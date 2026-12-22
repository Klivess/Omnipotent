using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience;
using Omnipotent.Services.Omniscience.Deduction;
using Omnipotent.Services.Omniscience.Domain;
using Omnipotent.Services.Omniscience.Ingest.Discord;
using System.Runtime.CompilerServices;
using OmniscienceService = Omnipotent.Services.Omniscience.Omniscience;

namespace Omnipotent.Tests.AuditFixes.P051_Omniscience
{
    /// <summary>
    /// Graph assembly, identity linking, hypothesis watching and Discord event dedupe against a real
    /// migrated database. The service is an uninitialised shell: its log calls fault quietly, and an
    /// awaited one (the run summary) throws after the work is done, which the tests tolerate.
    /// </summary>
    public class OmniscienceDeductionAuditTests : IDisposable
    {
        private readonly string dbPath;
        private readonly OmniscienceDb db;
        private readonly OmniscienceService service;

        public OmniscienceDeductionAuditTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), "omniscience_p051_" + Guid.NewGuid().ToString("N") + ".db");
            db = new OmniscienceDb(dbPath);
            db.Migrate();
            service = (OmniscienceService)RuntimeHelpers.GetUninitializedObject(typeof(OmniscienceService));
        }

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dbPath);
            try { File.Delete(dbPath); } catch { }
        }

        private void Exec(string sql, params (string Name, object? Value)[] args)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        private object? Scalar(string sql, params (string Name, object? Value)[] args)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            return cmd.ExecuteScalar();
        }

        private void AddPerson(string personId, string name, string tier, string identityId, string platform, string platformUserId)
        {
            Exec("INSERT INTO persons(person_id, display_name, created_at, updated_at, tier) VALUES($p,$n,1,1,$t)",
                ("$p", personId), ("$n", name), ("$t", tier));
            Exec(@"INSERT INTO platform_identities(identity_id, person_id, platform, platform_user_id, platform_username, display_name)
                VALUES($i,$p,$pl,$u,$n,$n)", ("$i", identityId), ("$p", personId), ("$pl", platform), ("$u", platformUserId), ("$n", name));
        }

        private static async Task RunIgnoringSummaryLog(Func<Task> run)
        {
            try { await run(); }
            catch (NullReferenceException) { /* the summary ServiceLog has no service manager here */ }
        }

        [Fact]
        public async Task GraphWindow_OneMalformedFact_KeepsTheRestAndMarksApplied()
        {
            AddPerson("p1", "Sam", "tracked", "id1", "discord", "100");
            var payload = new JObject(
                new JProperty("participants", new JObject(new JProperty("A", "id1"))),
                new JProperty("message_ids", new JObject(new JProperty("1", new JObject(new JProperty("id", "discord:9"), new JProperty("at", 5000L))))),
                new JProperty("extraction", new JObject(new JProperty("facts", new JArray(
                    new JObject(new JProperty("subject", new JArray("A", "B")), new JProperty("fact", "Lives in two places at once"), new JProperty("category", "location")),
                    new JObject(new JProperty("subject", "A"), new JProperty("fact", "Studies medicine at Leeds"), new JProperty("category", "education"),
                        new JProperty("confidence", "high"), new JProperty("evidence", new JArray(1))))))));
            Exec(@"INSERT INTO extraction_results(window_id, conversation_id, window_start_sent_at, window_end_sent_at, message_count, extracted_at, status, payload_json)
                VALUES('w1','discord:1',0,0,1,1,'ok',$p)", ("$p", payload.ToString()));

            var graph = new GraphAssembler(service, db);
            await RunIgnoringSummaryLog(() => graph.RunAsync(CancellationToken.None));

            Assert.Equal(1L, Scalar("SELECT graph_applied FROM extraction_results WHERE window_id='w1'"));
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM person_facts WHERE person_id='p1' AND fact_text='Studies medicine at Leeds'"));
        }

        [Fact]
        public async Task GraphWindow_Unparseable_IsMarkedFailedNotLeftToClogBatches()
        {
            Exec(@"INSERT INTO extraction_results(window_id, conversation_id, window_start_sent_at, window_end_sent_at, message_count, extracted_at, status, payload_json)
                VALUES('bad','discord:1',0,0,1,1,'ok','{not json')");
            var graph = new GraphAssembler(service, db);
            await RunIgnoringSummaryLog(() => graph.RunAsync(CancellationToken.None));
            Assert.Equal(2L, Scalar("SELECT graph_applied FROM extraction_results WHERE window_id='bad'"));
        }

        [Fact]
        public async Task ConfidenceDecay_RepeatedRuns_DoNotCompound()
        {
            long ancient = DateTimeOffset.UtcNow.AddDays(-400).ToUnixTimeMilliseconds();
            Exec(@"INSERT INTO person_facts(fact_id, person_id, category, fact_text, confidence, status, last_evidence_at, extracted_by, created_at, updated_at)
                VALUES('f1','p1','location','Lives in Leeds',0.6,'active',$at,'extraction',1,1)", ("$at", ancient));

            var graph = new GraphAssembler(service, db);
            for (int i = 0; i < 20; i++)
                await RunIgnoringSummaryLog(() => graph.RunAsync(CancellationToken.None));

            double conf = Convert.ToDouble(Scalar("SELECT confidence FROM person_facts WHERE fact_id='f1'"));
            Assert.Equal("active", Scalar("SELECT status FROM person_facts WHERE fact_id='f1'"));
            // One day's decay on the first run; the next 19 runs moments later add almost nothing.
            Assert.InRange(conf, 0.6 * 0.93 - 0.001, 0.6 * 0.93 + 0.001);
        }

        [Fact]
        public void UpsertFact_ReEvidencedDecayedFact_IsRevivedNotDuplicated()
        {
            Exec(@"INSERT INTO person_facts(fact_id, person_id, category, fact_text, confidence, status, extracted_by, created_at, updated_at)
                VALUES('f1','p1','location','Lives in Leeds',0.2,'decayed','extraction',1,1)");
            using (var conn = db.Open())
            using (var tx = conn.BeginTransaction())
            {
                GraphAssembler.UpsertFact(conn, tx, "p1", "location", "lives in leeds", 0.6, "dm", new JArray("discord:5"), 9000, "extraction", null);
                tx.Commit();
            }
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM person_facts WHERE person_id='p1'"));
            Assert.Equal("active", Scalar("SELECT status FROM person_facts WHERE fact_id='f1'"));
        }

        [Fact]
        public async Task IdentityLinks_ArchivePersonSortingBelowAnchor_IsStillScored()
        {
            // Anchor id sorts above the archive id: the old "a < b" skip never scored this pair.
            AddPerson("ffff", "Sarah Jones", "tracked", "idA", "whatsapp", "447700900000");
            AddPerson("1111", "Sarah Jones", "archive", "idB", "discord", "200");
            var style = new JObject(new JProperty("lowercase_start_rate", 0.4), new JProperty("avg_message_chars", 40.0)).ToString();
            foreach (var p in new[] { "ffff", "1111" })
                Exec(@"INSERT INTO person_statistics(person_id, module_name, module_version, computed_at, payload_json)
                    VALUES($p,'stylometry',1,1,$j)", ("$p", p), ("$j", style));

            var engine = new IdentityLinkEngine(service, db);
            await RunIgnoringSummaryLog(() => engine.RunAsync(CancellationToken.None));

            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM person_link_suggestions WHERE person_id_a='1111' AND person_id_b='ffff'"));
        }

        private static HarvestedMessage Message(string id, string authorUserId, string content, DateTime sentAt) => new()
        {
            Platform = "discord",
            PlatformMessageId = id,
            SentAt = sentAt,
            Content = content,
            ChannelId = "c1",
            Author = new HarvestedIdentity { Platform = "discord", PlatformUserId = authorUserId },
        };

        [Fact]
        public async Task HypothesisWatcher_TakesOnlyLiveWholeWordMessagesFromThePerson()
        {
            AddPerson("p1", "Sam", "tracked", "id1", "discord", "100");
            AddPerson("p2", "Other", "archive", "id2", "discord", "200");
            Exec(@"INSERT INTO hypotheses(hypothesis_id, person_id, statement, confirm_query, status, created_at)
                VALUES('h1','p1','Sam started a new job','new job',  'open',1)");

            var watcher = new HypothesisWatcher(service, db);
            var now = DateTime.UtcNow;
            watcher.InspectMessage(Message("1", "200", "I got a new job today, finally", now));               // someone else
            watcher.InspectMessage(Message("2", "100", "my new job starts on monday", now.AddDays(-30)));      // backfill
            watcher.InspectMessage(Message("3", "100", "renewal of the jobs board", now));                     // substrings only
            watcher.InspectMessage(Message("4", "100", "starting the new job on monday!", now));              // the real one

            string? evidence = null;
            for (int i = 0; i < 50 && evidence == null; i++)
            {
                await Task.Delay(100);
                evidence = Scalar("SELECT evidence_json FROM hypotheses WHERE hypothesis_id='h1'") as string;
            }
            Assert.NotNull(evidence);
            Assert.Equal(new[] { "discord:4" }, JArray.Parse(evidence!).Select(t => t.ToString()).ToArray());
        }

        [Fact]
        public async Task EventRecorder_SameEventFromTwoSensors_IsStoredOnce()
        {
            var recorder = new DiscordEventRecorder(service, db);
            var typing = new JObject(new JProperty("user_id", "100"), new JProperty("channel_id", "c1"), new JProperty("timestamp", 1_700_000_000L));
            var reaction = new JObject(new JProperty("user_id", "100"), new JProperty("message_id", "m1"), new JProperty("channel_id", "c1"),
                new JProperty("emoji", new JObject(new JProperty("name", "x"))));
            var delete = new JObject(new JProperty("id", "m2"), new JProperty("channel_id", "c1"));
            for (int sensor = 0; sensor < 2; sensor++)
            {
                recorder.OnGatewayEvent("TYPING_START", (JObject)typing.DeepClone());
                recorder.OnGatewayEvent("MESSAGE_REACTION_ADD", (JObject)reaction.DeepClone());
                recorder.OnGatewayEvent("MESSAGE_DELETE", (JObject)delete.DeepClone());
            }
            await recorder.DisposeAsync();

            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM typing_events"));
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM reaction_events"));
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM message_deletes"));
        }

        [Theory]
        [InlineData("9", "10", -1)]
        [InlineData("1200000000000000000", "999999999999999999", 1)]
        [InlineData("42", "42", 0)]
        public void Snowflakes_CompareNumerically(string a, string b, int expected)
        {
            Assert.Equal(expected, Math.Sign(DiscordHistoryBackfiller.CompareSnowflakes(a, b)));
        }
    }
}
