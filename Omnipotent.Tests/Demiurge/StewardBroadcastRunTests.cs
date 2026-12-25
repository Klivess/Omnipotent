using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>A broadcast goes to its Stewards side by side, and says how far it is while it does.</summary>
    public class StewardBroadcastRunTests
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

        private static Steward NewSteward(string id, StewardStatus status = StewardStatus.Active) =>
            new() { StewardID = id, Name = "Steward " + id, Status = status };

        private static StewardCommandReceipt Receipt(string id, string status, string agent = "commander", string? reason = null) =>
            new() { StewardID = id, TargetAgentID = agent, Status = status, Accepted = status != "rejected", Reason = reason };

        [Fact]
        public async Task ASlowSteward_DelaysOnlyItself_AndTheProgressSaysSo()
        {
            using var release = new ManualResetEventSlim();
            var run = new StewardBroadcastRun("b", new[] { NewSteward("slow"), NewSteward("a"), NewSteward("b"), NewSteward("c") });

            run.Start(id =>
            {
                if (id == "slow") release.Wait(Patience);
                return new[] { Receipt(id, id == "c" ? "deferred" : "delivered") };
            });

            Assert.True(SpinWait.SpinUntil(() => run.Describe().Done == 3, Patience));
            var during = run.Describe();
            Assert.True(during.Pending);
            Assert.Equal((4, 3, 2, 1, 0), (during.Total, during.Done, during.Delivered, during.Deferred, during.Rejected));
            Assert.Equal(StewardBroadcastState.Sending, during.Recipients.Single(r => r.StewardID == "slow").State);
            Assert.False(run.Completion.IsCompleted);

            release.Set();
            await run.Completion.WaitAsync(Patience);
            var after = run.Describe();
            Assert.False(after.Pending);
            Assert.Equal(4, after.Done);
            // The page reads these names.
            string json = DemiurgeRoutes.Json(after);
            Assert.StartsWith("{\"broadcastID\":\"b\",\"pending\":false,", json);
            Assert.Contains("{\"stewardID\":\"c\",\"name\":\"Steward c\",\"state\":\"Deferred\",\"reason\":null,", json);
            Assert.Equal(new[] { "slow", "a", "b", "c" }, run.Receipts().Select(r => r.StewardID)); // the order of the list, not of arrival
        }

        [Fact]
        public async Task AStewardThatCannotBeWritten_IsRefused_AndTheOthersStillGetIt()
        {
            var reported = new List<string>();
            var run = new StewardBroadcastRun("b", new[] { NewSteward("broken"), NewSteward("fine") });

            run.Start(id => id == "broken" ? throw new IOException("the disk is full") : new[] { Receipt(id, "delivered") },
                (_, id) => { lock (reported) reported.Add(id); });
            await run.Completion.WaitAsync(Patience);

            var progress = run.Describe();
            Assert.Equal((1, 1), (progress.Delivered, progress.Rejected));
            Assert.Contains("the disk is full", progress.Recipients.Single(r => r.StewardID == "broken").Reason);
            Assert.Equal(new[] { "broken" }, reported);
        }

        [Fact]
        public async Task ShelvedAndCompletedStewards_AreNeverSentTo_AndDoNotCountAsRefused()
        {
            int sent = 0;
            var run = new StewardBroadcastRun("b", new[]
            {
                NewSteward("live"), NewSteward("shelved", StewardStatus.Archived), NewSteward("over", StewardStatus.Completed),
            });

            run.Start(id => { Interlocked.Increment(ref sent); return new[] { Receipt(id, "delivered") }; });
            await run.Completion.WaitAsync(Patience);

            var progress = run.Describe();
            Assert.Equal(1, sent);
            Assert.Equal((1, 0, 2), (progress.Total, progress.Rejected, progress.Skipped));
            Assert.Equal(2, run.Receipts().Count(r => r.Status == "rejected"));
        }

        [Fact]
        public async Task WithNoLiveSteward_ItEndsAtOnce()
        {
            var run = new StewardBroadcastRun("b", new[] { NewSteward("shelved", StewardStatus.Archived) });
            run.Start(_ => throw new InvalidOperationException("nobody to send to"));
            await run.Completion.WaitAsync(Patience);
            Assert.False(run.Describe().Pending);
        }

        [Fact]
        public async Task TheCommanderAnswersForItsSteward_WhateverItsWorkersDid()
        {
            var run = new StewardBroadcastRun("b", new[] { NewSteward("s") });
            run.Start(id => new[] { Receipt(id, "rejected", "workers", "the roster could not be read"), Receipt(id, "delivered") });
            await run.Completion.WaitAsync(Patience);

            var line = Assert.Single(run.Describe().Recipients);
            Assert.Equal(StewardBroadcastState.Delivered, line.State);
            Assert.Contains("roster", line.Reason);
        }
    }
}
