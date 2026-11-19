// Copyright (C) Funplay. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Funplay.Editor.Services.HybridTests
{
    /// <summary>
    /// The filter a single run_tests request asked for. Empty means "every test of that mode".
    /// Within one request the three dimensions intersect, like Unity's own Filter.
    /// </summary>
    [Serializable]
    internal sealed class HybridTestFilter
    {
        public List<string> testNames = new List<string>();
        public List<string> categoryNames = new List<string>();
        public List<string> assemblyNames = new List<string>();

        internal bool IsEmpty => testNames.Count == 0 && categoryNames.Count == 0 && assemblyNames.Count == 0;
    }

    /// <summary>One leaf test case read back from an NUnit results file.</summary>
    internal sealed class HybridTestCase
    {
        internal string FullName;
        internal string Assembly;
        internal List<string> Categories = new List<string>();
        internal string Result;
        internal double Duration;
        internal string Message;
        internal string StackTrace;
    }

    /// <summary>A leaf test known from the Editor's test tree.</summary>
    [Serializable]
    internal sealed class HybridTestRef
    {
        public string FullName;
        public string Assembly;
        public string Fixture;
        public List<string> Categories = new List<string>();
    }

    /// <summary>One out-of-process host invocation: one assembly, explicit test names.</summary>
    [Serializable]
    internal sealed class HybridTestShard
    {
        public string assembly;
        public List<string> tests = new List<string>();
        public double estimatedSeconds;
        public string filterPath, resultsPath, logPath, status = "pending", startedAt, finishedAt;
        public int pid;
    }

    /// <summary>One in-Editor Test Runner invocation (PlayMode lane) that serves one or more queued requests.</summary>
    [Serializable]
    internal sealed class HybridTestRunPlan
    {
        public string mode;
        /// <summary>"all", "tests", "categories" or "assemblies".</summary>
        public string dimension;
        public List<string> values = new List<string>();
        public List<string> requestIds = new List<string>();
    }

    /// <summary>
    /// Pure merge / split / trust logic for the hybrid runner, kept free of Unity APIs so it can be unit tested.
    ///
    /// Unity's command line intersects -testFilter, -testCategory and -assemblyNames, so a union across
    /// dimensions cannot be expressed in one invocation. Requests are therefore grouped by the first
    /// dimension they carry (test names, then categories, then assemblies) and each group runs once with
    /// the union of its values. A run only has to be a superset of every request it serves: each request's
    /// own full filter is re-applied when its results are split out.
    /// </summary>
    internal static class HybridTestPlan
    {
        private static readonly string[] DimensionOrder = { "tests", "categories", "assemblies" };

        internal static List<HybridTestRunPlan> Plan(string mode, IEnumerable<KeyValuePair<string, HybridTestFilter>> requests)
        {
            var list = requests.ToList();
            var runs = new List<HybridTestRunPlan>();
            if (list.Count == 0) return runs;

            if (list.Any(r => r.Value == null || r.Value.IsEmpty))
            {
                runs.Add(new HybridTestRunPlan { mode = mode, dimension = "all", requestIds = list.Select(r => r.Key).ToList() });
                return runs;
            }

            foreach (var dimension in DimensionOrder)
            {
                var run = new HybridTestRunPlan { mode = mode, dimension = dimension };
                foreach (var request in list)
                {
                    if (PrimaryDimension(request.Value) != dimension) continue;
                    run.requestIds.Add(request.Key);
                    foreach (var value in Values(request.Value, dimension))
                        if (!run.values.Contains(value, StringComparer.Ordinal)) run.values.Add(value);
                }
                if (run.requestIds.Count > 0) runs.Add(run);
            }
            return runs;
        }

        internal static string PrimaryDimension(HybridTestFilter filter)
        {
            if (filter.testNames.Count > 0) return "tests";
            if (filter.categoryNames.Count > 0) return "categories";
            return "assemblies";
        }

        private static IEnumerable<string> Values(HybridTestFilter filter, string dimension)
        {
            switch (dimension)
            {
                case "tests": return filter.testNames;
                case "categories": return filter.categoryNames;
                default: return filter.assemblyNames;
            }
        }

        /// <summary>
        /// A test name selects that test and everything below it (fixture → its tests, test → its
        /// parameterized cases), matching how run_tests' test_names already behaves for fixture names.
        /// The pattern is what batchmode -testFilter expects; ';' separates patterns there, so it is
        /// widened to '.' (any character) inside a name.
        /// </summary>
        /// <summary>
        /// The name a test carries in NUnit result XML. Unity's test tree makes duplicate case names unique by
        /// inserting " GeneratedTestCase&lt;i&gt;" (e.g. <c>T(System.Int32[] GeneratedTestCase2)</c>); results keep the
        /// shared NUnit name, so routing and delivery key on this form and allow several results per name.
        /// </summary>
        internal static string CanonicalName(string name) =>
            string.IsNullOrEmpty(name) ? name : Regex.Replace(name, @" GeneratedTestCase\d+(\)?)$", "$1");

        internal static Dictionary<string, List<HybridTestCase>> ByName(IEnumerable<HybridTestCase> cases)
        {
            var map = new Dictionary<string, List<HybridTestCase>>();
            foreach (var test in cases)
            {
                if (!map.TryGetValue(test.FullName, out var list)) map[test.FullName] = list = new List<HybridTestCase>();
                list.Add(test);
            }
            return map;
        }

        internal static string NamePattern(string name)
        {
            return "^" + Regex.Escape(name.Trim()).Replace(";", ".") + @"($|[.(])";
        }

        internal static bool Matches(HybridTestCase test, HybridTestFilter filter)
        {
            if (filter == null || filter.IsEmpty) return true;
            if (filter.testNames.Count > 0 &&
                !filter.testNames.Any(n => Regex.IsMatch(test.FullName ?? string.Empty, NamePattern(n))))
                return false;
            if (filter.assemblyNames.Count > 0 &&
                !filter.assemblyNames.Any(a => string.Equals(a, test.Assembly, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (filter.categoryNames.Count > 0 &&
                !filter.categoryNames.Any(c => test.Categories.Contains(c, StringComparer.OrdinalIgnoreCase)))
                return false;
            return true;
        }

        /// <summary>Command line arguments that select a planned run (empty for a full run).</summary>
        internal static List<string> FilterArguments(HybridTestRunPlan run)
        {
            var args = new List<string>();
            switch (run.dimension)
            {
                case "tests":
                    args.Add("-testFilter");
                    args.Add(string.Join(";", run.values.Select(NamePattern)));
                    break;
                case "categories":
                    args.Add("-testCategory");
                    args.Add(string.Join(";", run.values));
                    break;
                case "assemblies":
                    args.Add("-assemblyNames");
                    args.Add(string.Join(";", run.values));
                    break;
            }
            return args;
        }

        // ---------------------------------------------------------------- host sharding

        internal const double UnknownTestSeconds = 0.05;
        private const double MinShardSeconds = 3.0;

        /// <summary>
        /// Splits the host-lane tests into at most <paramref name="slots"/> shards per assembly (a host process loads
        /// one assembly). Fixtures are kept together unless a fixture alone exceeds the per-shard target, in which case
        /// its tests are spread individually; units are placed largest-first into the currently lightest shard (LPT).
        /// Every shard lists explicit test names, so a shard never runs tests nobody asked for.
        /// </summary>
        internal static List<HybridTestShard> Shard(IEnumerable<HybridTestRef> tests, Func<string, double?> knownSeconds, int slots)
        {
            slots = Math.Max(1, slots);
            var list = tests.ToList();
            var cost = list.ToDictionary(t => t.FullName, t => knownSeconds(t.FullName) ?? UnknownTestSeconds);
            var target = Math.Max(MinShardSeconds, cost.Values.Sum() / slots);
            var shards = new List<HybridTestShard>();

            foreach (var assembly in list.GroupBy(t => t.Assembly))
            {
                var units = new List<KeyValuePair<double, List<string>>>();
                foreach (var fixture in assembly.GroupBy(t => t.Fixture))
                {
                    var fixtureSeconds = fixture.Sum(t => cost[t.FullName]);
                    if (fixtureSeconds > target)
                        units.AddRange(fixture.Select(t => new KeyValuePair<double, List<string>>(cost[t.FullName], new List<string> { t.FullName })));
                    else
                        units.Add(new KeyValuePair<double, List<string>>(fixtureSeconds, fixture.Select(t => t.FullName).ToList()));
                }

                var assemblySeconds = units.Sum(u => u.Key);
                var count = Math.Max(1, Math.Min(Math.Min(slots, units.Count), (int)Math.Ceiling(assemblySeconds / target)));
                var bins = Enumerable.Range(0, count).Select(_ => new HybridTestShard { assembly = assembly.Key }).ToList();
                foreach (var unit in units.OrderByDescending(u => u.Key))
                {
                    var bin = bins.OrderBy(b => b.estimatedSeconds).First();
                    bin.tests.AddRange(unit.Value);
                    bin.estimatedSeconds += unit.Key;
                }
                shards.AddRange(bins.Where(b => b.tests.Count > 0));
            }
            return shards.OrderByDescending(s => s.estimatedSeconds).ToList();
        }

        internal static string NUnitFilterXml(IEnumerable<string> testNames)
        {
            var sb = new System.Text.StringBuilder("<filter><or>");
            foreach (var name in testNames)
                sb.Append("<test>").Append(System.Security.SecurityElement.Escape(name)).Append("</test>");
            return sb.Append("</or></filter>").ToString();
        }

        // ---------------------------------------------------------------- trust

        private static readonly Regex NeedsUnity = new Regex(
            @"MissingMethodException|No log scope|TypeInitializationException|TypeLoadException|ReflectionTypeLoadException|" +
            @"SecurityException|UnityException|EntryPointNotFoundException|DllNotFoundException|Could not load file or assembly|ECall",
            RegexOptions.Compiled);

        /// <summary>
        /// The host only ever proves a pass. Returns null when the host result can be taken as-is, otherwise why the
        /// test must be (re)run in the Editor. <paramref name="needsUnity"/> marks results caused by missing native
        /// Unity code, which the router remembers so later runs send the test straight to the Editor.
        /// </summary>
        internal static string UntrustedReason(HybridTestCase test, ICollection<string> loggedErrors, out bool needsUnity)
        {
            needsUnity = false;
            var logged = loggedErrors != null && loggedErrors.Contains(test.FullName);
            switch (test.Result)
            {
                case "Passed":
                    return logged ? "logged an error or exception in the host" : null;
                case "Skipped":
                    return null;
                case "Failed":
                    var first = (test.Message ?? string.Empty).Split('\n')[0].Trim();
                    if (NeedsUnity.IsMatch(test.Message ?? string.Empty) || NeedsUnity.IsMatch(test.StackTrace ?? string.Empty))
                    {
                        needsUnity = true;
                        return "needs Unity: " + (first.Length > 160 ? first.Substring(0, 160) : first);
                    }
                    return "failed in the host; confirmed in the Editor";
                default:
                    return "result '" + test.Result + "' in the host";
            }
        }

        internal static List<string> SplitList(string csv)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(csv)) return list;
            foreach (var part in csv.Split(','))
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0 && !list.Contains(trimmed, StringComparer.Ordinal)) list.Add(trimmed);
            }
            return list;
        }
    }
}
