using System.Runtime.Versioning;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.AuditFixes.P008_Demiurge
{
    /// <summary>Stimulus adapter fixes: re-arming, timer catch-up/long waits, burst limiting, spec parsing.</summary>
    [Collection("DemiurgeSerial")]
    public class StimulusAdapterAuditTests
    {
        private static (StimulusAdapterManager mgr, StimulusHookStore hooks, string stewardID, List<StimulusEnvelope> delivered, Func<int> triageCalls)
            NewManager(string marker = "")
        {
            var log = new StewardEventLogStore(_ => { });
            var hooks = new StimulusHookStore(log);
            var queue = new StimulusQueue(_ => { });
            var store = new StewardStore(_ => { });
            var steward = store.CreateSteward("p008-audit", "test", 100, 100, 10, 5);
            int calls = 0;
            // Hooks of other tests share the on-disk store and see the same events, so only prompts
            // for this test's criterion (the marker) count.
            var triage = new StimulusAgent((_, prompt, _) =>
            {
                if (marker.Length > 0 && prompt.Contains(marker, StringComparison.Ordinal)) Interlocked.Increment(ref calls);
                return Task.FromResult<string?>("CONFIRM: yes");
            }, _ => ((IReadOnlyList<string>)new[] { "free" }, (IReadOnlyList<string>)Array.Empty<string>()), _ => { });
            var bus = new StimulusBus(hooks, queue, triage, log, store, _ => { });
            var delivered = new List<StimulusEnvelope>();
            bus.DeliverToAgent = env =>
            {
                if (env.StewardID == steward.StewardID) lock (delivered) delivered.Add(env);
                return Task.FromResult<string?>("wake-" + env.EnvelopeID);
            };
            var mgr = new StimulusAdapterManager(bus, hooks, _ => { });
            return (mgr, hooks, steward.StewardID, delivered, () => Volatile.Read(ref calls));
        }

        private static int Count(List<StimulusEnvelope> delivered) { lock (delivered) return delivered.Count; }

        [Fact]
        public void ErrorHook_IsReArmedOnceItsSourceComesUp()
        {
            var (mgr, hooks, sid, _, _) = NewManager();
            try
            {
                var h = hooks.Create(new StimulusHookRecord { StewardID = sid, SourceKind = "email" });
                mgr.ArmAll();
                Assert.Equal(HookArmState.Error, mgr.GetArmInfo(h.HookID)!.State);

                mgr.MailSource = _ => new ActionDisposable(() => { });
                mgr.ArmAll();
                Assert.Equal(HookArmState.Armed, mgr.GetArmInfo(h.HookID)!.State);
                hooks.Delete(sid, h.HookID);
            }
            finally { mgr.Dispose(); }
        }

        [Fact]
        public void DuplicateHookIDs_DoNotStopOtherHooksArming()
        {
            var (mgr, hooks, sid, _, _) = NewManager();
            try
            {
                string dup = "dup-" + Guid.NewGuid().ToString("N");
                hooks.Create(new StimulusHookRecord { HookID = dup, StewardID = sid, SourceKind = "webhook" });
                hooks.Create(new StimulusHookRecord { HookID = dup, StewardID = sid, SourceKind = "webhook" });
                var other = hooks.Create(new StimulusHookRecord { StewardID = sid, SourceKind = "webhook" });
                mgr.ArmAll();
                Assert.Equal(HookArmState.Passive, mgr.GetArmInfo(other.HookID)!.State);
                Assert.Equal(HookArmState.Passive, mgr.GetArmInfo(dup)!.State);
                hooks.Delete(sid, dup);
                hooks.Delete(sid, other.HookID);
            }
            finally { mgr.Dispose(); }
        }

        [Fact]
        public void TimerCatchUp_SkipsAnOccurrenceAlreadyDelivered()
        {
            var anchor = new DateTime(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);
            var day = TimeSpan.FromDays(1);
            var now = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
            var latest = new DateTime(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc);
            var created = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc);

            Assert.Null(StimulusAdapterManager.TimerCatchUpOccurrence(anchor, day, now, latest, created));
            Assert.Equal(latest, StimulusAdapterManager.TimerCatchUpOccurrence(anchor, day, now, latest - day, created));
            // No record: the occurrence may have been missed, so it is caught up...
            Assert.Equal(latest, StimulusAdapterManager.TimerCatchUpOccurrence(anchor, day, now, null, created));
            // ...unless the hook did not exist yet when it was due.
            Assert.Null(StimulusAdapterManager.TimerCatchUpOccurrence(anchor, day, now, null, now.AddHours(-1)));
            // Before the anchor there is nothing to catch up.
            Assert.Null(StimulusAdapterManager.TimerCatchUpOccurrence(anchor, day, anchor.AddMinutes(-1), null, created));
        }

        [Fact]
        public async Task TimerWait_BeyondTaskDelayLimit_WaitsInsteadOfThrowing()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var due = DateTime.UtcNow.AddDays(120);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StimulusAdapterManager.DelayUntilAsync(due, cts.Token));
        }

        [Fact]
        public void TimerLedger_SurvivesReloadAndKeepsAnUnreadableFile()
        {
            string dir = Path.Combine(Path.GetTempPath(), "p008-ledger-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "ledger.json");
                var at = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc);
                new TimerFireLedger(path, _ => { }).Record("h1", at);
                Assert.Equal(at, new TimerFireLedger(path, _ => { }).Get("h1"));

                File.WriteAllText(path, "{ not json");
                var fresh = new TimerFireLedger(path, _ => { });
                Assert.Null(fresh.Get("h1"));
                Assert.Contains(Directory.EnumerateFiles(dir, "ledger.json.*.bak"), f => File.ReadAllText(f) == "{ not json");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public async Task Coalescer_TurnsABurstIntoTwoBatches()
        {
            var batches = new List<CoalescedBatch>();
            using var c = new HookEventCoalescer(TimeSpan.Zero, TimeSpan.FromMilliseconds(300), maxPerHour: 100, maxItems: 5,
                flush: b => { lock (batches) batches.Add(b); return Task.CompletedTask; }, _ => { }, CancellationToken.None);

            await c.AddAsync("first");
            for (int i = 0; i < 200; i++) await c.AddAsync("event " + (i % 50));
            lock (batches) Assert.Single(batches);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline) { lock (batches) if (batches.Count >= 2) break; await Task.Delay(50); }
            await Task.Delay(500);
            lock (batches)
            {
                Assert.Equal(2, batches.Count);
                Assert.Equal(1, batches[0].Total);
                Assert.Equal(200, batches[1].Total);
                Assert.Equal(5, batches[1].Items.Count);
            }
        }

        [Fact]
        public async Task MailFlood_ToOneHook_WakesOnceThenWaits()
        {
            string box = "flood-" + Guid.NewGuid().ToString("N");
            string criterion = "mail-criterion-" + Guid.NewGuid().ToString("N");
            var (mgr, hooks, sid, delivered, triageCalls) = NewManager(criterion);
            Func<InboundMailStimulus, Task>? handler = null;
            mgr.MailSource = h => { handler = h; return new ActionDisposable(() => { }); };
            StimulusHookRecord? hook = null;
            try
            {
                hook = hooks.Create(new StimulusHookRecord { StewardID = sid, SourceKind = "email", SourceSpecJson = "{\"mailbox\":\"" + box + "\"}", RecognitionCriterion = criterion });
                mgr.ArmAll();
                Assert.NotNull(handler);

                for (int i = 0; i < 100; i++)
                    await handler!(new InboundMailStimulus { To = box + "@klive.dev", From = $"spam{i}@x.com", Subject = "s" });
                await Task.Delay(1000);
                Assert.Equal(1, Count(delivered));
                Assert.Equal(1, triageCalls());
            }
            finally { mgr.Dispose(); if (hook != null) hooks.Delete(sid, hook.HookID); }
        }

        [Fact]
        public async Task DiscordBotMessages_NeverReachTriage()
        {
            string channel = "chan-" + Guid.NewGuid().ToString("N");
            string criterion = "discord-criterion-" + Guid.NewGuid().ToString("N");
            var (mgr, hooks, sid, _, triageCalls) = NewManager(criterion);
            Func<InboundDiscordStimulus, Task>? handler = null;
            mgr.DiscordSource = h => { handler = h; return new ActionDisposable(() => { }); };
            StimulusHookRecord? hook = null;
            try
            {
                hook = hooks.Create(new StimulusHookRecord { StewardID = sid, SourceKind = "discord", SourceSpecJson = "{\"channelId\":\"" + channel + "\"}", RecognitionCriterion = criterion });
                mgr.ArmAll();
                await handler!(new InboundDiscordStimulus { ChannelId = channel, AuthorId = "bot", AuthorName = "KliveBot", Content = "progress", IsBot = true });
                Assert.Equal(0, triageCalls());
                await handler!(new InboundDiscordStimulus { ChannelId = channel, AuthorId = "u1", AuthorName = "person", Content = "progress" });
                Assert.Equal(1, triageCalls());
            }
            finally { mgr.Dispose(); if (hook != null) hooks.Delete(sid, hook.HookID); }
        }

        [Theory]
        [InlineData("node_modules/lodash/index.js", true)]
        [InlineData("src/.git/HEAD", true)]
        [InlineData(".klive/state.json", true)]
        [InlineData("src/app.ts", false)]
        [InlineData("docs/node_modules.md", false)]
        public void FileWatch_IgnoresChurnFolders(string relative, bool noisy)
            => Assert.Equal(noisy, StimulusAdapterManager.IsNoisyWorkspacePath(relative));

        [SupportedOSPlatform("windows")]
        [Theory]
        [InlineData("{\"intervalSeconds\":\"5%\"}", false)]
        [InlineData("{\"threshold\":\"lots\"}", false)]
        [InlineData("not json", false)]
        [InlineData("{\"intervalSeconds\":\"10\",\"threshold\":0.1}", true)]
        [InlineData("", true)]
        public void ScreenDiffSpec_BadValuesAreReportedNotThrown(string spec, bool ok)
        {
            Assert.Equal(ok, ScreenDiffAdapter.TryParseSpec(spec, out var settings, out var error));
            if (ok) Assert.True(settings.IntervalSeconds >= 2 && settings.CooldownSeconds >= 10);
            else Assert.False(string.IsNullOrEmpty(error));
        }
    }
}
