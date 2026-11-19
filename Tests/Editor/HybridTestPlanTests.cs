// Copyright (C) Funplay. Licensed under MIT.
using System.Collections.Generic;
using System.Linq;
using Funplay.Editor.Services.HybridTests;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Funplay.Editor.Tests
{
    internal sealed class HybridTestPlanTests
    {
        private static KeyValuePair<string, HybridTestFilter> Request(string id, string tests = null, string categories = null, string assemblies = null)
        {
            return new KeyValuePair<string, HybridTestFilter>(id, new HybridTestFilter
            {
                testNames = HybridTestPlan.SplitList(tests),
                categoryNames = HybridTestPlan.SplitList(categories),
                assemblyNames = HybridTestPlan.SplitList(assemblies)
            });
        }

        [Test]
        public void IdenticalRequests_ShareOneRun()
        {
            var runs = HybridTestPlan.Plan("EditMode", new[] { Request("a", tests: "Game.Tests.Shop"), Request("b", tests: "Game.Tests.Shop") });

            Assert.That(runs, Has.Count.EqualTo(1));
            Assert.That(runs[0].values, Is.EqualTo(new[] { "Game.Tests.Shop" }));
            Assert.That(runs[0].requestIds, Is.EqualTo(new[] { "a", "b" }));
        }

        [Test]
        public void AnyUnfilteredRequest_TurnsTheModeIntoOneFullRun()
        {
            var runs = HybridTestPlan.Plan("EditMode", new[] { Request("a", tests: "X.Y"), Request("b"), Request("c", assemblies: "Asm") });

            Assert.That(runs, Has.Count.EqualTo(1));
            Assert.That(runs[0].dimension, Is.EqualTo("all"));
            Assert.That(HybridTestPlan.FilterArguments(runs[0]), Is.Empty);
            Assert.That(runs[0].requestIds, Is.EquivalentTo(new[] { "a", "b", "c" }));
        }

        [Test]
        public void DifferentDimensions_RunSeparately_SmallestScopeFirst()
        {
            var runs = HybridTestPlan.Plan("EditMode", new[]
            {
                Request("asm", assemblies: "Game.Tests"),
                Request("t1", tests: "Game.Tests.A"),
                Request("cat", categories: "Fast"),
                Request("t2", tests: "Game.Tests.B,Game.Tests.A"),
            });

            Assert.That(runs.Select(r => r.dimension), Is.EqualTo(new[] { "tests", "categories", "assemblies" }));
            Assert.That(runs[0].values, Is.EqualTo(new[] { "Game.Tests.A", "Game.Tests.B" }));
            Assert.That(runs[0].requestIds, Is.EqualTo(new[] { "t1", "t2" }));
        }

        [Test]
        public void RequestWithSeveralDimensions_IsServedByItsTestNames_AndKeepsItsIntersection()
        {
            var request = Request("a", tests: "Game.Tests", categories: "Fast");
            var runs = HybridTestPlan.Plan("EditMode", new[] { request });

            Assert.That(runs.Single().dimension, Is.EqualTo("tests"));
            var fast = new HybridTestCase { FullName = "Game.Tests.A.One", Categories = new List<string> { "Fast" } };
            var slow = new HybridTestCase { FullName = "Game.Tests.A.Two", Categories = new List<string> { "Slow" } };
            Assert.That(HybridTestPlan.Matches(fast, request.Value), Is.True);
            Assert.That(HybridTestPlan.Matches(slow, request.Value), Is.False);
        }

        [TestCase("Game.Tests.Shop", "Game.Tests.Shop.Buy", true)]
        [TestCase("Game.Tests.Shop", "Game.Tests.Shop", true)]
        [TestCase("Game.Tests.Shop.Buy", "Game.Tests.Shop.Buy(1,\"a\")", true)]
        [TestCase("Game.Tests.Shop", "Game.Tests.ShopExtra.Buy", false)]
        [TestCase("Game.Tests.Shop", "Other.Game.Tests.Shop.Buy", false)]
        public void TestNames_SelectThemselvesAndEverythingBelow(string name, string fullName, bool expected)
        {
            var filter = new HybridTestFilter { testNames = new List<string> { name } };
            Assert.That(HybridTestPlan.Matches(new HybridTestCase { FullName = fullName }, filter), Is.EqualTo(expected));
        }

        [Test]
        public void TestFilterArgument_IsAnchoredAndSemicolonSafe()
        {
            var run = new HybridTestRunPlan { dimension = "tests", values = new List<string> { "A.B", "C;D" } };
            var args = HybridTestPlan.FilterArguments(run);

            Assert.That(args[0], Is.EqualTo("-testFilter"));
            Assert.That(args[1].Split(';'), Has.Length.EqualTo(2));
            Assert.That(args[1], Does.StartWith("^A\\.B"));
        }

        [Test]
        public void ResultsXml_IsSplitPerRequest_WithAssemblyAndInheritedCategories()
        {
            const string xml = @"<test-run>
  <test-suite type=""Assembly"" name=""Game.Tests.dll"">
    <test-suite type=""TestFixture"" fullname=""Game.Tests.Shop"">
      <properties><property name=""Category"" value=""Fast"" /></properties>
      <test-case fullname=""Game.Tests.Shop.Buy"" result=""Passed"" duration=""0.5"" />
      <test-case fullname=""Game.Tests.Shop.Sell"" result=""Failed"" duration=""0.25"">
        <failure><message>expected 1</message><stack-trace>at Sell()</stack-trace></failure>
      </test-case>
    </test-suite>
  </test-suite>
  <test-suite type=""Assembly"" name=""Other.Tests.dll"">
    <test-case fullname=""Other.Tests.Misc.Works"" result=""Skipped"" duration=""0"" />
  </test-suite>
</test-run>";
            var cases = HybridTestResults.ParseXml(xml);
            Assert.That(cases, Has.Count.EqualTo(3));
            Assert.That(cases[1].Assembly, Is.EqualTo("Game.Tests"));
            Assert.That(cases[1].Categories, Is.EqualTo(new[] { "Fast" }));
            Assert.That(cases[2].Categories, Is.Empty);

            var shop = new JObject();
            HybridTestResults.Summarize(shop, cases.Where(c => HybridTestPlan.Matches(c, new HybridTestFilter { categoryNames = new List<string> { "Fast" } })));
            Assert.That(shop.Value<string>("resultState"), Is.EqualTo("Failed"));
            Assert.That(shop.Value<int>("passCount"), Is.EqualTo(1));
            Assert.That(shop.Value<int>("failCount"), Is.EqualTo(1));
            Assert.That(shop.Value<int>("totalTests"), Is.EqualTo(2));
            Assert.That(shop["failures"][0].Value<string>("message"), Is.EqualTo("expected 1"));

            var other = new JObject();
            HybridTestResults.Summarize(other, cases.Where(c => HybridTestPlan.Matches(c, new HybridTestFilter { assemblyNames = new List<string> { "Other.Tests" } })));
            Assert.That(other.Value<string>("resultState"), Is.EqualTo("Passed"));
            Assert.That(other.Value<int>("skipCount"), Is.EqualTo(1));
        }
        [Test]
        public void Shards_StayWithinOneAssembly_AndSpreadOneHeavyFixtureByTest()
        {
            var tests = new List<HybridTestRef>();
            for (var i = 0; i < 3; i++) tests.Add(new HybridTestRef { FullName = "A.Heavy.T" + i, Assembly = "A", Fixture = "A.Heavy" });
            for (var i = 0; i < 20; i++) tests.Add(new HybridTestRef { FullName = "A.Light.T" + i, Assembly = "A", Fixture = "A.Light" });
            tests.Add(new HybridTestRef { FullName = "B.Only.T", Assembly = "B", Fixture = "B.Only" });
            var seconds = new Dictionary<string, double> { ["A.Heavy.T0"] = 100, ["A.Heavy.T1"] = 90, ["A.Heavy.T2"] = 80 };

            var shards = HybridTestPlan.Shard(tests, n => seconds.TryGetValue(n, out var s) ? s : (double?)null, 4);

            Assert.That(shards.All(s => s.tests.All(t => t.StartsWith(s.assembly + "."))), Is.True);
            Assert.That(shards.SelectMany(s => s.tests).OrderBy(t => t), Is.EqualTo(tests.Select(t => t.FullName).OrderBy(t => t)));
            var heavyShards = shards.Where(s => s.tests.Any(t => t.StartsWith("A.Heavy"))).ToList();
            Assert.That(heavyShards, Has.Count.EqualTo(3), "each heavy test gets its own process");
            Assert.That(shards.Single(s => s.assembly == "B").tests, Is.EqualTo(new[] { "B.Only.T" }));
        }

        [Test]
        public void NUnitFilterXml_EscapesNames()
        {
            Assert.That(HybridTestPlan.NUnitFilterXml(new[] { "A.B(\"<x>\")" }),
                Is.EqualTo("<filter><or><test>A.B(&quot;&lt;x&gt;&quot;)</test></or></filter>"));
        }

        [TestCase("Passed", null, false, false, null)]
        [TestCase("Passed", null, true, false, "logged an error or exception in the host")]
        [TestCase("Skipped", null, false, false, null)]
        [TestCase("Failed", "System.MissingMethodException : assembly:<unknown assembly>", false, true, "needs Unity")]
        [TestCase("Failed", "System.InvalidOperationException : No log scope is available", false, true, "needs Unity")]
        [TestCase("Failed", "  Expected: 4\n  But was:  10", false, false, "failed in the host; confirmed in the Editor")]
        [TestCase("Inconclusive", null, false, false, "result 'Inconclusive' in the host")]
        public void HostOnlyProvesPasses(string result, string message, bool logged, bool expectNeedsUnity, string expectReasonStart)
        {
            var test = new HybridTestCase { FullName = "A.B.C", Result = result, Message = message };
            var reason = HybridTestPlan.UntrustedReason(test, logged ? new[] { "A.B.C" } : new string[0], out var needsUnity);

            Assert.That(needsUnity, Is.EqualTo(expectNeedsUnity));
            if (expectReasonStart == null) Assert.That(reason, Is.Null);
            else Assert.That(reason, Does.StartWith(expectReasonStart));
        }

        [TestCase("A.B.T(System.Int32[] GeneratedTestCase2)", "A.B.T(System.Int32[])")]
        [TestCase("A.B.T GeneratedTestCase0", "A.B.T")]
        [TestCase("A.B.T(1,2)", "A.B.T(1,2)")]
        [TestCase("A.B.GeneratedTestCase", "A.B.GeneratedTestCase")]
        public void CanonicalNameDropsUnityUniqueSuffix(string listed, string expected)
        {
            Assert.That(HybridTestPlan.CanonicalName(listed), Is.EqualTo(expected));
        }

        [Test]
        public void ByNameKeepsEveryCaseSharingAName()
        {
            var map = HybridTestPlan.ByName(new[]
            {
                new HybridTestCase { FullName = "A.T(System.Int32[])", Result = "Passed" },
                new HybridTestCase { FullName = "A.T(System.Int32[])", Result = "Failed" },
                new HybridTestCase { FullName = "A.U", Result = "Passed" }
            });

            Assert.That(map["A.T(System.Int32[])"].Select(c => c.Result), Is.EquivalentTo(new[] { "Passed", "Failed" }));
            Assert.That(map["A.U"].Count, Is.EqualTo(1));
        }
    }
}
