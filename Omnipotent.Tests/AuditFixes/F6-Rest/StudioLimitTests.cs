using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Tests.OmniBlox;

namespace Omnipotent.Tests.AuditFixes.F6Rest
{
    /// <summary>Limits meant for a stuck game must not stop one that is being worked on.</summary>
    public class StudioLimitTests
    {
        private const string Failure = "engine game: Shop · buying works failed";

        private static void Attempt(StudioHarness h, string id, string what, string failure)
        {
            h.Ctx.Update(id, g => g.Stage = what == "a launch step" ? GameStage.Launch : GameStage.Test);
            Watchdog.Observe(h.Ctx, id, new[] { failure }, what);
        }

        private static void CleanBuild(StudioHarness h, string id, int round)
        {
            h.Ctx.Update(id, g => { g.Stage = GameStage.Build; g.Concepts.Add(new GameConcept { ConceptId = "c" + round, Pitch = "x" }); });
            Watchdog.Observe(h.Ctx, id, Array.Empty<string>(), "a builder cycle");
        }

        [Theory]
        [InlineData("a test run")]
        [InlineData("a launch step")]
        public void EightIdenticalFailuresBetweenCleanBuilds_SlowTheGameDown_AndNeverPauseIt(string what)
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int round = 1; round < Watchdog.AskOwnerAt; round++) { Attempt(h, id, what, Failure); CleanBuild(h, id, round); }
            Assert.Null(h.Game(id).NextAttemptUtc);

            Attempt(h, id, what, Failure);
            var game = h.Game(id);
            Assert.False(game.Paused);
            Assert.Null(game.WaitingReason);
            Assert.Equal(h.Now + Watchdog.SlowRetry, game.NextAttemptUtc);

            // Going back to the builder clears a game's wait, but not this one.
            h.Ctx.Update(id, g => g.NextAttemptUtc = null);
            Watchdog.KeepSlowed(h.Ctx, id);
            Assert.Equal(h.Now + Watchdog.SlowRetry, h.Game(id).NextAttemptUtc);

            for (int round = 0; round < 6; round++) { CleanBuild(h, id, 100 + round); Attempt(h, id, what, Failure); }
            game = h.Game(id);
            Assert.False(game.Paused);
            Assert.Equal(h.Now + Watchdog.SlowestRetry, game.NextAttemptUtc);
            Assert.Single(h.Alerts, a => a.Contains("buying works"));
            Assert.DoesNotContain(h.Ctx.Store.Read(s => s.Studio.OwnerTasks.ToList()), t => t.Kind == OwnerTaskKind.Escalation);
        }

        [Fact]
        public void ANewGameKit_ClearsTheSlowdown()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            for (int round = 1; round <= Watchdog.AskOwnerAt; round++) { Attempt(h, id, "a test run", Failure); if (round < Watchdog.AskOwnerAt) CleanBuild(h, id, round); }
            h.Ctx.Update(id, g => Assert.False(Watchdog.KitChanged(g, h.Now)));

            h.Ctx.Update(id, g => { g.Progress.SlowedKit = "an older kit"; Assert.True(Watchdog.KitChanged(g, h.Now)); });
            var game = h.Game(id);
            Assert.Null(game.NextAttemptUtc);
            Assert.Equal(0, game.Progress.Level);
        }

        [Fact]
        public void EightIdenticalBuilderFailuresInARow_StillAskTheOwner()
        {
            using var h = new StudioHarness();
            string id = h.Orchestrator.StartGame();
            h.Ctx.Update(id, g => g.Stage = GameStage.Build);
            for (int i = 0; i < Watchdog.AskOwnerAt; i++) Watchdog.Observe(h.Ctx, id, new[] { "syntax error in Shop.luau" }, "a builder cycle");
            Assert.True(h.Game(id).Paused);
            Assert.Equal(3, h.Game(id).Progress.Level);
        }

        [Theory]
        [InlineData("{\"ok\": true, \"problems\": [], \"sugg", "length")]
        [InlineData("", "length")]
        [InlineData("{\"ok\": true, \"problems\": [}", "stop")]
        public async Task AComplianceReviewCutOffOrUnreadable_IsAskedForAgainWithMoreRoom(string firstReply, string finish)
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            h.Llm.ComplianceReplies.Enqueue(new LlmTurn { Success = firstReply.Length > 0, Text = firstReply, FinishReason = finish });
            await LaunchTools.Create(h.Ctx, id).ExecuteAsync("compliance_check", "{}", CancellationToken.None);

            Assert.True(h.Game(id).Store.ComplianceOk);
            Assert.Equal(2, h.Llm.ComplianceCaps.Count);
            Assert.True(h.Llm.ComplianceCaps[0] >= 2000);
            Assert.True(h.Llm.ComplianceCaps[1] > h.Llm.ComplianceCaps[0]);
        }

        [Fact]
        public async Task AComplianceReviewThatFailsThePage_IsNotAskedAgain()
        {
            using var h = new StudioHarness();
            string id = StorePageChoresTests.SeedLiveGame(h);
            h.Llm.ComplianceJson = "{\"ok\": false, \"problems\": [\"promises free Robux\"]}";
            await LaunchTools.Create(h.Ctx, id).ExecuteAsync("compliance_check", "{}", CancellationToken.None);
            Assert.False(h.Game(id).Store.ComplianceOk);
            Assert.Single(h.Llm.ComplianceCaps);
        }
    }
}
