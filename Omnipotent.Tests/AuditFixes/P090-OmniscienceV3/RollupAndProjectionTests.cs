using System.Text.Json;
using Microsoft.Data.Sqlite;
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
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P090OmniscienceV3
{
    /// <summary>Rollup cells and read models that stayed wrong, or were worked out by reading everything.</summary>
    public class RollupAndProjectionTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p090_rollups_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc)));
        private V3Runtime rt = null!;
        private JobDriver driver = null!;

        public async Task InitializeAsync()
        {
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
                Seed = 31, Messages = 1_200, People = 20, Guilds = 2, ChannelsPerGuild = 2, DirectChats = 6, WhatsAppGroups = 1, Span = TimeSpan.FromDays(90),
            });
            await rt.Host.Settings.SetAsync(ClassificationModule.PriorityBacklogSetting, 10_000_000, "test");
        }

        public async Task DisposeAsync()
        {
            await rt.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        private static T Scalar<T>(SqliteStore store, string sql, params (string, object?)[] args)
        {
            using var c = store.OpenRead();
            return c.Scalar<T>(null, sql, args)!;
        }

        private async Task DrainAsync()
        {
            await driver.RunUntilIdleAsync(3_000);
            driver.AssertNoFailures();
            Assert.Equal(0, Scalar<long>(rt.Stores.Intel, "SELECT COUNT(*) FROM rollup_dirty"));
        }

        private const string Humans = """
            FROM messages m JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
            WHERE m.is_bot=0 AND m.is_system=0 AND i.kind<>'bot'
            """;

        /// <summary>Every global, server and conversation day holds exactly who wrote how much on it, by the corpus.</summary>
        private void AssertScopeDaysMatchTheCorpus()
        {
            var zone = Zones.GetOrThrow("Europe/London");
            var expected = new Dictionary<string, int>(StringComparer.Ordinal);
            using (var c = rt.Stores.Corpus.OpenRead())
                foreach (var (person, at, conversation, guild) in c.Query(null, "SELECT COALESCE(pc.canonical_id, i.person_id), m.sent_at_ms, m.conversation_id, m.guild_id " + Humans,
                             r => (r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetStringOrNull(3))))
                    foreach (string? scope in new[] { "global|all", "conversation|" + conversation, guild == null ? null : "guild|" + guild })
                        if (scope != null)
                        {
                            string key = $"{scope}|{RollupModule.Day(Zones.LocalDate(at, zone))}|{person}";
                            expected[key] = expected.GetValueOrDefault(key) + 1;
                        }
            var actual = new Dictionary<string, int>(StringComparer.Ordinal);
            using (var c = rt.Stores.Intel.OpenRead())
                foreach (var (scope, key, day, persons, msgs) in c.Query(null, "SELECT scope, key, day, persons, msgs FROM rollup_scope_day", r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4))))
                {
                    var counts = JsonSerializer.Deserialize<Dictionary<string, int>>(persons)!;
                    Assert.Equal(msgs, counts.Values.Sum());
                    foreach (var (person, n) in counts) actual[$"{scope}|{key}|{day}|{person}"] = n;
                }
            Assert.NotEmpty(expected);
            Assert.Equal(expected.OrderBy(x => x.Key, StringComparer.Ordinal), actual.OrderBy(x => x.Key, StringComparer.Ordinal));
        }

        // ── I0263, I0265, I0266 ──────────────────────────────────────────────────

        [Fact]
        public async Task SeveralPeopleGoingAtOnce_LeaveNoDayNamingThem()
        {
            await DrainAsync();
            AssertScopeDaysMatchTheCorpus();
            // Mentions of other people, per author, as the messages hold them.
            Assert.Equal(Scalar<long>(rt.Stores.Corpus, """
                SELECT COUNT(*) FROM message_mentions mm JOIN identities t ON t.identity_id=mm.target_id JOIN messages m ON m.message_id=mm.message_id
                JOIN identities i ON i.identity_id=m.author_identity_id WHERE mm.target_kind='user' AND t.person_id<>i.person_id AND m.is_bot=0 AND m.is_system=0 AND i.kind<>'bot'
                """), Scalar<long>(rt.Stores.Intel, "SELECT SUM(mentions_made) FROM rollup_person_day"));
            Assert.True(Scalar<long>(rt.Stores.Intel, "SELECT SUM(mentions_made) FROM rollup_person_day") > 0);
            Assert.Equal(Scalar<long>(rt.Stores.Intel, "SELECT SUM(mentions_made) FROM rollup_person_day"), Scalar<long>(rt.Stores.Intel, "SELECT SUM(mentions) FROM rollup_pair_day"));

            string[] gone = { "synth-p4", "synth-p5", "synth-p6", "synth-p7" };
            await rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                foreach (string p in gone)
                {
                    c.Exec(tx, "INSERT INTO person_merges(from_person_id, into_person_id, merged_at_ms, actor) VALUES($p,'synth-p3',$t,'test')", ("$p", p), ("$t", clock.NowMs));
                    c.Exec(tx, "UPDATE person_canonical SET canonical_id='synth-p3' WHERE person_id=$p", ("$p", p));
                    ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.PersonMerge, p, "synth-p3", null, SourceKinds.Operator);
                }
            });
            // One of them has no cells of their own left to say where they wrote.
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM rollup_person_day WHERE person_id='synth-p5'"));
            clock.Advance(TimeSpan.FromMinutes(1));
            await DrainAsync();
            AssertScopeDaysMatchTheCorpus();
            Assert.Equal(0, Scalar<long>(rt.Stores.Intel, "SELECT COUNT(*) FROM rollup_person_day WHERE person_id IN ('synth-p4','synth-p5','synth-p6','synth-p7')"));
        }

        // ── I0262 ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AnIdentityThatMoved_IsStillFoundMoved_WhenMarkingItsCellsFailed()
        {
            await DrainAsync();
            string identity = Scalar<string>(rt.Stores.Corpus, "SELECT i.identity_id FROM identities i JOIN messages m ON m.author_identity_id=i.identity_id WHERE i.person_id='synth-p4' LIMIT 1");
            Task ChangedAsync(string person) => rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE identities SET person_id=$p WHERE identity_id=$i", ("$p", person), ("$i", identity));
                ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.IdentityUpsert, identity, person, null, SourceKinds.Operator);
            });
            await ChangedAsync("synth-p4");
            clock.Advance(TimeSpan.FromMinutes(1));
            await DrainAsync();
            Assert.Equal("\"synth-p4\"", Scalar<string>(rt.Stores.Intel, "SELECT value_json FROM rollup_state WHERE key=$k", ("$k", "identity:" + identity)));

            // It moves, and the write that marks what must be rebuilt fails.
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "CREATE TRIGGER fail_marks BEFORE INSERT ON rollup_dirty WHEN NEW.kind='person-all' BEGIN SELECT RAISE(ABORT, 'disk full'); END"));
            await ChangedAsync("synth-p5");
            clock.Advance(TimeSpan.FromMinutes(1));
            await driver.RunUntilIdleAsync(3_000);
            Assert.Contains(driver.Ran, r => r.State == "failed" && r.Error!.Contains("disk full"));
            driver.Ran.Clear();
            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DROP TRIGGER fail_marks"));
            clock.Advance(TimeSpan.FromHours(2));
            await DrainAsync();
            foreach (string person in new[] { "synth-p4", "synth-p5" })
                Assert.Equal(Scalar<long>(rt.Stores.Corpus, "SELECT COUNT(*) " + Humans + " AND i.person_id=$p", ("$p", person)),
                    Scalar<long?>(rt.Stores.Intel, "SELECT SUM(msgs) FROM rollup_person_day WHERE person_id=$p", ("$p", person)) ?? 0);
        }

        // ── I0261 ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ACardWhoseChangeWasThrownAwayUnread_IsBuiltByTheNextDaysPass()
        {
            await DrainAsync();
            string conversation = Scalar<string>(rt.Stores.Corpus, "SELECT conversation_id FROM conversations WHERE guild_id IS NOT NULL ORDER BY conversation_id LIMIT 1");
            string guild = Scalar<string>(rt.Stores.Corpus, "SELECT guild_id FROM conversations WHERE conversation_id=$c", ("$c", conversation));
            // The state projections are left in when the outbox was trimmed before they read it: no card, and nothing saying one is due.
            await rt.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "DELETE FROM read_models WHERE (model_id=$c AND key=$ck) OR (model_id=$g AND key=$gk)",
                    ("$c", ProjectionModule.ConversationCard), ("$ck", conversation), ("$g", ProjectionModule.GuildCard), ("$gk", guild));
                c.Exec(tx, "DELETE FROM rollup_changes");
            });
            Assert.Null(rt.Host.ReadModels.Get(ProjectionModule.ConversationCard, conversation));
            clock.Advance(TimeSpan.FromHours(25));
            await DrainAsync();
            Assert.NotNull(rt.Host.ReadModels.Get(ProjectionModule.ConversationCard, conversation));
            Assert.NotNull(rt.Host.ReadModels.Get(ProjectionModule.GuildCard, guild));
        }

        // ── I0264, I0260 ─────────────────────────────────────────────────────────

        [Fact]
        public async Task ThePeopleWhoAreOnePerson_AreFoundFromAnIndex_AndAreTheSamePeople()
        {
            await rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE person_canonical SET canonical_id='synth-p3' WHERE person_id IN ('synth-p4','synth-p6')");
                c.Exec(tx, "DELETE FROM person_canonical WHERE person_id='synth-p8'");
            });
            using var corpus = rt.Stores.Corpus.OpenRead();
            foreach (string person in corpus.Query(null, "SELECT person_id FROM persons", r => r.GetString(0)).Append("nobody"))
                Assert.Equal(corpus.Query(null, """
                        SELECT i.identity_id FROM identities i LEFT JOIN person_canonical pc ON pc.person_id=i.person_id WHERE COALESCE(pc.canonical_id, i.person_id)=$p ORDER BY 1
                        """, r => r.GetString(0), ("$p", person)),
                    RollupModule.IdentitiesOf(corpus, person).OrderBy(i => i, StringComparer.Ordinal));
            Assert.Empty(RollupModule.IdentitiesOf(corpus, "synth-p4"));
            Assert.Single(RollupModule.IdentitiesOf(corpus, "synth-p8"));

            var plan = corpus.Query(null, $"EXPLAIN QUERY PLAN SELECT identity_id FROM identities WHERE person_id IN ({RollupModule.PersonIdsSql})", r => r.GetString(3), ("$p", "synth-p3"));
            Assert.Contains(plan, l => l.Contains("SEARCH identities"));
            Assert.DoesNotContain(plan, l => l.StartsWith("SCAN identities") || l.StartsWith("SCAN person_canonical"));
        }

        [Fact]
        public async Task AMergedPersonsDossier_HasEveryAccount_AndANameWhenTheyWereGivenNone()
        {
            await rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE person_canonical SET canonical_id='synth-p3' WHERE person_id='synth-p0'");
                c.Exec(tx, "UPDATE persons SET display_name=NULL WHERE person_id='synth-p3'");
            });
            await rt.Host.Modules.OfType<ProjectionModule>().Single().ProjectAsync("person", "synth-p3", default);
            using var doc = JsonDocument.Parse(rt.Host.ReadModels.Get(ProjectionModule.Dossier, "synth-p3")!.BodyJson);
            Assert.Equal(Scalar<long>(rt.Stores.Corpus, "SELECT COUNT(*) FROM identities WHERE person_id IN ('synth-p0','synth-p3')"), doc.RootElement.GetProperty("identities").GetArrayLength());
            Assert.True(doc.RootElement.GetProperty("isSelf").GetBoolean());
            string name = doc.RootElement.GetProperty("displayName").GetString()!;
            Assert.Equal(1, Scalar<long>(rt.Stores.Corpus, """
                SELECT COUNT(DISTINCT n.value) FROM identity_names n JOIN identities i ON i.identity_id=n.identity_id WHERE i.person_id IN ('synth-p0','synth-p3') AND n.valid_to_ms IS NULL AND n.value=$v
                """, ("$v", name)));
        }
    }
}
