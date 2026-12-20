using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Tests.OmniBlox;
using Xunit;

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
