using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniBlox;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Tests.OmniBlox;
using Xunit;

namespace Omnipotent.Tests.AuditFixes.P042_OmniBlox
{
    public class OmniBloxAuditFixTests
    {
        private static readonly CancellationToken None = CancellationToken.None;

        /// <summary>Scripts the pipeline and steps it until the game waits for the owner's launch approval (build signed off).</summary>
        private static async Task<string> WaitingForLaunchApprovalAsync(StudioHarness h)
        {
            await h.Harvester.RunOnceAsync(None);
            PipelineEndToEndTests.ScriptResearch(h.Llm);
            PipelineEndToEndTests.ScriptBuild(h);
            PipelineEndToEndTests.ScriptReview(h.Llm);
            PipelineEndToEndTests.ScriptMarketing(h.Llm);
            await h.StepUntilAsync(() => h.Ctx.Store.Read(s => s.Games.Count) == 1 && h.OnlyGame().WaitingReason?.Contains("sign it off") == true, 40);
            string id = h.OnlyGame().GameId;
            Approvals.Approve(h.Ctx, id, Approvals.BuildGate);
            await h.StepUntilAsync(() => h.Game(id).WaitingReason?.Contains("launch approval") == true, 40);
            return id;
        }

        private static async Task StepFor(StudioHarness h, int steps, TimeSpan every)
        {
            for (int i = 0; i < steps; i++)
            {
                h.Now += every;
                await h.Orchestrator.StepAsync(None);
            }
        }

        // ─────────────── telemetry ───────────────

        [Fact]
        public void Telemetry_KeepsEachFunnelApart_AndCountsWhatItKept()
        {
            using var dir = new TempDir();
            using var store = new TelemetryStore(Path.Combine(dir.Path, "t.db"));
            store.Open();
            var now = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
            var payload = JObject.Parse(@"{""events"":[
                {""n"":""session_start"",""s"":""a""},{""n"":""session_start"",""s"":""b""},
                {""n"":""funnel"",""s"":""a"",""f"":{""funnel"":""Obby"",""step"":1,""name"":""Joined""}},
                {""n"":""funnel"",""s"":""b"",""f"":{""funnel"":""Obby"",""step"":1,""name"":""Joined""}},
                {""n"":""funnel"",""s"":""a"",""f"":{""funnel"":""Obby"",""step"":2,""name"":""Stage 2""}},
                {""n"":""funnel"",""s"":""a"",""f"":{""funnel"":""Quests"",""step"":1,""name"":""q1""}},
                {""n"":""funnel"",""s"":""a"",""f"":{""funnel"":""Quests"",""step"":2,""name"":""q2""}},
                {""n"":""funnel"",""s"":""b"",""f"":{""funnel"":""Quests"",""step"":2,""name"":""q2""}},
                {""n"":""session_end"",""s"":""a"",""f"":{""seconds"":300}},
                {""n"":""heartbeat"",""f"":{""players"":4}},
                {""n"":""bad name!""}]}");
            var kept = new Dictionary<string, int>();
            Assert.Equal(10, store.Ingest("g1", payload, now, kept));
            Assert.Equal(2, kept["session_start"]);
            Assert.Equal(6, kept["funnel"]);
            Assert.False(kept.ContainsKey("bad name!"));

            var s = store.Summarize("g1", now.AddDays(-1));
            Assert.Equal(10, s.Events);
            Assert.Equal(2, s.Sessions);
            Assert.Equal(2, s.Funnels["Obby"][1]);
            Assert.Equal(1, s.Funnels["Obby"][2]);
            Assert.Equal(1, s.Funnels["Quests"][1]);
            Assert.Equal(2, s.Funnels["Quests"][2]);
            Assert.Equal("Obby", s.FunnelName);
            Assert.Equal(2, s.Funnel[1]);
            Assert.Equal(300, s.MedianSessionSeconds);
            Assert.Equal(4, s.PeakPlayersPerServer);
            string text = TelemetryStore.Describe(s);
            Assert.Contains("Funnel Obby", text);
            Assert.Contains("Funnel Quests", text);
            Assert.Contains("2 Stage 2: 1 (50%)", text);

