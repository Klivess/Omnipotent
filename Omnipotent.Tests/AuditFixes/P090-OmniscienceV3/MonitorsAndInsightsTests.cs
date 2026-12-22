using System.Text.Json;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Ml.Encoders;
using Omnipotent.Services.OmniscienceV3.Modules.Monitors;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P090OmniscienceV3
{
    /// <summary>Findings about people that were told twice, never, or in a burst. Synthetic data only.</summary>
    public class MonitorsAndInsightsTests
    {
        private const string Self = SignalsHarness.Self, Ana = SignalsHarness.Ana, Ben = SignalsHarness.Ben, Cyd = SignalsHarness.Cyd;
        private const string General = SignalsHarness.General, Other = SignalsHarness.Other, DmBen = SignalsHarness.DmBen;
        private const long Day = 86_400_000L;

        private static async Task RunAsync(SignalsHarness h, int minutes = 0)
        {
            if (minutes > 0) h.Clock.Advance(TimeSpan.FromMinutes(minutes));
            await h.Driver.RunUntilIdleAsync(3_000);
            h.Driver.AssertNoFailures();
        }

        private static string Trigger(MonitorEventDto e) => e.Data.GetProperty("trigger").GetString()!;

        // ── I0253 ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ACrisisMessage_IsRaisedOnce_AndANewOneIsRaisedAgain()
        {
            await using var h = await SignalsHarness.StartAsync(insights: true);
            await h.Driver.RunUntilIdleAsync(5_000);
            await h.Runtime.Stores.Operator.WriteAsync((c, tx) => c.Exec(tx, "INSERT INTO person_settings(person_id, tier, updated_at_ms) VALUES('p-ben','tracked',$t)", ("$t", h.Clock.NowMs)));
            async Task<string> CrisisAsync()
            {
                string id = await h.PostAsync(DmBen, Ben, "(a message the ensemble read as crisis)");
                await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
                {
                    c.Exec(tx, "INSERT OR IGNORE INTO classify_labelsets(labelset, state, encoder, heads_json, fusion_json, created_at_ms) VALUES(9,'active','test',$h,$f,$n)",
                        ("$h", """{"single":{},"context":{}}"""), ("$f", """{"tasks":{},"llmReliability":{}}"""), ("$n", h.Clock.NowMs));
                    c.Exec(tx, "INSERT INTO classify_message(message_id, labelset, item_version, text_hash, codes, gate, as_of_ms, source_seq) VALUES($m,9,1,$m,'distress=crisis:90',NULL,$n,1)",
                        ("$m", id), ("$n", h.Clock.NowMs));
                });
                return id;
            }
            async Task RebuildAsync()
            {
                await h.Insights!.RefreshAsync(CancellationToken.None);
                await h.Driver.RunUntilIdleAsync(5_000);
                h.Driver.AssertNoFailures();
            }
            List<string> Cited() => h.Insights!.Wellbeing(null, 50).Suggestions.Where(s => s.Kind == "crisis").OrderBy(s => s.CreatedAtMs)
                .Select(s => string.Join(",", s.Data.GetProperty("messageIds").EnumerateArray().Select(m => m.GetString()))).ToList();

            string first = await CrisisAsync();
            await RebuildAsync();
            Assert.Equal(new[] { first }, Cited());
            // Klives dealt with it. The next night still sees the message: it is not raised as new again.
            var raised = h.Insights!.Wellbeing(null, 50).Suggestions.Single(s => s.Kind == "crisis");
            Assert.True(await h.Insights.SetWellbeingStateAsync(raised.SuggestionId, "done", "tester", CancellationToken.None));
            h.Clock.Advance(TimeSpan.FromHours(24));
            await RebuildAsync();
            Assert.Equal(new[] { first }, Cited());
            Assert.Single(h.Signals.Notices(null, "wellbeing", null, null, 50).Items);

            // Another one is, even later the same day, naming only itself.
            string second = await CrisisAsync();
            await RebuildAsync();
            h.Clock.Advance(TimeSpan.FromHours(1));
            string third = await CrisisAsync();
            await RebuildAsync();
            Assert.Equal(new[] { first, second, third }, Cited());
            Assert.Equal(3, h.Signals.Notices(null, "wellbeing", null, null, 50).Items.Count(n => n.Severity == "urgent"));
        }

        // ── I0256, I0255 ─────────────────────────────────────────────────────────

        [Fact]
        public async Task AWatch_FollowsAPersonWhoWasMergedIntoAnother()
        {
            await using var h = await SignalsHarness.StartAsync(monitors: true);
            await RunAsync(h);
            // One watch names only the person who is merged away, the other both halves of what turns out to be one person.
            var ana = await h.Monitors!.SavePersonRuleAsync(null, null, new[] { "p-ana" }, null, new[] { "discord:g2" }, "tester", default);
            var both = await h.Monitors.SavePersonRuleAsync(null, null, new[] { "p-ana", "p-cyd" }, null, new[] { "discord:g2" }, "tester", default);
            await h.Runtime.Stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE person_canonical SET canonical_id='p-cyd' WHERE person_id='p-ana'");
                ChangeLog.Append(c, tx, h.Clock.NowMs, ChangeKinds.PersonMerge, "p-ana", "p-cyd", null, SourceKinds.Operator);
            });
            await h.PostAsync(Other, Ana, "from the account that was Ana's");
            await RunAsync(h, minutes: 1);
            foreach (var rule in new[] { ana, both })
                Assert.Equal("p-cyd", Assert.Single(h.Monitors.Events("person_activity", rule.WatchId).Items).PersonId);
        }

        [Fact]
        public async Task AWatchThatCannotBeSaved_IsRefusedWithTheReason_AndNotTriedAgain()
        {
            await using var h = await SignalsHarness.StartAsync(monitors: true);
            async Task RefusedAsync(string server, object parameters)
            {
                string runId = await h.Runtime.Tactics.StartAsync(PersonActivityWatchTactic.Key,
                    new TacticInput(new[] { Selection.Of(SelectionKind.Person, new[] { "p-ana" }), Selection.Of(SelectionKind.Guild, new[] { server }) }, JsonSerializer.SerializeToElement(parameters)), "tester");
                await RunAsync(h);
                var run = h.Runtime.Tactics.Get(runId)!;
                Assert.Equal(TacticRunStates.Failed, run.State);
                Assert.DoesNotContain("Exception", run.Error);
            }
            await RefusedAsync("discord:nowhere", new { });
            await RefusedAsync("discord:g2", new { watchId = "no-such-watch" });
            Assert.Empty(h.Monitors!.Rules().Rules);
        }

        // ── I0258 ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task APhraseWatch_CountsItsFourWeeks_WhateverOrderTheMessagesWereStoredIn()
        {
            await using var h = await SignalsHarness.StartAsync(monitors: true);
            long now = h.Clock.NowMs;
            for (int i = 0; i < 30; i++) await h.PostAsync(General, Ben, $"gg {i}", source: SourceKinds.Import, sentAt: now - 200 * Day + i);
            string today = await h.PostAsync(General, Ana, "gg", sentAt: now - 60_000);
            // Older days that arrive after it: one inside the four weeks, one long before them.
            await h.PostAsync(General, Ben, "gg wp", source: SourceKinds.Backfill, sentAt: now - 5 * Day);
            await h.PostAsync(General, Ben, "gg ez", source: SourceKinds.Backfill, sentAt: now - 100 * Day);
            var rule = await h.Monitors!.SaveTopicRuleAsync(null, null, null, "gg", Array.Empty<string>(), Array.Empty<string>(), null, null, "tester", default);
            var status = h.Monitors.TopicStatus(rule.WatchId);
            Assert.Equal((1, 1), (status.Last24h, status.Days.Sum()));
            Assert.Equal(new[] { today }, status.RecentMessageIds);

            // Nothing was written in the four weeks: nothing is counted.
            h.Clock.Advance(TimeSpan.FromDays(60));
            status = h.Monitors.TopicStatus(rule.WatchId);
            Assert.Equal((0, 0), (status.Last24h, status.Days.Sum()));
        }

        // ── I0257 ────────────────────────────────────────────────────────────────

        private static Task CircleAsync(SqliteStore intel, params string[] people) => intel.WriteAsync((c, tx) =>
        {
            c.Exec(tx, "CREATE TABLE IF NOT EXISTS ins_members(person_id TEXT PRIMARY KEY, community_id TEXT NOT NULL, strength REAL NOT NULL, outside_share REAL NOT NULL, bridge_to TEXT, updated_at_ms INTEGER NOT NULL)");
            c.Exec(tx, "DELETE FROM ins_members");
            foreach (string p in people) c.Exec(tx, "INSERT INTO ins_members(person_id, community_id, strength, outside_share, bridge_to, updated_at_ms) VALUES($p,'c1',5,0,NULL,1)", ("$p", p));
        });

        [Fact]
        public async Task ACircleThatWasNotRead_IsNotForgotten_AndTheFirstOneIsLearned()
        {
            await using var h = await SignalsHarness.StartAsync(monitors: true, insights: true);
            var intel = h.Runtime.Stores.Intel;
            List<string?> Joined() => h.Monitors!.Events("new_person", null).Items.Where(e => Trigger(e) == "joined_circle").Select(e => e.PersonId).ToList();
            // The monitor looks before the communities were ever worked out; when they are, everyone in the circle is learned.
            await CircleAsync(intel);
            await RunAsync(h);
            await RunAsync(h, minutes: 61);
            Assert.True(h.Driver.LastResult(MonitorsModule.PeopleKind)!.Value.GetProperty("learned").GetBoolean());
            await CircleAsync(intel, "p-klives", "p-ana", "p-ben");
            await RunAsync(h, minutes: 61);
            Assert.Empty(Joined());
            Assert.Equal(2, h.Intel("SELECT COUNT(*) FROM mon_circle"));

            // A run that leaves Klives out of every community finds nobody: nobody is new when he is back in one, but Cyd.
            await CircleAsync(intel, "p-ana", "p-ben");
            await RunAsync(h, minutes: 61);
            Assert.Equal(2, h.Intel("SELECT COUNT(*) FROM mon_circle"));
            await CircleAsync(intel, "p-klives", "p-ana", "p-ben", "p-cyd");
            await RunAsync(h, minutes: 61);
            Assert.Equal(new[] { "p-cyd" }, Joined());
        }

        // ── I0259 ────────────────────────────────────────────────────────────────

        private sealed class FlakySink : INoticeSink
        {
            public bool Down { get; set; }
            /// <summary>Takes the notice, then fails, as the real sink does when publishing it or its summary fails.</summary>
            public bool FailsAfterTaking { get; set; }
            public List<Notice> Told { get; } = new();

            public Task<bool> NoticeAsync(Notice notice, CancellationToken ct)
            {
                if (Down) throw new IOException("the store is busy");
                if (Told.Any(t => t.NoticeId == notice.NoticeId)) return Task.FromResult(false);
                Told.Add(notice);
                if (FailsAfterTaking) throw new IOException("the store is busy");
                return Task.FromResult(true);
            }
        }

        [Fact]
        public async Task AFindingTheSinkDidNotTake_IsToldWhenThePassIsTriedAgain()
        {
            string root = Path.Combine(Path.GetTempPath(), "omniv3_p090_sink_" + Guid.NewGuid().ToString("N"));
            var clock = new FixedClock(Instant.FromUtc(new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc)));
            var sink = new FlakySink();
            var monitors = new MonitorsModule(sink);
            var rt = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(root), Clock = clock, LlmClient = new FakeLlm(), Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false },
                Modules = new IIntelModule[] { monitors },
                Encoder = new HashingTextEncoder(128),
            });
            try
            {
                await rt.Stores.Corpus.WriteAsync((c, tx) =>
                {
                    c.Exec(tx, "INSERT INTO sources(source_id, platform, kind, label, status, rank, created_at_ms, updated_at_ms) VALUES('test','discord','synthetic','Test','active',0,1,1)");
                    foreach (string p in new[] { "klives", "ana", "ben", "cyd" })
                    {
                        c.Exec(tx, "INSERT INTO persons(person_id, created_at_ms, display_name, is_self) VALUES($p,1,$p,$s)", ("$p", "p-" + p), ("$s", p == "klives" ? 1 : 0));
                        c.Exec(tx, "INSERT INTO person_canonical(person_id, canonical_id) VALUES($p,$p)", ("$p", "p-" + p));
                        c.Exec(tx, "INSERT INTO identities(identity_id, platform, platform_user_id, person_id, kind, first_seen_ms, last_seen_ms) VALUES($i,'discord',$u,$p,'user',1,1)", ("$i", "discord:" + p), ("$u", p), ("$p", "p-" + p));
                    }
                    c.Exec(tx, "INSERT INTO conversations(conversation_id, platform, kind, title, first_seen_ms) VALUES('discord:dm','discord','dm','Ben',1)");
                    foreach (string p in new[] { "klives", "ben" })
                        c.Exec(tx, "INSERT INTO conversation_members(conversation_id, identity_id, role, from_ms) VALUES('discord:dm',$i,'member',1)", ("$i", "discord:" + p));
                });
                var driver = new JobDriver(rt, clock);
                await CircleAsync(rt.Stores.Intel, "p-klives", "p-ana");
                for (int i = 0; i < 2; i++)
                {
                    await driver.RunUntilIdleAsync();
                    driver.AssertNoFailures();
                    clock.Advance(TimeSpan.FromMinutes(61));
                }
                Assert.True(driver.LastResult(MonitorsModule.PeopleKind)!.Value.GetProperty("learned").GetBoolean());
                Assert.Empty(sink.Told);

                // Someone writes to Klives for the first time, someone joins his circle and a source goes down, while the sink fails.
                sink.Down = true;
                clock.Advance(TimeSpan.FromMinutes(61));
                await CircleAsync(rt.Stores.Intel, "p-klives", "p-ana", "p-cyd");
                await rt.Stores.Corpus.WriteAsync((c, tx) =>
                {
                    c.Exec(tx, "UPDATE sources SET status='error' WHERE source_id='test'");
                    long now = clock.NowMs, seq = ChangeLog.Append(c, tx, now, ChangeKinds.MessageInsert, "discord:m1", "p-ben", "discord:dm", SourceKinds.Live);
                    c.Exec(tx, """
                        INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                            first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                        VALUES('discord:m1','discord','m1','discord:dm','discord:ben',$t,0,$t,1,'hello','live','test',0,$t,$s)
                        """, ("$t", now), ("$s", seq));
                });
                await driver.RunUntilIdleAsync();
                foreach (string kind in new[] { MonitorsModule.ScanKind, MonitorsModule.PeopleKind, MonitorsModule.HealthKind })
                    Assert.Contains(driver.Ran, r => r.Kind == kind && r.State == "failed");
                Assert.Empty(monitors.Events(null, null).Items);

                // The sink is back: every one of them is told, once.
                sink.Down = false;
                clock.Advance(TimeSpan.FromMinutes(61));
                await driver.RunUntilIdleAsync();
                clock.Advance(TimeSpan.FromMinutes(61));
                await driver.RunUntilIdleAsync();
                var told = sink.Told.Select(n => (n.Kind, n.PersonId, n.Kind == "data_health" ? JsonSerializer.SerializeToElement(n.Data).GetProperty("issue").GetString() : null)).ToList();
                Assert.Equal(1, told.Count(t => t == ("new_person", "p-ben", null)));
                Assert.Equal(1, told.Count(t => t == ("new_person", "p-cyd", null)));
                Assert.Equal(1, told.Count(t => t == ("data_health", null, "source_down")));
                Assert.All(monitors.Events(null, null).Items, e => Assert.True(e.Notified));
            }
            finally
            {
                await rt.DisposeAsync();
                try { Directory.Delete(root, true); }
                catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
            }
        }

        [Fact]
        public async Task AHealthProblemTheSinkTookBeforeFailing_IsNotToldAgain_UntilItComesBack()
        {
            string root = Path.Combine(Path.GetTempPath(), "omniv3_p090_health_" + Guid.NewGuid().ToString("N"));
            var clock = new FixedClock(Instant.FromUtc(new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc)));
            var sink = new FlakySink { FailsAfterTaking = true };
            var monitors = new MonitorsModule(sink);
            var rt = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(root), Clock = clock, LlmClient = new FakeLlm(), Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false },
                Modules = new IIntelModule[] { monitors },
                Encoder = new HashingTextEncoder(128),
            });
            try
            {
                Task SourceAsync(string status) => rt.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, """
                    INSERT INTO sources(source_id, platform, kind, label, status, rank, created_at_ms, updated_at_ms) VALUES('test','discord','synthetic','Test',$s,0,1,1)
                    ON CONFLICT(source_id) DO UPDATE SET status=excluded.status
                    """, ("$s", status)));
                var driver = new JobDriver(rt, clock);
                async Task PassAsync()
                {
                    clock.Advance(TimeSpan.FromMinutes(61));
                    await driver.RunUntilIdleAsync();
                }
                int Told() => sink.Told.Count(n => JsonSerializer.SerializeToElement(n.Data).GetProperty("issueId").GetString() == "source_down|test");
                int Open() => monitors.Health().Open.Count(i => i.IssueId == "source_down|test");

                await driver.RunUntilIdleAsync(); // the first plan only sets when the checks are due

                // The notice is recorded, the pass fails before the problem is opened.
                await SourceAsync("error");
                await PassAsync();
                Assert.Contains(driver.Ran, r => r.Kind == MonitorsModule.HealthKind && r.State == "failed");
                Assert.Equal((1, 0), (Told(), Open()));

                // Tried again: opened, and not told a second time.
                sink.FailsAfterTaking = false;
                await PassAsync();
                await PassAsync();
                Assert.Equal((1, 1), (Told(), Open()));

                // Resolved, then down again: that is a new problem, and is told, once, through the same failure.
                await SourceAsync("active");
                await PassAsync();
                Assert.Equal((1, 0), (Told(), Open()));
                await SourceAsync("error");
                sink.FailsAfterTaking = true;
                await PassAsync();
                Assert.Equal((2, 0), (Told(), Open()));
                sink.FailsAfterTaking = false;
                await PassAsync();
                Assert.Equal((2, 1), (Told(), Open()));
            }
            finally
            {
                await rt.DisposeAsync();
                try { Directory.Delete(root, true); }
                catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
            }
        }
    }
}
