// Copyright (C) Funplay. Licensed under MIT.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Funplay.Editor.MCP.Server;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace Funplay.Editor.Services.HybridTests
{
    /// <summary>
    /// Builds the out-of-process test host from sources shipped in this package, using only what the Unity
    /// installation and the project already contain: the bundled Mono runtime and compiler, Unity.Cecil.dll,
    /// the project's NUnit (com.unity.ext.nunit) and the Editor's own UnityEngine.CoreModule.dll.
    /// Output is cached per Unity version / package source / NUnit build under Library/FunplayMcp/TestHost.
    /// </summary>
    internal sealed class HybridTestToolchain
    {
        internal const string HostExe = "test-host.exe";
        internal const string ShimsAssembly = "FunplayTestHostShims";

        internal string Mono;
        internal string Directory;
        internal string NUnit;
        internal List<string> PatchedMethods = new List<string>();
        internal List<string> MissingMethods = new List<string>();

        internal string HostPath => Path.Combine(Directory, HostExe);

        private static HybridTestToolchain _cached;

        internal static string Root => Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "FunplayMcp", "TestHost");

        /// <summary>Returns a ready toolchain, building it synchronously on first use (a few seconds).</summary>
        internal static HybridTestToolchain Ensure(out string error)
        {
            error = null;
            try
            {
                var mono = MCPBrokerProcessManager.ResolveMono(null);
                if (mono == null) { error = "Unity-bundled Mono runtime was not found."; return null; }
                var compiler = MCPBrokerProcessManager.ResolveCompiler(mono);
                if (compiler == null) { error = "Unity-bundled C# compiler was not found."; return null; }
                var nunit = FindNUnit();
                if (nunit == null) { error = "nunit.framework.dll (com.unity.ext.nunit) was not found; is com.unity.test-framework installed?"; return null; }
                var cecil = FindEditorManaged("Unity.Cecil.dll");
                if (cecil == null) { error = "Unity.Cecil.dll was not found in the Editor installation."; return null; }
                var coreModule = typeof(UnityEngine.Object).Assembly.Location;
                var sources = SourceDirectory();
                if (sources == null) { error = "Test host sources are missing from the package."; return null; }

                var key = Hash(string.Join("|", new[]
                {
                    Application.unityVersion, "toolchain-2", mono, nunit, new FileInfo(nunit).Length.ToString(), coreModule,
                    new FileInfo(coreModule).Length.ToString(), File.GetLastWriteTimeUtc(coreModule).Ticks.ToString(),
                    File.ReadAllText(Path.Combine(sources, "test-host.cs.txt")),
                    File.ReadAllText(Path.Combine(sources, "test-host-shims.cs.txt")),
                    File.ReadAllText(Path.Combine(sources, "test-host-patcher.cs.txt"))
                })).Substring(0, 16);
                var dir = Path.Combine(Root, "toolchain", key);
                var ready = Path.Combine(dir, "ready.txt");
                if (_cached != null && _cached.Directory == dir) return _cached;

                var toolchain = new HybridTestToolchain { Mono = mono, Directory = dir, NUnit = Path.Combine(dir, "nunit.framework.dll") };
                if (!File.Exists(ready))
                {
                    if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
                    System.IO.Directory.CreateDirectory(dir);
                    File.Copy(nunit, toolchain.NUnit, true);
                    File.Copy(cecil, Path.Combine(dir, "Unity.Cecil.dll"), true);
                    foreach (var name in new[] { "test-host", "test-host-shims", "test-host-patcher" })
                        File.Copy(Path.Combine(sources, name + ".cs.txt"), Path.Combine(dir, name + ".cs"), true);

                    Run(mono, new[] { compiler, "-nologo", "-target:library", "-out:" + ShimsAssembly + ".dll", "-r:nunit.framework.dll", "test-host-shims.cs" }, dir);
                    Run(mono, new[] { compiler, "-nologo", "-target:exe", "-out:" + HostExe, "-r:nunit.framework.dll", "-r:" + ShimsAssembly + ".dll", "test-host.cs" }, dir);
                    // Code under test may start background work that throws (e.g. a type initializer that needs the
                    // engine). Mono would terminate the whole host on such an exception; the legacy policy keeps the
                    // host alive so the remaining tests still produce results.
                    File.WriteAllText(Path.Combine(dir, HostExe + ".config"),
                        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration>\n  <runtime>\n    <legacyUnhandledExceptionPolicy enabled=\"1\" />\n  </runtime>\n</configuration>\n");
                    Run(mono, new[] { compiler, "-nologo", "-target:exe", "-out:test-host-patcher.exe", "-r:Unity.Cecil.dll", "test-host-patcher.cs" }, dir);
                    var patchLog = Run(mono, new[] { "test-host-patcher.exe", coreModule, ShimsAssembly + ".dll", "UnityEngine.CoreModule.dll" }, dir);
                    File.WriteAllText(ready, patchLog);
                    PruneOldToolchains(dir);
                }

                foreach (var line in File.ReadAllLines(ready))
                {
                    if (line.StartsWith("patched ")) toolchain.PatchedMethods.Add(line.Substring(8));
                    else if (line.StartsWith("missing ")) toolchain.MissingMethods.Add(line.Substring(8));
                }
                if (toolchain.MissingMethods.Count > 0)
                    UnityEngine.Debug.LogWarning("[Funplay Tests] Test host could not replace: " + string.Join(", ", toolchain.MissingMethods) +
                                                 ". Tests calling them run in the Editor instead.");
                return _cached = toolchain;
            }
            catch (Exception ex)
            {
                error = "Test host build failed: " + ex.Message;
                return null;
            }
        }

        /// <summary>
        /// name→path lines the host resolves assemblies from, in priority order: the toolchain (patched CoreModule,
        /// shims, NUnit), the compiled-assembly snapshot, then every precompiled and engine assembly the Editor knows.
        /// </summary>
        internal void WriteIndex(string snapshotDirectory, string indexPath)
        {
            var lines = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string path)
            {
                if (string.IsNullOrEmpty(path) || !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return;
                var name = Path.GetFileNameWithoutExtension(path);
                if (seen.Add(name)) lines.Add(name + "\t" + Path.GetFullPath(path));
            }

            foreach (var dll in System.IO.Directory.GetFiles(Directory, "*.dll")) Add(dll);
            foreach (var dll in System.IO.Directory.GetFiles(snapshotDirectory, "*.dll")) Add(dll);
            try
            {
                foreach (var path in CompilationPipeline.GetPrecompiledAssemblyPaths(CompilationPipeline.PrecompiledAssemblySources.All)) Add(path);
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning("[Funplay Tests] Could not list precompiled assemblies: " + ex.Message);
            }
            foreach (var engineDir in new[] { Path.GetDirectoryName(typeof(UnityEngine.Object).Assembly.Location), Path.GetDirectoryName(typeof(EditorApplication).Assembly.Location) })
                if (System.IO.Directory.Exists(engineDir))
                    foreach (var dll in System.IO.Directory.GetFiles(engineDir, "*.dll")) Add(dll);
            File.WriteAllLines(indexPath, lines);
        }

        private static string Run(string mono, string[] args, string workingDirectory)
        {
            var info = new ProcessStartInfo
            {
                FileName = mono,
                Arguments = string.Join(" ", args.Select(Quote)),
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = Process.Start(info))
            {
                if (process == null) throw new InvalidOperationException("could not start " + args[0]);
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60000))
                {
                    try { process.Kill(); } catch { }
                    throw new TimeoutException(Path.GetFileName(args[0]) + " timed out");
                }
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(Path.GetFileName(args[args.Length - 1]) + ": " + stderr.Result + stdout.Result);
                return stdout.Result;
            }
        }

        private static string FindNUnit()
        {
            try
            {
                foreach (var path in CompilationPipeline.GetPrecompiledAssemblyPaths(CompilationPipeline.PrecompiledAssemblySources.All))
                    if (string.Equals(Path.GetFileName(path), "nunit.framework.dll", StringComparison.OrdinalIgnoreCase)) return path;
            }
            catch
            {
            }
            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "nunit.framework");
            return loaded != null && File.Exists(loaded.Location) ? loaded.Location : null;
        }

        private static string FindEditorManaged(string fileName)
        {
            var managed = Path.GetDirectoryName(typeof(EditorApplication).Assembly.Location);
            foreach (var dir in new[] { managed, Path.Combine(managed ?? string.Empty, "UnityEngine") })
            {
                var path = Path.Combine(dir ?? string.Empty, fileName);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        private static string SourceDirectory()
        {
            try
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(HybridTestToolchain).Assembly);
                if (package != null)
                {
                    var dir = Path.Combine(package.resolvedPath, "Editor", "Services", "HybridTests", "HostSource");
                    if (File.Exists(Path.Combine(dir, "test-host.cs.txt"))) return dir;
                }
            }
            catch
            {
            }
            return null;
        }

        private static void PruneOldToolchains(string keep)
        {
            try
            {
                foreach (var dir in System.IO.Directory.GetDirectories(Path.Combine(Root, "toolchain")))
                    if (!string.Equals(Path.GetFullPath(dir), Path.GetFullPath(keep), StringComparison.Ordinal))
                        System.IO.Directory.Delete(dir, true);
            }
            catch
            {
            }
        }

        internal static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", string.Empty).ToLowerInvariant();
        }

        internal static string HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant().Substring(0, 16);
        }

        internal static string Quote(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? value : "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }
}
