using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.AuditFixes.F3_Demiurge
{
    /// <summary>Events that arrive while a Steward cannot run are held and come as one judged digest per hook.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class MissedStimulusTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "f3-missed-" + Guid.NewGuid().ToString("N"));
        private readonly StewardEventLogStore log = new(_ => { });
        private readonly StimulusHookStore hooks;
        private readonly StimulusQueue queue = new(_ => { });
        private readonly StewardStore stewards = new(_ => { });
        private readonly Steward steward;
        private readonly List<string> prompts = new();
        private readonly List<StimulusEnvelope> delivered = new();
        private string? reply = "CONFIRM: relevant";
        private string? halt;

        public MissedStimulusTests()
        {
            hooks = new StimulusHookStore(log);
            steward = stewards.CreateSteward("held", "test", 10, 0, 0, 1);
        }

        public void Dispose()
        {
            queue.Stop();
            foreach (var hook in hooks.List(steward.StewardID)) hooks.Delete(steward.StewardID, hook.HookID);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }

        private StimulusBus NewBus()
        {
            var triage = new StimulusAgent((_, prompt) => { lock (prompts) prompts.Add(prompt); return Task.FromResult(reply); },
                _ => { });
            return new StimulusBus(hooks, queue, triage, log, stewards, _ => { }, dir)
            {
                FleetAdmissionBlock = () => halt,
                DeliverToAgent = env =>
                {
                    lock (delivered) delivered.Add(env);
                    return Task.FromResult<string?>(StimulusQueue.DiscardReceipt);
                },
            };
        }

        private StimulusHookRecord Hook(string kind = "webhook") => hooks.Create(new StimulusHookRecord
            { StewardID = steward.StewardID, SourceKind = kind, RecognitionCriterion = "only price quotes" });

        private void SetStatus(StewardStatus status) { steward.Status = status; stewards.SaveSteward(steward); }

        private bool WaitForDelivery(int count) => SpinWait.SpinUntil(() => { lock (delivered) return delivered.Count >= count; }, TimeSpan.FromSeconds(10));

        private int FilesLeft => Directory.Exists(dir) ? Directory.GetFiles(dir).Length : 0;

        [Fact]
        public async Task EventsOfAPauseArriveTogetherOnResume_EvenAfterARestart()
        {
            var hook = Hook();
            SetStatus(StewardStatus.Paused);
            var bus = NewBus();
            for (int i = 1; i <= 3; i++) await bus.IngestAsync(hook, "quote number " + i);
            await bus.DeliverMissedAsync();
            Assert.Empty(prompts); // still paused: no model call, no wake

            SetStatus(StewardStatus.Active);
            bus = NewBus();
            await bus.DeliverMissedAsync();

            Assert.True(WaitForDelivery(1));
            await bus.DeliverMissedAsync();
            await Task.Delay(200);
            var envelope = Assert.Single(delivered);
            Assert.Single(prompts);
            Assert.StartsWith("3 event(s) arrived on this webhook hook", envelope.Payload);
            Assert.True(envelope.Payload.IndexOf("quote number 3") < envelope.Payload.IndexOf("quote number 1"));
            Assert.Equal(hook.HookID, envelope.HookID);
            Assert.Contains(log.ReadTail(steward.StewardID, 20), e => e.Type == StewardEventTypes.Stimulus && e.StimulusID == envelope.EnvelopeID);
            Assert.Equal(0, FilesLeft);
        }

        [Fact]
        public async Task AHeldEventThatDoesNotMatch_WakesNobody_AndIsNoted()
        {
            var hook = Hook();
            var bus = NewBus();
            halt = "fleet halted";
            await bus.IngestAsync(hook, "newsletter");
            halt = null;
            reply = "REJECT: a newsletter";
            await bus.DeliverMissedAsync();
            await Task.Delay(200);
            Assert.Empty(delivered);
            Assert.Contains(log.ReadTail(steward.StewardID, 20), e => e.Type == StewardEventTypes.Status && e.Text.Contains("a newsletter"));
            Assert.Equal(0, FilesLeft);
        }

        [Fact]
        public async Task OnlyTheNewestEventsKeepTheirText_AndTheDigestSaysSo()
        {
            var hook = Hook();
            SetStatus(StewardStatus.BudgetPaused);
            var bus = NewBus();
            for (int i = 1; i <= 40; i++) await bus.IngestAsync(hook, $"<{i}>" + new string('x', 9_000));
            Assert.True(Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length) < 80_000);

            SetStatus(StewardStatus.Active);
            await bus.DeliverMissedAsync();
            Assert.True(WaitForDelivery(1));
            string payload = delivered.Single().Payload;
            Assert.StartsWith("INCOMPLETE LIST", payload);
            Assert.Contains("40 event(s)", payload);
            Assert.Contains("<40>", payload);
            Assert.DoesNotContain("<30>", payload);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(40)]
        public async Task ATimersMissedTimes_AreOneShortLine(int times)
        {
            var hook = Hook("timer");
            SetStatus(StewardStatus.Paused);
            var bus = NewBus();
            for (int i = 0; i < times; i++) await bus.IngestAsync(hook, $"Timer fired for scheduled occurrence number {i} (1800s interval).");
            SetStatus(StewardStatus.Active);
            await bus.DeliverMissedAsync();

            Assert.True(WaitForDelivery(1));
            string payload = Assert.Single(delivered).Payload;
            Assert.Contains(times == 1 ? "went off at " : "went off 40 times between ", payload);
            Assert.Contains("the Steward is Paused", payload);
            Assert.DoesNotContain("INCOMPLETE", payload);
            Assert.DoesNotContain("scheduled occurrence", payload);
            Assert.InRange(payload.Length, 1, 300);
            Assert.Empty(prompts); // a timer is never judged
            Assert.Equal(0, FilesLeft);
        }

        [Fact]
        public async Task AHaltDuringTriageKeepsTheEventsHeld()
        {
            var hook = Hook();
            var bus = NewBus();
            halt = "fleet halted";
            await bus.IngestAsync(hook, "quote");
            halt = null;
            reply = null; // the call is refused...
            bus.FleetAdmissionBlock = () => { lock (prompts) return prompts.Count > 0 ? "halted again" : null; }; // ...because a halt began
            await bus.DeliverMissedAsync();
            Assert.Empty(delivered);

            reply = "CONFIRM: a quote";
            bus.FleetAdmissionBlock = null;
            await bus.DeliverMissedAsync();
            Assert.True(WaitForDelivery(1));
        }

        [Fact]
        public async Task TwoBusesAroundARestart_DeliverHeldEventsOnce()
        {
            var hook = Hook();
            var old = NewBus();
            halt = "fleet halted";
            await old.IngestAsync(hook, "quote");
            halt = null;
            await Task.WhenAll(Task.Run(old.DeliverMissedAsync), Task.Run(NewBus().DeliverMissedAsync));
            Assert.True(WaitForDelivery(1));
            await Task.Delay(200);
            Assert.Single(delivered);
        }

        [Fact]
        public void AnEventThatCameInDuringDeliveryStaysHeld()
        {
            var store = new StimulusMissedStore(dir, _ => { });
            store.Record("s", "h", "one", null, "paused", goesStale: false, withheld: false);
            var taken = store.Read("s")["h"];
            store.Record("s", "h", "two", null, "paused", goesStale: false, withheld: false);
            store.Settle("s", "h", taken);
            var left = store.Read("s")["h"];
            Assert.Equal(1, left.Count);
            Assert.Equal("two", Assert.Single(left.Kept).Payload);
        }

        [Fact]
        public async Task MailTextShownOnlyToTriageIsNotStored_AndAScreenChangeIsOnlyCounted()
        {
            var mail = Hook("email");
            var screen = Hook("screen-diff");
            SetStatus(StewardStatus.Paused);
            var bus = NewBus();
            await bus.IngestAsync(mail, "To: a\nFrom: b", triageContext: "Subject: the masked secret");
            await bus.IngestAsync(screen, "Screen change: 40%", supersessionKey: "k", ttl: TimeSpan.FromMinutes(2));
            Assert.DoesNotContain("masked secret", string.Concat(Directory.GetFiles(dir).Select(File.ReadAllText)));

            SetStatus(StewardStatus.Active);
            await bus.DeliverMissedAsync();
            Assert.True(WaitForDelivery(2));
            Assert.Contains("was not kept", prompts.Single(p => p.Contains("From: b")));
            string change = delivered.Single(e => e.HookID == screen.HookID).Payload;
            Assert.DoesNotContain("40%", change);
            Assert.Contains("look at the screen as it is now", change);
        }

        [Fact]
        public async Task HeldEventsOfADeletedHookOrAFinishedStewardAreDropped()
        {
            var hook = Hook();
            var other = Hook();
            SetStatus(StewardStatus.Paused);
            var bus = NewBus();
            await bus.IngestAsync(hook, "a");
            await bus.IngestAsync(other, "b");
            hooks.Delete(steward.StewardID, hook.HookID);
            SetStatus(StewardStatus.Active);
            await bus.DeliverMissedAsync();
            Assert.True(WaitForDelivery(1));
            Assert.Equal(other.HookID, delivered.Single().HookID);

            SetStatus(StewardStatus.Paused);
            await bus.IngestAsync(other, "c");
            SetStatus(StewardStatus.Completed);
            await bus.DeliverMissedAsync();
            Assert.Equal(0, FilesLeft);
            Assert.Single(delivered);
        }
    }
}
