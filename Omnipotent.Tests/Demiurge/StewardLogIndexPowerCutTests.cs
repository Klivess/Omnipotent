using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Adding to the log search index does not wait for the disk at every commit, and what a power cut
/// takes back from the index is read from the event log again.</summary>
[Collection("DemiurgeSerial")]
public sealed class StewardLogIndexPowerCutTests : IDisposable
{
    private readonly string temp = Path.Combine(Path.GetTempPath(), "steward-log-power-cut", Guid.NewGuid().ToString("N"));
    private readonly string stewardID = "test_" + Guid.NewGuid().ToString("N");

    public StewardLogIndexPowerCutTests() => Directory.CreateDirectory(temp);

    private static string LogFolder => Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "EventLog");
    private string LogPath => Path.Combine(LogFolder, stewardID + ".log.jsonl");

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(temp);
        try { Directory.Delete(temp, recursive: true); } catch { }
        try { File.Delete(LogPath); } catch { }
    }

    private StewardEvent Event(int i) => new()
    {
        Sequence = i, EventID = "e" + i, StewardID = stewardID, Type = "status", Author = "commander", Text = "harbour note " + i,
        Timestamp = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i),
    };

    private StewardEventLogStore Log(int events)
    {
        Directory.CreateDirectory(LogFolder);
        var lines = new StringBuilder();
        for (int i = 1; i <= events; i++) lines.Append(JsonConvert.SerializeObject(Event(i))).Append('\n');
        File.WriteAllText(LogPath, lines.ToString());
        return new StewardEventLogStore(_ => { });
    }

    private long Cursor(string indexPath)
    {
        using var conn = new SqliteConnection("Data Source=" + indexPath);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT contiguous_sequence FROM steward_retrieval_cursors WHERE steward_id=$s";
        cmd.Parameters.AddWithValue("$s", stewardID);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private static long Pragma(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA {name};";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>A pooled connection keeps the setting, so the one the last writer used still shows it.</summary>
    private static bool AWriterDidNotWaitForTheDisk(StewardRetrievalIndex index)
    {
        using var one = index.Open();
        using var two = index.Open();
        using var three = index.Open();
        return new[] { one, two, three }.Any(c => Pragma(c, "synchronous") == 1);
    }

    [Fact]
    public void BothWaysOfAddingEvents_UseTheLighterCommit()
    {
        var pulled = new StewardRetrievalIndex(Log(3), Path.Combine(temp, "pulled.sqlite"));
        pulled.EnsureFresh(stewardID);
        Assert.True(AWriterDidNotWaitForTheDisk(pulled));

        string path = Path.Combine(temp, "pushed.sqlite");
        var pushed = new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), path);
        pushed.Ingest(Event(1));
        Assert.True(SpinWait.SpinUntil(() => Cursor(path) == 1, TimeSpan.FromSeconds(20)));
        Assert.True(SpinWait.SpinUntil(() => AWriterDidNotWaitForTheDisk(pushed), TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void EventsTakenBackByAPowerCut_ComeBackFromTheLog()
    {
        string live = Path.Combine(temp, "live.sqlite");
        var index = new StewardRetrievalIndex(Log(5), live);
        index.EnsureFresh(stewardID);
        // Kept open, or closing the last connection would fold the journal into the database.
        using var open = index.Open();
        Pragma(open, "schema_version");
        long journalBefore = LengthOf(live + "-wal");

        index = new StewardRetrievalIndex(Log(12), live);
        index.EnsureFresh(stewardID);
        Assert.Equal(12, Cursor(live));
        long journalAfter = LengthOf(live + "-wal");
        Assert.True(journalAfter > journalBefore);

        // What a power cut can leave: the log complete, the index journal cut inside its last commit.
        string cut = Path.Combine(temp, "cut.sqlite");
        Copy(live, cut, long.MaxValue);
        Copy(live + "-wal", cut + "-wal", journalBefore + (journalAfter - journalBefore) / 2);
        Assert.Equal(5, Cursor(cut));

        var restarted = new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), cut);
        Assert.Equal(Enumerable.Range(1, 12).Select(i => (long)i),
            restarted.Search(stewardID, "harbour", 50).Select(h => h.Sequence).Order());
        Assert.Equal(12, Cursor(cut));
    }

    private static long LengthOf(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return file.Length;
    }

    private static void Copy(string from, string to, long atMost)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[Math.Min(source.Length, atMost)];
        source.ReadExactly(bytes);
        File.WriteAllBytes(to, bytes);
    }
}
