using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.AuditFixes.P029Demiurge
{
    [Collection("DemiurgeSerial")]
    public class P029DemiurgeAuditTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-p029-tests", Guid.NewGuid().ToString("N"));

        public P029DemiurgeAuditTests()
        {
            Directory.CreateDirectory(root);
            StewardAutonomyPolicy.ResetForTests();
        }

        public void Dispose()
        {
            StewardAutonomyPolicy.ResetForTests();
            try { Directory.Delete(root, recursive: true); } catch { }
            GC.SuppressFinalize(this);
        }

        // ── I0057 / I0073: autonomy policy ──

        [Fact]
        public void HostShellOff_RefusesScriptStimulusHooks_ButNotOtherHooks()
        {
            var s = new StewardSettings { StewardID = "p" };
            s.TrySet("allowHostShell", "false");
            Assert.NotNull(StewardAutonomyPolicy.FindViolation("p", s, "create_stimulus_hook",
                "{\"sourceKind\":\"Script\",\"sourceSpec\":{\"script\":\"await Emit(\\\"x\\\");\"}}", out _));
            Assert.Null(StewardAutonomyPolicy.FindViolation("p", s, "create_stimulus_hook",
                "{\"sourceKind\":\"timer\",\"sourceSpec\":{\"intervalSeconds\":60}}", out _));

            var on = new StewardSettings { StewardID = "p" };
            Assert.Null(StewardAutonomyPolicy.FindViolation("p", on, "create_stimulus_hook",
                "{\"sourceKind\":\"script\",\"sourceSpec\":{\"script\":\"\"}}", out _));
        }

        [Fact]
        public void BlockedSites_RefusePageScripts_ThatCouldNavigateAnywhere()
        {
            var s = new StewardSettings { StewardID = "p" };
            Assert.True(s.TrySet("blockedDomains", new JArray("facebook.com")));
            Assert.NotNull(StewardAutonomyPolicy.FindViolation("p", s, "computer_cdp",
                "{\"action\":\"evaluate\",\"expression\":\"location.href='https://face'+'book.com'\"}", out _));
            Assert.NotNull(StewardAutonomyPolicy.FindViolation("p", s, "computer_cdp",
                "{\"action\":\"send\",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":\"window.open('x')\"}}", out _));
            Assert.NotNull(StewardAutonomyPolicy.FindViolation("p", s, "computer_browser_action",
                "{\"op\":\"script\",\"script\":\"location.href='x'\"}", out _));
            Assert.Null(StewardAutonomyPolicy.FindViolation("p", s, "computer_browser_action",
                "{\"op\":\"click\",\"ref\":\"e1\"}", out _));

            // With no blocked sites, page scripts are untouched.
            var open = new StewardSettings { StewardID = "p" };
            Assert.Null(StewardAutonomyPolicy.FindViolation("p", open, "computer_cdp",
                "{\"action\":\"evaluate\",\"expression\":\"1+1\"}", out _));
        }

        // ── I0072: attempt key ──

        [Fact]
        public void AttemptKey_KeepsScriptBodies_ButStillDropsOneTimeCodes()
        {
            Assert.NotEqual(
                StewardAttemptKey.For("execute_csharp", "{\"code\":\"return 1;\"}"),
                StewardAttemptKey.For("execute_csharp", "{\"code\":\"return File.ReadAllText(\\\"a\\\");\"}"));
            Assert.NotEqual(
                StewardAttemptKey.For("run_script", "{\"code\":\"A();\"}"),
                StewardAttemptKey.For("run_script", "{\"code\":\"B();\"}"));
            Assert.Equal(
                StewardAttemptKey.For("computer_type", "{\"text\":\"submit\",\"code\":\"114522\"}"),
                StewardAttemptKey.For("computer_type", "{\"text\":\"submit\",\"code\":\"998877\"}"));
        }

        // ── I0065: handovers ──

        [Fact]
        public void Handovers_CorruptFile_IsKeptAside_BeforeANewRecordIsSaved()
        {
            var store = new StewardAgentHandoverStore(_ => { }, root);
            string path = store.GetPath("p");
            File.WriteAllText(path, "[{\"HandoverID\":\"old\", truncated");

            Assert.Empty(store.List("p")); // a read does not touch the file
            Assert.Equal("[{\"HandoverID\":\"old\", truncated", File.ReadAllText(path));

            store.Record(new StewardAgentHandover { StewardID = "p", AgentID = "a", Role = "r" });
            var aside = Directory.GetFiles(root, "p.handovers.json.corrupt-*");
            Assert.Single(aside);
            Assert.Equal("[{\"HandoverID\":\"old\", truncated", File.ReadAllText(aside[0]));
        }

        [Fact]
        public void Handovers_LockedFile_IsNotOverwritten()
        {
            if (!OperatingSystem.IsWindows()) return; // exclusive locks are a Windows behaviour
            var store = new StewardAgentHandoverStore(_ => { }, root);
            store.Record(new StewardAgentHandover { StewardID = "p", AgentID = "first", Role = "r" });
            string path = store.GetPath("p");
            string before = File.ReadAllText(path);

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<IOException>(() =>
                    store.Record(new StewardAgentHandover { StewardID = "p", AgentID = "second", Role = "r" }));

            Assert.Equal(before, File.ReadAllText(path));
            Assert.Single(store.List("p"));
        }

        // ── I0069 / I0070 / I0071: artifact index ──

        [Fact]
        public void Artifacts_SaveAppendsOneLine_AndRecordsSurviveAFreshStore()
        {
            var store = new StewardArtifactStore(_ => { }, root);
            var a = store.Save("p", new byte[] { 1 }, "image/jpeg", "first");
            var b = store.Save("p", new byte[] { 2 }, "image/jpeg", "second");
            store.Validate("p", a.ArtifactID, true, "ok");

            Assert.Equal(3, File.ReadAllLines(Path.Combine(root, "p.index.jsonl")).Length);
            var fresh = new StewardArtifactStore(_ => { }, root);
            Assert.Equal(StewardArtifactStore.ArtifactLifecycleState.Validated, fresh.GetRecord("p", a.ArtifactID)!.State);
            Assert.Equal("second", fresh.GetRecord("p", b.ArtifactID)!.Description);
            Assert.Equal(2, fresh.List("p").Count);
        }

        [Fact]
        public void Artifacts_LegacyIndex_IsMigrated_AndACorruptOneIsKeptAside()
        {
            var legacy = new List<StewardArtifactStore.ArtifactRecord>
            {
                new() { ArtifactID = "live", StewardID = "p", Description = "live one" },
                new() { ArtifactID = "gone", StewardID = "p", Description = "old one", Degraded = true },
            };
            File.WriteAllText(Path.Combine(root, "p.index.json"), JsonConvert.SerializeObject(legacy));
            var store = new StewardArtifactStore(_ => { }, root);
            Assert.Equal("live one", store.GetRecord("p", "live")!.Description);
            Assert.True(store.GetRecord("p", "gone")!.Degraded);
            Assert.True(File.Exists(Path.Combine(root, "p.index.json.bak")));

            File.WriteAllText(Path.Combine(root, "q.index.json"), "[{\"ArtifactID\":\"x\" torn");
            var saved = store.Save("q", new byte[] { 3 }, "image/jpeg", "new");
            Assert.Single(Directory.GetFiles(root, "q.index.json.corrupt-*"));
            Assert.NotNull(store.GetRecord("q", saved.ArtifactID));
        }

        [Fact]
        public void Artifacts_RetentionMovesOldRecords_AndKeepsOnesWhoseBlobCouldNotBeDeleted()
        {
            var store = new StewardArtifactStore(_ => { }, root);
            var oldOne = store.Save("p", new byte[] { 1 }, "image/jpeg", "old");
            var locked = store.Save("p", new byte[] { 2 }, "image/jpeg", "locked");
            var fresh = store.Save("p", new byte[] { 3 }, "image/jpeg", "fresh");
            string index = Path.Combine(root, "p.index.jsonl");
            var lines = File.ReadAllLines(index)
                .Select(l => JsonConvert.DeserializeObject<StewardArtifactStore.ArtifactRecord>(l)!)
                .Select(r =>
                {
                    if (r.ArtifactID != fresh.ArtifactID) r.CapturedAt = DateTime.UtcNow.AddHours(-49);
                    return JsonConvert.SerializeObject(r);
                });
            File.WriteAllLines(index, lines);

            var sweeper = new StewardArtifactStore(_ => { }, root);
            string lockedBlob = Path.Combine(root, "p", locked.ArtifactID + ".jpg");
            int degraded;
            using (OperatingSystem.IsWindows() ? new FileStream(lockedBlob, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                degraded = sweeper.RunRetentionSweep();

            Assert.True(sweeper.GetRecord("p", oldOne.ArtifactID)!.Degraded);
            Assert.Equal("old", sweeper.GetRecord("p", oldOne.ArtifactID)!.Description);
            Assert.NotNull(sweeper.GetBytes("p", fresh.ArtifactID));
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(1, degraded);
                Assert.False(sweeper.GetRecord("p", locked.ArtifactID)!.Degraded);
                Assert.Equal(1, sweeper.RunRetentionSweep()); // released: the next sweep finishes it
            }
            Assert.True(sweeper.GetRecord("p", locked.ArtifactID)!.Degraded);
            Assert.False(File.Exists(lockedBlob));
            Assert.Single(File.ReadAllLines(index));
            Assert.Equal(3, new StewardArtifactStore(_ => { }, root).List("p").Count);
        }

        // ── I0068: bounded analytics builds ──

        [Fact]
        public async Task AnalyticsReads_ShareABoundedBuildPool()
        {
            var slots = new SemaphoreSlim(1);
            var reader = new StaleWhileRebuilding<string>(_ => { }, slots: slots);
            int running = 0, peak = 0;
            string Build()
            {
                int now = Interlocked.Increment(ref running);
                peak = Math.Max(peak, now);
                Thread.Sleep(100);
                Interlocked.Decrement(ref running);
                return "r";
            }
            var reads = Enumerable.Range(0, 4)
                .Select(i => reader.ReadAsync("q" + i, Build, force: false, wait: TimeSpan.FromSeconds(10)))
                .ToList();
            await Task.WhenAll(reads);
            Assert.Equal(1, peak);
            Assert.All(reads, r => Assert.Equal("r", r.Result.Value));
        }

        // ── I0061 / I0062: OpenRouter preflights ──

        private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            public int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref Calls);
                return send(request, ct);
            }
        }

        [Fact]
        public async Task CreditPreflight_Timeout_FailsOpen()
        {
            var handler = new ScriptedHandler(async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            var checker = new OpenRouterCreditChecker(() => Task.FromResult<string?>("k"), _ => { },
                new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) });
            var result = await checker.CheckAsync();
            Assert.Equal(OpenRouterCreditStatus.Unknown, result.Status);
        }

        [Fact]
        public async Task ContextCatalog_TimeoutFailsOpen_AndBacksOffInsteadOfRetryingEveryCall()
        {
            var handler = new ScriptedHandler(async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            var resolver = new OpenRouterContextWindowResolver(() => Task.FromResult<string?>(null), _ => { },
                new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) });
            var first = await resolver.ResolveAsync(new[] { "some/model" });
            var second = await resolver.ResolveAsync(new[] { "some/model" });
            Assert.False(first.AllRoutesResolved);
            Assert.Equal(OpenRouterContextWindowResolver.FallbackContextWindowTokens, second.ContextWindowTokens);
            Assert.Equal(1, handler.Calls);
        }
    }
}
