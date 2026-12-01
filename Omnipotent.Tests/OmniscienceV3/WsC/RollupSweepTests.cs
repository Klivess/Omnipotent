using System.Globalization;
using System.Text;
using System.Text.Json;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Ml.Encoders;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Projections;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Storage.Synthetic;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.WsC
{
    /// <summary>
    /// A long backlog of changes is worked as a sweep: new messages are counted at once, the messages of the backlog newest
    /// first, then its other changes. On the server the rollups worked the v2 migration's 6.27 million changes in the order
    /// v2 had stored them, at 918,961 after two weeks (1 Dec 2026), with every message since waiting behind them: every
    /// person's page said they had last written on 31 May, Klives's own included.
    /// </summary>
    [Collection(nameof(EngineKnobsCollection))]
    public class RollupSweepTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_sweep_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc)));
        private V3Runtime rt = null!;
        private JobDriver driver = null!;
        private (long, int, TimeSpan, TimeSpan) knobs;

        public async Task InitializeAsync()
        {
            knobs = (RollupModule.SweepAbove, RollupModule.SweepPage, RollupModule.Budget, RollupModule.LiveEvery);
            RollupModule.SweepAbove = long.MaxValue;
            rt = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(root), Clock = clock, LlmClient = new FakeLlm(), Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false },
                Modules = new IIntelModule[] { new ClassificationModule(), new RollupModule(), new ProjectionModule() },
                Encoder = new HashingTextEncoder(128),
            });
            driver = new JobDriver(rt, clock);
            await SyntheticCorpus.GenerateAsync(rt.Stores, clock, new SyntheticCorpusOptions
            {
                Seed = 23, Messages = 1_500, People = 20, Guilds = 2, ChannelsPerGuild = 2, DirectChats = 6, WhatsAppGroups = 1, Span = TimeSpan.FromDays(120),
            });
            await rt.Host.Settings.SetAsync(ClassificationModule.PriorityBacklogSetting, 10_000_000, "test");
        }

        public async Task DisposeAsync()
        {
            (RollupModule.SweepAbove, RollupModule.SweepPage, RollupModule.Budget, RollupModule.LiveEvery) = knobs;
            await rt.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        private long Intel(string sql, params (string, object?)[] args)
        {
            using var c = rt.Stores.Intel.OpenRead();
            return c.Scalar<long?>(null, sql, args) ?? 0;
        }

        private bool Sweeping => Intel("SELECT COUNT(*) FROM rollup_state WHERE key='sweep'") > 0;

        /// <summary>Runs drains (half a minute apart) until no cell waits and no sweep is left.</summary>
        private async Task DrainAllAsync(int rounds = 600)
        {
            for (int i = 0; i < rounds; i++)
            {
                await driver.RunUntilIdleAsync(2_000);
                driver.AssertNoFailures();
                if (Intel("SELECT COUNT(*) FROM rollup_dirty") == 0 && !Sweeping) return;
                clock.Advance(TimeSpan.FromSeconds(31));
            }
            Assert.Fail($"Still {Intel("SELECT COUNT(*) FROM rollup_dirty")} cells waiting, sweep {(Sweeping ? "on" : "off")}, after {rounds} rounds.");
        }

        /// <summary>Every rollup cell as text, without when or from which change it was built and without labels.</summary>
        private List<string> Cells()
        {
            var rows = new List<string>();
            using var c = rt.Stores.Intel.OpenRead();
            foreach (string table in new[] { "rollup_person_day", "rollup_pair_day", "rollup_scope_day", "rollup_slots" })
                rows.AddRange(c.Query(null, $"SELECT * FROM {table}", r =>
                {
                    var sb = new StringBuilder(table);
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        if (r.GetName(i) is "computed_at_ms" or "source_seq" or "labels" or "labelset" or "klives") continue;
                        sb.Append('|').Append(r.GetName(i)).Append('=').Append(Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture));
                    }
                    return sb.ToString();
                }));
            rows.Sort(StringComparer.Ordinal);
            return rows;
        }

        /// <summary>
        /// After the archive is counted: a backlog of new inserts copied from old messages (spread over the whole span), and,
        /// among them, changes to messages older than the backlog (a deletion, a reaction taken back) and a merge.
        /// </summary>
        private async Task MakeBacklogAsync(int copies)
        {
            List<(string Id, long SentAt)> sources;
            using (var c = rt.Stores.Corpus.OpenRead())
                sources = c.Query(null, "SELECT message_id, sent_at_ms FROM messages WHERE platform='discord' ORDER BY rowid LIMIT $n",
                    r => (r.GetString(0), r.GetInt64(1)), ("$n", copies));
            Assert.Equal(copies, sources.Count);
            await rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    var (id, sentAt) = sources[i];
                    string copy = "discord:copy" + i.ToString(CultureInfo.InvariantCulture);
                    string? person = c.Scalar<string>(tx, """
                        SELECT COALESCE(pc.canonical_id, i.person_id) FROM messages m JOIN identities i ON i.identity_id=m.author_identity_id
                        LEFT JOIN person_canonical pc ON pc.person_id=i.person_id WHERE m.message_id=$m
                        """, ("$m", id));
                    long seq = ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.MessageInsert, copy, person, null, SourceKinds.Backfill);
                    c.Exec(tx, """
                        INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, guild_id, author_identity_id, sent_at_ms, time_quality,
                            order_key, current_version, content, first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq, reply_to_message_id)
                        SELECT $copy, platform, $pm, conversation_id, guild_id, author_identity_id, $t, time_quality, order_key + 1, 1, content, 'backfill',
                            best_source_id, 0, $now, $seq, reply_to_message_id FROM messages WHERE message_id=$m
                        """, ("$copy", copy), ("$pm", "copy" + i.ToString(CultureInfo.InvariantCulture)), ("$t", sentAt - (i % 9) * 3_600_000L - 86_400_000L * (i % 3)),
                        ("$now", clock.NowMs), ("$seq", seq), ("$m", id));
                }
                // An old message deleted, an old reaction taken back, two people merged: changes the message pass does not see.
                string old = c.Scalar<string>(tx, "SELECT message_id FROM messages WHERE deleted_at_ms IS NULL AND message_id NOT LIKE 'discord:copy%' ORDER BY rowid DESC LIMIT 1")!;
                c.Exec(tx, "UPDATE messages SET deleted_at_ms=$t WHERE message_id=$m", ("$t", clock.NowMs), ("$m", old));
                ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.MessageDelete, old, null, null, SourceKinds.Live);
                var reaction = c.Query(tx, "SELECT message_id, identity_id, added_at_ms FROM reactions WHERE removed_at_ms IS NULL AND message_id NOT LIKE 'discord:copy%' LIMIT 1",
                    r => (r.GetString(0), r.GetString(1), r.GetInt64(2))).Single();
                c.Exec(tx, "UPDATE reactions SET removed_at_ms=$t WHERE message_id=$m AND identity_id=$i", ("$t", reaction.Item3 + 1000), ("$m", reaction.Item1), ("$i", reaction.Item2));
                ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.ReactionChange, reaction.Item1, null, null, SourceKinds.Live);
                c.Exec(tx, "INSERT INTO person_merges(from_person_id, into_person_id, merged_at_ms, actor) VALUES('synth-p4','synth-p3',$t,'test')", ("$t", clock.NowMs));
                c.Exec(tx, "UPDATE person_canonical SET canonical_id='synth-p3' WHERE person_id='synth-p4'");
                ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.PersonMerge, "synth-p4", "synth-p3", null, SourceKinds.Operator);
            });
        }

        private async Task<List<string>> CountBacklogAsync(bool sweep)
        {
            await DrainAllAsync();
            await MakeBacklogAsync(600);
            if (sweep) (RollupModule.SweepAbove, RollupModule.SweepPage) = (100, 64);
            await DrainAllAsync();
            return Cells();
        }

        [Fact]
        public async Task ASweep_BuildsExactlyWhatTheDrainBuildsChangeByChange()
        {
            var sweepCells = await CountBacklogAsync(sweep: true);
            var drains = driver.Ran.Where(r => r.Module == RollupModule.ModuleId && r.Kind == "drain" && r.Result != null)
                .Select(r => JsonDocument.Parse(r.Result!).RootElement).ToList();
            // A sweep ran: through the messages (newest first) and then through the other changes, and it is gone at the end.
            var swept = drains.Where(d => d.TryGetProperty("swept", out var x) && x.ValueKind == JsonValueKind.Object).Select(d => d.GetProperty("swept")).ToList();
            Assert.True(swept.Sum(x => x.GetProperty("messagePages").GetInt32()) >= 2100 / 64, "the message pass reads the whole archive, 64 a page");
            Assert.True(swept.Sum(x => x.GetProperty("changePages").GetInt32()) >= 9, "every kind of the other changes is read at least once");
            Assert.Single(swept, x => x.GetProperty("finished").GetBoolean());
            Assert.False(Sweeping);
            using (var ic = rt.Stores.Intel.OpenRead()) Assert.Null(RollupModule.Coverage(ic));

            // The same archive and the same backlog, worked change by change in a runtime of its own.
            List<string> changeByChange;
            var other = new RollupSweepTests();
            await other.InitializeAsync();
            try { changeByChange = await other.CountBacklogAsync(sweep: false); }
            finally { await other.DisposeAsync(); }
            (RollupModule.SweepAbove, RollupModule.SweepPage) = (100, 64);

            var different = changeByChange.Except(sweepCells, StringComparer.Ordinal).Select(c => "change by change: " + c)
                .Concat(sweepCells.Except(changeByChange, StringComparer.Ordinal).Select(c => "sweep:            " + c)).Take(8).ToList();
            Assert.True(different.Count == 0, string.Join("\n", different));
            Assert.Equal(changeByChange.Count, sweepCells.Count);
            // The merge was worked: the merged-away person has no cells left.
            Assert.Equal(0, Intel("SELECT COUNT(*) FROM rollup_person_day WHERE person_id='synth-p4'"));
        }

        [Fact]
        public async Task WhileABacklogWaits_NewMessagesAreCountedFirst_AndOldDaysLast()
        {
            await DrainAllAsync();
            await MakeBacklogAsync(600);
            (RollupModule.SweepAbove, RollupModule.SweepPage, RollupModule.Budget) = (100, 64, TimeSpan.Zero); // a drain builds a cell or two
            await driver.RunUntilIdleAsync(2_000);
            driver.AssertNoFailures();
            Assert.True(Sweeping);

            // A message arrives now from someone, in a conversation of theirs.
            var (conversation, identity, person) = Single3("""
                SELECT m.conversation_id, m.author_identity_id, COALESCE(pc.canonical_id, i.person_id) FROM messages m JOIN identities i ON i.identity_id=m.author_identity_id
                LEFT JOIN person_canonical pc ON pc.person_id=i.person_id WHERE m.platform='discord' AND i.kind<>'bot' AND m.is_bot=0 ORDER BY m.rowid LIMIT 1
                """);
            string today = RollupModule.Day(DateOnly.FromDateTime(Instant.ToUtcDateTime(clock.NowMs)));
            long before = Intel("SELECT COALESCE(SUM(msgs),0) FROM rollup_person_day WHERE person_id=$p AND day=$d", ("$p", person), ("$d", today));
            await rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                long seq = ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.MessageInsert, "discord:fresh", person, conversation, SourceKinds.Live);
                c.Exec(tx, """
                    INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, guild_id, author_identity_id, sent_at_ms, time_quality, order_key,
                        current_version, content, first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                    SELECT 'discord:fresh', 'discord', 'fresh', conversation_id, guild_id, $a, $t, 0, 1, 1, 'just now', 'live', best_source_id, 0, $t, $q
                    FROM messages WHERE conversation_id=$c LIMIT 1
                    """, ("$a", identity), ("$t", clock.NowMs), ("$q", seq), ("$c", conversation));
            });

            // Its day is built within a few drains of a cell or two each, while the backlog is still being worked.
            int drainsToCount = 0;
            while (Intel("SELECT COALESCE(SUM(msgs),0) FROM rollup_person_day WHERE person_id=$p AND day=$d", ("$p", person), ("$d", today)) == before)
            {
                Assert.True(++drainsToCount <= 8, "the new message was still not counted after 8 drains");
                clock.Advance(TimeSpan.FromSeconds(31));
                await driver.RunUntilIdleAsync(2_000);
                driver.AssertNoFailures();
            }
            Assert.True(Sweeping);
            Assert.True(Intel("SELECT COUNT(*) FROM rollup_dirty") > 0 || Sweeping);

            // Newest first: what the sweep has counted so far is the latest stretch of the archive, and the pages are told so.
            using (var c = rt.Stores.Intel.OpenRead())
            {
                var coverage = RollupModule.Coverage(c);
                Assert.NotNull(coverage);
                Assert.Equal("messages", coverage!.Phase);
                Assert.NotNull(coverage.CountedSinceMs);
                long oldest;
                using (var corpus = rt.Stores.Corpus.OpenRead()) oldest = corpus.Scalar<long>(null, "SELECT MIN(sent_at_ms) FROM messages");
                Assert.True(coverage.CountedSinceMs > oldest + 30 * 86_400_000L, "the sweep should still be in the recent part of the archive");
            }
            var dossier = rt.Host.ReadModels.Get(ProjectionModule.Dossier, person);
            if (dossier != null)
            {
                var served = ((ProjectionModule)rt.Host.Modules.Single(m => m is ProjectionModule)).Filter(dossier, rt.Host.Policy, clock.NowMs);
                using var doc = JsonDocument.Parse(served);
                Assert.Equal("messages", doc.RootElement.GetProperty("countsPhase").GetString());
                Assert.True(doc.RootElement.GetProperty("countedSinceMs").GetInt64() > 0);
            }

            // And it all finishes, after which nothing says the counts are incomplete.
            RollupModule.Budget = knobs.Item3;
            await DrainAllAsync();
            using (var c = rt.Stores.Intel.OpenRead()) Assert.Null(RollupModule.Coverage(c));
            Assert.Equal(before + 1, Intel("SELECT COALESCE(SUM(msgs),0) FROM rollup_person_day WHERE person_id=$p AND day=$d", ("$p", person), ("$d", today)));
        }

        private (string, string, string) Single3(string sql)
        {
            using var c = rt.Stores.Corpus.OpenRead();
            return c.Query(null, sql, r => (r.GetString(0), r.GetString(1), r.GetString(2))).First();
        }
    }
}
