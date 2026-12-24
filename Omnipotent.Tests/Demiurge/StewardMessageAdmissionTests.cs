using Omnipotent.Services.Demiurge;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>A message from Klives that could not start a wake when it arrived is still his when the keepalive tries
    /// again: it does not queue behind the fleet's background wakes. An old one does, and nothing else is overridden.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class StewardMessageAdmissionTests : IDisposable
    {
        private const string Keepalive = "Periodic keepalive: resume the next unfinished step.";
        private readonly string temp = Path.Combine(Path.GetTempPath(), "steward-message-admission", Guid.NewGuid().ToString("N"));
        private readonly DemiurgeService svc = new();
        private readonly Steward steward;
        private string Pid => steward.StewardID;

        public StewardMessageAdmissionTests()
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
            Set(nameof(DemiurgeService.CacheHealth), new StewardCacheHealthMonitor(Path.Combine(temp, "health")));
            Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => 1));
            Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
            Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));
            steward = svc.Store.CreateSteward("t", "goal", 100, 100, 10, 5);
            steward.Status = StewardStatus.Active;
            svc.Store.SaveSteward(steward);
            Assert.True(svc.WakeAdmission.TryAdmit("another", "commander", "busy", out _)); // the only place is taken
        }

        public void Dispose()
        {
            svc.CommanderRunner.CancelAllActiveWakes("test over");
            SpinWait.SpinUntil(() => svc.RuntimeState.Get(Pid).ActiveWakeLease == null, TimeSpan.FromSeconds(20));
            try { Directory.Delete(temp, recursive: true); } catch { }
        }

        private void Store(string payload, TimeSpan age, StewardWakeTriggerKind kind = StewardWakeTriggerKind.HumanMessage, int attempts = 0) =>
            Assert.True(svc.RuntimeState.EnqueueTrigger(Pid, new StewardWakeTrigger
            {
                TriggerID = payload, Kind = kind, Payload = payload, Priority = 100, AttemptCount = attempts, CreatedAt = DateTime.UtcNow - age,
            }).Applied);

        private bool TheKeepaliveStartsAWake() => svc.CommanderRunner.Wake(steward, Keepalive, queueIfBusy: false) != null;

        private string[] Inbox() => svc.RuntimeState.ListPendingTriggers(Pid).Select(t => t.Payload).ToArray();

        private string TriggerOfTheWake() => svc.EventLog.ReadTail(Pid, 200).First(e => e.Type == StewardEventTypes.CommanderWake).Text;

        [Fact]
        public void ARecentMessage_IsLetIn_AndIsTheOneTheWakeCarries()
        {
            Store("an old message", TimeSpan.FromDays(60));
            Store("a new message", TimeSpan.FromMinutes(10));

            Assert.True(TheKeepaliveStartsAWake());

            Assert.Contains("a new message", TriggerOfTheWake());
        }

        [Fact]
        public void WhatTheWakeWasCalledWith_IsKept_WhenItCarriesHisMessage()
        {
            Store("a new message", TimeSpan.FromMinutes(10));

            Assert.NotNull(svc.CommanderRunner.Wake(steward, "a worker is stuck")); // no wake completes here, so nothing is taken out

            Assert.Contains("a new message", TriggerOfTheWake());
            Assert.Contains("a new message", Inbox());
            Assert.Contains("a worker is stuck", Inbox());
        }

        [Fact]
        public void AKeepalive_IsNotKept()
        {
            Store("a new message", TimeSpan.FromMinutes(10));
            Assert.True(TheKeepaliveStartsAWake());
            Assert.DoesNotContain(Keepalive, Inbox());
        }

        // Nothing could start for 59 of the hours since the message was written.
        [Theory]
        [InlineData(true, 80, true)]
        [InlineData(false, 80, true)]
        [InlineData(true, 100, false)] // it had waited over a day besides
        [InlineData(false, 100, false)]
        public void TimeInAHaltOrAProviderPause_DoesNotAgeAMessage(bool halt, int ageHours, bool letIn)
        {
            DateTime from = DateTime.UtcNow.AddHours(-60), until = DateTime.UtcNow.AddHours(-1);
            if (halt)
            {
                string folder = Path.Combine(temp, "past-halt");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "cache-halt.json"), Newtonsoft.Json.JsonConvert.SerializeObject(
                    new StewardCacheHaltState { Engaged = false, EngagedAt = from, ClearedAt = until }));
                typeof(DemiurgeService).GetProperty(nameof(DemiurgeService.CacheHealth))!.SetValue(svc, new StewardCacheHealthMonitor(folder));
            }
            else svc.RuntimeState.DeferProviderAdmission(Pid, "commander", until, nowUtc: from);
            Store("a message", TimeSpan.FromHours(ageHours));

            Assert.Equal(letIn, TheKeepaliveStartsAWake());
        }

        [Fact]
        public void PausesThatOverlap_AreCountedOnce()
        {
            var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
            DateTime Ago(int hours) => now.AddHours(-hours);
            TimeSpan Waited(params (DateTime, DateTime)[] pauses) => StewardCommanderRunner.WaitedFor(Ago(10), now, pauses);
            Assert.Equal(TimeSpan.FromHours(10), Waited());
            Assert.Equal(TimeSpan.FromHours(10), Waited((Ago(30), Ago(20)))); // over before the message
            Assert.Equal(TimeSpan.FromHours(4), Waited((Ago(6), Ago(2)), (Ago(8), Ago(4)), (Ago(5), Ago(3))));
            Assert.Equal(TimeSpan.Zero, Waited((Ago(20), DateTime.MaxValue))); // still in force
        }

        [Theory]
        [InlineData(60 * 24, StewardWakeTriggerKind.HumanMessage, 0)]
        [InlineData(0, StewardWakeTriggerKind.HumanMessage, StewardCommanderRunner.MessageUrgentAttempts)] // it keeps failing
        [InlineData(0, StewardWakeTriggerKind.Recovery, 0)]
        public void AnythingElse_WaitsForAPlace(int ageHours, StewardWakeTriggerKind kind, int attempts)
        {
            Store("stored", TimeSpan.FromHours(ageHours), kind, attempts);
            Assert.False(TheKeepaliveStartsAWake());
            Assert.True(svc.WakeAdmission.IsDeferred(Pid, StewardWakeAdmission.CommanderAgentID));
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void AnInstructionThatIsDone_NoLongerHurries(bool done, bool letIn)
        {
            var directive = svc.Directives.Create(Pid, "look at this", StewardDirectiveKind.Task, StewardDirectiveScope.Commander);
            if (done) Assert.NotNull(svc.Directives.Revoke(Pid, directive.DirectiveID));
            Store($"Message from Klives: [directive:{directive.DirectiveID}] look at this", TimeSpan.FromMinutes(1));
            Assert.Equal(letIn, TheKeepaliveStartsAWake());
        }

        [Fact]
        public void AnInstructionHeReplaced_NoLongerHurries()
        {
            StewardDirective Said(string text) => svc.Directives.Create(Pid, text, StewardDirectiveKind.Task, StewardDirectiveScope.Commander);
            var old = Said("look at this");
            Assert.NotNull(svc.Directives.Supersede(Pid, old.DirectiveID, Said("look at that").DirectiveID));
            Store($"Message from Klives: [directive:{old.DirectiveID}] look at this", TimeSpan.FromMinutes(1));
            Assert.False(TheKeepaliveStartsAWake());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ABackOffOrAnOpenCircuit_StillHoldsIt(bool circuit)
        {
            Store("a new message", TimeSpan.FromMinutes(1));
            DateTime retryAt = DateTime.UtcNow.AddMinutes(10);
            if (circuit) svc.RuntimeState.RecordExecutionFailure(Pid, new StewardExecutionFailure { Code = "x", Summary = "x", Retryable = true, RetryAt = retryAt }, openCircuit: true, circuitRetryAt: retryAt);
            else svc.RuntimeState.DeferProviderAdmission(Pid, "commander", retryAt);

            Assert.False(TheKeepaliveStartsAWake());

            var runtime = svc.RuntimeState.Get(Pid);
            if (circuit) Assert.Equal(StewardCircuitStatus.Open, runtime.Health.Circuit.Status);
            else Assert.NotNull(StewardWakeRecovery.BlockedUntil(runtime, "commander", DateTime.UtcNow));
        }

        [Fact]
        public void AFullInbox_SaysSoOnceAnHour_WithoutTheText()
        {
            var said = new List<string>();
            var store = new StewardRuntimeStateStore(said.Add, Path.Combine(temp, "full"));
            var now = DateTime.UtcNow;
            StewardRuntimeMutationResult Add(string id, int i, DateTime at) =>
                store.EnqueueTrigger(id, new StewardWakeTrigger { TriggerID = $"t{i}", Payload = "private words", Kind = StewardWakeTriggerKind.HumanMessage }, nowUtc: at);
            for (int i = 0; i < StewardRuntimeStateStore.MaxPendingTriggersPerSteward; i++) Assert.True(Add("s1", i, now).Applied);
            Assert.Empty(said);

            Assert.False(Add("s1", 1000, now).Applied);
            Assert.False(Add("s1", 1001, now.AddMinutes(59)).Applied);
            Assert.True(Add("s1", 5, now).Applied); // already there: nothing was lost
            string line = Assert.Single(said);
            Assert.Contains("s1", line);
            Assert.DoesNotContain("private words", line);

            Assert.False(Add("s1", 1002, now.AddMinutes(61)).Applied);
            Assert.Equal(2, said.Count);
        }

        [Fact]
        public void APreferredItem_IsClaimedOnlyWhileItCanRun()
        {
            Store("first in line", TimeSpan.FromHours(2));
            Assert.True(svc.RuntimeState.EnqueueTrigger(Pid, new StewardWakeTrigger
                { TriggerID = "later", Payload = "later", NotBefore = DateTime.UtcNow.AddHours(1) }).Applied);
            var lease = svc.RuntimeState.TryAcquireWakeLease(Pid, "w").Lease!;
            Assert.Equal("first in line", svc.RuntimeState.TryClaimNextTrigger(Pid, "w", lease.Generation, preferTriggerID: "later").Trigger!.Payload);
        }
    }
}
