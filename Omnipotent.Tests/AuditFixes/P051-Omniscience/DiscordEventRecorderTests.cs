using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniscienceCapture;
using Omnipotent.Services.OmniscienceCapture.Domain;
using Omnipotent.Services.OmniscienceCapture.Ingest.Discord;
using System.Runtime.CompilerServices;
using OmniscienceService = Omnipotent.Services.OmniscienceCapture.OmniscienceCapture;

namespace Omnipotent.Tests.AuditFixes.P051_Omniscience
{
    /// <summary>
    /// Discord event dedupe against a real migrated database. The service is an uninitialised shell: its log calls
    /// fault quietly.
    /// </summary>
    public class DiscordEventRecorderTests : IDisposable
    {
        private readonly string dbPath;
        private readonly OmniscienceDb db;
        private readonly OmniscienceService service;

        public DiscordEventRecorderTests()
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