            // A flood past the per-minute cap: only what was stored is counted.
            var flood = new JObject { ["events"] = new JArray(Enumerable.Range(0, 600).Select(_ => new JObject { ["n"] = "session_start", ["s"] = "x" })) };
            int total = 0, counted = 0;
            for (int i = 0; i < 8; i++)
            {
                var byName = new Dictionary<string, int>();
                total += store.Ingest("g1", flood, now.AddSeconds(i), byName);
                counted += byName.GetValueOrDefault("session_start");
            }
            Assert.Equal(total, counted);
            Assert.True(total < 8 * 600);
        }

        [Fact]
        public void Telemetry_AClippedFieldRowDoesNotBreakTheSummary()
        {
            using var dir = new TempDir();
            using var store = new TelemetryStore(Path.Combine(dir.Path, "t.db"));
            store.Open();
            var now = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
            // Fields over 2,000 characters are clipped, so the stored JSON is malformed.
            var big = new JObject { ["message"] = new string('x', 2500) };
            var payload = new JObject { ["events"] = new JArray(new JObject { ["n"] = "error", ["f"] = big }, new JObject { ["n"] = "purchase", ["f"] = new JObject { ["key"] = "vip", ["robux"] = 99 } }) };
            Assert.Equal(2, store.Ingest("g1", payload, now));
            var s = store.Summarize("g1", now.AddDays(-1));
            Assert.Equal(2, s.Events);
            Assert.Equal(99, s.PurchaseRobux);
            Assert.Equal("?", s.TopErrors.Single().Message);
        }

        // ─────────────── research fetches ───────────────

        [Theory]
        [InlineData("http://127.0.0.1:5000/omniblox/games")]
        [InlineData("http://localhost/")]
        [InlineData("http://192.168.1.1/admin")]
        [InlineData("http://10.0.0.5/")]
        [InlineData("http://169.254.169.254/latest/meta-data/")]
        [InlineData("http://[::1]/")]
        [InlineData("http://router/")]
        [InlineData("https://user:pass@example.com/")]
        public async Task WebFetch_RefusesLocalAndPrivateHosts(string url)
        {
            Assert.NotNull(await KliveRagWebResearch.RefusedHostAsync(new Uri(url), None));
        }

        [Fact]
        public async Task WebFetch_LetsAPublicAddressThrough()
        {
            Assert.Null(await KliveRagWebResearch.RefusedHostAsync(new Uri("https://93.184.216.34/page"), None));
        }

        // ─────────────── takedown while launching ───────────────

        [Fact]
        public async Task TakingDownALaunchingGame_HoldsItsLaunch_UntilTheOwnerResumesIt()
        {
            using var h = new StudioHarness(requireApproval: true);
            h.Roblox.Maturity = "unrated";
            string id = await WaitingForLaunchApprovalAsync(h);
            Approvals.Approve(h.Ctx, id, Approvals.LaunchGate);
            await h.StepUntilAsync(() => h.Game(id).Publish.LastLaunchStep == "maturity rating" && h.Game(id).WaitingReason != null, 40);
            Assert.All(h.Game(id).Products, p => Assert.NotNull(p.RobloxId));

            var action = await h.ActAsync(id, "takedown");
            Assert.True(action.Ok, action.Message + " | " + string.Join(" | ", action.Steps));
            var game = h.Game(id);
            Assert.Equal(GameStage.Launch, game.Stage);
            Assert.True(game.Paused);
            Assert.True(game.Publish.HeldByOwner);
            Assert.All(game.Products, p => Assert.True(p.Retired));
            Assert.Throws<GameActionRefused>(() => h.Actions.Start(id, "public"));

            // The rating arrives; the studio's loop still does not take it public.
            h.Roblox.Maturity = "minimal";
            await StepFor(h, 4, TimeSpan.FromMinutes(15));
            game = h.Game(id);
            Assert.Equal(GameStage.Launch, game.Stage);
            Assert.False(game.Publish.IsPublic);
            Assert.DoesNotContain(h.Roblox.Requests, r => r.Method == "PATCH" && r.Url.Contains("/cloud/v2/universes/1001") && r.Body.Contains("PUBLIC") && !r.Body.Contains("PRIVATE"));

            // Resumed: the launch carries on, its products go back on sale and it goes live.
            int before = h.Roblox.Requests.Count;
            Orchestrator.Resume(h.Ctx, id);
            await h.StepUntilAsync(() => h.Game(id).Stage == GameStage.Live, 20);
            game = h.Game(id);
            Assert.True(game.Publish.IsPublic);
            Assert.False(game.Publish.HeldByOwner);
            Assert.All(game.Products, p => Assert.False(p.Retired));
            Assert.Contains(h.Roblox.Requests.Skip(before), r => r.Method == "PATCH" && (r.Url.Contains("/game-passes/v1/") || r.Url.Contains("/developer-products/v2/")) && r.Body.Contains("true"));
        }

