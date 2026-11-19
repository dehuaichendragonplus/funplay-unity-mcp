// Copyright (C) Funplay. Licensed under MIT.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Funplay.Editor.DI;
using Funplay.Editor.Settings;
using Funplay.Editor.Tools.Builtins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Funplay.Editor.Services.HybridTests
{
    /// <summary>
    /// Hybrid test runner: queues run_tests requests from any number of callers, merges the ones queued together,
    /// runs everything that does not need the Unity engine in parallel out-of-process hosts (Unity's own Mono loading
    /// the Editor's compiled assemblies), and runs only the remainder in this Editor's Test Runner.
    ///
    /// Batch lifecycle (persisted in Library/FunplayMcp/TestHost/queue.json, so domain reloads resume it):
    ///   waiting_compile → listing (EditMode test tree) → snapshot (copy Library/ScriptAssemblies) → host (sharded
    ///   processes; tests already known to need Unity start in the Editor meanwhile) → editor (what the host sent back,
    ///   and all PlayMode) → finished. Requests answered by the host alone are delivered as soon as the host stage ends.
    /// Batches are pipelined: once a batch has taken its snapshot, requests queued after it form the next batch and run
    ///   their own host shards while earlier batches are still in the host or Editor lane. Host processes are capped
    ///   across all batches; the Editor runs one Test Runner job at a time, oldest batch first.
    /// Correctness: the host only ever proves a pass; failures, error logs and missing native code are re-run in the
    /// Editor, whose result wins. See <see cref="HybridTestPlan.UntrustedReason"/>.
    /// </summary>
    [InitializeOnLoad]
    internal static class HybridTestScheduler
    {
        private const string ProtocolVersion = "2";
        private const double PumpIntervalSeconds = 0.5;
        private const int HostTimeoutSeconds = 30 * 60;
        private const double CoalesceSeconds = 1.0;

        private static double _nextPump;
        private static QueueState _state;
        private static LearnState _learn;
        private static List<HybridTestRef> _listedTests;
        private static Dictionary<string, string> _staticEditorReasons;
        private static bool _listing;

        static HybridTestScheduler()
        {
            EditorApplication.update -= Pump;
            EditorApplication.update += Pump;
        }

        // ================================================================== public API

        internal static RequestState Enqueue(string mode, HybridTestFilter filter, bool verify)
        {
            var state = Load();
            var request = new RequestState
            {
                id = Guid.NewGuid().ToString(),
                mode = mode,
                filter = filter ?? new HybridTestFilter(),
                verify = verify,
                status = "queued",
                phase = "queued",
                queuedAt = Now()
            };
            state.requests.Add(request);
            Prune(state);
            Save();
            return request;
        }

        internal static bool Owns(string jobId) => !string.IsNullOrEmpty(jobId) && Load().requests.Any(r => r.id == jobId);

        internal static JObject Describe(string jobId)
        {
            var state = Load();
            var request = state.requests.FirstOrDefault(r => r.id == jobId);
            if (request == null) return null;
            var job = new JObject
            {
                ["jobId"] = request.id,
                ["runner"] = "hybrid",
                ["status"] = request.status,
                ["phase"] = request.phase,
                ["mode"] = request.mode,
                ["queuedAt"] = request.queuedAt,
                ["filter"] = JObject.FromObject(request.filter)
            };
            if (request.verify) job["verify"] = true;
            if (request.startedAt != null) job["startedAt"] = request.startedAt;
            if (request.finishedAt != null) job["finishedAt"] = request.finishedAt;
            if (request.status == "queued")
                job["queuePosition"] = state.requests.Where(r => r.status == "queued").ToList().IndexOf(request) + 1;
            if (request.status != "finished") job["testsCompleted"] = 0;
            var batch = state.batches.FirstOrDefault(b => b.id == request.batchId);
            if (batch != null) job["batch"] = BatchSummary(batch);
            if (request.result != null)
                foreach (var property in request.result.Properties())
                    job[property.Name] = property.Value.DeepClone();
            return job;
        }

        internal static bool Cancel(string jobId)
        {
            var request = Load().requests.FirstOrDefault(r => r.id == jobId);
            if (request == null || request.status == "finished" || request.status == "cancelled") return false;
            request.status = "cancelled";
            request.phase = "cancelled";
            request.finishedAt = Now();
            Save();
            return true;
        }

        /// <summary>True while the hybrid runner drives this Editor's Test Runner (so the "editor" runner must wait).</summary>
        internal static bool OwnsEditorRun() => Load().batches.Any(b => b.editorJobId != null);

        // ================================================================== pump

        private static void Pump()
        {
            if (EditorApplication.timeSinceStartup < _nextPump) return;
            _nextPump = EditorApplication.timeSinceStartup + PumpIntervalSeconds;
            QueueState state;
            try
            {
                state = Load();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Funplay Tests] Hybrid test queue state unreadable: " + ex.Message);
                return;
            }
            if (state.batches.Count == 0 && !state.requests.Any(r => r.status == "queued")) return;

            var changed = false;
            try
            {
                changed = TryStartBatch(state);
            }
            catch (Exception ex)
            {
                Debug.LogError("[Funplay Tests] Hybrid test runner could not start a batch: " + ex);
            }
            // Oldest first: it gets free host slots and the Editor's Test Runner before later batches.
            foreach (var batch in state.batches.ToList())
            {
                try
                {
                    if (Advance(state, batch)) changed = true;
                }
                catch (Exception ex)
                {
                    Debug.LogError("[Funplay Tests] Hybrid test runner failed: " + ex);
                    FailBatch(state, batch, "Hybrid runner error: " + ex.Message);
                    changed = true;
                }
            }
            if (changed) Save();
        }

        private static bool TryStartBatch(QueueState state)
        {
            var queued = state.requests.Where(r => r.status == "queued").ToList();
            if (queued.Count == 0 || Elapsed(queued.Min(r => r.queuedAt)) < CoalesceSeconds) return false;
            // Listing and snapshot share the in-memory test tree; until the previous batch has its snapshot, new
            // requests keep queueing (and merge into the next batch).
            if (state.batches.Any(b => b.stage == "waiting_compile" || b.stage == "listing" || b.stage == "snapshot")) return false;
            var batch = new BatchState
            {
                id = Guid.NewGuid().ToString("N").Substring(0, 12),
                stage = "waiting_compile",
                createdAt = Now(),
                requestIds = queued.Select(r => r.id).ToList()
            };
            foreach (var request in queued)
            {
                request.status = "running";
                request.phase = "waiting_compile";
                request.batchId = batch.id;
                request.startedAt = Now();
            }
            // The test tree cannot change without a domain reload, which clears it; later batches reuse it.
            state.batches.Add(batch);
            return true;
        }

        private static bool Advance(QueueState state, BatchState batch)
        {
            switch (batch.stage)
            {
                case "waiting_compile":
                    if (EditorApplication.isCompiling || EditorApplication.isUpdating) return false;
                    batch.stage = Requests(state, batch).Any(r => r.mode == "EditMode") ? "listing" : "snapshot";
                    return true;

                case "listing":
                    if (_listedTests != null)
                    {
                        batch.stage = "snapshot";
                        return true;
                    }
                    if (!_listing) StartListing(state, batch);
                    return false;

                case "snapshot":
                    SetPhase(state, batch, "snapshot");
                    if (EditorApplication.isCompiling) { batch.stage = "waiting_compile"; return true; }
                    if (_listedTests == null && Requests(state, batch).Any(r => r.mode == "EditMode"))
                    {
                        batch.stage = "listing"; // the test tree lives in memory; a domain reload dropped it
                        return true;
                    }
                    Snapshot(state, batch);
                    return true;

                case "host":
                    return AdvanceHost(state, batch);

                case "editor":
                    return AdvanceEditor(state, batch);

                case "finished":
                    Finish(state, batch);
                    return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ listing & planning

        private static void StartListing(QueueState state, BatchState batch)
        {
            _listing = true;
            SetPhase(state, batch, "listing_tests");
            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            api.RetrieveTestList(TestMode.EditMode, root =>
            {
                _listing = false;
                var tests = new List<HybridTestRef>();
                var editorOnly = new Dictionary<string, string>();
                Collect(root, null, new List<string>(), tests, editorOnly);
                _staticEditorReasons = editorOnly;
                _listedTests = tests;
                _nextPump = 0;
            });
        }

        private static void Collect(ITestAdaptor node, string assembly, List<string> categories, List<HybridTestRef> tests, Dictionary<string, string> editorOnly)
        {
            if (node == null) return;
            if (node.IsTestAssembly) assembly = Path.GetFileNameWithoutExtension(node.Name);
            if (node.Categories != null && node.Categories.Length > 0) categories = categories.Concat(node.Categories).Distinct().ToList();
            if (!node.IsSuite)
            {
                // Parameterized cases sit under a method suite; their fixture is the nearest ancestor with a type.
                var parent = node.Parent;
                while (parent != null && TypeOf(parent) == null) parent = parent.Parent;
                var fixture = parent?.FullName ?? node.Parent?.FullName ?? node.FullName;
                tests.Add(new HybridTestRef { FullName = node.FullName, Assembly = assembly, Fixture = fixture, Categories = categories });
                var reason = StaticEditorReason(node);
                if (reason != null) editorOnly[node.FullName] = reason;
                return;
            }
            if (node.Children != null)
                foreach (var child in node.Children) Collect(child, assembly, categories, tests, editorOnly);
        }

        /// <summary>Tests that can only run inside Unity's frame loop never go to the host.</summary>
        private static string StaticEditorReason(ITestAdaptor test)
        {
            var method = MethodOf(test);
            if (method != null)
            {
                if (typeof(IEnumerator).IsAssignableFrom(method.ReturnType)) return "needs Unity: [UnityTest] coroutine";
                if (method.GetCustomAttributes(true).Any(a => a.GetType().Name == "UnityTestAttribute")) return "needs Unity: [UnityTest]";
            }
            var type = TypeOf(test);
            if (type != null && type.GetMethods().Any(m => m.GetCustomAttributes(true).Any(a =>
                    a.GetType().Name == "UnitySetUpAttribute" || a.GetType().Name == "UnityTearDownAttribute")))
                return "needs Unity: [UnitySetUp]/[UnityTearDown]";
            return null;
        }

        // ITestAdaptor exposes NUnit's IMethodInfo / ITypeInfo; this assembly does not reference NUnit.
        private static System.Reflection.MethodInfo MethodOf(ITestAdaptor test)
        {
            var method = test.GetType().GetProperty("Method")?.GetValue(test);
            return method?.GetType().GetProperty("MethodInfo")?.GetValue(method) as System.Reflection.MethodInfo;
        }

        private static Type TypeOf(ITestAdaptor test)
        {
            var typeInfo = test.GetType().GetProperty("TypeInfo")?.GetValue(test);
            return typeInfo?.GetType().GetProperty("Type")?.GetValue(typeInfo) as Type;
        }

        private static void Snapshot(QueueState state, BatchState batch)
        {
            var toolchain = HybridTestToolchain.Ensure(out var error);
            var requests = Requests(state, batch).ToList();
            var editModeRequests = requests.Where(r => r.mode == "EditMode").ToList();

            // Select each EditMode request's tests from the Editor's tree.
            var selectedByAssembly = new Dictionary<string, HybridTestRef>();
            foreach (var request in editModeRequests)
            {
                var selected = (_listedTests ?? new List<HybridTestRef>())
                    .Where(t => HybridTestPlan.Matches(new HybridTestCase { FullName = t.FullName, Assembly = t.Assembly, Categories = t.Categories ?? new List<string>() }, request.filter))
                    .ToList();
                request.selected = selected.Select(t => t.FullName).ToList();
                foreach (var test in selected) selectedByAssembly[HybridTestPlan.CanonicalName(test.FullName)] = test;
            }

            var editorReasons = new Dictionary<string, string>();
            var snapshotDir = Path.Combine(HybridTestToolchain.Root, "snapshots", batch.id);
            var hostTests = new List<HybridTestRef>();
            if (selectedByAssembly.Count > 0)
            {
                if (toolchain == null)
                {
                    foreach (var name in selectedByAssembly.Keys) editorReasons[name] = "test host unavailable: " + error;
                }
                else
                {
                    CopySnapshot(snapshotDir);
                    batch.snapshotDir = snapshotDir;
                    batch.indexPath = Path.Combine(snapshotDir, "index.txt");
                    toolchain.WriteIndex(snapshotDir, batch.indexPath);
                    var learn = LoadLearn();
                    var hashes = new Dictionary<string, string>();
                    foreach (var pair in selectedByAssembly)
                    {
                        var name = pair.Key;
                        var test = pair.Value;
                        string reason = null;
                        var dll = Path.Combine(snapshotDir, test.Assembly + ".dll");
                        if (!File.Exists(dll)) reason = "precompiled test assembly (not compiled by this Editor)";
                        else if (_staticEditorReasons != null && _staticEditorReasons.TryGetValue(test.FullName, out var staticReason)) reason = staticReason;
                        else
                        {
                            if (!hashes.TryGetValue(test.Assembly, out var hash)) hashes[test.Assembly] = hash = HybridTestToolchain.HashFile(dll);
                            if (learn.needsUnity.TryGetValue(name, out var learned) && learned.assemblyHash == hash) reason = learned.reason + " (learned)";
                        }
                        if (reason != null) editorReasons[name] = reason;
                        else hostTests.Add(new HybridTestRef { FullName = name, Assembly = test.Assembly, Fixture = test.Fixture, Categories = test.Categories });
                    }
                    batch.assemblyHashes = hashes;
                }
            }

            batch.editorReasons = editorReasons;
            batch.shards = HybridTestPlan.Shard(hostTests, KnownSeconds, Parallelism());
            var runsDir = RunsDirectory();
            foreach (var shard in batch.shards)
            {
                var stem = Path.Combine(runsDir, $"{batch.id}-{shard.assembly}-{batch.shards.IndexOf(shard)}");
                shard.filterPath = stem + ".filter.xml";
                shard.resultsPath = stem + ".xml";
                shard.logPath = stem + ".log";
                File.WriteAllText(shard.filterPath, HybridTestPlan.NUnitFilterXml(shard.tests), new UTF8Encoding(false));
            }
            batch.snapshotAt = Now();
            batch.stage = "host";
            SetPhase(state, batch, batch.shards.Count > 0 ? "host" : "editor");
        }

        private static void CopySnapshot(string target)
        {
            var source = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "ScriptAssemblies");
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            if (Application.platform == RuntimePlatform.OSXEditor && TryRun("/bin/cp", "-cR " + HybridTestToolchain.Quote(source) + " " + HybridTestToolchain.Quote(target)))
                return; // APFS clone: no data copied
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
                if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }

        private static bool TryRun(string file, string arguments)
        {
            try
            {
                using (var process = Process.Start(new ProcessStartInfo { FileName = file, Arguments = arguments, UseShellExecute = false, CreateNoWindow = true }))
                    return process != null && process.WaitForExit(30000) && process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------ host lane

        private static bool AdvanceHost(QueueState state, BatchState batch)
        {
            var changed = false;
            if (batch.editorRuns == null)
            {
                // Tests already known to need Unity (static, learned, precompiled) and every PlayMode request run in
                // the Editor while the host shards are still going, instead of after the slowest shard.
                batch.editorRuns = new List<EditorRun>();
                var early = EditModeRun(state, batch, null);
                if (early != null) batch.editorRuns.Add(early);
                batch.editorRuns.AddRange(PlayModeRuns(state, batch));
                changed = true;
            }
            changed |= PumpEditorRuns(state, batch);

            foreach (var shard in batch.shards.Where(s => s.status == "running"))
            {
                var done = File.Exists(shard.resultsPath + ".done");
                if (done || !IsAlive(shard.pid) || Elapsed(shard.startedAt) > HostTimeoutSeconds)
                {
                    if (!done) Kill(shard.pid);
                    shard.status = done ? "done" : Elapsed(shard.startedAt) > HostTimeoutSeconds ? "timeout" : "crashed";
                    shard.finishedAt = Now();
                    changed = true;
                }
            }

            var running = state.batches.Sum(b => b.shards?.Count(s => s.status == "running") ?? 0);
            foreach (var shard in batch.shards.Where(s => s.status == "pending"))
            {
                if (running >= Parallelism()) break;
                StartShard(batch, shard);
                running++;
                changed = true;
            }

            if (batch.shards.Any(s => s.status == "pending" || s.status == "running")) return changed;

            CollectHostResults(state, batch);
            // Only what the host just sent back (failures, missing natives) still has to run in the Editor.
            var covered = new HashSet<string>(batch.editorRuns.Where(r => r.mode == "EditMode").SelectMany(r => r.testNames));
            var remaining = EditModeRun(state, batch, covered);
            if (remaining != null) batch.editorRuns.Add(remaining);
            batch.stage = "editor";
            SetPhase(state, batch, "editor");
            return true;
        }

        private static void StartShard(BatchState batch, HybridTestShard shard)
        {
            var toolchain = HybridTestToolchain.Ensure(out _);
            var projectRoot = Path.GetDirectoryName(Application.dataPath);
            var args = new[]
            {
                "--debug", toolchain.HostPath,
                "--asm", Path.Combine(batch.snapshotDir, shard.assembly + ".dll"),
                "--index", batch.indexPath,
                "--filter-file", shard.filterPath,
                "--out", shard.resultsPath,
                "--cwd", projectRoot,
                "--datapath", Application.dataPath,
                "--log", shard.logPath
            };
            var info = new ProcessStartInfo
            {
                FileName = toolchain.Mono,
                Arguments = string.Join(" ", args.Select(HybridTestToolchain.Quote)),
                WorkingDirectory = projectRoot,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                // CreateProcess(bInheritHandles: TRUE) would hand the host every inheritable Editor handle, the MCP
                // port included; ShellExecuteEx does not. The host needs no redirected streams (it writes --log).
                info.UseShellExecute = true;
                info.WindowStyle = ProcessWindowStyle.Hidden;
            }
            var process = Process.Start(info);
            shard.pid = process?.Id ?? 0;
            shard.startedAt = Now();
            shard.status = "running";
        }

        private static void CollectHostResults(QueueState state, BatchState batch)
        {
            var learn = LoadLearn();
            var hostCases = new List<HybridTestCase>();
            foreach (var shard in batch.shards)
            {
                if (shard.status != "done" || !File.Exists(shard.resultsPath))
                {
                    var reason = shard.status == "timeout" ? $"timed out in the host after {HostTimeoutSeconds}s" : "the host process exited without results";
                    foreach (var name in shard.tests)
                        if (!batch.editorReasons.ContainsKey(name)) batch.editorReasons[name] = reason;
                    continue;
                }
                var logged = File.Exists(shard.resultsPath + ".errors")
                    ? new HashSet<string>(File.ReadAllLines(shard.resultsPath + ".errors"))
                    : new HashSet<string>();
                foreach (var test in HybridTestResults.Parse(shard.resultsPath))
                {
                    hostCases.Add(test);
                    learn.seconds[test.FullName] = Math.Round(test.Duration, 3);
                    var reason = HybridTestPlan.UntrustedReason(test, logged, out var needsUnity);
                    if (needsUnity && batch.assemblyHashes != null && batch.assemblyHashes.TryGetValue(shard.assembly, out var hash))
                        learn.needsUnity[test.FullName] = new LearnedRoute { reason = reason, assemblyHash = hash };
                    else if (reason == null) learn.needsUnity.Remove(test.FullName);
                    if (reason != null && !batch.editorReasons.ContainsKey(test.FullName)) batch.editorReasons[test.FullName] = reason;
                }
            }
            SaveLearn();

            // Persist trusted host results for delivery (the shard XML files stay until the batch ends).
            var hostResults = HybridTestPlan.ByName(hostCases);
            batch.hostTrusted = hostResults.Keys.Where(n => !batch.editorReasons.ContainsKey(n)).ToList();

            // Requests the host fully answered do not wait for the Editor.
            foreach (var request in Requests(state, batch).Where(r => r.mode == "EditMode" && !r.verify))
                if (request.selected.All(n => !batch.editorReasons.ContainsKey(HybridTestPlan.CanonicalName(n))))
                    Deliver(state, batch, request, hostResults, new Dictionary<string, List<HybridTestCase>>());
        }

        // ------------------------------------------------------------------ editor lane

        private static bool AdvanceEditor(QueueState state, BatchState batch)
        {
            var changed = PumpEditorRuns(state, batch);
            if (batch.editorJobId != null || batch.editorRunIndex < batch.editorRuns.Count) return changed;
            batch.stage = "finished";
            return true;
        }

        /// <summary>Runs the planned Editor runs one at a time, whenever the Editor's Test Runner is free.</summary>
        private static bool PumpEditorRuns(QueueState state, BatchState batch)
        {
            if (batch.editorJobId != null)
            {
                var job = TestRunnerFunctions.LoadJob();
                if (job != null && job.Value<string>("jobId") == batch.editorJobId && job.Value<string>("status") == "running") return false;
                var finished = batch.editorRuns[batch.editorRunIndex];
                // Another batch may already have started the next job; the results file is what counts.
                finished.status = job != null && job.Value<string>("jobId") == batch.editorJobId ? job.Value<string>("status")
                    : File.Exists(finished.resultsPath ?? string.Empty) ? "completed" : "lost";
                batch.editorJobId = null;
                batch.editorRunIndex++;
                return true;
            }
            if (batch.editorRunIndex >= batch.editorRuns.Count) return false;

            // Wait for the Editor to be free: no compile, no Play Mode, no other Test Runner job.
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode) return false;
            var active = TestRunnerFunctions.LoadJob();
            if (active != null && active.Value<string>("status") == "running") return false;

            var next = batch.editorRuns[batch.editorRunIndex];
            next.resultsPath = Path.Combine(RunsDirectory(), $"{batch.id}-editor-{batch.editorRunIndex}-{next.mode}.xml");
            var filter = new Filter { testMode = next.mode == "PlayMode" ? TestMode.PlayMode : TestMode.EditMode };
            if (next.testNames.Count > 0) filter.testNames = next.testNames.ToArray();
            if (next.dimension == "tests") filter.groupNames = next.values.Select(HybridTestPlan.NamePattern).ToArray();
            if (next.dimension == "categories") filter.categoryNames = next.values.ToArray();
            if (next.dimension == "assemblies") filter.assemblyNames = next.values.ToArray();
            var jobId = TestRunnerFunctions.StartEditorRun(filter, next.resultsPath, out var error);
            if (jobId == null)
            {
                next.status = "error: " + error;
                batch.editorRunIndex++;
                return true;
            }
            next.status = "running";
            batch.editorJobId = jobId;
            return true;
        }

        /// <summary>One EditMode run with every selected test routed to the Editor (all of them under verify), minus <paramref name="covered"/>.</summary>
        private static EditorRun EditModeRun(QueueState state, BatchState batch, HashSet<string> covered)
        {
            var editMode = Requests(state, batch).Where(r => r.mode == "EditMode" && r.status == "running").ToList();
            var names = editMode
                .SelectMany(r => (r.selected ?? new List<string>()).Where(n => batch.editorReasons.ContainsKey(HybridTestPlan.CanonicalName(n)) || r.verify))
                .Distinct()
                .Where(n => covered == null || !covered.Contains(n))
                .ToList();
            return names.Count == 0 ? null : new EditorRun { mode = "EditMode", testNames = names, requestIds = editMode.Select(r => r.id).ToList() };
        }

        private static IEnumerable<EditorRun> PlayModeRuns(QueueState state, BatchState batch)
        {
            var playMode = Requests(state, batch).Where(r => r.mode == "PlayMode" && r.status == "running").ToList();
            foreach (var plan in HybridTestPlan.Plan("PlayMode", playMode.Select(r => new KeyValuePair<string, HybridTestFilter>(r.id, r.filter))))
                yield return new EditorRun { mode = "PlayMode", dimension = plan.dimension, values = plan.values, requestIds = plan.requestIds };
        }

        // ------------------------------------------------------------------ delivery

        private static void Finish(QueueState state, BatchState batch)
        {
            var hostResults = HybridTestPlan.ByName(batch.shards.Where(s => s.status == "done" && File.Exists(s.resultsPath))
                .SelectMany(s => HybridTestResults.Parse(s.resultsPath)));
            var editorResults = HybridTestPlan.ByName((batch.editorRuns ?? new List<EditorRun>())
                .Where(run => run.resultsPath != null && File.Exists(run.resultsPath))
                .SelectMany(run => HybridTestResults.Parse(run.resultsPath)));

            foreach (var request in Requests(state, batch).Where(r => r.status == "running").ToList())
                Deliver(state, batch, request, hostResults, editorResults);

            try
            {
                if (batch.snapshotDir != null && Directory.Exists(batch.snapshotDir)) Directory.Delete(batch.snapshotDir, true);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Funplay Tests] Could not delete test snapshot: " + ex.Message);
            }
            state.batches.Remove(batch);
            PruneRunFiles();
        }

        private static void Deliver(QueueState state, BatchState batch, RequestState request,
            Dictionary<string, List<HybridTestCase>> hostResults, Dictionary<string, List<HybridTestCase>> editorResults)
        {
            if (request.status != "running") return;
            var result = new JObject();
            var cases = new List<HybridTestCase>();
            var lanes = new Dictionary<string, string>();
            var mismatches = new JArray();
            var missing = new JArray();

            if (request.mode == "EditMode")
            {
                foreach (var name in (request.selected ?? new List<string>()).Select(HybridTestPlan.CanonicalName).Distinct())
                {
                    hostResults.TryGetValue(name, out var host);
                    editorResults.TryGetValue(name, out var editor);
                    var routed = batch.editorReasons.ContainsKey(name);
                    var chosen = routed || (request.verify && editor != null) ? editor : host;
                    if (chosen == null)
                    {
                        missing.Add(name);
                        continue;
                    }
                    if (request.verify && host != null && editor != null && !routed)
                    {
                        var hostOutcome = string.Join(",", host.Select(c => c.Result).OrderBy(r => r));
                        var editorOutcome = string.Join(",", editor.Select(c => c.Result).OrderBy(r => r));
                        if (hostOutcome != editorOutcome)
                            mismatches.Add(new JObject { ["test"] = name, ["host"] = hostOutcome, ["editor"] = editorOutcome });
                    }
                    lanes[name] = chosen == editor ? "editor" : "host";
                    cases.AddRange(chosen);
                }
            }
            else
            {
                cases = editorResults.Values.SelectMany(list => list).Where(c => HybridTestPlan.Matches(c, request.filter)).ToList();
                foreach (var c in cases) lanes[c.FullName] = "editor";
            }

            HybridTestResults.Summarize(result, cases);
            foreach (var failure in ((JArray)result["failures"]).OfType<JObject>())
            {
                var test = failure.Value<string>("test");
                failure["lane"] = lanes.TryGetValue(test, out var lane) ? lane : "editor";
            }
            var reasons = cases.Where(c => lanes.TryGetValue(c.FullName, out var l) && l == "editor" && batch.editorReasons.ContainsKey(c.FullName))
                .GroupBy(c => Shorten(batch.editorReasons[c.FullName])).OrderByDescending(g => g.Count()).Take(10)
                .ToDictionary(g => g.Key, g => g.Count());
            result["routing"] = new JObject
            {
                ["host"] = lanes.Count(l => l.Value == "host"),
                ["editor"] = lanes.Count(l => l.Value == "editor"),
                ["editorReasons"] = JObject.FromObject(reasons)
            };
            if (missing.Count > 0)
            {
                result["missingResults"] = missing;
                result["error"] = $"{missing.Count} selected test(s) produced no result in either lane.";
                result["resultState"] = "Error";
            }
            if (request.verify) result["verifyMismatches"] = mismatches;

            request.status = "finished";
            request.phase = "finished";
            request.finishedAt = Now();
            request.result = result;
        }

        private static string Shorten(string reason) => reason.Length > 120 ? reason.Substring(0, 120) : reason;

        private static void FailBatch(QueueState state, BatchState batch, string message)
        {
            foreach (var shard in batch.shards ?? new List<HybridTestShard>())
                if (shard.status == "running") Kill(shard.pid);
            foreach (var request in Requests(state, batch).Where(r => r.status == "running"))
            {
                var result = new JObject { ["error"] = message };
                HybridTestResults.Summarize(result, Enumerable.Empty<HybridTestCase>());
                result["resultState"] = "Error";
                request.status = "finished";
                request.phase = "finished";
                request.finishedAt = Now();
                request.result = result;
            }
            state.batches.Remove(batch);
            try
            {
                if (batch.snapshotDir != null && Directory.Exists(batch.snapshotDir)) Directory.Delete(batch.snapshotDir, true);
            }
            catch
            {
            }
        }

        // ================================================================== helpers

        private static IEnumerable<RequestState> Requests(QueueState state, BatchState batch) =>
            batch.requestIds.Select(id => state.requests.FirstOrDefault(r => r.id == id)).Where(r => r != null);

        private static void SetPhase(QueueState state, BatchState batch, string phase)
        {
            foreach (var request in Requests(state, batch).Where(r => r.status == "running")) request.phase = phase;
        }

        private static JObject BatchSummary(BatchState batch) => new JObject
        {
            ["id"] = batch.id,
            ["stage"] = batch.stage,
            ["mergedRequests"] = batch.requestIds.Count,
            ["snapshotAt"] = batch.snapshotAt,
            ["hostShards"] = batch.shards?.Count ?? 0,
            ["hostShardsDone"] = batch.shards?.Count(s => s.status != "pending" && s.status != "running") ?? 0,
            ["editorRuns"] = batch.editorRuns?.Count ?? 0,
            ["editorRunsDone"] = batch.editorRunIndex
        };

        private static double? KnownSeconds(string fullName) =>
            LoadLearn().seconds.TryGetValue(fullName, out var seconds) ? seconds : (double?)null;

        internal static int Parallelism()
        {
            var settings = RootScopeServices.Services?.GetService(typeof(ISettingsController)) as ISettingsController;
            var configured = settings?.HybridTestHostParallelism ?? 0;
            if (configured > 0) return Math.Min(16, configured);
            return Math.Max(1, Math.Min(8, SystemInfo.processorCount - 2));
        }

        private static bool IsAlive(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (var process = Process.GetProcessById(pid)) return !process.HasExited;
            }
            catch
            {
                return false;
            }
        }

        private static void Kill(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid)) process.Kill();
            }
            catch
            {
            }
        }

        private static string RunsDirectory()
        {
            var dir = Path.Combine(HybridTestToolchain.Root, "runs");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void PruneRunFiles()
        {
            try
            {
                var active = new HashSet<string>((_state?.batches ?? new List<BatchState>()).Select(b => b.id));
                bool Active(string name) => active.Any(id => name.StartsWith(id, StringComparison.Ordinal));
                foreach (var file in new DirectoryInfo(RunsDirectory()).GetFiles().Where(f => !Active(f.Name))
                             .OrderByDescending(f => f.LastWriteTimeUtc).Skip(200))
                    file.Delete();
                var snapshots = Path.Combine(HybridTestToolchain.Root, "snapshots");
                if (Directory.Exists(snapshots))
                    foreach (var dir in Directory.GetDirectories(snapshots))
                        if (!active.Contains(Path.GetFileName(dir)))
                            Directory.Delete(dir, true);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Funplay Tests] Could not prune hybrid test files: " + ex.Message);
            }
        }

        private static void Prune(QueueState state)
        {
            state.requests.RemoveAll(r => (r.status == "finished" || r.status == "cancelled") && Elapsed(r.finishedAt) > 24 * 60 * 60);
            var done = state.requests.Where(r => r.status == "finished" || r.status == "cancelled").ToList();
            foreach (var old in done.Take(Math.Max(0, done.Count - 100))) state.requests.Remove(old);
        }

        internal static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        private static double Elapsed(string timestamp)
        {
            if (timestamp == null || !DateTime.TryParseExact(timestamp, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                return 0;
            return (DateTime.Now - at).TotalSeconds;
        }

        // ================================================================== persistence

        private static string StatePath => Path.Combine(HybridTestToolchain.Root, "queue.json");
        private static string LearnPath => Path.Combine(HybridTestToolchain.Root, "learned.json");

        private static QueueState Load()
        {
            if (_state != null) return _state;
            QueueState loaded = null;
            if (File.Exists(StatePath))
            {
                try { loaded = JsonConvert.DeserializeObject<QueueState>(File.ReadAllText(StatePath)); }
                catch (Exception ex) { Debug.LogWarning("[Funplay Tests] Resetting unreadable hybrid test queue: " + ex.Message); }
            }
            if (loaded == null || loaded.version != ProtocolVersion) loaded = new QueueState();
            // A listing in flight is lost on domain reload; restart it.
            if (loaded.batches == null) loaded.batches = new List<BatchState>();
            if (loaded.batches.Any(b => b.stage == "listing")) _listing = false;
            return _state = loaded;
        }

        private static void Save() => WriteJson(StatePath, _state);

        private static LearnState LoadLearn()
        {
            if (_learn != null) return _learn;
            try
            {
                if (File.Exists(LearnPath)) _learn = JsonConvert.DeserializeObject<LearnState>(File.ReadAllText(LearnPath));
            }
            catch
            {
            }
            return _learn = _learn ?? new LearnState();
        }

        private static void SaveLearn() => WriteJson(LearnPath, _learn);

        private static void WriteJson(string path, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(value, Formatting.Indented), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
        }

        // ================================================================== state model

        [Serializable]
        private sealed class QueueState
        {
            public string version = ProtocolVersion;
            public List<RequestState> requests = new List<RequestState>();
            public List<BatchState> batches = new List<BatchState>();
        }

        [Serializable]
        internal sealed class RequestState
        {
            public string id, mode, status, phase, queuedAt, startedAt, finishedAt, batchId;
            public bool verify;
            public HybridTestFilter filter = new HybridTestFilter();
            public List<string> selected;
            public JObject result;
        }

        [Serializable]
        private sealed class BatchState
        {
            public string id, stage, createdAt, snapshotAt, snapshotDir, indexPath, editorJobId;
            public List<string> requestIds = new List<string>();
            public List<HybridTestShard> shards = new List<HybridTestShard>();
            public Dictionary<string, string> editorReasons = new Dictionary<string, string>();
            public Dictionary<string, string> assemblyHashes;
            public List<string> hostTrusted;
            public List<EditorRun> editorRuns;
            public int editorRunIndex;
        }

        [Serializable]
        private sealed class EditorRun
        {
            public string mode, dimension, status = "pending", resultsPath;
            public List<string> testNames = new List<string>();
            public List<string> values = new List<string>();
            public List<string> requestIds = new List<string>();
        }

        [Serializable]
        private sealed class LearnState
        {
            public Dictionary<string, double> seconds = new Dictionary<string, double>();
            public Dictionary<string, LearnedRoute> needsUnity = new Dictionary<string, LearnedRoute>();
        }

        [Serializable]
        private sealed class LearnedRoute
        {
            public string reason, assemblyHash;
        }
    }
}
