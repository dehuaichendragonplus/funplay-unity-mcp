// Copyright (C) Funplay. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using Newtonsoft.Json.Linq;

namespace Funplay.Editor.Services.HybridTests
{
    /// <summary>Reads batchmode NUnit results and shapes per-request job payloads.</summary>
    internal static class HybridTestResults
    {
        internal const int MaxFailures = 50;
        private const int MaxText = 500;

        internal static List<HybridTestCase> Parse(string xmlPath)
        {
            var doc = new XmlDocument();
            doc.Load(xmlPath);
            return ParseDocument(doc);
        }

        internal static List<HybridTestCase> ParseXml(string xml)
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            return ParseDocument(doc);
        }

        private static List<HybridTestCase> ParseDocument(XmlDocument doc)
        {
            var cases = new List<HybridTestCase>();
            if (doc.DocumentElement != null)
                Walk(doc.DocumentElement, string.Empty, new List<string>(), cases);
            return cases;
        }

        private static void Walk(XmlElement node, string assembly, List<string> categories, List<HybridTestCase> cases)
        {
            if (node.Name == "test-suite" && node.GetAttribute("type") == "Assembly")
                assembly = Regex.Replace(node.GetAttribute("name") ?? string.Empty, @"\.dll$", string.Empty, RegexOptions.IgnoreCase);

            var own = categories;
            if (node["properties"] is XmlElement props)
            {
                foreach (XmlElement property in props.GetElementsByTagName("property"))
                {
                    if (property.ParentNode != props || property.GetAttribute("name") != "Category") continue;
                    if (own == categories) own = new List<string>(categories);
                    own.Add(property.GetAttribute("value"));
                }
            }

            if (node.Name == "test-case")
            {
                var message = node.SelectSingleNode("failure/message") ?? node.SelectSingleNode("reason/message");
                var stack = node.SelectSingleNode("failure/stack-trace");
                double.TryParse(node.GetAttribute("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration);
                cases.Add(new HybridTestCase
                {
                    FullName = node.GetAttribute("fullname"),
                    Assembly = assembly,
                    Categories = own,
                    Result = node.GetAttribute("result"),
                    Duration = duration,
                    Message = message?.InnerText,
                    StackTrace = stack?.InnerText
                });
                return;
            }

            foreach (XmlNode child in node.ChildNodes)
                if (child is XmlElement element) Walk(element, assembly, own, cases);
        }

        /// <summary>
        /// Same field names as the in-Editor test job so existing get_task / get_test_job consumers keep working.
        /// </summary>
        internal static void Summarize(JObject job, IEnumerable<HybridTestCase> selected)
        {
            var cases = selected.ToList();
            int pass = 0, fail = 0, skip = 0, inconclusive = 0;
            var failures = new JArray();
            foreach (var test in cases)
            {
                switch (test.Result)
                {
                    case "Passed": pass++; break;
                    case "Failed":
                        fail++;
                        if (failures.Count < MaxFailures)
                            failures.Add(new JObject
                            {
                                ["test"] = test.FullName,
                                ["message"] = Truncate(test.Message),
                                ["stackTrace"] = Truncate(test.StackTrace)
                            });
                        break;
                    case "Skipped": skip++; break;
                    default: inconclusive++; break;
                }
            }

            job["resultState"] = fail > 0 ? "Failed" : cases.Count == 0 ? "Empty" : "Passed";
            job["passCount"] = pass;
            job["failCount"] = fail;
            job["skipCount"] = skip;
            job["inconclusiveCount"] = inconclusive;
            job["totalTests"] = cases.Count;
            job["testsCompleted"] = cases.Count;
            job["durationSeconds"] = Math.Round(cases.Sum(c => c.Duration), 2);
            job["failures"] = failures;
        }

        /// <summary>Distinct compiler error lines from a batchmode log, for runs that produced no results file.</summary>
        internal static List<string> CompileErrors(string logPath, int max = 20)
        {
            var errors = new List<string>();
            if (!File.Exists(logPath)) return errors;
            foreach (var line in File.ReadLines(logPath))
            {
                if (!Regex.IsMatch(line, @"error CS\d+")) continue;
                var trimmed = line.Trim();
                if (!errors.Contains(trimmed)) errors.Add(trimmed);
                if (errors.Count >= max) break;
            }
            return errors;
        }

        private static string Truncate(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= MaxText) return s;
            return s.Substring(0, MaxText) + $"... (+{s.Length - MaxText} chars)";
        }
    }
}
