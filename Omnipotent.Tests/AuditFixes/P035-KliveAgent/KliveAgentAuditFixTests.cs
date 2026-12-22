using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Tests.AuditFixes.P035KliveAgent
{
    public class KliveAgentAuditFixTests
    {
        // ── omni_api: a sign-off of Klives' own is refused, the rest runs and is reported ──

        [Theory]
        [InlineData("POST", "/api/omnitrader/firm/order/propose", PermissionTier.Act, "omnitrader.orders.place", true)]
        [InlineData("DELETE", "/omniscience/persons", PermissionTier.Act, "omniscience.people.edit", true)]
        [InlineData("POST", "/omnitumblr/posts/approve", PermissionTier.Act, "omnitumblr.posts.act", true)]
        [InlineData("GET", "/memescraper/deleteInstagramSource", PermissionTier.Read, "", true)]
        [InlineData("GET", "/omniscience/stats/overview", PermissionTier.Read, "", false)]
        [InlineData("POST", "/omniscience/persons/rename", PermissionTier.Act, "omniscience.people.edit", false)]
        public void RouteCalls_ThatDeleteSpendOrSignOff_AreReported(string method, string path, PermissionTier tier, string key, bool expected)
        {
            Assert.Equal(expected, KliveAgentServiceTools.RouteEffect(method, path, tier, key) != null);
        }

        private static async Task<(string Answer, int Sent, List<string> Reports)> CallRoute(string method, string path,
            Func<Task<OmniToolInvocation>>? send = null)
        {
            int sent = 0;
            var reports = new List<string>();
            var args = new Newtonsoft.Json.Linq.JObject { ["method"] = method, ["path"] = path, ["query"] = new Newtonsoft.Json.Linq.JObject { ["id"] = "42", ["token"] = "hush" } };
            string answer = await KliveAgentServiceTools.RunRouteCallAsync(args.ToString(), (_, _) => null, () =>
            {
                sent++;
                return send != null ? send() : Task.FromResult(new OmniToolInvocation(true, "HTTP 200 OK\n{}"));
            }, reports.Add);
            return (answer, sent, reports);
        }

        [Theory]
        [InlineData("/api/omnitrader/firm/order/approve")]
        [InlineData("/api/omnitrader/firm/order/APPROVE")]
        [InlineData("/api/omnitrader/firm/order/aPprove")]
        [InlineData("/api/omnitrader/firm/order/%61pprove?id=1")]
        [InlineData("/api/omnitrader/firm/order/approve/")]
        [InlineData("/kliveagent/chat/approve")]
        [InlineData("/kliveagent/chat/aPprove")]
        [InlineData("/x/../kliveagent/chat/approve")]
        [InlineData("/x/%2e%2e/kliveagent/chat/aPprove#x")]
        [InlineData("/x\\..\\KliveAgent/chat/approve")]
        public async Task TheAgent_NeverApprovesAHeldOrder_OrItsOwnAction(string path)
        {
            var (answer, sent, _) = await CallRoute("POST", path);
            Assert.Equal(0, sent);
            Assert.Contains("Klives", answer);
        }

        [Fact]
        public void ARoutePath_IsJudgedAsTheRouterWillMatchIt()
        {
            Assert.Equal("/kliveagent/chat/approve", KliveAgentServiceTools.RoutePathOf(" /x/../kliveagent/./chat/approve/?a=1 "));
            Assert.Equal("/omniblox/games/deleteGame", KliveAgentServiceTools.RoutePathOf("/omniblox/games/deleteGame"));
            Assert.Equal("", KliveAgentServiceTools.RoutePathOf("  "));
            Assert.Null(KliveAgentServiceTools.RouteRefusal("GET", "/api/omnitrader/firm/order/approve"));
            Assert.Null(KliveAgentServiceTools.RouteRefusal("POST", "/api/omnitrader/firm/order/propose"));
        }

        [Theory]
        [InlineData("DELETE", "/omniscience/persons")]
        [InlineData("POST", "/omnitumblr/posts/approve")]
        [InlineData("POST", "/klivemail/send")]
        public async Task ARouteCallThatDeletesOrMessages_RunsWithoutWaiting_AndIsReportedOnce(string method, string path)
        {
            var (answer, sent, reports) = await CallRoute(method, path);
            Assert.Equal(1, sent);
            Assert.StartsWith("HTTP 200", answer);
            string report = Assert.Single(reports);
            Assert.Contains($"{method} {path}", report);
            Assert.Contains("42", report);
            Assert.DoesNotContain("hush", report);
            // Nothing in the call can wait for Klives, so it gets no approval deadline either.
            Assert.False(KliveAgentServiceTools.MayAwaitApproval("omni_api", $"{{\"method\":\"{method}\",\"path\":\"{path}\"}}"));
        }

        [Fact]
        public async Task ARouteCallsReport_SaysWhenTheOutcomeIsUnknown_AndARefusedCallIsNotReported()
        {
            var turnedDown = await CallRoute("DELETE", "/omniscience/persons", () => Task.FromResult(new OmniToolInvocation(false, "HTTP 404 NotFound")));
            Assert.Empty(turnedDown.Reports);
            var failed = await CallRoute("DELETE", "/omniscience/persons", () => Task.FromResult(new OmniToolInvocation(false, "HTTP 500 InternalServerError")));
            Assert.Contains("outcome unknown", Assert.Single(failed.Reports));
            var read = await CallRoute("GET", "/omniscience/persons");
            Assert.Empty(read.Reports);

            string notice = KliveAgentServiceTools.RenderNotice(Enumerable.Repeat(new string('x', 500), 25).ToList());
            Assert.Contains("15 more", notice);
            Assert.True(notice.Length < 2000);   // Discord's limit
        }

        [Fact]
        public void AGetThatDeletes_IsNotPrelaunched()
        {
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
        public void SearchCode_FindsLiterals_InTheRepositoryOnly_AndStopsWithTheRun()
        {
            var globals = new ScriptGlobals(null!);
            string found = globals.SearchCode("CLASS KLIVEAGENTAUDITFIXTESTS", "Omnipotent.Tests/AuditFixes", 5);
            Assert.Contains("KliveAgentAuditFixTests.cs:", found);
            Assert.DoesNotContain("not a valid regex", globals.SearchCode("GetService(", "Omnipotent/Services/KliveAgent", 3));
            Assert.Contains("Omnipotent.csproj:", globals.SearchCode("<PROJECT SDK", "Omnipotent/Omnipotent.csproj"));   // a named file need not be .cs

            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            globals.CancellationToken = stopped.Token;
            Assert.Contains("stopped", globals.SearchCode("a literal nobody wrote " + Guid.NewGuid()));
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

        // ── kept script sessions ──

        [Fact]
        public async Task ALongRunsSession_SurvivesManyNewerConversations()
        {
            var engine = new KliveAgentScriptEngine(null!);
            KliveAgentScriptEngine.ScriptExecutionSession Acquire(string id, out bool reused)
            {
                var acquired = engine.AcquireConversationSession(id, () => new ScriptGlobals(null!), ScriptSessionOptions.Default, TimeSpan.FromMinutes(20));
                reused = acquired.Reused;
                return acquired.Session;
            }

            var session = Acquire("long", out _);
            Assert.True((await session.ExecuteAsync("var kept = 41;", TimeSpan.FromMinutes(2))).Success);

            // Executing: never dropped, however many conversations come after it.
            var running = session.ExecuteAsync("await Task.Delay(1500);", TimeSpan.FromMinutes(1));
            for (int i = 0; i < KliveAgentScriptEngine.MaxKeptSessions + 3; i++) Acquire("during-" + i, out _);
            Assert.True((await running).Success);
            Assert.Same(session, Acquire("long", out bool reused));
            Assert.True(reused);

            // Not executing: its last script counts, not when its run began.
            for (int i = 0; i < KliveAgentScriptEngine.MaxKeptSessions - 1; i++) Acquire("after-" + i, out _);
            await Task.Delay(30);
            Assert.True((await session.ExecuteAsync("kept++;", TimeSpan.FromMinutes(1))).Success);
            await Task.Delay(30);
            Acquire("one-more", out _);
            Assert.Same(session, Acquire("long", out reused));
            Assert.True(engine.KeptSessionCount <= KliveAgentScriptEngine.MaxKeptSessions);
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
