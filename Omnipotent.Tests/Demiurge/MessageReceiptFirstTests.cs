using Omnipotent.Services.Demiurge;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>A message is answered once it is safe and handed over; the record of its delivery follows, and nothing depends on it.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class MessageReceiptFirstTests : IDisposable
    {
        private readonly string temp = Path.Combine(Path.GetTempPath(), "message-receipt-first", Guid.NewGuid().ToString("N"));
        private readonly DemiurgeService svc = new();
        private readonly Steward steward;
        private string Pid => steward.StewardID;

        public MessageReceiptFirstTests()
        {
            Directory.CreateDirectory(temp);
            void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);
            Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
            Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
            Set(nameof(DemiurgeService.Digests), new StewardDigestStore(_ => { }));
            Set(nameof(DemiurgeService.RuntimeState), new StewardRuntimeStateStore(_ => { }, Path.Combine(temp, "runtime")));
            Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
            Set(nameof(DemiurgeService.Activity), new StewardAgentActivityTracker());
            Set(nameof(DemiurgeService.Gates), new StewardGateManager(svc.EventLog, _ => { }));
            Set(nameof(DemiurgeService.Directives), new StewardDirectiveStore(_ => { }, Path.Combine(temp, "directives")));
            Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(svc.Store, svc.EventLog));
            Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => 1));
            Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
            Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));
            steward = svc.Store.CreateSteward("t", "goal", 100, 100, 10, 5);
            steward.Status = StewardStatus.Active;
            svc.Store.SaveSteward(steward);
            svc.Digests.Update(Pid, d => d.ActiveWakeID = "running"); // awake: messages go into this wake
        }

        public void Dispose() { try { Directory.Delete(temp, recursive: true); } catch { } }

        private StewardCommandReceipt Send(string text, List<Action>? late, StewardDirectiveKind kind = StewardDirectiveKind.Task) =>
            svc.MessageStewardWithReceipt(Pid, text, kind, allowRulePromotion: false, afterReceipt: late);

        private StewardDirective Stored(StewardCommandReceipt receipt) => svc.Directives.Get(Pid, receipt.DirectiveID)!;
        private int Delivered(StewardCommandReceipt receipt) => svc.EventLog.ReadTail(Pid, 200)
            .Count(e => e.Type == StewardEventTypes.DirectiveDelivered && e.StimulusID == receipt.DirectiveID);

        [Fact]
        public void TheReceiptIsTheSame_AndOnlyTheDeliveryRecordIsLeftForLater()
        {
            var late = new List<Action>();
            var waited = Send("one", null);
            var first = Send("two", late);

            Assert.Equal((waited.Accepted, waited.Status, waited.WakeID, waited.TargetAgentID, waited.Reason, waited.PromotedToRule),
                (first.Accepted, first.Status, first.WakeID, first.TargetAgentID, first.Reason, first.PromotedToRule));
            Assert.Equal("delivered", first.Status);
            var said = svc.EventLog.ReadTail(Pid, 200).Where(e => e.StimulusID == first.DirectiveID).ToList();
            Assert.Equal(new[] { StewardEventTypes.KlivesMessage, StewardEventTypes.DirectiveCreated }, said.Select(e => e.Type));
            Assert.Equal(first.EventSequence, said[0].Sequence);
            Assert.Equal(StewardDirectiveStatus.Active, Stored(first).Status);

            Assert.Single(late)();
            Assert.Equal(StewardDirectiveStatus.Delivered, Stored(first).Status);
            Assert.Equal(first.EventSequence, Stored(first).SourceEventSequence);
            Assert.Equal((1, 1), (Delivered(waited), Delivered(first)));
        }

        [Fact]
        public void AStopBeforeTheRecordHasTheMessageDeliveredAgain()
        {
            var receipt = Send("do it", new List<Action>()); // never run
            Assert.Equal(0, Delivered(receipt));
            svc.DeliverPendingDirectives(Pid);
            Assert.Equal(StewardDirectiveStatus.Delivered, Stored(receipt).Status);
            Assert.Equal(1, Delivered(receipt));
        }

        [Fact]
        public void ARuleIsRecordedFirstAndThenPushedToTheWorkers_AndAStopHasItDeliveredAgain()
        {
            var late = new List<Action>();
            var receipt = Send("never post on Sundays", late, StewardDirectiveKind.Rule);
            Assert.Equal(2, late.Count);
            Assert.Empty(Stored(receipt).Deliveries);

            svc.DeliverPendingDirectives(Pid); // the next start, with neither of them run
            Assert.True(DemiurgeService.WasDeliveredTo(Stored(receipt), "commander"));
            foreach (var step in late) step(); // running them all the same changes nothing for the worse
            Assert.Single(Stored(receipt).Deliveries);
        }

        [Fact]
        public void WorkFinishedBeforeTheRecordStaysFinished()
        {
            var late = new List<Action>();
            var receipt = Send("quick one", late);
            Assert.NotNull(svc.Directives.Acknowledge(Pid, receipt.DirectiveID, "commander"));
            Assert.NotNull(svc.Directives.Complete(Pid, receipt.DirectiveID, "commander", "done"));
            Assert.Single(late)();
            Assert.Equal(StewardDirectiveStatus.Completed, Stored(receipt).Status);
        }

        [Fact]
        public void TwoQuickMessagesKeepTheirOwnRecords_WhicheverIsWrittenFirst()
        {
            List<Action> one = new(), two = new();
            var first = Send("first", one);
            var second = Send("second", two);
            Assert.True(first.EventSequence < second.EventSequence);
            Assert.Single(two)();
            Assert.Single(one)();
            Assert.Equal((first.EventSequence, second.EventSequence), (Stored(first).SourceEventSequence, Stored(second).SourceEventSequence));
            Assert.Equal((1, 1), (Delivered(first), Delivered(second)));
        }

        [Fact]
        public void AMessageToAPausedStewardIsKept_AndItsSourceIsRecordedLater()
        {
            steward.Status = StewardStatus.Paused;
            svc.Store.SaveSteward(steward);
            var late = new List<Action>();
            var receipt = Send("later", late);
            Assert.Equal("deferred", receipt.Status);
            Assert.True(Stored(receipt).IsOpen);
            Assert.Single(late)();
            Assert.Equal(receipt.EventSequence, Stored(receipt).SourceEventSequence);
        }

        [Fact]
        public async Task WorkBehindAnAnswerGoesOnPastAStepThatFails()
        {
            var ran = new List<string>();
            var failures = new List<string>();
            await DemiurgeRoutes.RunBehindAnswer(new StewardActionTrace("test", _ => { }),
                [() => ran.Add("a"), () => throw new IOException("disk"), () => ran.Add("c")], ex => failures.Add(ex.Message))
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { "a", "c" }, ran);
            Assert.Equal(new[] { "disk" }, failures);
        }
    }
}
