using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.Demiurge
{
    // A replay takes up the waiting files of every queue, so tests that use queues must take turns.
    [Collection("DemiurgeSerial")]
    public class StimulusQueueTests
    {
        // Only ends a hang: every envelope is flushed to disk, which takes seconds on a busy machine.
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

        private static string NewPid() => "test_" + Guid.NewGuid().ToString("N");

        private static StimulusEnvelope Env(string pid, string hookID, string payload,
            StimulusDurability dur = StimulusDurability.Standard, string supKey = "", TimeSpan? ttl = null) => new()
        {
            StewardID = pid,
            HookID = hookID,
            SourceKind = "test",
            Durability = dur,
            SupersessionKey = supKey,
            Payload = payload,
            ExpiresAt = ttl.HasValue ? DateTime.UtcNow + ttl.Value : null,
        };

        [Fact]
        public async Task Enqueue_DeliversToDestinationAgent()
        {
            var q = new StimulusQueue(_ => { });
            var delivered = new List<StimulusEnvelope>();
            var done = new TaskCompletionSource();
            q.OnDeliver = e => { delivered.Add(e); done.TrySetResult(); return Task.CompletedTask; };
            string pid = NewPid();
            await q.EnqueueAsync(Env(pid, "hook1", "hello"), "commander");
            await done.Task.WaitAsync(Patience);
            Assert.Single(delivered);
            Assert.Equal("hello", delivered[0].Payload);
        }

        [Fact]
        public async Task UnavailableDestinationCannotDeadlockAFullChannelWhenRequeuing()
        {
            var q = new StimulusQueue(_ => { });
            string pid = NewPid();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
            int firstAttempts = 0;
            q.OnClaim = async env =>
            {
                if (env.Payload == "initial" && Interlocked.Increment(ref firstAttempts) == 1)
                {
                    entered.TrySetResult();
                    await release.Task;
                    return null;
                }
                seen[env.Payload] = true;
                if (seen.Count == 257) delivered.TrySetResult();
                return StimulusQueue.DiscardReceipt;
            };
            try
            {
                await q.EnqueueAsync(Env(pid, "full-channel", "initial"), "worker");
                await entered.Task.WaitAsync(Patience);
                // The reader is inside OnClaim. Fill all 256 channel slots before allowing
                // the null receipt; an awaited write by that reader can never make room.
                for (int i = 0; i < 256; i++)
                    await q.EnqueueAsync(Env(pid, "full-channel", "message-" + i), "worker");
                release.TrySetResult();
                await delivered.Task.WaitAsync(Patience);
                Assert.Equal(257, seen.Count);
                Assert.Equal(2, firstAttempts);
                // Its 257 rewrites hold the gate every queue shares; the next test must not start behind them.
                await AssertQueueFileGoesAsync(pid, "full-channel");
            }
            finally
            {
                release.TrySetResult();
                q.OnClaim = _ => Task.FromResult<string?>(StimulusQueue.DiscardReceipt);
            }
        }

        [Fact]
        public async Task PerAgentChannels_FanOutIndependently()
        {
            var q = new StimulusQueue(_ => { });
            var byAgent = new System.Collections.Concurrent.ConcurrentBag<string>();
            int count = 0;
            var done = new TaskCompletionSource();
            q.OnDeliver = e => { byAgent.Add(e.Payload); if (Interlocked.Increment(ref count) == 2) done.TrySetResult(); return Task.CompletedTask; };
            string pid = NewPid();
            await q.EnqueueAsync(Env(pid, "h1", "for-A"), "agentA");
            await q.EnqueueAsync(Env(pid, "h2", "for-B"), "agentB");
            await done.Task.WaitAsync(Patience);
            Assert.Contains("for-A", byAgent);
            Assert.Contains("for-B", byAgent);
        }

        [Fact]
        public async Task ExpiredSuperseding_IsDroppedNotDelivered()
        {
            var q = new StimulusQueue(_ => { });
            var (delivered, afterDelivered) = RecordDeliveries(q);
            string pid = NewPid();
            // Already-expired TTL → the reader drops it.
            await q.EnqueueAsync(Env(pid, "screen", "stale frame", StimulusDurability.SupersedingByKey, "region1", TimeSpan.FromMilliseconds(-1)), "commander");
            await q.EnqueueAsync(Env(pid, "after", After), "commander");
            await afterDelivered.WaitAsync(Patience);
            Assert.Equal(new[] { After }, delivered);
        }

        // Each destination has one reader that takes its envelopes in order, so once this one arrives
        // everything enqueued before it has been delivered or dropped.
        private const string After = "after";

        private static (System.Collections.Concurrent.ConcurrentQueue<string> Delivered, Task AfterDelivered) RecordDeliveries(
            StimulusQueue q, string? onlySteward = null)
        {
            var delivered = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var after = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            q.OnDeliver = e =>
            {
                if (onlySteward != null && e.StewardID != onlySteward) return Task.CompletedTask;
                delivered.Enqueue(e.Payload);
                if (e.Payload == After) after.TrySetResult();
                return Task.CompletedTask;
            };
            return (delivered, after.Task);
        }

        /// <summary>The queue file is deleted once nothing in it is undelivered.</summary>
        private static async Task AssertQueueFileGoesAsync(string pid, string hook)
        {
            string file = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), $"{pid}__{hook}.queue.jsonl");
            var deadline = DateTime.UtcNow + Patience;
            while (File.Exists(file) && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.False(File.Exists(file), $"{Path.GetFileName(file)} still holds undelivered work");
        }

        [Fact]
        public async Task Replay_RedeliversUndeliveredAfterRestart()
        {
            string pid = NewPid();
            // First queue instance: delivery always fails, so the envelope stays undelivered on disk.
            var q1 = new StimulusQueue(_ => { });
            q1.OnDeliver = _ => throw new Exception("simulated delivery failure");
            await q1.EnqueueAsync(Env(pid, "hookR", "durable-payload"), "commander");
            await Task.Delay(150);

            // Second instance (a "restart"): replay must re-dispatch the undelivered envelope.
            var q2 = new StimulusQueue(_ => { });
            var redelivered = new TaskCompletionSource<string>();
            q2.OnDeliver = e =>
            {
                // Replay scans the durable global inbox, which can include unrelated envelopes
                // left by another concurrently running or previously interrupted test.
                if (e.StewardID == pid) redelivered.TrySetResult(e.Payload);
                return Task.CompletedTask;
            };
            q2.ReplayUndelivered();
            string got = await redelivered.Task.WaitAsync(Patience);
            Assert.Equal("durable-payload", got);
        }

        [Fact]
        public async Task DeliveredEnvelope_IsNotReplayed()
        {
            string pid = NewPid();
            var q1 = new StimulusQueue(_ => { });
            var done = new TaskCompletionSource();
            q1.OnDeliver = _ => { done.TrySetResult(); return Task.CompletedTask; };
            await q1.EnqueueAsync(Env(pid, "hookD", "one-shot"), "commander");
            await done.Task.WaitAsync(Patience);
            await AssertQueueFileGoesAsync(pid, "hookD"); // MarkDelivered has persisted

            var q2 = new StimulusQueue(_ => { });
            // Count only THIS test's envelopes. Replay scans the durable global inbox, which also
            // holds envelopes left by other tests in this run —
            // the same reason DurableEnvelope_IsReplayedAfterRestart above filters on StewardID.
            // Counting every delivery made this assertion fail on accumulated state rather than on
            // the behaviour under test.
            var (delivered, afterDelivered) = RecordDeliveries(q2, onlySteward: pid);
            q2.ReplayUndelivered();
            await q2.EnqueueAsync(Env(pid, "after", After), "commander");
            await afterDelivered.WaitAsync(Patience);
            Assert.Equal(new[] { After }, delivered); // already delivered, nothing to replay
        }

        [Fact]
        public async Task DeliveredEnvelopes_AreCompacted_NotAccumulated()
        {
            string pid = NewPid();
            var dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory);
            var q = new StimulusQueue(_ => { });
            int delivered = 0;
            var gate = new object();
            q.OnDeliver = _ => { lock (gate) delivered++; return Task.CompletedTask; };

            // Deliver several envelopes on the same (Steward, hook) queue file.
            for (int i = 0; i < 5; i++)
                await q.EnqueueAsync(Env(pid, "hookC", "msg" + i), "commander");

            // Wait until all are delivered.
            for (int i = 0; i < 50 && delivered < 5; i++) await Task.Delay(50);
            Assert.Equal(5, delivered);
            await Task.Delay(100); // give the first compaction attempt a chance to settle

            // The queue file must NOT retain a line per delivered envelope — compaction drops them
            // (the file is deleted once nothing undelivered remains).
            var file = Path.Combine(dir, $"{pid}__hookC.queue.jsonl");
            for (int i = 0; i < 40 && File.Exists(file); i++) await Task.Delay(50);
            long remainingLines = File.Exists(file) ? File.ReadAllLines(file).Count(l => !string.IsNullOrWhiteSpace(l)) : 0;
            Assert.Equal(0, remainingLines);
        }

        [Fact]
        public async Task LateSecondClaim_ForCompletedLiveWake_IsAlsoAcknowledged()
        {
            string pid = NewPid();
            const string hook = "inter-agent";
            const string wake = "shared-live-wake";
            var q = new StimulusQueue(_ => { });
            int claims = 0;
            var firstClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            q.OnClaim = _ =>
            {
                int n = Interlocked.Increment(ref claims);
                if (n == 1) firstClaim.TrySetResult();
                if (n == 2) secondClaim.TrySetResult();
                return Task.FromResult<string?>(wake);
            };

            await q.EnqueueAsync(Env(pid, hook, "first"), "agentA");
            await firstClaim.Task.WaitAsync(Patience);
            await Task.Delay(100); // let the first claim reach disk
            q.AcknowledgeWake(wake, succeeded: true);

            // The same live wake accepts another message just after completing. Its retained
            // outcome must reconcile this late claim too; otherwise it remains stuck until boot.
            await q.EnqueueAsync(Env(pid, hook, "second"), "agentA");
            await secondClaim.Task.WaitAsync(Patience);
            await AssertQueueFileGoesAsync(pid, hook);
        }
    }

    [Collection("DemiurgeSerial")]
    public class StimulusBusCorrelationTests
    {
        [Fact]
        public async Task ConfirmedStimulus_EventCarriesDeliveredEnvelopeId()
        {
            var log = new StewardEventLogStore(_ => { });
            var hooks = new StimulusHookStore(log);
            var queue = new StimulusQueue(_ => { });
            var store = new StewardStore(_ => { });
            var triage = new StimulusAgent((_, _) => Task.FromResult<string?>("CONFIRM: relevant"), _ => { });
            var bus = new StimulusBus(hooks, queue, triage, log, store, _ => { });
            string stewardID = "stimulus_corr_" + Guid.NewGuid().ToString("N");
            store.CreateSteward("correlation", "verify correlation", 1, 0, 0, 1, stewardID);
            var hook = hooks.Create(new StimulusHookRecord
            {
                StewardID = stewardID,
                SourceKind = "webhook",
                RecognitionCriterion = "a relevant event",
                DestinationAgentID = "commander",
            });
            var delivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            bus.DeliverToAgent = env =>
            {
                delivered.TrySetResult(env.EnvelopeID);
                return Task.FromResult<string?>(StimulusQueue.DiscardReceipt);
            };

            await bus.IngestAsync(hook, "relevant payload");
            string envelopeID = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var stimulusEvent = Assert.Single(log.ReadSince(stewardID, 0),
                e => e.Type == StewardEventTypes.Stimulus);
            Assert.False(string.IsNullOrWhiteSpace(stimulusEvent.StimulusID));
            Assert.Equal(envelopeID, stimulusEvent.StimulusID);
        }
    }

    public class StimulusAgentTests
    {
        private static StimulusAgent Agent(Func<string, string, Task<string?>> query) => new(query, _ => { });

        private static StimulusEnvelope Env(string payload) => new() { SourceKind = "email", Payload = payload };

        [Fact]
        public async Task Confirm_IsParsed()
        {
            var agent = Agent((_, _) => Task.FromResult<string?>("CONFIRM: supplier sent a quote"));
            var r = await agent.EvaluateAsync(Env("quote attached"), "a supplier price quote");
            Assert.True(r.Confirmed);
            Assert.Equal("supplier sent a quote", r.Verdict);
        }

        [Fact]
        public async Task Reject_IsParsed()
        {
            var agent = Agent((_, _) => Task.FromResult<string?>("REJECT: just a newsletter"));
            var r = await agent.EvaluateAsync(Env("50% off sale"), "a supplier price quote");
            Assert.False(r.Confirmed);
        }

        [Fact]
        public async Task EmptyCriterion_AlwaysConfirms_WithoutCallingModel()
        {
            bool called = false;
            var agent = Agent((_, _) => { called = true; return Task.FromResult<string?>("REJECT: x"); });
            var r = await agent.EvaluateAsync(Env("anything"), "");
            Assert.True(r.Confirmed);
            Assert.False(called);
        }

        [Fact]
        public async Task DiscordEmptyCriterion_RejectsWithoutCallingModel()
        {
            bool called = false;
            var agent = Agent((_, _) => { called = true; return Task.FromResult<string?>("CONFIRM: x"); });
            var env = new StimulusEnvelope { SourceKind = "discord", Payload = "anything" };

            var result = await agent.EvaluateAsync(env, "");

            Assert.False(result.Confirmed);
            Assert.False(called);
        }

        [Fact]
        public async Task Triage_AsksOnce_ForTheStewardOfTheEvent()
        {
            // Fallback routers are KliveLLM's business: the agent must not loop over models itself.
            var asked = new List<string>();
            var agent = Agent((stewardID, _) => { asked.Add(stewardID); return Task.FromResult<string?>(null); });
            var env = Env("x");
            env.StewardID = "steward-1";

            var r = await agent.EvaluateAsync(env, "some criterion");

            Assert.Equal(new[] { "steward-1" }, asked);
            Assert.True(r.Confirmed);
            Assert.False(r.Evaluated);
        }

        [Fact]
        public async Task ModelFails_FailsOpen()
        {
            var agent = Agent((_, _) => throw new Exception("down"));
            var r = await agent.EvaluateAsync(Env("x"), "criterion");
            Assert.True(r.Confirmed); // over-deliver rather than drop a real event
        }
    }

    [Collection("DemiurgeSerial")]
    public class StimulusAdapterManagerTests
    {
        private static (StimulusAdapterManager mgr, StimulusHookStore hooks, string pid) NewManager(
            bool withMailSource = false, bool withDiscordSource = false)
        {
            var log = new StewardEventLogStore(_ => { });
            var hooks = new StimulusHookStore(log);
            var queue = new StimulusQueue(_ => { });
            var store = new StewardStore(_ => { });
            var triage = new StimulusAgent((_, _) => Task.FromResult<string?>("CONFIRM: x"), _ => { });
            var bus = new StimulusBus(hooks, queue, triage, log, store, _ => { });
            var mgr = new StimulusAdapterManager(bus, hooks, _ => { });
            if (withMailSource) mgr.MailSource = _ => new ActionDisposable(() => { });
            if (withDiscordSource) mgr.DiscordSource = _ => new ActionDisposable(() => { });
            return (mgr, hooks, "test_" + Guid.NewGuid().ToString("N"));
        }

        [Fact]
        public void FileWatch_MissingPath_ArmsAsError()
        {
            var (mgr, hooks, pid) = NewManager();
            var h = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "file-watch", SourceSpecJson = "{\"path\":\"C:/nope_" + Guid.NewGuid().ToString("N") + "\"}" });
            mgr.ArmAll();
            Assert.Equal(HookArmState.Error, mgr.GetArmInfo(h.HookID)!.State);
            mgr.Dispose();
        }

        [Fact]
        public void ProcessExit_NoSpec_ArmsAsError()
        {
            var (mgr, hooks, pid) = NewManager();
            var h = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "process-exit", SourceSpecJson = "{}" });
            mgr.ArmAll();
            Assert.Equal(HookArmState.Error, mgr.GetArmInfo(h.HookID)!.State);
            mgr.Dispose();
        }

        [Fact]
        public void Webhook_ArmsAsPassive()
        {
            var (mgr, hooks, pid) = NewManager();
            var h = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "webhook" });
            mgr.ArmAll();
            Assert.Equal(HookArmState.Passive, mgr.GetArmInfo(h.HookID)!.State);
            mgr.Dispose();
        }

        [Theory]
        [InlineData("timer")]
        [InlineData("process-exit")]
        public async Task WatchingForChanges_IsCountedAsThat_NotAsTheRequestThatSwitchedItOn(string kind)
        {
            using var watched = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 3 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            string marker = "criterion-" + Guid.NewGuid().ToString("N");
            var ranAs = new TaskCompletionSource<WorkTag?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var log = new StewardEventLogStore(_ => { });
            // A timer is not triaged: its delivery is written to the event log instead.
            log.EventAppended += e => { if (kind == "timer" && e.Text.Contains(marker)) ranAs.TrySetResult(WorkMeter.Current); };
            var hooks = new StimulusHookStore(log);
            var stewards = new StewardStore(_ => { });
            var triage = new StimulusAgent((_, prompt) => { if (prompt.Contains(marker)) ranAs.TrySetResult(WorkMeter.Current); return Task.FromResult<string?>("IGNORE: x"); }, _ => { });
            var mgr = new StimulusAdapterManager(new StimulusBus(hooks, new StimulusQueue(_ => { }), triage, log, stewards, _ => { }), hooks, _ => { });
            var hook = hooks.Create(new StimulusHookRecord
            {
                StewardID = stewards.CreateSteward("watching", "test", 100, 100, 10, 5).StewardID, SourceKind = kind, RecognitionCriterion = marker,
                SourceSpecJson = kind == "timer" ? $"{{\"intervalSeconds\":60,\"firstRunUtc\":\"{DateTime.UtcNow.AddSeconds(1):O}\"}}" : $"{{\"pid\":{watched.Id},\"pollSeconds\":2}}",
            });
            try
            {
                await WorkMeter.RunAsync(WorkMeter.TagFor("Demiurge", "POST /demiurge/hooks/create"), () => { mgr.ArmAll(); return Task.CompletedTask; });
                Assert.Equal("Watching for changes", (await ranAs.Task.WaitAsync(TimeSpan.FromSeconds(30)))?.Activity);
            }
            finally { mgr.Dispose(); hooks.Delete(hook.StewardID, hook.HookID); }
        }

        [Fact]
        public async Task AScriptThatWatches_IsCountedAsThat()
        {
            var ranAs = new TaskCompletionSource<WorkTag?>(TaskCreationOptions.RunContinuationsAsynchronously);
            StimulusScriptAdapter? script = null;
            await WorkMeter.RunAsync(WorkMeter.TagFor("Demiurge", "POST /demiurge/hooks/create"), () =>
            {
                script = new StimulusScriptAdapter(new StimulusHookRecord { HookID = "h" }, "await Emit(\"x\");", 60, _ => { ranAs.TrySetResult(WorkMeter.Current); return Task.CompletedTask; }, _ => { });
                return Task.CompletedTask;
            });
            try { Assert.Equal("Watching for changes", (await ranAs.Task.WaitAsync(TimeSpan.FromSeconds(60)))?.Activity); }
            finally { script!.Dispose(); }
        }

        [Fact]
        public void Timer_ArmsAsArmed()
        {
            var (mgr, hooks, pid) = NewManager();
            var h = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "timer", SourceSpecJson = "{\"intervalSeconds\":3600}" });
            mgr.ArmAll();
            Assert.Equal(HookArmState.Armed, mgr.GetArmInfo(h.HookID)!.State);
            mgr.Dispose();
        }

        [Fact]
        public void Email_ArmsAsErrorWithoutSource_ArmedWithSource()
        {
            var (mgr, hooks, pid) = NewManager(withMailSource: false);
            var h = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "email" });
            mgr.ArmAll();
            Assert.Equal(HookArmState.Error, mgr.GetArmInfo(h.HookID)!.State);
            mgr.Dispose();

            var (mgr2, hooks2, pid2) = NewManager(withMailSource: true);
            var h2 = hooks2.Create(new StimulusHookRecord { StewardID = pid2, SourceKind = "email" });
            mgr2.ArmAll();
            Assert.Equal(HookArmState.Armed, mgr2.GetArmInfo(h2.HookID)!.State);
            mgr2.Dispose();
        }

        [Fact]
        public void DisabledHook_IsNotArmed()
        {
            var (mgr, hooks, pid) = NewManager();
            var h = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "timer", Enabled = false, SourceSpecJson = "{\"intervalSeconds\":3600}" });
            mgr.ArmAll();
            Assert.Null(mgr.GetArmInfo(h.HookID));
            mgr.Dispose();
        }

        [Fact]
        public async Task DiscordContentFilter_ReachesTriageInsteadOfAdapterPrefilter()
        {
            var log = new StewardEventLogStore(_ => { });
            var hooks = new StimulusHookStore(log);
            var queue = new StimulusQueue(_ => { });
            var stewards = new StewardStore(_ => { });
            var steward = stewards.CreateSteward("discord", "test", 100, 100, 10, 5);
            string uniqueFilter = "urgent-" + Guid.NewGuid().ToString("N");
            int matchingTriageCalls = 0;
            string? promptSeen = null;
            var triage = new StimulusAgent((_, prompt) =>
            {
                if (prompt.Contains(uniqueFilter, StringComparison.Ordinal))
                {
                    matchingTriageCalls++;
                    promptSeen = prompt;
                }
                return Task.FromResult<string?>("REJECT: literal absent");
            }, _ => { });
            var bus = new StimulusBus(hooks, queue, triage, log, stewards, _ => { });
            var manager = new StimulusAdapterManager(bus, hooks, _ => { });
            Func<InboundDiscordStimulus, Task>? inbound = null;
            manager.DiscordSource = handler =>
            {
                inbound = handler;
                return new ActionDisposable(() => { });
            };
            hooks.Create(new StimulusHookRecord
            {
                StewardID = steward.StewardID,
                SourceKind = "discord",
                SourceSpecJson = "{\"contains\":\"" + uniqueFilter + "\"}",
                RecognitionCriterion = ""
            });
            manager.ArmAll();

            var handler = Assert.IsType<Func<InboundDiscordStimulus, Task>>(inbound);
            await handler(new InboundDiscordStimulus
            {
                ChannelId = "general", AuthorId = "u1", AuthorName = "person", Content = "routine update"
            });

            Assert.Equal(1, matchingTriageCalls);
            Assert.Contains(uniqueFilter, promptSeen);
            manager.Dispose();
        }
    }

    public class StimulusHookStoreTests
    {
        [Fact]
        public void CRUD_RoundTripsAndLogsChanges()
        {
            var log = new StewardEventLogStore(_ => { });
            var store = new StimulusHookStore(log);
            string pid = "test_" + Guid.NewGuid().ToString("N");

            var hook = store.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "timer", RecognitionCriterion = "always" });
            Assert.NotEmpty(hook.HookID);
            Assert.Single(store.List(pid));
            Assert.True(store.Delete(pid, hook.HookID));
            Assert.Empty(store.List(pid));
            // Each mutation logged a HookChanged event.
            Assert.Equal(2, log.ReadSince(pid, 0).Count(e => e.Type == StewardEventTypes.HookChanged));
        }

        [Fact]
        public void MalformedTimerFirstRun_IsRejectedBeforeAnyRecordOrEventIsCreated()
        {
            var log = new StewardEventLogStore(_ => { });
            var store = new StimulusHookStore(log);
            string pid = "test_" + Guid.NewGuid().ToString("N");

            var error = Assert.Throws<InvalidOperationException>(() => store.Create(new StimulusHookRecord
            {
                StewardID = pid,
                SourceKind = "timer",
                SourceSpecJson = "{\"intervalSeconds\":60,\"firstRunUtc\":\"not-a-date\"}"
            }));

            Assert.Contains("firstRunUtc", error.Message);
            Assert.Empty(store.List(pid));
            Assert.Empty(log.ReadSince(pid, 0).Where(e => e.Type == StewardEventTypes.HookChanged));
        }
    }
}
