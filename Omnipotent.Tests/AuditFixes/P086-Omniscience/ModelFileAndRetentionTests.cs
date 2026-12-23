using System.Net;
using System.Net.Http;
using System.Text;
using Omnipotent.Services.OmniscienceCapture;
using Omnipotent.Services.KliveRAG;

namespace Omnipotent.Tests.AuditFixes.P086Omniscience;

/// <summary>
/// KliveRAG's embedding model is loaded only when it is the pinned file, and pruning the capture database's event
/// streams stays bounded.
/// </summary>
public sealed class ModelFileAndRetentionTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "p086_" + Guid.NewGuid().ToString("N"));
    private readonly OmniscienceDb db;

    public ModelFileAndRetentionTests()
    {
        Directory.CreateDirectory(dir);
        db = new OmniscienceDb(Path.Combine(dir, "omniscience.db"));
        db.Migrate();
    }

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dir);
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    // ── model files ──

    [Fact]
    public async Task ModelFile_IsLoadedOnlyWhenItIsThePinnedOne()
    {
        string path = Path.Combine(dir, "model.onnx");
        string good = Hash("good");
        Task Ensure(string served) => ReplicaEmbedder.EnsureAssetAsync(new HttpClient(new Serves(served)), "http://hub.test/model", path,
            ReplicaEmbedder.Sha256, good, _ => { }, CancellationToken.None);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Ensure("tampered"));
        Assert.Contains("not the pinned file", refused.Message);
        Assert.Empty(Directory.GetFiles(dir, "model.onnx*"));

        File.WriteAllText(path, "republished"); // a different file already on disk is replaced
        await Ensure("good");
        Assert.Equal("good", File.ReadAllText(path));
        await Ensure("tampered"); // the pinned file is kept and nothing is fetched
        Assert.Equal("good", File.ReadAllText(path));
    }

    [Fact]
    public void GitBlobId_MatchesGit()
    {
        string path = Path.Combine(dir, "blob.txt");
        File.WriteAllText(path, "hello\n");
        Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", ReplicaEmbedder.GitBlobId(path)); // git hash-object
    }

    // ── retention ──

    [Fact]
    public async Task Prune_RemovesOnlyOldRows_InBatches_AndLetsWritersInBetween()
    {
        var sql = new StringBuilder();
        for (int i = 1; i <= 50; i++) // old and new rows interleaved
            sql.Append($"INSERT INTO presence_events(platform_user_id,captured_at) VALUES('u{i % 3}',{(i % 2 == 0 ? 10 : 1000)});");
        Exec(sql.ToString());

        await db.WriteLock.WaitAsync();
        var prune = EventRetention.PruneTableAsync(db, "presence_events", "captured_at", 500, 10, CancellationToken.None);
        var writer = db.WriteLock.WaitAsync(); // queued behind the first batch at most
        db.WriteLock.Release();
        await writer;
        long leftWhenTheWriterGotIn = Number("SELECT COUNT(*) FROM presence_events");
        db.WriteLock.Release();

        Assert.Equal(25, await prune);
        Assert.True(leftWhenTheWriterGotIn > 25, $"the writer waited for the whole prune ({leftWhenTheWriterGotIn} rows left)");
        Assert.Equal(25, Number("SELECT COUNT(*) FROM presence_events WHERE captured_at=1000"));
        Assert.Equal(25, Number("SELECT COUNT(*) FROM presence_events"));
        Assert.Equal(0, await EventRetention.PruneTableAsync(db, "typing_events", "started_at", 500, 10, CancellationToken.None));
    }

    [Fact]
    public async Task Prune_IsDueAgainADayAfterItFinished_OrAtOnceWhenASettingChanged()
    {
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(db, 365, 0)); // never run
        await EventRetention.NoteFinishedAsync(db, 365, 0, CancellationToken.None);
        // Read from the file, as after a restart.
        var reopened = new OmniscienceDb(db.DbPath);
        reopened.Migrate();
        Assert.InRange(EventRetention.UntilDue(reopened, 365, 0), TimeSpan.FromHours(23.9), TimeSpan.FromHours(24));
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(reopened, 30, 0));
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(reopened, 365, 30));

        void FinishedAgo(TimeSpan ago) => Exec($"UPDATE omniscience_meta SET value='{DateTimeOffset.UtcNow.Subtract(ago).ToUnixTimeMilliseconds()} 365/0' WHERE key='event_retention.finished'");
        FinishedAgo(TimeSpan.FromHours(20));
        Assert.InRange(EventRetention.UntilDue(db, 365, 0), TimeSpan.FromHours(3.9), TimeSpan.FromHours(4));
        FinishedAgo(TimeSpan.FromHours(24));
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(db, 365, 0));
        FinishedAgo(TimeSpan.FromHours(-1)); // the clock was set back
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(db, 365, 0));
        Exec("UPDATE omniscience_meta SET value='nonsense' WHERE key='event_retention.finished'");
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(db, 365, 0));
    }

    [Fact]
    public async Task APruneThatWasCutOff_IsStillDue()
    {
        Exec("INSERT INTO presence_events(platform_user_id,captured_at) VALUES('u',10);");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EventRetention.PruneEventsAsync(db, 365, 0, stopped.Token));
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(db, 365, 0));
        await EventRetention.PruneEventsAsync(db, 365, 0, CancellationToken.None);
        Assert.Equal(TimeSpan.Zero, EventRetention.UntilDue(db, 365, 0)); // only the loop notes a finished run
        Assert.Equal(0, Number("SELECT COUNT(*) FROM presence_events"));
    }

    // ── helpers ──

    private sealed class Serves(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private string Hash(string content)
    {
        string path = Path.Combine(dir, "hash.txt");
        File.WriteAllText(path, content);
        return ReplicaEmbedder.Sha256(path);
    }

    private void Exec(string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Number(string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
