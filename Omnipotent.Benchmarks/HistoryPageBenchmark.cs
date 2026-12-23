using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniscienceCapture;
using Omnipotent.Services.OmniscienceCapture.Ingest;
using Omnipotent.Services.OmniscienceCapture.Ingest.Discord;
using CaptureService = Omnipotent.Services.OmniscienceCapture.OmniscienceCapture;

namespace Omnipotent.Benchmarks;

/// <summary>Discord history written to the capture database: 50 pages of 100 messages of a group chat, without Discord and without the pauses between pages.</summary>
public sealed class HistoryPageBenchmark : IBenchmark
{
    private const int Pages = 50, PerPage = 100, Recipients = 9;
    private readonly List<JArray> pages = new();
    private OmniscienceDb db = null!;
    private HttpClient http = null!;
    private Func<JArray, Task> store = null!;

    public string Name => "data/omniscience-capture/store-50-pages";
    public string DataSize => $"{Pages} pages of {PerPage} new messages, a group chat with {Recipients} recipients";
    public int WarmIterations => 5;

    public Task SetupAsync(string workDirectory)
    {
        db = new OmniscienceDb(Path.Combine(workDirectory, "capture.db"));
        db.Migrate();
        http = new HttpClient();
        var service = (CaptureService)RuntimeHelpers.GetUninitializedObject(typeof(CaptureService));
        var backfiller = new DiscordHistoryBackfiller(service, db, new DiscordRestClient(http, "bench"), new IngestPipeline(service, db, http), "bench");

        static JObject User(int i) => new(new JProperty("id", (9000 + i).ToString()), new JProperty("username", "user" + i), new JProperty("global_name", "User " + i));
        var channel = new JObject(new JProperty("id", "77"), new JProperty("type", 3), new JProperty("name", "room"), new JProperty("recipients", new JArray(Enumerable.Range(0, Recipients).Select(User))));
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        // The step between Discord's answer and the cursor. It is private: run whole, the 550 ms pause per page would be all there is to see.
        MethodInfo method = typeof(DiscordHistoryBackfiller).GetMethod("IngestPageAsync", hidden)!;
        Type refType = typeof(DiscordHistoryBackfiller).GetNestedType("ChannelRef", BindingFlags.NonPublic)!;
        object channelRef = Activator.CreateInstance(refType)!;
        refType.GetField("Channel", hidden)!.SetValue(channelRef, channel);
        store = page => (Task)method.Invoke(backfiller, new[] { page, channelRef, "group_dm", "room", (object)CancellationToken.None })!;

        long newest = 1_300_000_000_000_000_000;
        for (int p = 0; p < Pages * (WarmIterations + 1); p++)
        {
            var page = new JArray();
            for (int i = 0; i < PerPage; i++, newest -= 4096)
                page.Add(new JObject(new JProperty("id", newest.ToString()), new JProperty("channel_id", "77"), new JProperty("content", new string('x', 80)),
                    new JProperty("timestamp", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(-(p * PerPage + i)).ToString("o")), new JProperty("author", User(i % Recipients))));
            pages.Add(page);
        }
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration)
    {
        foreach (var page in pages.Skip(iteration * Pages).Take(Pages)) await store(page);
    }

    public Task<string> OutputDigestAsync()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.message_id || m.conversation_id || i.platform_user_id || i.display_name || m.sent_at || m.content || m.raw_json
            FROM messages m JOIN platform_identities i ON i.identity_id = m.author_identity_id
            UNION ALL SELECT 'identities ' || COUNT(*) FROM platform_identities UNION ALL SELECT 'names ' || COUNT(*) FROM identity_alt_names ORDER BY 1
            """;
        var all = new StringBuilder();
        using var r = cmd.ExecuteReader();
        while (r.Read()) all.Append(r.GetString(0)).Append('\n');
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(all.ToString())));
    }

    public Task CleanupAsync()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }
}
