using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience;
using Omnipotent.Services.Omniscience.Replica;
using Omnipotent.Services.Omniscience.Scheduling;
using Omnipotent.Services.Omniscience.Workspace;

namespace Omnipotent.Tests.AuditFixes.P087Omniscience;

public sealed class WorkspaceAndSchedulerTests : IDisposable
{
    private const long Day = 86_400_000;
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omniscience_p087_ws_" + Guid.NewGuid().ToString("N") + ".db");
    private readonly OmniscienceDb db;
    private readonly WorkspaceExplorer explorer;
    private readonly long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public WorkspaceAndSchedulerTests()
    {
        db = new OmniscienceDb(dbPath);
        db.Migrate();
        explorer = new WorkspaceExplorer(db);
        Run(@"INSERT INTO persons(person_id,display_name,tier,created_at,updated_at) VALUES('p1','=1+1','tracked',0,0);
INSERT INTO platform_identities(identity_id,person_id,platform,platform_user_id) VALUES('i1','p1','test','u1');
INSERT INTO conversations(conversation_id,platform,kind,channel_id,title) VALUES('c1','test','dm','c1','Chat'),('c2','other','guild','c2','Room');");
    }

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dbPath);
        try { File.Delete(dbPath); } catch { }
    }

    // ── Search by date alone ──

    [Fact]
    public void DateOnlySearch_PagesThroughEverythingNewestFirst()
    {
        var random = new Random(5);
        var sent = Enumerable.Range(0, 120).Select(i => now - (long)(Math.Pow(random.NextDouble(), 3) * 3000 * Day) - i - 1).ToArray();
        for (int i = 0; i < sent.Length; i++) Message($"m{i}", i % 3 == 0 ? "c2" : "c1", sent[i], "text " + i);
        long from = now - 2000 * Day;
        var expected = sent.Select((at, i) => (Id: $"m{i}", At: at, i)).Where(m => m.At >= from).OrderByDescending(m => m.At).ToList();

        var seen = new List<string>();
        for (int offset = 0; ; offset += 25)
        {
            var page = explorer.SearchMessages(new JObject { ["from"] = from }, 25, offset);
            seen.AddRange(((JArray)page["items"]!).Select(m => m.Value<string>("message_id")!));
            if (!page.Value<bool>("has_more")) break;
        }
        Assert.Equal(expected.Select(m => m.Id), seen);

        var rooms = explorer.SearchMessages(new JObject { ["to"] = now, ["contextKind"] = "guild", ["platform"] = "all" }, 200, 0);
        Assert.Equal(40, ((JArray)rooms["items"]!).Count);
        Assert.All((JArray)rooms["items"]!, m => Assert.Equal("c2", m.Value<string>("conversation_id")));
        Assert.Empty((JArray)explorer.SearchMessages(new JObject { ["from"] = from, ["platform"] = "none" }, 25, 0)["items"]!);
        Assert.Empty((JArray)explorer.SearchMessages(new JObject { ["from"] = now + Day }, 25, 0)["items"]!);
    }

    [Fact]
    public void WordsWithOnlyADate_NeedARangeThatCanBeRead()
    {
        Message("near", "c1", now - 10 * Day, "the library card");
        Message("far", "c1", now - 200 * Day, "the library book");

        var hits = explorer.SearchMessages(new JObject { ["q"] = "library", ["from"] = now - 90 * Day }, 20, 0);
        Assert.Equal("near", Assert.Single((JArray)hits["items"]!).Value<string>("message_id"));
        hits = explorer.SearchMessages(new JObject { ["q"] = "library", ["from"] = now - 220 * Day, ["to"] = now - 150 * Day }, 20, 0);
        Assert.Equal("far", Assert.Single((JArray)hits["items"]!).Value<string>("message_id"));

        foreach (var wide in new[] { new JObject { ["from"] = 0 }, new JObject { ["from"] = long.MinValue }, new JObject { ["to"] = now }, new JObject { ["from"] = 0, ["to"] = now } })
        {
            wide["q"] = "library";
            Assert.Throws<ArgumentException>(() => explorer.SearchMessages(wide, 20, 0));
            Assert.Throws<ArgumentException>(() => explorer.MessagesCsv(wide));
            wide["personId"] = "p1"; // a person bounds it: any dates will do
            explorer.SearchMessages(wide, 20, 0);
        }
    }

    [Fact]
    public void DateOnlySearch_ReadsOnlyTheNewestStretch_HoweverWideTheDatesAre()
    {
        // 20,000 messages, one an hour, over 800 days and ten conversations.
        Run($@"WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i<9) INSERT INTO conversations(conversation_id,platform,kind,channel_id) SELECT 'h'||i,'test','dm','h'||i FROM n;
WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<20000)
INSERT INTO messages(message_id,platform,platform_message_id,conversation_id,author_identity_id,sent_at,content,captured_at)
SELECT 'b'||i,'test','b'||i,'h'||(i%10),'i1',{now}-i*3600000,'text',0 FROM n;");

        long narrow = Steps(new JObject { ["from"] = now - 2 * Day, ["to"] = now }, 10);
        Assert.InRange(narrow, 100, 20_000); // the counter works, and a page is far less than the table
        foreach (var wide in new[] { new JObject { ["from"] = 0 }, new JObject { ["to"] = now }, new JObject { ["from"] = 0, ["to"] = now } })
            Assert.InRange(Steps(wide, 10), 1, narrow * 2);

        // Words too stop at the stretch that fills the page.
        long words = Steps(new JObject { ["q"] = "text", ["from"] = now - 90 * Day, ["to"] = now }, 10);
        Assert.InRange(words, 1, narrow * 2);
    }

    /// <summary>SQLite's own count of the work a search does, over every statement it runs.</summary>
    private long Steps(JObject filters, int limit)
    {
        long steps = 0;
        using var conn = db.Open();
        SQLitePCL.raw.sqlite3_progress_handler(conn.Handle, 1, _ => { steps++; return 0; }, null);
        try { Assert.Equal(limit, ((JArray)WorkspaceExplorer.SearchMessages(conn, filters, limit, 0)["items"]!).Count); }
        finally { SQLitePCL.raw.sqlite3_progress_handler(conn.Handle, 0, null, null); }
        return steps;
    }

    // ── Export, activity, history, health ──

    [Theory]
    [InlineData("=HYPERLINK(\"http://evil/\")", "\"'=HYPERLINK(\"\"http://evil/\"\")\"")]
    [InlineData("+1", "\"'+1\"")]
    [InlineData("-1", "\"'-1\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData("\t=1", "\"'\t=1\"")]
    [InlineData("plain = text", "\"plain = text\"")]
    public void Export_DoesNotStartACellWithAFormula(string content, string cell)
    {
        Message("m1", "c1", now - 1000, content);
        string line = explorer.MessagesCsv(new JObject { ["conversationId"] = "c1" }).Split('\n')[1].TrimEnd('\r');
        Assert.EndsWith("," + cell, line);
        Assert.Contains("\"'=1+1\"", line); // the author's name
    }

    [Fact]
    public void ActivityHours_CoverTheSamePeriodAsTheTotal()
    {
        Message("m1", "c1", now - 1000, "now");
        Message("m2", "c1", now - 2000, "now too");
        Message("m3", "c1", now - 40 * Day, "the period before");
        var activity = explorer.Activity("p1", 30);
        Assert.Equal(2, activity.Value<long>("current_messages"));
        Assert.Equal(1, activity.Value<long>("previous_messages"));
        Assert.Equal(2, ((JArray)activity["hourly"]!).Sum(h => h.Value<long>("count")));
    }

    [Fact]
    public void History_KeepsTheNewestSearches_AndRefusesAnOversizedScope()
    {
        var store = new WorkspaceStore(db);
        Run("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<700) INSERT INTO workspace_query_history(query_text,scope_json,created_at) SELECT 'old '||i,'{}',0 FROM n");
        store.RecordHistory("newest", new JObject { ["personId"] = "p1" });
        Assert.Equal(WorkspaceStore.HistoryKept, Scalar("SELECT COUNT(*) FROM workspace_query_history"));
        Assert.Equal("newest", store.ListHistory()[0]!.Value<string>("query_text"));

        var huge = new JObject { ["q"] = new string('x', 9000) };
        Assert.Throws<ArgumentException>(() => store.RecordHistory("q", huge));
        Assert.Throws<ArgumentException>(() => store.UseQuery("id", "q", huge));
        Assert.Equal(WorkspaceStore.HistoryKept, Scalar("SELECT COUNT(*) FROM workspace_query_history"));
    }

    [Fact]
    public async Task Health_KeepsItsCountsLongerThanAReplicaPanel()
    {
        DateTimeOffset clock = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        int counts = 0;
        var readiness = new ReplicaReadinessCounts(_ => { Interlocked.Increment(ref counts); return (5, 2); }, TimeSpan.FromMinutes(10), utcNow: () => clock);
        var health = new WorkspaceExplorer(db, null, () => readiness);

        health.Health();
        await IdleAsync(readiness);
        Assert.Equal(1, counts);

        clock += TimeSpan.FromHours(5);
        Assert.Equal(5, health.Health()["metrics"]!.Value<long>("tracked_embedded"));
        await IdleAsync(readiness);
        Assert.Equal(1, counts);

        clock += TimeSpan.FromHours(2);
        health.Health();
        await IdleAsync(readiness);
        Assert.Equal(2, counts);
    }

    // ── Nightly run ──

    [Fact]
    public async Task ARunIsFinishedOnlyAfterItsLastStage_AndNamesTheStagesThatFailed()
    {
        var service = new Omnipotent.Services.Omniscience.Omniscience();
        typeof(Omnipotent.Services.Omniscience.Omniscience).GetProperty("Db")!.SetValue(service, db);
        // The engines behind the stages are not built, so every stage that needs one fails.
        var scheduler = new OmniscienceScheduler(service, null!, null!);

        Assert.True(await scheduler.RunNowAsync(CancellationToken.None));

        var status = scheduler.BuildStatusJson();
        var job = (JObject)status["current_job"]!;
        Assert.False(status.Value<bool>("running"));
        Assert.False(job.Value<bool>("running"));
        Assert.StartsWith("partial: extraction, graph", job.Value<string>("status"));
        var stages = (JArray)job["stages"]!;
        Assert.Equal(new[] { "extraction", "graph", "aliases", "detective", "target suggestions", "identity links", "briefing" }, stages.Select(s => s.Value<string>("name")));
        Assert.Equal("ok", stages[3]!.Value<string>("status")); // nobody to look at
        Assert.All(stages, s => Assert.NotNull(s.Value<string>("finished_at")));
        Assert.StartsWith("partial (0 targets", scheduler.LastRunStatus);
        Assert.Contains("briefing failed", scheduler.LastRunStatus);
    }

    [Fact]
    public async Task ARecomputeThatCannotOpenTheDatabase_DoesNotBlockLaterRuns()
    {
        var service = new Omnipotent.Services.Omniscience.Omniscience(); // no database yet
        var scheduler = new OmniscienceScheduler(service, null!, null!);
        await Assert.ThrowsAnyAsync<Exception>(() => scheduler.StartPersonRecomputeAsync("p1", CancellationToken.None));
        Assert.False(scheduler.IsRunning);
    }

    private static async Task IdleAsync(ReplicaReadinessCounts readiness)
    {
        for (int i = 0; i < 500 && readiness.Running > 0; i++) await Task.Delay(10);
        Assert.Equal(0, readiness.Running);
    }

    private void Message(string id, string conversation, long sentAt, string content)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO messages(message_id,platform,platform_message_id,conversation_id,author_identity_id,sent_at,content,captured_at) VALUES($id,$p,$id,$c,'i1',$at,$content,0)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$p", conversation == "c2" ? "other" : "test");
        cmd.Parameters.AddWithValue("$c", conversation);
        cmd.Parameters.AddWithValue("$at", sentAt);
        cmd.Parameters.AddWithValue("$content", content);
        cmd.ExecuteNonQuery();
    }

    private void Run(string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
