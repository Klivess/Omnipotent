using System.Globalization;
using System.Text.Json;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Kernel.Explore;
using Omnipotent.Services.OmniscienceV3.Modules.Explore;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P023_OmniscienceV3
{
    /// <summary>The Explore mirror's cursors and passes (audit package P023).</summary>
    public class ExploreMirrorAuditTests
    {
        private const string Self = SignalsHarness.Self, Ana = SignalsHarness.Ana, Ben = SignalsHarness.Ben;
        private const string General = SignalsHarness.General;
        private const long Hour = 3_600_000L;

        private static bool All(string _) => true;

        private static ExploreFilter F(string dim, FilterOp op, params object[] values) => new(dim, op, values.Select(v => JsonSerializer.SerializeToElement(v)).ToList());

        private static async Task PassAsync(SignalsHarness h)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(31));
            await h.Driver.RunUntilIdleAsync(3_000);
            h.Driver.AssertNoFailures();
        }

        private static List<object?[]> Mirror(ExploreModule explore, string sql)
        {
            using var c = explore.OpenReader();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            var rows = new List<object?[]>();
            while (r.Read())
            {
                var row = new object?[r.FieldCount];
                for (int i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }

        private static long VoiceRowid(SignalsHarness h, string session)
        {
            using var c = h.Runtime.Stores.Corpus.OpenRead();
            return c.Scalar<long>(null, "SELECT rowid FROM voice_sessions WHERE session_id=$s", ("$s", session));
        }

        [Fact]
        public async Task Voice_AnOpenSessionNeverMovesTheCursorBack_AndIsWrittenAgainWhenItEnds()
        {
            await using var h = await SignalsHarness.StartAsync(explore: true);
            var explore = h.Explore!;
            long t0 = h.Clock.NowMs - Hour;
            Task Session(string id, string who, long? left) => h.Runtime.Stores.Corpus.WriteAsync((c, tx) =>
                c.Exec(tx, "INSERT INTO voice_sessions(session_id, identity_id, guild_id, channel_id, joined_at_ms, left_at_ms, source_id) VALUES($s,$i,'discord:g1','discord:v1',$t,$l,'test')",
                    ("$s", id), ("$i", who), ("$t", t0), ("$l", left)));

            await Session("open", Ana, null);
            await PassAsync(h);
            await Session("closed", Ben, t0 + 10_000);
            await PassAsync(h);
            long open = VoiceRowid(h, "open"), closed = VoiceRowid(h, "closed");
            Assert.Equal(closed, explore.ReadState("events.voice"));

            // Nothing new: the cursor stays where it was (it used to drop back to the open session and copy everything after it again).
            await PassAsync(h);
            Assert.Equal(closed, explore.ReadState("events.voice"));
            var last = JsonDocument.Parse(h.Driver.Ran.Last(r => r.Module == ExploreModule.ModuleId && r.Kind == "mirror").Result!).RootElement;
            Assert.Equal(0, last.GetProperty("events").GetInt32());

            // The open session ends: its row is updated in place, and the mirror writes it again with its length.
            await h.Runtime.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "UPDATE voice_sessions SET left_at_ms=$l, left_reason='left' WHERE session_id='open'", ("$l", t0 + Hour)));
            await PassAsync(h);
            var row = Assert.Single(Mirror(explore, $"SELECT duration_ms, status FROM events WHERE event_id='voice:{open.ToString(CultureInfo.InvariantCulture)}'"));
            Assert.Equal(Hour, Convert.ToInt64(row[0], CultureInfo.InvariantCulture));
            Assert.Equal("left", row[1]);
            Assert.Equal(closed, explore.ReadState("events.voice"));
        }

        [Fact]
        public async Task Relations_FollowTheOutbox_AndAreCopiedWholeWhenItsRowsWerePrunedUnread()
        {
            await using var h = await SignalsHarness.StartAsync(explore: true);
            var explore = h.Explore!;
            string a = await h.PostAsync(General, Ana, "hello there");
            await h.PostAsync(General, Ben, "hi", replyTo: a);
            string b = await h.PostAsync(General, Ben, "and again");
            await h.PostAsync(General, Ana, "yes", replyTo: b);
            await h.Driver.RunUntilIdleAsync(3_000);
            await PassAsync(h);
            long cells = h.Intel("SELECT COUNT(*) FROM rollup_pair_day");
            Assert.True(cells > 0);
            Assert.Equal(cells, Convert.ToInt64(Mirror(explore, "SELECT COUNT(*) FROM relations")[0][0], CultureInfo.InvariantCulture));

            // A cell changes while the mirror is not reading, and the outbox rows naming it are pruned before it reads them.
            string person = h.IntelText("SELECT person_id FROM rollup_pair_day ORDER BY person_id, partner_id, day LIMIT 1")!;
            string partner = h.IntelText("SELECT partner_id FROM rollup_pair_day ORDER BY person_id, partner_id, day LIMIT 1")!;
            string day = h.IntelText("SELECT day FROM rollup_pair_day ORDER BY person_id, partner_id, day LIMIT 1")!;
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE rollup_pair_day SET replies = replies + 100 WHERE person_id=$p AND partner_id=$q AND day=$d", ("$p", person), ("$q", partner), ("$d", day));
                c.Exec(tx, "INSERT INTO rollup_changes(subject_kind, subject_id, day, at_ms) VALUES('person',$p,$d,$t)", ("$p", person), ("$d", day), ("$t", h.Clock.NowMs));
                c.Exec(tx, "DELETE FROM rollup_changes");
            });
            await PassAsync(h);
            var copied = Assert.Single(Mirror(explore, $"SELECT replies FROM relations WHERE person='{person}' AND partner='{partner}' AND day_text='{day}'"));
            Assert.Equal(h.Intel("SELECT replies FROM rollup_pair_day WHERE person_id=$p AND partner_id=$q AND day=$d", ("$p", person), ("$q", partner), ("$d", day)),
                Convert.ToInt64(copied[0], CultureInfo.InvariantCulture));
            Assert.Equal(cells, Convert.ToInt64(Mirror(explore, "SELECT COUNT(*) FROM relations")[0][0], CultureInfo.InvariantCulture));

            // A later change of one person and day replaces exactly that person's rows of that day, through the one-pass delete.
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE rollup_pair_day SET mentions = mentions + 7 WHERE person_id=$p AND partner_id=$q AND day=$d", ("$p", person), ("$q", partner), ("$d", day));
                c.Exec(tx, "INSERT INTO rollup_changes(subject_kind, subject_id, day, at_ms) VALUES('person',$p,$d,$t)", ("$p", person), ("$d", day), ("$t", h.Clock.NowMs));
            });
            await PassAsync(h);
            Assert.Equal(cells, Convert.ToInt64(Mirror(explore, "SELECT COUNT(*) FROM relations")[0][0], CultureInfo.InvariantCulture));
            Assert.Equal(h.Intel("SELECT mentions FROM rollup_pair_day WHERE person_id=$p AND partner_id=$q AND day=$d", ("$p", person), ("$q", partner), ("$d", day)),
                Convert.ToInt64(Mirror(explore, $"SELECT mentions FROM relations WHERE person='{person}' AND partner='{partner}' AND day_text='{day}'")[0][0], CultureInfo.InvariantCulture));
        }

        [Fact]
        public async Task AggregateExport_IsNotCappedAtOnePageOfGroups_AndABucketNarrowWithTheWrongValuesIsABadRequest()
        {
            await using var h = await SignalsHarness.StartAsync(explore: true);
            var explore = h.Explore!;
            await h.PostAsync(General, Ana, "one");
            await h.PostAsync(General, Ben, "two");
            await h.Driver.RunUntilIdleAsync(3_000);
            await PassAsync(h);
            int extra = ExploreModule.MaxGroups + 50;
            using (var appender = explore.Db.CreateAppender("messages"))
                for (int i = 0; i < extra; i++)
                {
                    var row = appender.CreateRow().AppendValue("bulk:" + i.ToString(CultureInfo.InvariantCulture)).AppendValue(h.Clock.NowMs - i).AppendValue(h.Clock.NowMs)
                        .AppendValue((long?)null).AppendValue((long?)null).AppendValue((sbyte)0).AppendValue("p-ben").AppendValue((string?)null)
                        .AppendValue("bulkconv" + i.ToString(CultureInfo.InvariantCulture)).AppendValue((string?)null).AppendValue("guild_channel").AppendValue("discord")
                        .AppendValue("synthetic").AppendValue(3).AppendValue((string?)null).AppendValue((string?)null).AppendValue(false)
                        .AppendValue(false).AppendValue(false).AppendValue(false).AppendValue(false);
                    for (int k = 0; k < 14; k++) row = row.AppendValue((string?)null);
                    row.AppendValue(false).AppendValue(1).AppendValue("UTC").AppendValue(0).EndRow();
                }
            long groups = Convert.ToInt64(Mirror(explore, "SELECT COUNT(DISTINCT conversation) FROM messages")[0][0], CultureInfo.InvariantCulture);
            Assert.True(groups > ExploreModule.MaxGroups);

            var query = new ExploreQuery("messages", Array.Empty<ExploreFilter>(), new[] { "where.conversation" }, new[] { "count" });
            string csv = Path.Combine(Path.GetTempPath(), "p023_export_" + Guid.NewGuid().ToString("N") + ".csv");
            try
            {
                long n = await explore.ExportAsync(new ExploreExportRequest(ExportFormat.Csv, Query: query), All, csv, CancellationToken.None);
                Assert.Equal(groups, n);
                var lines = File.ReadAllLines(csv);
                Assert.Equal(groups + 1, lines.Length); // one header, then every group once
                Assert.Equal(groups, lines.Skip(1).Distinct(StringComparer.Ordinal).LongCount());

                // Rows that move from one end of the result to the other while it is exported (each move one commit, as the
                // mirror's own copy commits while it works): every export holds one state, complete, never parts of two.
                explore.Exec("UPDATE messages SET conversation = 'aa' || message_id WHERE message_id LIKE 'bulk:1__'");
                using var stop = new CancellationTokenSource();
                int moves = 0;
                var writer = Task.Run(() =>
                {
                    using var conn = explore.OpenReader();
                    using var cmd = conn.CreateCommand();
                    for (bool up = true; !stop.IsCancellationRequested; up = !up, moves++)
                    {
                        cmd.CommandText = $"UPDATE messages SET conversation = '{(up ? "zz" : "aa")}' || message_id WHERE message_id LIKE 'bulk:1__'";
                        cmd.ExecuteNonQuery();
                    }
                });
                try
                {
                    for (int i = 0; i < 5; i++)
                    {
                        Assert.Equal(groups, await explore.ExportAsync(new ExploreExportRequest(ExportFormat.Csv, Query: query), All, csv, CancellationToken.None));
                        var moved = File.ReadAllLines(csv).Where(l => l.StartsWith("aabulk:", StringComparison.Ordinal) || l.StartsWith("zzbulk:", StringComparison.Ordinal)).ToList();
                        Assert.Equal(100, moved.Distinct(StringComparer.Ordinal).Count());
                        Assert.Single(moved.Select(l => l[..2]).Distinct(StringComparer.Ordinal));
                    }
                }
                finally
                {
                    stop.Cancel();
                    await writer;
                }
                Assert.True(moves > 0);
            }
            finally
            {
                File.Delete(csv);
            }

            // A narrow on the drilled bucket is checked like any other filter: a range needs two values, an equality one.
            var monthly = await explore.QueryAsync(new ExploreQuery("messages", new[] { F("where.kind", FilterOp.Eq, "guild_channel") }, Array.Empty<string>(), new[] { "count" }, TimeBucket.Month),
                All, CancellationToken.None);
            string month = monthly.Rows[0][0].GetString()!;
            var between = await Assert.ThrowsAsync<ApiException>(() => explore.RecordsAsync(new ExploreRecordsRequest(monthly.DrillToken!, new[] { F("@bucket", FilterOp.Between, month) }), All, CancellationToken.None));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, between.Status);
            await Assert.ThrowsAsync<ApiException>(() => explore.RecordsAsync(new ExploreRecordsRequest(monthly.DrillToken!, new[] { new ExploreFilter("@bucket", FilterOp.Eq, Array.Empty<JsonElement>()) }),
                All, CancellationToken.None));
            Assert.NotEmpty((await explore.RecordsAsync(new ExploreRecordsRequest(monthly.DrillToken!, new[] { F("@bucket", FilterOp.Between, month, month) }), All, CancellationToken.None)).Records);
        }
    }

    /// <summary>Mirror passes that keep their own place inside a person, run with the time budget turned down.</summary>
    [Collection(nameof(EngineKnobsCollection))]
    public class ExploreMirrorBudgetAuditTests
    {
        private const string Ana = SignalsHarness.Ana, Ben = SignalsHarness.Ben, Cyd = SignalsHarness.Cyd;
        private const string General = SignalsHarness.General;

        private static async Task<SignalsHarness> StartWithMessagesAsync()
        {
            var h = await SignalsHarness.StartAsync(explore: true);
            long t0 = h.Clock.NowMs - 5 * 86_400_000L;
            int i = 0;
            foreach (string who in new[] { Ana, Ben, Cyd })
                for (int k = 0; k < 7; k++, i++)
                    await h.PostAsync(General, who, "line " + i.ToString(CultureInfo.InvariantCulture), sentAt: t0 + i * 60_000L);
            return h;
        }

        private static long Scalar(SqliteStore store, string sql, params (string, object?)[] args)
        {
            using var c = store.OpenRead();
            return c.Scalar<long?>(null, sql, args) ?? 0;
        }

        /// <summary>Rounds of the mirror's schedule (the rollups' daily zones run is left out: the test writes the zones itself).</summary>
        private static async Task<int> RoundsUntilAsync(SignalsHarness h, Func<bool> done, int max = 80)
        {
            for (int round = 0; round < max; round++)
            {
                if (done()) return round;
                h.Clock.Advance(TimeSpan.FromSeconds(31));
                await h.Driver.RunUntilIdleAsync(3_000, skip: j => j.ModuleId == RollupModule.ModuleId && j.Kind == "zones");
                h.Driver.AssertNoFailures();
            }
            return done() ? max : -1;
        }

        [Fact]
        public async Task ZoneChanges_AtOneInstant_AreWorkedThroughPersonByPersonAndChunkByChunk()
        {
            var before = (ExploreModule.ChangeBatch, ExploreModule.Budget);
            (ExploreModule.ChangeBatch, ExploreModule.Budget) = (3, TimeSpan.Zero); // one chunk of three messages a job
            try
            {
                await using var h = await StartWithMessagesAsync();
                var explore = h.Explore!;
                long head = Scalar(h.Runtime.Stores.Corpus, "SELECT MAX(seq) FROM change_log");
                Assert.True(await RoundsUntilAsync(h, () => explore.ReadState("changes") == head) >= 0);

                // One zones run gives three people a zone at one and the same instant.
                string month = RollupModule.Month(DateOnly.FromDateTime(Instant.ToUtcDateTime(h.Clock.NowMs - 5 * 86_400_000L)));
                long stamp = h.Clock.NowMs;
                await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
                {
                    foreach (string person in new[] { "p-ana", "p-ben", "p-cyd" })
                        c.Exec(tx, """
                            INSERT INTO rollup_zones(person_id, month, zone, offset_minutes, confidence, method, alternatives, computed_at_ms) VALUES($p,$m,'Asia/Tokyo',540,0.9,'stated','[]',$t)
                            ON CONFLICT(person_id, month) DO UPDATE SET zone=excluded.zone, computed_at_ms=excluded.computed_at_ms
                            """, ("$p", person), ("$m", month), ("$t", stamp));
                });
                // Seven messages each, three a job: every person takes three jobs, and the pass ends after the last of them
                // (it used to save "just before that instant" and start again from the first person every time).
                int rounds = await RoundsUntilAsync(h, () => explore.ReadText("zones.person") == "p-cyd");
                Assert.InRange(rounds, 3, 40);
                Assert.Equal(stamp, explore.ReadState("zones"));
                Assert.Null(explore.ReadText("zones.partial"));
                var zones = await explore.QueryAsync(new ExploreQuery("messages", Array.Empty<ExploreFilter>(), new[] { "person.author" }, new[] { "count" }), _ => true, CancellationToken.None);
                Assert.Equal(21, zones.Rows.Sum(r => r[1].GetInt64()));
                using (var c = explore.OpenReader())
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE s_zone = 'Asia/Tokyo'";
                    Assert.Equal(21L, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
                }

                // Nothing changed since: later passes rewrite nobody.
                int jobsBefore = h.Driver.Ran.Count(r => r.Kind == "mirror");
                await RoundsUntilAsync(h, () => h.Driver.Ran.Count(r => r.Kind == "mirror") >= jobsBefore + 2);
                var last = JsonDocument.Parse(h.Driver.Ran.Last(r => r.Module == ExploreModule.ModuleId && r.Kind == "mirror").Result!).RootElement;
                Assert.Equal(0, last.GetProperty("messages").GetInt32());
            }
            finally
            {
                (ExploreModule.ChangeBatch, ExploreModule.Budget) = before;
            }
        }

        [Fact]
        public async Task Reanalyse_RewritesAProlificPersonAChunkAJob_FromItsOwnPlace()
        {
            var before = (ExploreModule.ChangeBatch, ExploreModule.Budget);
            (ExploreModule.ChangeBatch, ExploreModule.Budget) = (2, TimeSpan.Zero);
            try
            {
                await using var h = await StartWithMessagesAsync();
                var explore = h.Explore!;
                long head = Scalar(h.Runtime.Stores.Corpus, "SELECT MAX(seq) FROM change_log");
                Assert.True(await RoundsUntilAsync(h, () => explore.ReadState("changes") == head) >= 0);

                await h.Runtime.Stores.Corpus.WriteAsync((c, tx) => ChangeLog.Append(c, tx, h.Clock.NowMs, ChangeKinds.PersonReanalyse, "p-ana", "p-ana", null, SourceKinds.Operator));
                head = Scalar(h.Runtime.Stores.Corpus, "SELECT MAX(seq) FROM change_log");
                int jobsBefore = h.Driver.Ran.Count(r => r.Kind == "mirror");
                var places = new List<string?>();
                int rounds = await RoundsUntilAsync(h, () =>
                {
                    places.Add(explore.ReadText("remirror.after"));
                    return explore.ReadState("changes") == head;
                });
                Assert.True(rounds >= 0, "the step with the person was never finished");
                // Seven messages, two a job: four jobs, each carrying on after the last message the one before wrote.
                Assert.True(h.Driver.Ran.Count(r => r.Kind == "mirror") - jobsBefore >= 4);
                var seen = places.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                Assert.True(seen.Count >= 3, string.Join(",", seen));
                Assert.Equal(seen.OrderBy(s => s, StringComparer.Ordinal), seen);
                Assert.Null(explore.ReadState("remirror.seq"));
                Assert.Null(explore.ReadText("remirror.after"));
            }
            finally
            {
                (ExploreModule.ChangeBatch, ExploreModule.Budget) = before;
            }
        }

        [Fact]
        public async Task Reanalyse_ChangedAgainWhileTheRewriteIsUnfinished_IsRewrittenWhole_ForTheUnfinishedAndTheFinishedPerson()
        {
            var before = (ExploreModule.ChangeBatch, ExploreModule.Budget);
            (ExploreModule.ChangeBatch, ExploreModule.Budget) = (4, TimeSpan.Zero); // seven messages each: two jobs a person
            try
            {
                await using var h = await StartWithMessagesAsync();
                var explore = h.Explore!;
                Task Change(string person) => h.Runtime.Stores.Corpus.WriteAsync((c, tx) => ChangeLog.Append(c, tx, h.Clock.NowMs, ChangeKinds.PersonReanalyse, person, person, null, SourceKinds.Operator));
                long Head() => Scalar(h.Runtime.Stores.Corpus, "SELECT MAX(seq) FROM change_log");
                long Stale()
                {
                    using var c = explore.OpenReader();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE s_zone = 'stale'";
                    return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
                Assert.True(await RoundsUntilAsync(h, () => explore.ReadState("changes") == Head()) >= 0);

                await Change("p-ben");
                await Change("p-ana");
                long ana = Head();
                Assert.True(await RoundsUntilAsync(h, () => explore.ReadState("remirror.seq") == ana) >= 0, "Ana's rewrite never stopped half way");
                Assert.NotNull(explore.ReadText("remirror.after"));

                // Ben is finished and Ana half written when both change again: every row of theirs is out of date now.
                explore.Exec("UPDATE messages SET s_zone = 'stale' WHERE author IN ('p-ana', 'p-ben')");
                Assert.Equal(14, Stale());
                await Change("p-ana");
                await Change("p-ben");
                Assert.True(await RoundsUntilAsync(h, () => explore.ReadState("changes") == Head()) >= 0, "the step was never finished");
                Assert.Equal(0, Stale());
                Assert.Null(explore.ReadState("remirror.seq"));
            }
            finally
            {
                (ExploreModule.ChangeBatch, ExploreModule.Budget) = before;
            }
        }
    }
}