        [Fact]
        public async Task MakingALaunchingGamePrivate_HoldsItsLaunch()
        {
            using var h = new StudioHarness(requireApproval: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            var action = await h.ActAsync(id, "private");
            Assert.True(action.Ok, action.Message);
            Assert.True(h.Game(id).Paused);
            Assert.True(h.Game(id).Publish.HeldByOwner);

            Approvals.Approve(h.Ctx, id, Approvals.LaunchGate);
            await StepFor(h, 4, TimeSpan.FromMinutes(15));
            Assert.Equal(GameStage.Launch, h.Game(id).Stage);
            Assert.False(h.Game(id).Publish.IsPublic);
        }

        [Fact]
        public async Task AHoldEndsWhenTheOwnerResumes_SoALaterWatchdogPauseTakesASteer()
        {
            using var h = new StudioHarness(requireApproval: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            var action = await h.ActAsync(id, "private");
            Assert.True(action.Ok, action.Message);
            Assert.True(h.Game(id).PausedByHold);

            // Stuck while still held: a direction is noted, only resuming carries on.
            h.Ctx.Update(id, g => { g.Progress.Level = 3; g.Publish.LastPublishedVersion = 1; });
            Watchdog.AskOwner(h.Ctx, id, "the same failure again");
            Assert.False(GameActions.AddDirective(h.Ctx, id, "make the lava redder").Resumed);
            Assert.True(h.Game(id).Paused);
            Assert.Contains("resume the game", Assert.Throws<GameActionRefused>(() => h.Actions.Start(id, "public")).Message);

            // Resumed and back in Build, its products still owed: the watchdog's pause is its own, and a direction ends it.
            Orchestrator.Resume(h.Ctx, id);
            Assert.False(h.Game(id).PausedByHold);
            Assert.True(h.Game(id).Publish.HeldByOwner);
            Assert.DoesNotContain("resume the game", Assert.Throws<GameActionRefused>(() => h.Actions.Start(id, "public")).Message);
            h.Ctx.Update(id, g => { g.Stage = GameStage.Build; g.Progress.Level = 3; });
            Watchdog.AskOwner(h.Ctx, id, "the same failure again");
            Assert.True(h.Game(id).Paused);
            Assert.True(GameActions.AddDirective(h.Ctx, id, "try a smaller map").Resumed);
            Assert.False(h.Game(id).Paused);
            Assert.True(h.Game(id).Publish.HeldByOwner);
        }

        /// <summary>Takes the game down when a request matching arrives, and lets the request go on once the launch is held.</summary>
        private static void TakeDownDuring(StudioHarness h, string id, Func<string, string, string, bool> match) =>
            h.Roblox.OnRequest = async (method, url, body) =>
            {
                if (!match(method, url, body)) return;
                h.Roblox.OnRequest = null;
                h.Actions.Start(id, "takedown");
                for (int i = 0; i < 400 && !h.Game(id).Paused; i++) await Task.Delay(10);
            };

        private static bool IsVisibility(string method, string url, string body, string visibility) =>
            method == "PATCH" && url.Contains("/cloud/v2/universes/1001") && body.Contains($"\"{visibility}\"");

        [Theory]
        [InlineData("engine tests")]
        [InlineData("products")]
        [InlineData("publish")]
        [InlineData("public")]
        public async Task ATakedownDuringALaunchStep_IsNotUndoneByIt(string during)
        {
            using var h = new StudioHarness(requireApproval: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            Approvals.Approve(h.Ctx, id, Approvals.LaunchGate);
            // Held and resumed before: the launch puts its products back on sale, unless it is held again meanwhile.
            h.Ctx.Update(id, g => g.Publish.HeldByOwner = true);
            if (during == "engine tests") h.Ctx.Update(id, g => g.Build.LastEngineRun = null);
            bool hit = false;
            TakeDownDuring(h, id, (method, url, body) => hit |= during switch
            {
                "engine tests" => url.Contains("/luau-execution-session-tasks"),
                "products" => method == "POST" && (url.Contains("/game-passes/v1/") || url.Contains("/developer-products/v2/")),
                "publish" => url.Contains("versionType=Published"),
                _ => IsVisibility(method, url, body, "PUBLIC"),
            });
            for (int i = 0; i < 10 && !hit; i++) await h.Orchestrator.StepAsync(None);
            Assert.True(hit);
            await (h.Actions.Running(id) ?? Task.CompletedTask);

            var game = h.Game(id);
            Assert.True(game.OwnerAction!.Ok, game.OwnerAction.Message);
            Assert.Equal(GameStage.Launch, game.Stage);
            Assert.True(game.Paused);
            Assert.True(game.Publish.HeldByOwner);
            Assert.False(game.Publish.IsPublic);
            Assert.All(game.Products.Where(p => p.RobloxId != null), p => Assert.True(p.Retired));
            if (during == "engine tests") Assert.Empty(h.Roblox.Created);
            var visibility = h.Roblox.Requests.Where(r => IsVisibility(r.Method, r.Url, r.Body, "PUBLIC") || IsVisibility(r.Method, r.Url, r.Body, "PRIVATE")).ToList();
            Assert.True(IsVisibility(visibility[^1].Method, visibility[^1].Url, visibility[^1].Body, "PRIVATE"));
            Assert.Equal(during == "public" ? 1 : 0, visibility.Count(r => r.Body.Contains("\"PUBLIC\"")));

            // A steer does not carry it on, resuming does.
            h.Ctx.Update(id, g => g.Progress.Level = 3);
            Assert.False(GameActions.AddDirective(h.Ctx, id, "make the lava redder").Resumed);
            await StepFor(h, 3, TimeSpan.FromMinutes(15));
            Assert.Equal(GameStage.Launch, h.Game(id).Stage);
            Orchestrator.Resume(h.Ctx, id);
            await h.StepUntilAsync(() => h.Game(id).Stage == GameStage.Live, 20);
            Assert.All(h.Game(id).Products, p => Assert.False(p.Retired));
            Assert.False(h.Game(id).Publish.HeldByOwner);
        }

        // ─────────────── moving a game still waiting for approval ───────────────

        [Fact]
        public async Task MovingAGameThatAwaitsApproval_KeepsTheApprovalGate()
        {
            using var h = new StudioHarness(requireApproval: true, session: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            int approvals = h.Game(id).Publish.Approvals.Count;

            var action = await h.ActAsync(id, "move");
            Assert.True(action.Ok, action.Message + " | " + string.Join(" | ", action.Steps));
            Assert.Contains("launch approval", action.Message);
            var game = h.Game(id);
            Assert.Equal(GameStage.Launch, game.Stage);
            Assert.False(game.Publish.IsPublic);
            Assert.Null(game.Publish.ApprovedRevision);
            Assert.Equal(approvals, game.Publish.Approvals.Count);
            Assert.DoesNotContain(h.Roblox.Requests, r => r.Method == "POST" && (r.Url.Contains("/game-passes/v1/") || r.Url.Contains("/developer-products/v2/")));
        }

        [Fact]
        public async Task MovingALaunchingGameWithAnUnsignedBuild_WaitsForTheSignOff()
        {
            using var h = new StudioHarness(requireApproval: true, session: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            h.Ctx.Settings.RequireLaunchApproval = false;
            h.Ctx.Update(id, g => g.Publish.SignoffRevision = null); // as after a trip back to Build: a new, unsigned revision

            var action = await h.ActAsync(id, "move");
            Assert.True(action.Ok, action.Message + " | " + string.Join(" | ", action.Steps));
            Assert.Contains("sign-off", action.Message);
            await StepFor(h, 3, TimeSpan.FromMinutes(15));
            var game = h.Game(id);
            Assert.Equal(GameStage.Launch, game.Stage);
            Assert.False(game.Publish.IsPublic);
            Assert.Contains("sign it off", game.WaitingReason);
            Assert.Empty(h.Roblox.Created);

            Approvals.Approve(h.Ctx, id, Approvals.BuildGate);
            await h.StepUntilAsync(() => h.Game(id).Stage == GameStage.Live, 20);
        }

        // ─────────────── products made once ───────────────

        [Theory]
        [InlineData("unreadable")]
        [InlineData("no id")]
        [InlineData("stopped")]
        [InlineData("refused")]
        public async Task ACreateWithoutAClearAnswer_IsLookedForFirst_EvenAfterTheProductsWereSetAgain(string answer)
        {
            using var h = new StudioHarness(requireApproval: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            var slot = h.Game(id).Slot!;
            var first = h.Game(id).Products[0];
            using var stop = new CancellationTokenSource();
            string onDisk = "";
            h.Roblox.OnRequest = (method, url, _) =>
            {
                if (method == "POST" && onDisk.Length == 0) onDisk = File.ReadAllText(Path.Combine(h.Ctx.Store.GameDirectory(id), "dossier.json"));
                return Task.CompletedTask;
            };
            h.Roblox.NextCreateAnswer = () => answer switch
            {
                "unreadable" => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("<html>") },
                "no id" => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") },
                "refused" => new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{}") },
                _ => Stop(),
            };
            HttpResponseMessage Stop() { stop.Cancel(); throw new OperationCanceledException(stop.Token); }

            await Assert.ThrowsAnyAsync<Exception>(() => LaunchSequence.SyncProductsAsync(h.Ctx, id, slot, all: false, stop.Token));
            // The create was on disk before it was sent, so a crash would not have lost it either.
            Assert.Equal(first.Key, (string?)JObject.Parse(onDisk)["Publish"]!["UnconfirmedCreates"]![0]!["Key"]);
            Assert.Null(h.Game(id).Products[0].RobloxId);
            if (answer == "refused")
            {
                Assert.Empty(h.Game(id).Publish.UnconfirmedCreates);
                return;
            }
            Assert.Equal(first.Key, Assert.Single(h.Game(id).Publish.UnconfirmedCreates).Key);

            // The marketer sets the products again, under another name: what was made is still found.
            h.Ctx.Update(id, g => g.Products = g.Products.Select(p => new ProductRecord { Key = p.Key, Kind = p.Kind, Name = p.Name + " Plus", Description = p.Description, PriceRobux = p.PriceRobux, Grant = p.Grant }).ToList());
            await LaunchSequence.SyncProductsAsync(h.Ctx, id, slot, all: false, None);
            var game = h.Game(id);
            Assert.Equal(game.Products.Count, h.Roblox.Created.Count);
            Assert.Equal(h.Roblox.Created[0].Id, game.Products[0].RobloxId);
            Assert.Empty(game.Publish.UnconfirmedCreates);
        }

        [Fact]
        public async Task ACreateWithoutAClearAnswer_ForAProductLeftOutSince_ComesOffSale()
        {
            using var h = new StudioHarness(requireApproval: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            var slot = h.Game(id).Slot!;
            h.Roblox.LoseNextCreateAnswer = true;
            await Assert.ThrowsAnyAsync<Exception>(() => LaunchSequence.SyncProductsAsync(h.Ctx, id, slot, all: false, None));
            long stray = Assert.Single(h.Roblox.Created).Id;
            h.Ctx.Update(id, g => g.Products.RemoveAt(0));
            await LaunchSequence.SyncProductsAsync(h.Ctx, id, slot, all: false, None);
            Assert.Contains(h.Roblox.Requests, r => r.Method == "PATCH" && r.Url.EndsWith("/" + stray) && r.Body.Contains("false"));
            Assert.Empty(h.Game(id).Publish.UnconfirmedCreates);
            Assert.DoesNotContain(h.Game(id).Products, p => p.RobloxId == stray);
        }

        [Fact]
        public async Task AProductCreateWhoseAnswerWasLost_IsAdopted_NotMadeAgain()
        {
            using var h = new StudioHarness();
            h.Roblox.LoseNextCreateAnswer = true;
            await h.Harvester.RunOnceAsync(None);
            PipelineEndToEndTests.ScriptResearch(h.Llm);
            PipelineEndToEndTests.ScriptBuild(h);
            PipelineEndToEndTests.ScriptReview(h.Llm);
            PipelineEndToEndTests.ScriptMarketing(h.Llm);
            for (int i = 0; i < 80 && !(h.Ctx.Store.Read(s => s.Games.Count) == 1 && h.OnlyGame().Stage == GameStage.Live); i++)
            {
                await h.Orchestrator.StepAsync(None);
                h.Now += TimeSpan.FromMinutes(20);
            }
            var game = h.OnlyGame();
            Assert.Equal(GameStage.Live, game.Stage);
            Assert.False(h.Roblox.LoseNextCreateAnswer); // the lost answer happened
            Assert.Equal(game.Products.Count, h.Roblox.Created.Count); // each product made once
            Assert.All(game.Products, p =>
            {
                Assert.Contains(h.Roblox.Created, c => c.Id == p.RobloxId);
            });
            Assert.Empty(game.Publish.UnconfirmedCreates);
            Assert.Contains(h.Ctx.Store.Read(s => s.Events.ToList()), e => e.Kind == "launch.adopted");
        }

        // ─────────────── waiting does not rebuild ───────────────

        [Fact]
        public async Task WaitingForApproval_DoesNotRedoTheFinalBuild()
        {
            using var h = new StudioHarness(requireApproval: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            string place = Path.Combine(h.Ctx.Store.BuildDirectory(id), "place.rbxlx");
            Assert.True(File.Exists(place));
            var written = File.GetLastWriteTimeUtc(place);
            await Task.Delay(50);
            await StepFor(h, 3, TimeSpan.FromMinutes(15));
            Assert.Equal(written, File.GetLastWriteTimeUtc(place));
            Assert.Contains("launch approval", h.Game(id).WaitingReason);

            Approvals.Approve(h.Ctx, id, Approvals.LaunchGate);
            await h.StepUntilAsync(() => h.Game(id).Stage == GameStage.Live, 20);
        }

        [Fact]
        public async Task WaitingForTheRating_DoesNotRedoTheFinalBuild_AndGoesLiveOnceRated()
        {
            using var h = new StudioHarness(requireApproval: true);
            h.Roblox.Maturity = "unrated";
            string id = await WaitingForLaunchApprovalAsync(h);
            Approvals.Approve(h.Ctx, id, Approvals.LaunchGate);
            await h.StepUntilAsync(() => h.Game(id).WaitingReason?.Contains("maturity rating") == true, 20);
            string place = Path.Combine(h.Ctx.Store.BuildDirectory(id), "place.rbxlx");
            var written = File.GetLastWriteTimeUtc(place);
            var built = h.Game(id).Build.LastBuildUtc;
            await Task.Delay(50);
            for (int i = 0; i < 4; i++)
            {
                await StepFor(h, 1, TimeSpan.FromMinutes(15));
                Assert.Equal(written, File.GetLastWriteTimeUtc(place));
                Assert.Equal(built, h.Game(id).Build.LastBuildUtc);
                Assert.Contains("maturity rating", h.Game(id).WaitingReason);
            }

            h.Roblox.Maturity = "minimal";
            await h.StepUntilAsync(() => { h.Now += TimeSpan.FromMinutes(15); return h.Game(id).Stage == GameStage.Live; }, 20);
        }

        [Fact]
        public async Task WaitingForApproval_AfterTheGameKitChanged_RebuildsBeforeTheOwnerApproves()
        {
            using var h = new StudioHarness(requireApproval: true);
            string id = await WaitingForLaunchApprovalAsync(h);
            h.Ctx.Settings.RequireBuildSignoff = false; // a new revision asks for its sign-off first; this is about the launch approval
            int revision = h.Game(id).Build.Revision;
            h.Ctx.Update(id, g => g.Build.KitFingerprint = "an older kit");
            await StepFor(h, 2, TimeSpan.FromMinutes(15));
            Assert.Equal(revision + 1, h.Game(id).Build.Revision);
            Assert.Contains("launch approval", h.Game(id).WaitingReason);

            Approvals.Approve(h.Ctx, id, Approvals.LaunchGate);
            await h.StepUntilAsync(() => h.Game(id).Stage == GameStage.Live, 20);
            Assert.Equal(revision + 1, h.Game(id).Build.Revision);
            Assert.Single(h.Game(id).Publish.Approvals, a => a.Gate == Approvals.LaunchGate);
        }
    }
}
