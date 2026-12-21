using System.Runtime.Versioning;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.AuditFixes.P008_Demiurge
{
    /// <summary>Stimulus adapter fixes: re-arming, timer catch-up/long waits, burst limiting, spec parsing.</summary>
    [Collection("DemiurgeSerial")]
    public class StimulusAdapterAuditTests
    {
        private static (StimulusAdapterManager mgr, StimulusHookStore hooks, string stewardID, List<StimulusEnvelope> delivered, Func<int> triageCalls)
            NewManager(string marker = "", string? confirmOnlyIfEventContains = null)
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
                // Judge only the event text that triage is really shown, as a model would.
                string shown = prompt[prompt.IndexOf("<raw_event>", StringComparison.Ordinal)..];
                bool confirm = confirmOnlyIfEventContains == null || shown.Contains(confirmOnlyIfEventContains, StringComparison.Ordinal);
                return Task.FromResult<string?>(confirm ? "CONFIRM: yes" : "REJECT: no match");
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

        [Theory]
        [InlineData("yyyy-MM-ddTHH:mm:ssZ")]
        [InlineData("yyyy-MM-ddTHH:mm:ss+00:00")]
        public void TimerHook_WithAFarOffIsoFirstRun_Arms(string format)
        {
            var (mgr, _, sid, _, _) = NewManager();
            string ledger = Path.Combine(Path.GetTempPath(), "p008-ledger-" + Guid.NewGuid().ToString("N") + ".json");
            mgr.TimerLedgerPath = ledger;
            var due = DateTime.UtcNow.Date.AddDays(120).AddHours(9);
            string firstRun = due.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
            var good = new StimulusHookRecord { HookID = Guid.NewGuid().ToString("N"), StewardID = sid, SourceKind = "timer", SourceSpecJson = "{\"intervalSeconds\":3600,\"firstRunUtc\":\"" + firstRun + "\"}" };
            var bad = new StimulusHookRecord { HookID = Guid.NewGuid().ToString("N"), StewardID = sid, SourceKind = "timer", SourceSpecJson = "{\"firstRunUtc\":\"next tuesday\"}" };
            // Written straight to the store's folder, so this covers arming whatever the store's own validation accepts.
            string file = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), "Hooks", sid + ".hooks.json");
            try
            {
                File.WriteAllText(file, JsonConvert.SerializeObject(new[] { good, bad }));
                mgr.ArmAll();
                var info = mgr.GetArmInfo(good.HookID)!;
                Assert.Equal(HookArmState.Armed, info.State);
                Assert.Contains($"anchored at {due:O}", info.Detail);
                Assert.Equal(HookArmState.Error, mgr.GetArmInfo(bad.HookID)!.State);
            }
            finally
            {
                mgr.Dispose();
                try { File.Delete(file); } catch { }
                try { File.Delete(ledger); } catch { }
            }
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

        private static async Task WaitUntil(Func<bool> done, int seconds = 20)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (!done() && DateTime.UtcNow < deadline) await Task.Delay(25);
        }

        [Fact]
        public async Task Coalescer_CarriesWhatDoesNotFitIntoTheNextBatches()
        {
            var batches = new List<CoalescedBatch>();
            using var c = new HookEventCoalescer(TimeSpan.Zero, TimeSpan.FromMilliseconds(100), maxPerHour: 100, maxItems: 20, maxBacklog: 100,
                fits: b => b.Items.Sum(i => i.Length) <= 40, flush: b => { lock (batches) batches.Add(b); return Task.CompletedTask; }, _ => { }, CancellationToken.None);

            await c.AddAsync("first");
            for (int i = 0; i < 200; i++) await c.AddAsync("event " + (i % 50).ToString("00"));

            await WaitUntil(() => { lock (batches) return batches.Sum(b => b.Total) >= 201; });
            lock (batches)
            {
                Assert.Equal(new[] { "first" }, batches[0].Items);
                Assert.Equal(201, batches.Sum(b => b.Total));
                Assert.All(batches, b => Assert.True(b.Omitted == 0 && b.Items.Count <= 5));
                Assert.Equal(Enumerable.Range(0, 50).Select(i => "event " + i.ToString("00")),
                    batches.Skip(1).SelectMany(b => b.Items).Distinct());
            }
        }

        [Fact]
        public async Task Coalescer_HoldsToTheHourlyCapWhileCarryingABacklog()
        {
            int flushes = 0;
            using var c = new HookEventCoalescer(TimeSpan.Zero, TimeSpan.Zero, maxPerHour: 3, maxItems: 2, maxBacklog: 100,
                fits: _ => true, flush: _ => { Interlocked.Increment(ref flushes); return Task.CompletedTask; }, _ => { }, CancellationToken.None);
            for (int i = 0; i < 50; i++) await c.AddAsync("event " + i);
            await Task.Delay(500);
            Assert.Equal(3, Volatile.Read(ref flushes));
        }

        [Fact]
        public async Task Coalescer_PastItsBacklogLimit_ReportsHowManyWereLeftOut()
        {
            var batches = new List<CoalescedBatch>();
            using var c = new HookEventCoalescer(TimeSpan.FromMilliseconds(500), TimeSpan.Zero, maxPerHour: 100, maxItems: 5, maxBacklog: 10,
                fits: _ => true, flush: b => { lock (batches) batches.Add(b); return Task.CompletedTask; }, _ => { }, CancellationToken.None);
            for (int i = 0; i < 30; i++) await c.AddAsync("event " + i);
            await WaitUntil(() => { lock (batches) return batches.Count >= 2; });
            lock (batches)
            {
                Assert.Equal(new[] { 20, 0 }, batches.Select(b => b.Omitted));
                Assert.Equal(30, batches.Sum(b => b.Total));
            }
        }

        [Fact]
        public void IncompleteBatches_SaySoBeforeAnythingElse()
        {
            var batch = new CoalescedBatch(new[] { "a", "b" }, 9, 7);
            foreach (var payload in new[] { StimulusAdapterManager.FileWatchPayload("/project", batch), StimulusAdapterManager.MailPayload(batch), StimulusAdapterManager.DiscordPayload(batch) })
            {
                Assert.StartsWith("INCOMPLETE LIST: 7 more ", payload);
                Assert.Contains("confirm if it could apply", payload);
            }
            var complete = new CoalescedBatch(new[] { "a", "b" }, 2, 0);
            Assert.DoesNotContain("INCOMPLETE", StimulusAdapterManager.FileWatchPayload("/project", complete));
        }

        [Fact]
        public async Task DiscordBurst_AMatchLateInTheBurstIsStillConfirmed()
        {
            string channel = "chan-" + Guid.NewGuid().ToString("N");
            const string wanted = "the supplier has shipped the order";
            var (mgr, hooks, sid, delivered, _) = NewManager(confirmOnlyIfEventContains: wanted);
            Func<InboundDiscordStimulus, Task>? handler = null;
            mgr.DiscordSource = h => { handler = h; return new ActionDisposable(() => { }); };
            mgr.BatchGapOverride = TimeSpan.FromMilliseconds(20);
            StimulusHookRecord? hook = null;
            try
            {
                hook = hooks.Create(new StimulusHookRecord { StewardID = sid, SourceKind = "discord", SourceSpecJson = "{\"channelId\":\"" + channel + "\"}", RecognitionCriterion = "news about the supplier order" });
                mgr.ArmAll();
                for (int i = 0; i < 40; i++)
                    await handler!(new InboundDiscordStimulus { ChannelId = channel, AuthorId = "u" + i, AuthorName = "person", Content = i == 35 ? wanted : i + new string('x', 1500) });
                await WaitUntil(() => Count(delivered) > 0);
                lock (delivered)
                {
                    Assert.Contains(wanted, Assert.Single(delivered).Payload);
                    Assert.True(delivered[0].Payload.Length <= StimulusAdapterManager.MaxBatchPayloadChars);
                }
            }
            finally { mgr.Dispose(); if (hook != null) hooks.Delete(sid, hook.HookID); }
        }

        [Fact]
        public async Task MailBurst_AMatchLateInTheBurstIsStillConfirmed()
        {
            string box = "burst-" + Guid.NewGuid().ToString("N");
            const string wanted = "orders@supplier.example";
            var (mgr, hooks, sid, delivered, _) = NewManager(confirmOnlyIfEventContains: wanted);
            Func<InboundMailStimulus, Task>? handler = null;
            mgr.MailSource = h => { handler = h; return new ActionDisposable(() => { }); };
            mgr.BatchGapOverride = TimeSpan.FromMilliseconds(20);
            StimulusHookRecord? hook = null;
            try
            {
                hook = hooks.Create(new StimulusHookRecord { StewardID = sid, SourceKind = "email", SourceSpecJson = "{\"mailbox\":\"" + box + "\"}", RecognitionCriterion = "mail from the supplier" });
                mgr.ArmAll();
                for (int i = 0; i < 80; i++)
                    await handler!(new InboundMailStimulus { To = box + "@klive.dev", From = i == 70 ? wanted : $"\"{new string('n', 150)}\" <spam{i}@x.com>" });
                await WaitUntil(() => Count(delivered) > 0);
                lock (delivered) Assert.Contains(wanted, Assert.Single(delivered).Payload);
            }
            finally { mgr.Dispose(); if (hook != null) hooks.Delete(sid, hook.HookID); }
        }

        [Fact]
        public async Task FileBurst_AMatchLateInTheBurstIsStillConfirmed()
        {
            const string wanted = "/project/outputs/report.md";
            var (mgr, hooks, sid, delivered, _) = NewManager(confirmOnlyIfEventContains: wanted);
            mgr.BatchGapOverride = TimeSpan.FromMilliseconds(20);
            string root = StewardWorkspaceLocator.HostRoot(sid);
            Directory.CreateDirectory(Path.Combine(root, "outputs"));
            Directory.CreateDirectory(Path.Combine(root, "src"));
            StimulusHookRecord? hook = null;
            try
            {
                hook = hooks.Create(new StimulusHookRecord { StewardID = sid, SourceKind = "file-watch", SourceSpecJson = "{\"path\":\"/project\"}", RecognitionCriterion = "outputs/report.md was created" });
                mgr.ArmAll();
                Assert.Equal(HookArmState.Armed, mgr.GetArmInfo(hook.HookID)!.State);
                for (int i = 0; i < 100; i++) File.WriteAllText(Path.Combine(root, "src", $"generated-source-file-{i:000}.ts"), "x");
                File.WriteAllText(Path.Combine(root, "outputs", "report.md"), "done");
                await WaitUntil(() => Count(delivered) > 0);
                lock (delivered) Assert.Contains(wanted, delivered[0].Payload);
            }
            finally
            {
                mgr.Dispose();
                if (hook != null) hooks.Delete(sid, hook.HookID);
                try { Directory.Delete(root, true); } catch { }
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
