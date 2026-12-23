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

        [Theory]
        [InlineData("Page.navigate", "javascript:location.href='https://facebook.com/'")]
        [InlineData("Target.createTarget", "javascript:location.href='https://facebook.com/'")]
        [InlineData("Page.navigate", "  JavaScript:location.href='https://facebook.com/'")]
        [InlineData("Page.navigate", "\t javascript:location.href='https://facebook.com/'")]
        [InlineData("Page.navigate", "java\tscript:location.href='https://facebook.com/'")]
        [InlineData("Page.navigate", "data:text/html,<script>location='https://facebook.com/'</script>")]
        [InlineData("Target.createTarget", "DATA:text/html,<script>location='https://facebook.com/'</script>")]
        [InlineData("Page.navigate", "https:///facebook.com/")]
        [InlineData("Page.navigate", "https:/facebook.com/")]
        [InlineData("Page.navigate", "https://face\nbook.com/")]
        public void BlockedSites_RefuseCdpNavigation_ToUrlsThatRunScriptOrHideTheirHost(string method, string url)
        {
            var blocked = new StewardSettings { StewardID = "p" };
            Assert.True(blocked.TrySet("blockedDomains", new JArray("facebook.com")));
            var open = new StewardSettings { StewardID = "p" };
            foreach (string args in CdpSend(method, url))
            {
                Assert.StartsWith("AUTONOMY_POLICY", StewardAutonomyPolicy.FindViolation("p", blocked, "computer_cdp", args, out _));
                Assert.Null(StewardAutonomyPolicy.FindViolation("p", open, "computer_cdp", args, out _));
            }
        }

        [Theory]
        [InlineData("https://example.com/a?b=javascript:1")]
        [InlineData("HTTP://localhost:3000/")]
        [InlineData("about:blank")]
        public void BlockedSites_StillAllowCdpNavigation_ToOrdinaryAddresses(string url)
        {
            var s = new StewardSettings { StewardID = "p" };
            Assert.True(s.TrySet("blockedDomains", new JArray("facebook.com")));
            foreach (string args in CdpSend("Page.navigate", url))
                Assert.Null(StewardAutonomyPolicy.FindViolation("p", s, "computer_cdp", args, out _));
        }

        // params as an object and as a JSON string: the adapter accepts both.
        private static string[] CdpSend(string method, string url)
        {
            var parameters = new JObject { ["url"] = url };
            return
            [
                new JObject { ["action"] = "send", ["method"] = method, ["params"] = parameters }.ToString(),
                new JObject { ["action"] = "send", ["method"] = method, ["params"] = parameters.ToString() }.ToString(),
            ];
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

        [Fact]
        public void Artifacts_ADegradedLookup_FindsWhatParsingTheWholeFileFinds()
        {
            string Line(string id, string description, string? supersedes = null) => JsonConvert.SerializeObject(
                new StewardArtifactStore.ArtifactRecord { ArtifactID = id, StewardID = "p", Description = description, Degraded = true, SupersedesArtifactID = supersedes });
            string path = Path.Combine(root, "p.degraded.jsonl");
            // An ID inside another record, a prefix of another ID, a replaced record, a line that does not
            // parse, an ID stored escaped, and a last line without its newline.
            File.WriteAllText(path, "\n" + string.Join("\n", Line("a1", "first"), Line("b2", "mentions a1", "a1"), Line("a11", "longer"),
                "{\"ArtifactID\":\"a1\" torn", Line("a1", "second"), "", Line("q\"x", "escaped"), Line("c3", "about a1 again", "a1")));
            var store = new StewardArtifactStore(_ => { }, root);

            var all = store.List("p").ToDictionary(a => a.ArtifactID);
            Assert.Equal(5, all.Count);
            foreach (var (id, record) in all)
                Assert.Equal(JsonConvert.SerializeObject(record), JsonConvert.SerializeObject(store.GetRecord("p", id)));
            Assert.Equal("second", store.GetRecord("p", "a1")!.Description);
            foreach (string unknown in new[] { "a", "first", "", "none", "A1" }) Assert.Null(store.GetRecord("p", unknown));

            // A line another process adds shows in the next read.
            File.AppendAllText(path, "\n" + Line("a1", "third") + "\n");
            Assert.Equal("third", store.GetRecord("p", "a1")!.Description);
        }

        [Theory]
        [InlineData(true, StewardArtifactStore.ArtifactLifecycleState.Validated)]
        [InlineData(false, StewardArtifactStore.ArtifactLifecycleState.Rejected)]
        public void Artifacts_ValidatingADegradedRecord_KeepsTheVerdict(bool valid, StewardArtifactStore.ArtifactLifecycleState expected)
        {
            File.WriteAllText(Path.Combine(root, "p.index.json"), JsonConvert.SerializeObject(new List<StewardArtifactStore.ArtifactRecord>
            {
                new() { ArtifactID = "gone", StewardID = "p", Description = "old one", Degraded = true,
                    State = StewardArtifactStore.ArtifactLifecycleState.Degraded },
            }));
            var store = new StewardArtifactStore(_ => { }, root);

            var result = store.Validate("p", "gone", valid, " checked ");
            Assert.Equal(expected, result!.State);

            foreach (var reader in new[] { store, new StewardArtifactStore(_ => { }, root) })
            {
                var record = reader.GetRecord("p", "gone")!;
                Assert.Equal(expected, record.State);
                Assert.True(record.Degraded);
                Assert.NotNull(record.ValidatedAt);
                Assert.Equal("checked", record.ValidationSummary);
                Assert.Equal("old one", record.Description);
                Assert.Single(reader.List("p"));
            }
            Assert.Null(store.Validate("p", "unknown", true, ""));

            // A torn earlier append does not swallow the next record.
            File.AppendAllText(Path.Combine(root, "p.degraded.jsonl"), "{\"ArtifactID\":\"to");
            Assert.NotNull(store.Validate("p", "gone", valid, "again"));
            Assert.Equal("again", store.GetRecord("p", "gone")!.ValidationSummary);
        }

        // ── I0066: a snapshot finished after the caller started is reused ──

        [Fact]
        public void Analytics_SnapshotBuiltAfterTheCallersStart_IsNotScannedAgain()
        {
            var stewards = new StewardStore(_ => { }, Path.Combine(root, "stewards.json"));
            var steward = stewards.CreateSteward("Live", "Outcome", 20, 0, 0, 2);
            var events = new StewardEventLogStore(_ => { });
            var budgets = new StewardBudgetLedger(stewards, events,
                new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
            var service = new StewardAnalyticsService(stewards, budgets, events,
                new StewardSubAgentManager(stewards, events), new StewardCouncilStore(_ => { }));

            // Two callers start; the slow one (waiting for a build slot) gets there after the first has finished,
            // even in a later five-minute bucket than the one it started in.
            DateTime slowCallerStart = DateTime.UtcNow.AddMinutes(-6);
            var range = StewardAnalyticsCalculator.ResolveRange("30d", steward.CreatedAt, slowCallerStart);
            var built = service.GetSteward(steward, range, DateTime.UtcNow);
            Assert.True(built.GeneratedAt >= slowCallerStart);

            Assert.Same(built, service.GetSteward(steward, range, slowCallerStart));
            Assert.NotSame(built, service.GetSteward(steward, range, slowCallerStart, forceRefresh: true));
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

        [Fact]
        public async Task ContextCatalog_FailureWithNothingCached_RecoversSoon_ButAHeldCatalogBacksOffLonger()
        {
            bool up = false;
            var handler = new ScriptedHandler((_, _) => Task.FromResult(up
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[{\"id\":\"some/model\",\"context_length\":200000," +
                        "\"top_provider\":{\"context_length\":200000,\"max_completion_tokens\":32000}}]}"),
                }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
            DateTime now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
            var resolver = new OpenRouterContextWindowResolver(() => Task.FromResult<string?>(null), _ => { },
                new HttpClient(handler), () => now);
            async Task<int> Window() => (await resolver.ResolveAsync(new[] { "some/model" })).ContextWindowTokens;

            Assert.Equal(OpenRouterContextWindowResolver.FallbackContextWindowTokens, await Window());
            up = true;
            now += TimeSpan.FromSeconds(5); // still inside the short backoff: nobody queues behind another request
            Assert.Equal(OpenRouterContextWindowResolver.FallbackContextWindowTokens, await Window());
            Assert.Equal(1, handler.Calls);
            now += TimeSpan.FromSeconds(10);
            Assert.Equal(200_000, await Window());
            Assert.Equal(2, handler.Calls);

            // Expired, and the refresh fails: the held catalog is served, with the longer backoff.
            up = false;
            now += TimeSpan.FromHours(7);
            Assert.Equal(200_000, await Window());
            now += TimeSpan.FromSeconds(60);
            Assert.Equal(200_000, await Window());
            Assert.Equal(3, handler.Calls);
        }
    }
}
