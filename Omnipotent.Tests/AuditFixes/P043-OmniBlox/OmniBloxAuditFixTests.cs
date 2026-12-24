using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Tests.OmniBlox;
using Xunit;
using LlmTurn = Omnipotent.Services.OmniBlox.Agents.LlmTurn;

namespace Omnipotent.Tests.AuditFixes.P043_OmniBlox
{
    public class OmniBloxAuditFixTests
    {
        private static void Errors(StudioHarness h, string id, int batches, DateTime at)
        {
            // Each event with count > 1 counts as 25 errors.
            for (int i = 0; i < batches; i++)
                h.Ctx.Telemetry.Ingest(id, JObject.Parse(@"{""server"":""s" + i + @""",""events"":[{""n"":""error"",""s"":""a"",""f"":{""message"":""attempt to index nil"",""count"":5}}]}"), at);
        }

        [Fact]
        public void ErrorsAMaintenanceAlreadySaw_DoNotPullAnotherOneForward()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            Errors(h, id, 4, h.Now.AddHours(-2)); // 100 errors
            h.Ctx.Update(id, g => g.Maintenance.Add(new MaintenanceRecord { Utc = h.Now.AddHours(-1), Urgent = true }));

            LiveOps.FlagUrgent(h.Ctx, id);
            Assert.False(h.Game(id).UrgentMaintenance); // inside the cooldown

            h.Now = h.Now.AddHours(13);
            LiveOps.FlagUrgent(h.Ctx, id);
            Assert.False(h.Game(id).UrgentMaintenance); // the same errors, from before that maintenance

            Errors(h, id, 4, h.Now.AddMinutes(-10));
            LiveOps.FlagUrgent(h.Ctx, id);
            Assert.True(h.Game(id).UrgentMaintenance); // new ones are
        }

        [Fact]
        public void AnErrorSpikeWithNoMaintenanceYet_IsStillFlagged()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            Errors(h, id, 4, h.Now.AddHours(-2));
            LiveOps.FlagUrgent(h.Ctx, id);
            Assert.True(h.Game(id).UrgentMaintenance);
        }

        [Fact]
        public async Task SetMilestones_WithRepeatedTitles_StoresThemOnce_AndKeepsWorkingOnAnOldDuplicatedList()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            h.Ctx.Update(id, g => g.Milestones = new List<Milestone> { new() { MilestoneId = "m1", Title = "Polish", Done = true }, new() { MilestoneId = "m2", Title = "polish" } });
            var box = BuildTools.Create(h.Ctx, id);
            var result = await box.ExecuteAsync("set_milestones", "{\"milestones\":[\"Polish\",\"POLISH\",\"Launch\"]}", CancellationToken.None);
            Assert.False(result.IsError, result.Text);
            var milestones = h.Game(id).Milestones;
            Assert.Equal(new[] { "Polish", "Launch" }, milestones.Select(m => m.Title));
            Assert.True(milestones[0].Done);
        }

        [Fact]
        public async Task SetProducts_LeavingOutAProductRobloxHas_KeepsItAsideAndQueuesItOffSale_AndRefusesAKindChange()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h); // vip: a game pass, Roblox id 5001
            var box = LaunchTools.Create(h.Ctx, id);

            var refused = await box.ExecuteAsync("set_products", "{\"products\":[{\"key\":\"vip\",\"kind\":\"DeveloperProduct\",\"name\":\"VIP\",\"description\":\"Coins\",\"price\":50,\"grant\":\"currency:100\"}]}", CancellationToken.None);
            Assert.True(refused.IsError);
            Assert.Equal(5001, h.Game(id).Products.Single().RobloxId);

            var saved = await box.ExecuteAsync("set_products", "{\"products\":[{\"key\":\"vip_pass\",\"kind\":\"GamePass\",\"name\":\"VIP\",\"description\":\"Double coins forever.\",\"price\":99,\"grant\":\"flag:vip\"}]}", CancellationToken.None);
            Assert.False(saved.IsError, saved.Text);
            var game = h.Game(id);
            Assert.Equal("vip_pass", game.Products.Single().Key);
            Assert.Null(game.Products.Single().RobloxId);
            Assert.Equal(5001, game.DroppedProducts.Single().RobloxId);
            Assert.True(h.Ctx.Store.Read(s => s.Studio.Chores.ContainsKey(StorePageChores.RetireKey(5001))));

            // Brought back under its old key: the same Roblox item, and nothing takes it off sale.
            var back = await box.ExecuteAsync("set_products", "{\"products\":[{\"key\":\"vip\",\"kind\":\"GamePass\",\"name\":\"VIP\",\"description\":\"Double coins forever.\",\"price\":99,\"grant\":\"flag:vip\"}]}", CancellationToken.None);
            Assert.False(back.IsError, back.Text);
            game = h.Game(id);
            Assert.Equal(5001, game.Products.Single().RobloxId);
            Assert.Empty(game.DroppedProducts);
            Assert.False(h.Ctx.Store.Read(s => s.Studio.Chores.ContainsKey(StorePageChores.RetireKey(5001))));
        }

        private const string Vip = "{\"products\":[{\"key\":\"vip\",\"kind\":\"GamePass\",\"name\":\"VIP\",\"description\":\"Double coins forever.\",\"price\":99,\"grant\":\"flag:vip\"}]}";
        private const string NoProducts = "{\"products\":[]}";

        private static async Task SetProducts(StudioHarness h, string id, string json)
        {
            var result = await LaunchTools.Create(h.Ctx, id).ExecuteAsync("set_products", json, CancellationToken.None);
            Assert.False(result.IsError, result.Text);
        }

        [Fact]
        public async Task AProductDroppedInAnEarlierExperience_IsANewOneAfterAMove_AndComesOffSaleWhereItWas()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            await SetProducts(h, id, NoProducts);
            h.Ctx.Store.Mutate(s =>
            {
                var g = s.Game(id)!;
                GameActions.ForgetExperience(s, g, h.Now);
                g.Slot = new ExperienceSlot { UniverseId = 3003, PlaceId = 4004 };
                s.Studio.SlotAssignments["3003:4004"] = id;
            });

            await SetProducts(h, id, Vip);
            Assert.Null(h.Game(id).Products.Single().RobloxId);
            Assert.Equal(1001, h.Game(id).DroppedProducts.Single().DroppedFromUniverse);

            await StorePageChores.SweepAsync(h.Ctx, CancellationToken.None);
            var patch = Assert.Single(h.Roblox.Requests, r => r.Method == "PATCH" && r.Url.Contains("/game-passes/5001"));
            Assert.Contains("/universes/1001/", patch.Url);
            Assert.NotNull(h.Game(id).DroppedProducts.Single().RetiredUtc);
        }

        /// <summary>A game that built cleanly and passed its engine tests (r1), with its own experience.</summary>
        private static async Task<string> BuiltGameAsync(StudioHarness h)
        {
            await h.Harvester.RunOnceAsync(CancellationToken.None);
            PipelineEndToEndTests.ScriptResearch(h.Llm);
            PipelineEndToEndTests.ScriptBuild(h);
            await h.StepUntilAsync(() => h.Ctx.Store.Read(s => s.Games.Count) == 1 && h.OnlyGame().Stage == GameStage.Test);
            return h.OnlyGame().GameId;
        }

        [Fact]
        public async Task AProductBroughtBackAfterItCameOffSale_GoesOnSaleWithTheNextUpdate_AndARefusalIsRetriedByItself()
        {
            using var h = new StudioHarness();
            string id = await BuiltGameAsync(h);
            h.Ctx.Update(id, g =>
            {
                g.Stage = GameStage.Live;
                g.Publish.IsPublic = true;
                g.Products = new() { new ProductRecord { Key = "vip", Kind = ProductKind.GamePass, Name = "VIP", Description = "Double coins forever.", PriceRobux = 99, Grant = "flag:vip", RobloxId = 5001, SyncedUtc = h.Now } };
            });
            await SetProducts(h, id, NoProducts);
            await StorePageChores.SweepAsync(h.Ctx, CancellationToken.None);
            Assert.NotNull(h.Game(id).DroppedProducts.Single().RetiredUtc);

            await SetProducts(h, id, Vip);
            await StorePageChores.SweepAsync(h.Ctx, CancellationToken.None);
            Assert.Null(h.Game(id).Products.Single().SyncedUtc); // not before the build with it ships

            int before = h.Roblox.Requests.Count;
            h.Roblox.RefuseProductUpdates = true;
            var (ok, message) = await LiveOps.ShipUpdateAsync(h.Ctx, id, "VIP is back", CancellationToken.None);
            Assert.True(ok, message); // Roblox refusing a product does not hold the update back
            Assert.Null(h.Game(id).Products.Single().SyncedUtc);
            Assert.True(h.Ctx.Store.Read(s => s.Studio.Chores.ContainsKey(StorePageChores.ProductsKey(id))));

            h.Roblox.RefuseProductUpdates = false;
            h.Now = h.Now.AddMinutes(6);
            await StorePageChores.SweepAsync(h.Ctx, CancellationToken.None);
            var calls = h.Roblox.Requests.Skip(before).ToList();
            var onSale = calls.Last(r => r.Method == "PATCH" && r.Url.Contains("/game-passes/5001"));
            Assert.Matches("name=\"?isForSale\"?\\s+true", onSale.Body);
            Assert.True(calls.FindIndex(r => r.Url.Contains("versionType=Published")) < calls.FindIndex(r => r.Url.Contains("/game-passes/5001")));
            Assert.DoesNotContain(calls, r => r.Method == "POST" && r.Url.EndsWith("/game-passes"));
            Assert.NotNull(h.Game(id).Products.Single().SyncedUtc);
            Assert.False(h.Ctx.Store.Read(s => s.Studio.Chores.ContainsKey(StorePageChores.ProductsKey(id))));
        }

        /// <summary>A provider that is up (its route answers) but fails every call.</summary>
        private sealed class FailingLlm : IOmniBloxLlm
        {
            public int Sessions;
            public Task<(bool Ok, string? Reason)> CheckAvailableAsync(CancellationToken ct, Omnipotent.Services.KliveLLM.LlmCaller? lane = null) => Task.FromResult((true, (string?)null));
            public bool HasSpareCapacity() => true;
            public TimeSpan PrefixLifetime => TimeSpan.FromMinutes(5);
            public void StartSession(string sessionId, string systemPrompt) => Sessions++;
            public void AppendUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null) { }
            public void AppendStableUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null) { }
            public void AppendAssistant(string sessionId, string text) { }
            public void AppendToolResult(string sessionId, string toolCallId, string toolName, string content) { }
            public Task<LlmTurn> QueryAsync(string sessionId, IReadOnlyList<ToolDefinition> tools, LlmCallOptions options, CancellationToken ct) =>
                Task.FromResult(new LlmTurn { Success = false, Error = "502 from the provider" });
            public int DropPictures(string sessionId, int keepNewest) => 0;
            public void EndSession(string sessionId) { }
        }

        [Fact]
        public async Task AnUrgentGameWhoseCycleHitsAProviderError_WaitsBeforeItIsTriedAgain()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            h.Ctx.Settings.MaxGamesInProduction = 1;
            h.Ctx.Store.Mutate(s => s.Games["g-waiting"] = new GameDossier { GameId = "g-waiting", Stage = GameStage.Research, Paused = true, CreatedUtc = h.Now }); // no room for a new game
            h.Ctx.Update(id, g => g.UrgentMaintenance = true);
            var llm = new FailingLlm();
            typeof(StudioContext).GetProperty(nameof(StudioContext.Runner))!.SetValue(h.Ctx, new AgentCycleRunner(llm, () => h.Now, (_, _) => Task.CompletedTask));

            Assert.True(await h.Orchestrator.StepAsync(CancellationToken.None));
            Assert.Equal(1, llm.Sessions);
            Assert.True(h.Game(id).UrgentMaintenance);
            Assert.Empty(h.Game(id).Maintenance);

            h.Now = h.Now.AddMinutes(50);
            Assert.False(await h.Orchestrator.StepAsync(CancellationToken.None));
            Assert.Equal(1, llm.Sessions);

            h.Now = h.Now.AddMinutes(11);
            Assert.True(await h.Orchestrator.StepAsync(CancellationToken.None));
            Assert.Equal(2, llm.Sessions);
        }

        private static int PlaytestUploads(StudioHarness h) => h.Roblox.Requests.Count(r => r.Url.Contains("versionType=Published"));

        [Fact]
        public async Task APlaytestUploadThatFailed_StillMakesTheLaunchPublishAgain()
        {
            using var h = new StudioHarness();
            string id = await BuiltGameAsync(h);
            h.Ctx.Update(id, g => g.Publish.LastPublishedRevision = 1);
            h.Roblox.RefusePlaceUploads = true;
            await Assert.ThrowsAnyAsync<Exception>(() => h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None));
            Assert.Null(h.Game(id).Publish.LastPublishedRevision);
        }

        [Fact]
        public async Task APlaytestThatWaitedWhileTheGameWentPublic_IsNotPublishedToIt()
        {
            using var h = new StudioHarness();
            string id = await BuiltGameAsync(h);
            var gate = h.Ctx.Playtests.OwnExperienceGate(id);
            await gate.WaitAsync(); // a launch step is running
            var playtest = h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None);
            Assert.False(playtest.IsCompleted);
            h.Ctx.Update(id, g => { g.Stage = GameStage.Live; g.Publish.IsPublic = true; g.Publish.LastPublishedRevision = 1; });
            gate.Release();
            var refused = await Assert.ThrowsAsync<PlaytestException>(() => playtest);
            Assert.Equal(PlaytestProblem.NoRoblox, refused.Problem);
            Assert.Equal(0, PlaytestUploads(h));
            Assert.Equal(1, h.Game(id).Publish.LastPublishedRevision);
        }

        [Fact]
        public async Task ALaunchStepAndAPlaytestInTheSameExperience_NeverOverlap()
        {
            using var h = new StudioHarness();
            string id = await BuiltGameAsync(h);
            h.Ctx.Playtests.LaunchWait = TimeSpan.FromMilliseconds(20);
            var gate = h.Ctx.Playtests.OwnExperienceGate(id);
            await gate.WaitAsync();
            await Assert.ThrowsAsync<PlaytestException>(() => h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None));
            string? step = h.Game(id).Publish.LastLaunchStep;
            var launch = h.Orchestrator.LaunchStepAsync(id, CancellationToken.None);
            await Task.Delay(50);
            Assert.False(launch.IsCompleted);
            Assert.Equal(step, h.Game(id).Publish.LastLaunchStep); // it has not begun
            gate.Release();
            await launch;
            Assert.NotEqual(step, h.Game(id).Publish.LastLaunchStep);
            Assert.Equal(1, gate.CurrentCount);
        }

        [Fact]
        public async Task Verdict_WithoutASummary_RecordsNothing()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            var verdict = new ReviewTools.Verdict();
            var box = ReviewTools.Create(h.Ctx, id, verdict);
            var scores = string.Join(",", ReviewTools.Aspects.Select(a => $"\"{a}\":8"));
            var result = await box.ExecuteAsync("verdict", "{\"pass\":true,\"summary\":\"\",\"scores\":{" + scores + "}}", CancellationToken.None);
            Assert.True(result.IsError);
            Assert.Null(verdict.Pass);
        }

        [Fact]
        public async Task ComplianceCheck_WhoseReviewCouldNotBeRead_IsNotAPass()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            h.Llm.ComplianceJson = "no json here";
            var box = LaunchTools.Create(h.Ctx, id);
            await box.ExecuteAsync("compliance_check", "{}", CancellationToken.None);
            Assert.Null(h.Game(id).Store.ComplianceOk);
        }

        [Fact]
        public void BlockedDedupeKey_IsTheSameForTheSameText()
        {
            Assert.Equal(Orchestrator.StableKey("waiting for the API key"), Orchestrator.StableKey("waiting for the API key"));
            Assert.NotEqual(Orchestrator.StableKey("waiting for the API key"), Orchestrator.StableKey("waiting for a slot"));
            Assert.Equal(16, Orchestrator.StableKey("x").Length);
        }

        [Fact]
        public async Task LocalEngineOutput_IsBounded_AndKeepsTheStartAndTheResultLine()
        {
            var sb = new StringBuilder();
            sb.Append("[error] first\n");
            for (int i = 0; i < 200_000; i++) sb.Append("waiting waiting waiting\n"); // ~4.8M chars
            sb.Append(LocalEngine.Marker).Append("{\"ok\":true}\n");
            bool flooded = false;
            string kept = await LuneEngine.ReadBoundedAsync(new StringReader(sb.ToString()), () => flooded = true);
            Assert.False(flooded);
            Assert.True(kept.Length < LuneEngine.HeadChars + LuneEngine.TailChars + 200);
            Assert.StartsWith("[error] first", kept);
            Assert.Contains(LocalEngine.Marker + "{\"ok\":true}", kept);
        }

        [Fact]
        public void AFloodedRun_FailsWithItsOwnReason()
        {
            var (run, _) = LocalEngine.Interpret(new LocalEngineOutput("waiting\n", "", -1, true, TimeSpan.FromSeconds(30), "it printed more than 16M characters"), null);
            Assert.NotNull(run);
            Assert.False(run!.Ok);
            Assert.Contains("printed more than", run.Summary);
        }
    }
}
