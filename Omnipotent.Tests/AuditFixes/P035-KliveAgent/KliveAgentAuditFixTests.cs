using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Tests.AuditFixes.P035KliveAgent
{
    public class KliveAgentAuditFixTests
    {
        // ── omni_api: money, deletes, messages and sign-offs ask Klives ──

        [Theory]
        [InlineData("POST", "/api/omnitrader/firm/order/propose", PermissionTier.Act, "omnitrader.orders.place", true)]
        [InlineData("DELETE", "/omniscience/persons", PermissionTier.Act, "omniscience.people.edit", true)]
        [InlineData("POST", "/omnitumblr/posts/approve", PermissionTier.Act, "omnitumblr.posts.act", true)]
        [InlineData("GET", "/memescraper/deleteInstagramSource", PermissionTier.Read, "", true)]
        [InlineData("GET", "/omniscience/stats/overview", PermissionTier.Read, "", false)]
        [InlineData("POST", "/omniscience/persons/rename", PermissionTier.Act, "omniscience.people.edit", false)]
        public void RouteCalls_ThatDeleteSpendOrSignOff_NeedApproval(string method, string path, PermissionTier tier, string key, bool expected)
        {
            Assert.Equal(expected, KliveAgentServiceTools.RouteNeedsApproval(method, path, tier, key));
        }

        [Fact]
        public void TheAgent_NeverApprovesAHeldOrder_OrItsOwnAction()
        {
            Assert.NotNull(KliveAgentServiceTools.RouteRefusal("POST", "/api/omnitrader/firm/order/approve"));
            Assert.NotNull(KliveAgentServiceTools.RouteRefusal("POST", "/kliveagent/chat/approve"));
            Assert.Null(KliveAgentServiceTools.RouteRefusal("GET", "/api/omnitrader/firm/order/approve"));
            Assert.Null(KliveAgentServiceTools.RouteRefusal("POST", "/api/omnitrader/firm/order/propose"));
        }

        [Fact]
        public void AnOrderRouteCall_GetsTheApprovalDeadline_AndIsNotPrelaunched()
        {
            const string propose = "{\"method\":\"POST\",\"path\":\"/api/omnitrader/firm/order/propose\"}";
            Assert.True(KliveAgentServiceTools.MayAwaitApproval("omni_api", propose));
            Assert.False(KliveAgentServiceTools.IsParallelSafe("omni_api", "{\"method\":\"GET\",\"path\":\"/memescraper/deleteInstagramSource\"}"));
            Assert.True(KliveAgentServiceTools.IsParallelSafe("omni_api", "{\"method\":\"GET\",\"path\":\"/omniscience/stats/overview\"}"));
        }

        // ── script helpers ──

        [Fact]
        public void SearchCodeRegex_ReportsABadPattern_InsteadOfNoMatches()
        {
            string result = new ScriptGlobals(null!).SearchCodeRegex("GetService(");
            Assert.Contains("not a valid regex", result);
        }

        [Fact]
        public void SearchCodeHybrid_RanksLinesThatHoldTheTerms()
        {
            string result = new ScriptGlobals(null!).SearchCodeHybrid("SearchCodeHybrid BM25", 5);
            Assert.DoesNotContain("No matches", result);
            Assert.Contains(".cs:", result);
        }

        [Fact]
        public void Uptime_KeepsTheDays()
        {
            Assert.Equal("3d 02:00:00", ScriptGlobals.FormatUptime(new TimeSpan(3, 2, 0, 0)));
            Assert.Equal("02:05:09", ScriptGlobals.FormatUptime(new TimeSpan(0, 2, 5, 9)));
        }

        [Fact]
        public void ReadFile_ReturnsCommentsAndBlankLines()
        {
            string text = new ScriptGlobals(null!).ReadFile("Omnipotent.Tests/AuditFixes/P035-KliveAgent/KliveAgentAuditFixTests.cs", 1, 12);
            Assert.Contains("// ── omni_api", text);
            Assert.Contains("    2 | ", text);
            Assert.Contains("(lines 1-12 of", text);
        }

        // ── abandoned scripts ──

        [Fact]
        public async Task AnAbandonedScript_DoesNotWriteIntoTheNextScriptsOutput()
        {
            var session = new KliveAgentScriptEngine(null!).CreateSession(new ScriptGlobals(null!));
            var first = await session.ExecuteAsync(
                "for (int i = 0; i < 60; i++) { Log(\"zombie\"); System.Threading.Thread.Sleep(50); }", TimeSpan.FromSeconds(1));
            Assert.False(first.Success);

            var second = await session.ExecuteAsync("await Task.Delay(1500); Log(\"mine\");", TimeSpan.FromMinutes(1));
            Assert.True(second.Success, second.ErrorMessage);
            Assert.Equal("mine", second.Output);
        }

        // ── stats ──

        [Fact]
        public async Task AStatsFileThatDoesNotLoad_IsKeptAside_BeforeAnySave()
        {
            string dir = Path.Combine(Path.GetTempPath(), "kliveagent-stats-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "KliveAgentStats.json");
                const string bad = "{ \"TotalMessages\": [ not json";
                File.WriteAllText(path, bad);
                var logged = new List<string>();
                var stats = new KliveAgentStats(path) { ErrorLogger = (_, message) => { lock (logged) logged.Add(message); } };
                await stats.InitializeAsync();

                Assert.Contains(logged, m => m.Contains("did not load"));
                var aside = Directory.GetFiles(dir, "KliveAgentStats.json.unreadable-*");
                Assert.Single(aside);
                Assert.Equal(bad, File.ReadAllText(aside[0]));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void FailureBreakdown_CountAndRate_ComeFromOneCounter()
        {
            var stats = new KliveAgentStats(Path.Combine(Path.GetTempPath(), "kliveagent-stats-" + Guid.NewGuid().ToString("N") + ".json"));
            stats.Record(10, 10, 1, scripts: 10, scriptFailures: 2);
            var breakdown = stats.BuildScriptFailureBreakdown();
            Assert.Equal(2, breakdown.TotalFailures);
            Assert.Equal(20.0, breakdown.FailureRatePct);
            Assert.Equal(breakdown.TotalFailures, breakdown.CompileFailures + breakdown.RuntimeFailures + breakdown.UncategorizedFailures);
        }
    }
}
