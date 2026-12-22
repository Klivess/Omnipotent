using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience;
using Omnipotent.Services.Omniscience.Deduction;

namespace Omnipotent.Tests.Omniscience
{
    /// <summary>
    /// Fresh-database migration chain v1→v9: every table the Tier-1 expansion relies on
    /// must exist, persons.tier must seed from person_profile_targets, and Migrate()
    /// must be idempotent (deploys re-run it on every startup).
    /// </summary>
    public class OmniscienceMigrationTests : IDisposable
    {
        private readonly string dbPath;
        private readonly OmniscienceDb db;

        public OmniscienceMigrationTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), "omniscience_test_" + Guid.NewGuid().ToString("N") + ".db");
            db = new OmniscienceDb(dbPath);
            db.Migrate();
        }

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dbPath);
            try { File.Delete(dbPath); } catch { }
        }

        [Fact]
        public void Migrate_FreshDb_ReachesLatestVersion()
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(12, Convert.ToInt32(cmd.ExecuteScalar()));
        }

        [Theory]
        [InlineData("persons")]
        [InlineData("messages")]
        [InlineData("presence_events")]
        [InlineData("typing_events")]
        [InlineData("reaction_events")]
        [InlineData("voice_sessions")]
        [InlineData("message_edits")]
        [InlineData("message_deletes")]
        [InlineData("identity_history")]
        [InlineData("radar_alerts")]
        [InlineData("omniscience_meta")]
        [InlineData("message_embeddings")]
        [InlineData("extraction_results")]
        [InlineData("extraction_cursors")]
        [InlineData("qa_pairs")]
        [InlineData("name_usages")]
        [InlineData("stimulus_reply_pairs")]
        [InlineData("person_facts")]
        [InlineData("entities")]
        [InlineData("entity_relationships")]
        [InlineData("entity_merge_suggestions")]
        [InlineData("hypotheses")]
        [InlineData("open_questions")]
        [InlineData("profile_changelogs")]
        [InlineData("target_suggestions")]
        [InlineData("replica_fidelity_runs")]
        [InlineData("watchlists")]
        [InlineData("person_link_suggestions")]
        [InlineData("person_message_counts")]
        [InlineData("conversation_message_counts")]
        [InlineData("replica_era_profiles")]
        [InlineData("replica_feedback")]
        [InlineData("workspace_saved_queries")]
        [InlineData("workspace_query_history")]
        [InlineData("workspace_notes")]
        [InlineData("workspace_pins")]
        public void Migrate_CreatesExpectedTable(string table)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$t";
            cmd.Parameters.AddWithValue("$t", table);
            Assert.NotNull(cmd.ExecuteScalar());
        }

        [Fact]
        public void Migrate_AddsTierColumnDefaultingToArchive()
        {
            using var conn = db.Open();
            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = "INSERT INTO persons(person_id, display_name, created_at, updated_at) VALUES('p1','Test',0,0)";
                ins.ExecuteNonQuery();
            }
            using var get = conn.CreateCommand();
            get.CommandText = "SELECT tier FROM persons WHERE person_id='p1'";
            Assert.Equal("archive", get.ExecuteScalar());
        }

        [Fact]
        public void Migrate_AddsEvidenceAndEraColumnsToProfiles()
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('personality_profiles') WHERE name IN ('evidence_json','era')";
            Assert.Equal(2L, cmd.ExecuteScalar());
        }

        [Fact]
        public void Migrate_AddsTemporalReplicaAndWorkspaceColumns()
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT
                (SELECT COUNT(*) FROM pragma_table_info('replica_chats') WHERE name IN ('as_of_at','context_kind','summary','summary_through_message_id')),
                (SELECT COUNT(*) FROM pragma_table_info('replica_chat_messages') WHERE name IN ('as_of_at','context_kind','evidence_json','style_json','generation_version')),
                (SELECT COUNT(*) FROM pragma_table_info('replica_fidelity_runs') WHERE name IN ('method','metadata_json'))";
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal(4, r.GetInt32(0));
            Assert.Equal(5, r.GetInt32(1));
            Assert.Equal(2, r.GetInt32(2));
        }

        [Fact]
        public void Migrate_IsIdempotent()
        {
            db.Migrate(); // second run must not throw (ALTER TABLE is version-guarded)
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(12, Convert.ToInt32(cmd.ExecuteScalar()));
        }

        [Fact]
        public void TierSeeding_PromotesExistingProfileTargets()
        {
            // A database as v4 left it (no tiers yet), with an enabled target, a disabled one and
            // a person who is no target, migrated the rest of the way.
            string seededPath = Path.Combine(Path.GetTempPath(), "omniscience_seed_" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                var seeded = new OmniscienceDb(seededPath);
                seeded.MigrateTo(4);
                using (var conn = seeded.Open())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('persons') WHERE name='tier'";
                    Assert.Equal(0L, cmd.ExecuteScalar());
                    cmd.CommandText = @"INSERT INTO persons(person_id, display_name, created_at, updated_at) VALUES('pt','T',0,0),('off','O',0,0),('none','N',0,0);
                        INSERT INTO person_profile_targets(person_id, enabled, added_at, updated_at) VALUES('pt',1,0,0),('off',0,0,0);";
                    cmd.ExecuteNonQuery();
                }

                seeded.Migrate();
                using (var conn = seeded.Open())
                using (var get = conn.CreateCommand())
                {
                    get.CommandText = "SELECT group_concat(person_id || '=' || tier, ' ') FROM (SELECT person_id, tier FROM persons ORDER BY person_id)";
                    Assert.Equal("none=archive off=archive pt=tracked", get.ExecuteScalar());
                    get.CommandText = "PRAGMA user_version;";
                    Assert.Equal(12, Convert.ToInt32(get.ExecuteScalar()));
                }
            }
            finally
            {
                TestSqlitePools.ClearUnder(seededPath);
                try { File.Delete(seededPath); } catch { }
            }
        }

        [Fact]
        public void UpsertFact_ReEvidencedFact_BumpsConfidenceInsteadOfDuplicating()
        {
            using var conn = db.Open();
            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = "INSERT INTO persons(person_id, display_name, created_at, updated_at) VALUES('pf','F',0,0)";
                ins.ExecuteNonQuery();
            }

            using (var tx = conn.BeginTransaction())
            {
                GraphAssembler.UpsertFact(conn, tx, "pf", "location", "Lives in Leeds", 0.6, "dm", new JArray("discord:1"), 1000, "extraction", null);
                GraphAssembler.UpsertFact(conn, tx, "pf", "location", "lives in leeds!", 0.6, "server", new JArray("discord:2"), 2000, "extraction", null);
                tx.Commit();
            }

            using var count = conn.CreateCommand();
            count.CommandText = "SELECT COUNT(*), MAX(confidence) FROM person_facts WHERE person_id='pf' AND status='active'";
            using var r = count.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal(1, r.GetInt32(0));            // normalised duplicate folded in
            Assert.True(r.GetDouble(1) > 0.6);          // confidence bumped on re-evidence
        }
    }
}
