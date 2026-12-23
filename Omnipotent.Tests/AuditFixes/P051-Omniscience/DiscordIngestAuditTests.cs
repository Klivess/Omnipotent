using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniscienceCapture;
using Omnipotent.Services.OmniscienceCapture.Domain;
using Omnipotent.Services.OmniscienceCapture.Ingest;
using Omnipotent.Services.OmniscienceCapture.Ingest.Discord;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using OmniscienceService = Omnipotent.Services.OmniscienceCapture.OmniscienceCapture;

namespace Omnipotent.Tests.AuditFixes.P051_Omniscience
{
    /// <summary>
    /// The Discord backfiller, ingester and gateway against a scripted Discord (an HttpMessageHandler, and
    /// a loopback websocket for the gateway) and a real migrated database.
    /// </summary>
    public class DiscordIngestAuditTests : IDisposable
    {
        private readonly string dbPath;
        private readonly OmniscienceDb db;
        private readonly OmniscienceService service;

        public DiscordIngestAuditTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), "omniscience_p051d_" + Guid.NewGuid().ToString("N") + ".db");
            db = new OmniscienceDb(dbPath);
            db.Migrate();

            // Just enough of the service for its log calls to work.
            var logger = new OmniLogging();
            SetField(typeof(OmniService), logger, "ServiceActive", true);
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            SetField(typeof(OmniServiceManager), manager, "logger", logger);
            service = (OmniscienceService)RuntimeHelpers.GetUninitializedObject(typeof(OmniscienceService));
            SetField(typeof(OmniService), service, "serviceManager", manager);
        }

        private static void SetField(Type type, object target, string name, object value) =>
            type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(target, value);

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dbPath);
            try { File.Delete(dbPath); } catch { }
        }

        private void Exec(string sql)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private object? Scalar(string sql)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }

        private long StoredMessages(string channelId) =>
            Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM messages WHERE conversation_id='discord:{channelId}'"));

        /// <summary>A Discord account with DM channels, answering the REST calls the backfiller makes.</summary>
        private sealed class FakeDiscord : HttpMessageHandler
        {
            public readonly ConcurrentDictionary<string, (int Type, List<long> Messages)> Dms = new();
            public readonly ConcurrentDictionary<string, HttpStatusCode> Failing = new();
            public readonly ConcurrentQueue<string> Requests = new();
            public Func<string, Task>? BeforeReply;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                string path = request.RequestUri!.AbsolutePath.Replace("/api/v9", "");
                Requests.Enqueue(request.RequestUri.PathAndQuery);
                if (BeforeReply != null) await BeforeReply(path);
                ct.ThrowIfCancellationRequested();
                if (path == "/users/@me/guilds") return Json(new JArray());
                if (path == "/users/@me/channels")
                    return Json(new JArray(Dms.Select(kv => new JObject(
                        new JProperty("id", kv.Key), new JProperty("type", kv.Value.Type),
                        new JProperty("last_message_id", kv.Value.Messages.Count == 0 ? null : kv.Value.Messages.Max().ToString()),
                        new JProperty("recipients", new JArray(new JObject(new JProperty("id", "900"), new JProperty("username", "pal"))))))));

                string channel = path.Split('/')[2];
                if (Failing.TryGetValue(channel, out var status)) return new HttpResponseMessage(status);
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                IEnumerable<long> page = Dms[channel].Messages;
                if (query["after"] is string after) page = page.Where(id => id > long.Parse(after)).OrderBy(id => id).Take(100);
                else
                {
                    if (query["before"] is string before) page = page.Where(id => id < long.Parse(before));
                    page = page.OrderByDescending(id => id).Take(100);
                }
                return Json(new JArray(page.OrderByDescending(id => id).Select(id => new JObject(
                    new JProperty("id", id.ToString()), new JProperty("channel_id", channel), new JProperty("content", "message " + id),
                    new JProperty("timestamp", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(id).ToString("o")),
                    new JProperty("author", new JObject(new JProperty("id", "900"), new JProperty("username", "pal")))))));
            }

            private static HttpResponseMessage Json(JToken body) =>
                new(HttpStatusCode.OK) { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") };
        }

        private DiscordHistoryBackfiller Backfiller(FakeDiscord discord)
        {
            var http = new HttpClient(discord);
            return new DiscordHistoryBackfiller(service, db, new DiscordRestClient(http, "t"), new IngestPipeline(service, db, http), "s1");
        }

        private void AddSource() =>
            Exec("INSERT INTO harvest_sources(source_id, platform, label, status, added_at) VALUES('s1','discord','test','active',1)");

        [Fact]
        public async Task Backfill_FetchesWhatWasSentWhileDown_InFinishedAndPreviouslyEmptyChannels()
        {
            AddSource();
            var discord = new FakeDiscord();
            discord.Dms["1"] = (1, new List<long> { 10, 11, 12 });
            discord.Dms["2"] = (1, new List<long>());
            await Backfiller(discord).RunAsync(CancellationToken.None);
            Assert.Equal(3, StoredMessages("1"));
            Assert.Equal(1L, Scalar("SELECT fully_backfilled FROM ingest_cursors WHERE conversation_id='discord:1'"));

            // Sent while the server was off: more than a page in one channel, the first ever in the other.
            discord.Dms["1"].Messages.AddRange(Enumerable.Range(100, 130).Select(i => (long)i));
            discord.Dms["2"].Messages.AddRange(new long[] { 50, 51 });
            await Backfiller(discord).RunAsync(CancellationToken.None);

            Assert.Equal(133, StoredMessages("1"));
            Assert.Equal(2, StoredMessages("2"));
            Assert.Equal("229", Scalar("SELECT latest_message_id FROM ingest_cursors WHERE conversation_id='discord:1'"));

            // Nothing new: listing the channels is enough, no channel is read again.
            discord.Requests.Clear();
            await Backfiller(discord).RunAsync(CancellationToken.None);
            Assert.DoesNotContain(discord.Requests, r => r.Contains("/messages"));
        }

        [Fact]
        public async Task Backfill_CursorFromBeforeForwardPaging_CatchesUpFromTheNewestStoredMessage()
        {
            AddSource();
            var discord = new FakeDiscord();
            discord.Dms["1"] = (1, new List<long> { 10, 11 });
            await Backfiller(discord).RunAsync(CancellationToken.None);
            Exec("UPDATE ingest_cursors SET latest_message_id=NULL");
            discord.Dms["1"].Messages.Add(12);

            await Backfiller(discord).RunAsync(CancellationToken.None);
            Assert.Equal(3, StoredMessages("1"));
        }

        [Fact]
        public async Task Backfill_OneFailingDm_DoesNotSkipTheOthersOrStampAFullSync()
        {
            AddSource();
            var discord = new FakeDiscord();
            foreach (var id in new[] { "1", "2", "3" }) discord.Dms[id] = (1, new List<long> { long.Parse(id) * 10 });
            string failing = discord.Dms.Keys.First();
            discord.Failing[failing] = HttpStatusCode.BadGateway;
            await Backfiller(discord).RunAsync(CancellationToken.None);

            foreach (var id in discord.Dms.Keys) Assert.Equal(id == failing ? 0 : 1, StoredMessages(id));
            Assert.Null(Scalar("SELECT last_full_sync_at FROM harvest_sources WHERE source_id='s1'"));

            discord.Failing.Clear();
            await Backfiller(discord).RunAsync(CancellationToken.None);
            Assert.Equal(1, StoredMessages(failing));
            Assert.NotNull(Scalar("SELECT last_full_sync_at FROM harvest_sources WHERE source_id='s1'"));
        }

        [Fact]
        public async Task Backfill_RevokedToken_DoesNotMarkChannelsFinished()
        {
            AddSource();
            var discord = new FakeDiscord();
            discord.Dms["1"] = (1, new List<long> { 10 });
            discord.Failing["1"] = HttpStatusCode.Unauthorized;
            await Backfiller(discord).RunAsync(CancellationToken.None);

            Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM ingest_cursors WHERE fully_backfilled=1"));
            Assert.Null(Scalar("SELECT last_full_sync_at FROM harvest_sources WHERE source_id='s1'"));
        }

        [Fact]
        public async Task Backfill_CorrectsAGroupDmStoredAsDm()
        {
            AddSource();
            Exec(@"INSERT INTO conversations(conversation_id, platform, kind, channel_id, first_seen, last_seen)
                VALUES('discord:7','discord','dm','7',1,1)");
            var discord = new FakeDiscord();
            discord.Dms["7"] = (3, new List<long> { 10 });
            await Backfiller(discord).RunAsync(CancellationToken.None);
            Assert.Equal("group_dm", Scalar("SELECT kind FROM conversations WHERE conversation_id='discord:7'"));
        }

        [Fact]
        public async Task EventRecorder_ReactionTakenOffAndPutBack_KeepsAllThreeEvents()
        {
            var recorder = new DiscordEventRecorder(service, db);
            foreach (var name in new[] { "MESSAGE_REACTION_ADD", "MESSAGE_REACTION_REMOVE", "MESSAGE_REACTION_ADD" })
                for (int sensor = 0; sensor < 2; sensor++)
                    recorder.OnGatewayEvent(name, new JObject(new JProperty("user_id", "100"), new JProperty("message_id", "m1"),
                        new JProperty("emoji", new JObject(new JProperty("name", "x")))));
            await recorder.DisposeAsync();
            Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM reaction_events WHERE action='add'"));
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM reaction_events WHERE action='remove'"));
        }

        // The ingester's private running-source record, with a gateway that is never started.
        private (object Source, CancellationTokenSource Lifetime) AddRunningSource(DiscordIngester ingester, HttpClient http)
        {
            Type rsType = typeof(DiscordIngester).GetNestedType("RunningSource", BindingFlags.NonPublic)!;
            object rs = Activator.CreateInstance(rsType)!;
            var lifetime = new CancellationTokenSource();
            ((HarvestSourceRecord)rsType.GetProperty("Source")!.GetValue(rs)!).SourceId = "s1";
            rsType.GetProperty("Rest")!.SetValue(rs, new DiscordRestClient(http, "t"));
            rsType.GetProperty("Gateway")!.SetValue(rs, new DiscordGateway("t"));
            rsType.GetProperty("Token")!.SetValue(rs, lifetime.Token);
            object Field(string n) => typeof(DiscordIngester).GetField(n, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(ingester)!;
            ((System.Collections.IDictionary)Field("running"))["s1"] = rs;
            ((System.Collections.IDictionary)Field("sourceLifetimes"))["s1"] = lifetime;
            return (rs, lifetime);
        }

        [Fact]
        public async Task Backfill_RepeatedRequestsShareOneWalker_AndRemovingTheSourceStopsIt()
        {
            AddSource();
            var discord = new FakeDiscord();
            discord.Dms["1"] = (1, new List<long> { 10 });
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            discord.BeforeReply = _ => gate.Task;
            var http = new HttpClient(discord);
            var ingester = new DiscordIngester(service, db, new IngestPipeline(service, db, http), http, new DiscordEventRecorder(service, db));
            var (rs, _) = AddRunningSource(ingester, http);

            for (int i = 0; i < 4; i++) await ingester.RequestBackfillAsync("s1", CancellationToken.None);
            var backfill = (Task)rs.GetType().GetProperty("Backfill")!.GetValue(rs)!;
            for (int i = 0; i < 100 && discord.Requests.IsEmpty; i++) await Task.Delay(50);
            Assert.Single(discord.Requests);

            await ingester.RemoveSourceAsync("s1");
            gate.SetResult();
            await backfill.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(discord.Requests);
            Assert.Equal(0, StoredMessages("1"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ingester.RequestBackfillAsync("s1", CancellationToken.None));
        }

        [Fact(Timeout = 60_000)]
        public async Task Gateway_IdentifiesAgainAndKeepsDeliveringAfterDiscordDropsTheConnection()
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();

            int identifies = 0;
            var server = Task.Run(async () =>
            {
                for (int connection = 1; connection <= 2; connection++)
                {
                    var ws = (await (await listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
                    await Send(ws, "{\"op\":10,\"d\":{\"heartbeat_interval\":41250}}");
                    while (!(await Receive(ws)).Contains("\"op\":2")) { }
                    Interlocked.Increment(ref identifies);
                    await Send(ws, $"{{\"op\":0,\"t\":\"MESSAGE_CREATE\",\"s\":1,\"d\":{{\"id\":\"{connection}\"}}}}");
                    if (connection == 1) await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "reconnect", CancellationToken.None);
                }
            });

            var seen = new ConcurrentQueue<string>();
            await using var gateway = new DiscordGateway("t", new Uri($"ws://localhost:{port}/"));
            gateway.OnDispatch += (_, d) =>
            {
                seen.Enqueue(d.Value<string>("id")!);
                throw new InvalidOperationException("a failing handler must not end the subscription");
            };
            await gateway.StartAsync(CancellationToken.None);
            for (int i = 0; i < 300 && seen.Count < 2; i++) await Task.Delay(100);

            Assert.Equal(new[] { "1", "2" }, seen.ToArray());
            Assert.Equal(2, identifies);
            await server;
        }

        private static Task Send(WebSocket ws, string text) =>
            ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

        private static async Task<string> Receive(WebSocket ws)
        {
            var buffer = new byte[16384];
            var text = new StringBuilder();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                text.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
            } while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);
            return text.ToString();
        }
    }
}
