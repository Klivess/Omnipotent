using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.Omniscience;
using Omnipotent.Services.Omniscience.Replica;
using Omnipotent.Services.Omniscience.Scheduling;

namespace Omnipotent.Tests.AuditFixes.P086Omniscience;

/// <summary>
/// The v2 replica's lifecycle: a retrain never takes a working replica offline, a restart leaves nothing
/// stuck, one training runs per person, and the background work it shares with the corpus stays bounded.
/// </summary>
public sealed class ReplicaLifecycleTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "p086_" + Guid.NewGuid().ToString("N"));
    private readonly OmniscienceDb db;
    private readonly Services.Omniscience.Omniscience service = new();

    public ReplicaLifecycleTests()
    {
        Directory.CreateDirectory(dir);
        db = new OmniscienceDb(Path.Combine(dir, "omniscience.db"));
        db.Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    // ── training ──

    [Fact]
    public async Task FailedRetrain_LeavesAWorkingReplicaServed()
    {
        // 'pw' has a dossier, 'pn' never had one; neither has messages, so both trainings fail.
        Exec(@"INSERT INTO persons(person_id,display_name,created_at,updated_at) VALUES('pw','Working',0,0),('pn','New',0,0);
               INSERT INTO replicas(person_id,status,version,built_at,dossier_json,last_status_at) VALUES('pw','ready',3,1,'{}',0);");
        var trainer = new ReplicaTrainer(service, db, new HttpClient());

        foreach (string person in new[] { "pw", "pn" })
        {
            long? job = await trainer.TryStartTrainingAsync(person);
            Assert.NotNull(job);
            await WaitUntil(() => trainer.RunningJobId(person) == null);
            Assert.Equal("failed", Text($"SELECT status FROM replica_training_jobs WHERE job_id={job}"));
        }

        Assert.Equal("ready", Text("SELECT status FROM replicas WHERE person_id='pw'"));
        Assert.Contains("no captured messages", Text("SELECT last_error FROM replicas WHERE person_id='pw'"));
        Assert.Equal("failed", Text("SELECT status FROM replicas WHERE person_id='pn'"));
        Assert.Contains("\"display_name\":\"Working\"", Text("SELECT payload_json FROM replica_notifications WHERE person_id='pw'"));
    }

    [Fact]
    public async Task WhileRetraining_TheReplicaStaysReady_AndASecondStartIsRefused_AndTheNewJobIsReturned()
    {
        Exec(@"INSERT INTO persons(person_id,display_name,created_at,updated_at) VALUES('p1','P1',0,0);
               INSERT INTO replicas(person_id,status,dossier_json,last_status_at) VALUES('p1','ready','{}',0);
               INSERT INTO replica_training_jobs(person_id,started_at,status) VALUES('p1',99999999999999,'ok');");
        long oldJob = Number("SELECT MAX(job_id) FROM replica_training_jobs");
        var trainer = new ReplicaTrainer(service, db, new HttpClient());

        await db.WriteLock.WaitAsync(); // the first request is still waiting to insert its row
        Task<long?> first;
        try
        {
            first = trainer.TryStartTrainingAsync("p1");
            Assert.Null(await trainer.TryStartTrainingAsync("p1"));
        }
        finally { db.WriteLock.Release(); }

        long? job = await first;
        Assert.True(job > oldJob);
        await WaitUntil(() => trainer.RunningJobId("p1") == null);
        Assert.Equal(2, Number("SELECT COUNT(*) FROM replica_training_jobs"));
        Assert.NotNull(await trainer.TryStartTrainingAsync("p1")); // free again once it ended
        await WaitUntil(() => trainer.RunningJobId("p1") == null);
    }

    [Fact]
    public async Task Restart_FailsUnfinishedJobs_AndPutsReplicasBack()
    {
        Exec(@"INSERT INTO replicas(person_id,status,dossier_json,last_error,last_status_at) VALUES
                 ('old-training','training','{}',NULL,0), ('first-training','training',NULL,NULL,0),
                 ('retraining','ready','{}',NULL,0), ('stale-retraining','stale','{}',NULL,0),
                 ('failed-with-dossier','failed','{}','outage',0), ('failed-empty','failed',NULL,'outage',0), ('idle','ready','{}',NULL,0);
               INSERT INTO replica_training_jobs(person_id,started_at,status) VALUES
                 ('old-training',1,'running'), ('first-training',1,'queued'), ('retraining',1,'running'), ('stale-retraining',1,'running'), ('idle',1,'ok');");

        Assert.Equal(4, await new ReplicaTrainer(service, db, new HttpClient()).RecoverInterruptedAsync(CancellationToken.None));

        string Row(string p) => Text($"SELECT status || '|' || COALESCE(last_error,'') FROM replicas WHERE person_id='{p}'")!;
        const string Interrupted = "Training was interrupted by a server restart.";
        Assert.Equal("ready|" + Interrupted, Row("old-training"));
        Assert.Equal("failed|" + Interrupted, Row("first-training"));
        Assert.Equal("ready|" + Interrupted, Row("retraining"));
        Assert.Equal("stale|" + Interrupted, Row("stale-retraining"));
        Assert.Equal("ready|outage", Row("failed-with-dossier"));
        Assert.Equal("failed|outage", Row("failed-empty"));
        Assert.Equal("ready|", Row("idle"));
        Assert.Equal(0, Number("SELECT COUNT(*) FROM replica_training_jobs WHERE status IN ('queued','running')"));
        Assert.Equal("ok", Text("SELECT status FROM replica_training_jobs WHERE person_id='idle'"));
    }

    [Fact]
    public async Task ServiceRestartInTheSameProcess_LeavesARunningTrainingAlone_AndStillRefusesASecondOne()
    {
        Exec(@"INSERT INTO persons(person_id,display_name,created_at,updated_at) VALUES('p1','P1',0,0);
               INSERT INTO replicas(person_id,status,last_status_at) VALUES('p1','training',0),('gone','training',0);
               INSERT INTO replica_training_jobs(person_id,started_at,status) VALUES('gone',1,'running');");
        var before = new ReplicaTrainer(service, db, new HttpClient());
        // A restarted service opens the same file with a store and trainer of its own.
        var restarted = new ReplicaTrainer(service, new OmniscienceDb(db.DbPath), new HttpClient());

        // Queued right behind the job insert, the test gets the old store's lock before the run's next write and holds it there.
        await db.WriteLock.WaitAsync();
        var starting = before.TryStartTrainingAsync("p1");
        var held = db.WriteLock.WaitAsync();
        db.WriteLock.Release();
        await held;
        long? job;
        try
        {
            job = await starting;
            Assert.NotNull(job);

            Assert.Equal(1, await restarted.RecoverInterruptedAsync(CancellationToken.None));
            Assert.Equal("running", Text($"SELECT status FROM replica_training_jobs WHERE job_id={job}"));
            Assert.Equal("training", Text("SELECT status FROM replicas WHERE person_id='p1'"));
            Assert.Equal("failed", Text("SELECT status FROM replicas WHERE person_id='gone'"));
            Assert.Equal(job, restarted.RunningJobId("p1"));
            Assert.Null(await restarted.TryStartTrainingAsync("p1"));
        }
        finally { db.WriteLock.Release(); }

        await WaitUntil(() => restarted.RunningJobId("p1") == null);
        Assert.Contains("no captured messages", Text($"SELECT error FROM replica_training_jobs WHERE job_id={job}")); // its own outcome
        Assert.Equal(1, Number("SELECT COUNT(*) FROM replica_training_jobs WHERE person_id='p1'"));
    }

    [Fact]
    public void EmbeddingProgress_HasAtMostThirteenSteps()
    {
        var steps = Enumerable.Range(1, 6250).Select(i => ReplicaTrainer.EmbeddingProgressPct(i * 32, 200_000)).Distinct().ToList();
        Assert.InRange(steps.Count, 2, 14);
        Assert.Equal(98, steps.Max());
    }

    // ── fidelity ──

    [Fact]
    public async Task SecondBenchmark_IsRefused_WhileOneRuns()
    {
        SeedMessages("p1", "i1", 0);
        for (int i = 0; i < 6; i++)
            Exec($"INSERT INTO stimulus_reply_pairs(replier_identity_id,stimulus_message_id,reply_message_id,stimulus_text,reply_text) VALUES('i1','s{i}','r{i}','s','r')");
        var fidelity = new ReplicaFidelity(service, db);

        await db.WriteLock.WaitAsync(); // the run cannot store its result yet, so it is still going
        try
        {
            Assert.True(fidelity.TryStartBenchmark("p1", 5));
            await Task.Delay(100);
            Assert.False(fidelity.TryStartBenchmark("p2", 5));
        }
        finally { db.WriteLock.Release(); }

        await WaitUntil(() => fidelity.TryStartBenchmark("nobody", 5)); // free again once it ended
        Assert.Equal(1, Number("SELECT COUNT(*) FROM replica_fidelity_runs WHERE person_id='p1'"));
    }

    // ── eras ──

    [Fact]
    public async Task Eras_AreBuiltInTheBackground_AndTheReadWaitsOnlyBriefly()
    {
        SeedMessages("p1", "i1", 4);
        SeedMessages("silent", "i2", 0);
        var analyzer = new ReplicaTemporalAnalyzer(db);

        await db.WriteLock.WaitAsync();
        try
        {
            var reads = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => analyzer.ReadErasAsync("p1", TimeSpan.FromMilliseconds(100))));
            Assert.All(reads, r => Assert.True(r.Building && r.Eras.Count == 0));
            Assert.False((await analyzer.ReadErasAsync("silent", TimeSpan.FromSeconds(5))).Building); // nothing to build
        }
        finally { db.WriteLock.Release(); }

        var (eras, building) = await analyzer.ReadErasAsync("p1", TimeSpan.FromSeconds(20));
        Assert.False(building);
        Assert.Equal(4, Assert.Single(eras).MessageCount);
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

    // ── style ──

    [Fact]
    public void Style_IsAppliedFromTheMeasuredProfile()
    {
        var post = new ReplicaStylePostProcessor(db);
        var style = new ReplicaStyleProfile { SampleSize = 60, LowercaseStartRate = 0.9, TerminalPeriodRate = 0.05, DominantLaughFamily = "lol" };
        Assert.Equal("that is mad lol", post.Apply(style, "That is mad haha."));
        style.SampleSize = 49;
        Assert.Equal("That is mad haha.", post.Apply(style, "That is mad haha."));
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
        var prune = MaintenanceJobs.PruneTableAsync(db, "presence_events", "captured_at", 500, 10, CancellationToken.None);
        var writer = db.WriteLock.WaitAsync(); // queued behind the first batch at most
        db.WriteLock.Release();
        await writer;
        long leftWhenTheWriterGotIn = Number("SELECT COUNT(*) FROM presence_events");
        db.WriteLock.Release();

        Assert.Equal(25, await prune);
        Assert.True(leftWhenTheWriterGotIn > 25, $"the writer waited for the whole prune ({leftWhenTheWriterGotIn} rows left)");
        Assert.Equal(25, Number("SELECT COUNT(*) FROM presence_events WHERE captured_at=1000"));
        Assert.Equal(25, Number("SELECT COUNT(*) FROM presence_events"));
        Assert.Equal(0, await MaintenanceJobs.PruneTableAsync(db, "typing_events", "started_at", 500, 10, CancellationToken.None));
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

    private void SeedMessages(string person, string identity, int count)
    {
        Exec($@"INSERT INTO persons(person_id,display_name,created_at,updated_at) VALUES('{person}','{person}',0,0);
                INSERT INTO platform_identities(identity_id,person_id,platform,platform_user_id) VALUES('{identity}','{person}','test','{identity}');");
        for (int i = 0; i < count; i++)
            Exec($"INSERT INTO messages(message_id,platform,platform_message_id,conversation_id,author_identity_id,sent_at,content,captured_at) VALUES('{identity}m{i}','test','{identity}m{i}','c1','{identity}',{1_700_000_000_000 + i},'hello there',0)");
    }

    private void Exec(string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string? Text(string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    private long Number(string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(20);
        }
    }
}
