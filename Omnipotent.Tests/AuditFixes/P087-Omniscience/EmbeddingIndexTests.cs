using Microsoft.Data.Sqlite;
using Omnipotent.Services.Omniscience;
using Omnipotent.Services.Omniscience.Replica;
using Omnipotent.Services.Omniscience.Search;

namespace Omnipotent.Tests.AuditFixes.P087Omniscience;

public sealed class EmbeddingIndexTests : IDisposable
{
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omniscience_p087_embed_" + Guid.NewGuid().ToString("N") + ".db");
    private readonly OmniscienceDb db;
    private DateTimeOffset now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public EmbeddingIndexTests()
    {
        db = new OmniscienceDb(dbPath);
        db.Migrate();
        Run(@"INSERT INTO persons(person_id,display_name,tier,created_at,updated_at) VALUES('p1','P1','tracked',0,0),('p2','P2','archive',0,0),('p3','P3','tracked',0,0);
INSERT INTO platform_identities(identity_id,person_id,platform,platform_user_id) VALUES('i1','p1','test','u1'),('i2','p2','test','u2'),('i3','p3','test','u3');");
    }

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dbPath);
        try { File.Delete(dbPath); } catch { }
    }

    // ── What is left to embed ──

    [Fact]
    public async Task Backlog_FindsEveryTrackedMessageOnce_AcrossBatches()
    {
        for (int i = 0; i < 25; i++) Message($"m{i}", i % 2 == 0 ? "i1" : "i2", i / 6, "long enough text " + i);
        Message("short", "i1", 1, "hi");
        var backlog = new EmbeddingBacklog(db);

        var found = await DrainAsync(backlog, 4);

        Assert.Equal(Enumerable.Range(0, 25).Where(i => i % 2 == 0).Select(i => $"m{i}").Order(), found.Order());
        Assert.Empty(backlog.Next(4, default).Rows);
    }

    [Fact]
    public async Task Backlog_CaughtUp_LooksOnlyAtNewRows_AlsoAfterARestart()
    {
        for (int i = 0; i < 10; i++) Message($"m{i}", "i1", i, "long enough text " + i);
        await DrainAsync(new EmbeddingBacklog(db, () => now), 256);
        // Taken out of the index by hand: only a pass that reads the old messages again would notice.
        Run("DELETE FROM message_embeddings WHERE message_id='m3'");

        var restarted = new EmbeddingBacklog(db, () => now);
        Assert.Empty(await DrainAsync(restarted, 256));

        Message("late", "i1", -5, "backfilled, older than all the others");
        Assert.Equal(new[] { "late" }, await DrainAsync(restarted, 256));

        now += EmbeddingBacklog.SweepEvery; // the weekly full read does notice
        Assert.Equal(new[] { "m3" }, await DrainAsync(restarted, 256));
    }

    [Fact]
    public async Task Backlog_ReadsTheHistoryOfSomeonePromotedToTracked()
    {
        Message("a", "i1", 1, "by the tracked person");
        Message("b", "i2", 2, "by the other person");
        var backlog = new EmbeddingBacklog(db);
        Assert.Equal(new[] { "a" }, await DrainAsync(backlog, 256));

        Run("UPDATE persons SET tier='tracked' WHERE person_id='p2'");
        Assert.Equal(new[] { "b" }, await DrainAsync(backlog, 256));
    }

    [Fact]
    public async Task Backlog_IncludesStimuli_AndDoesNotMovePastABatchThatWasNotStored()
    {
        Message("question", "i2", 1, "what are you up to tonight?");
        Message("answer", "i1", 2, "nothing much really");
        Run("INSERT INTO stimulus_reply_pairs(replier_identity_id,stimulus_message_id,reply_message_id,stimulus_text,reply_text) VALUES('i1','question','answer','s','r')");
        var backlog = new EmbeddingBacklog(db);

        Assert.Equal(2, backlog.Next(256, default).Rows.Count); // embedding it fails: no commit
        Assert.Equal(new[] { "answer", "question" }, (await DrainAsync(backlog, 256)).Order());
    }

    // ── Searching what is embedded ──

    [Fact]
    public async Task Search_GivesTheSameHitsAsComparingEveryVector()
    {
        var random = new Random(7);
        var stored = new Dictionary<string, float[]>();
        using (var conn = db.Open())
        using (var tx = conn.BeginTransaction())
        {
            for (int i = 0; i < 5000; i++)
            {
                stored["m" + i] = Unit(random);
                Embed(conn, tx, "m" + i, stored["m" + i]);
            }
            tx.Commit();
        }
        var search = new EmbeddingSearch(db);
        var query = Unit(random);

        var hits = await search.SearchAsync(query, null, 25, default);

        var expected = stored.Select(v => (v.Key, Score: ReplicaEmbedder.CosineSimilarity(query, v.Value))).OrderByDescending(v => v.Score).Take(25).ToList();
        Assert.Equal(expected.Select(e => e.Key), hits.Select(h => h.MessageId));
        Assert.Equal(expected.Select(e => e.Score), hits.Select(h => h.Score));
        Assert.Equal(5000, search.LoadedCount);
    }

    [Fact]
    public async Task Search_SeesNewAndReplacedVectors_AndGivesTheMemoryBack()
    {
        var random = new Random(3);
        var query = Unit(random);
        Embed("a", Unit(random));
        Embed("b", Unit(random));
        var search = new EmbeddingSearch(db);
        Assert.Equal(2, (await search.SearchAsync(query, null, 10, default)).Count);

        Embed("c", query);
        Embed("a", query); // embedded again: one hit for it, with the new score
        var hits = await search.SearchAsync(query, null, 10, default);
        Assert.Equal(new[] { "a", "b", "c" }, hits.Select(h => h.MessageId).Order());
        Assert.Equal(1f, hits.Single(h => h.MessageId == "a").Score, 3);

        search.ReleaseIfIdle(TimeSpan.Zero);
        Assert.Equal(0, search.LoadedCount);
        Assert.Equal(3, (await search.SearchAsync(query, null, 10, default)).Count);
    }

    [Theory]
    [InlineData(5)]       // reads the person's own messages
    [InlineData(50_000)]  // reads the index in memory
    public async Task Search_ForOnePerson_ReturnsOnlyTheirMessages(long countedMessages)
    {
        var random = new Random(11);
        var query = Unit(random);
        for (int i = 0; i < 900; i++)
        {
            Message("m" + i, i % 100 == 0 ? "i1" : "i2", i, "text number " + i);
            Embed("m" + i, Unit(random));
        }
        Run($"INSERT INTO person_message_counts(person_id,message_count,updated_at) VALUES('p1',{countedMessages},0)");

        var hits = await new EmbeddingSearch(db).SearchAsync(query, "p1", 5, default);

        var all = await new EmbeddingSearch(db).SearchAsync(query, null, 900, default);
        Assert.Equal(all.Where(h => int.Parse(h.MessageId[1..]) % 100 == 0).Take(5), hits);
        Assert.Empty(await new EmbeddingSearch(db).SearchAsync(query, "nobody", 5, default));
    }

    [Theory]
    [InlineData(0, 0)]     // counted, but nothing of theirs is embedded yet
    [InlineData(7, 7)]     // fewer than asked for: all of them, and nobody else's
    [InlineData(200, 70)]  // more than needed: only the best limit*4+50
    public async Task Search_ForSomeoneWithManyMessages_LooksUpOnlyTheirBestRows(int embedded, int lookedUp)
    {
        var random = new Random(5);
        var query = Unit(random);
        var theirs = new Dictionary<string, float[]>();
        using (var conn = db.Open())
        using (var tx = conn.BeginTransaction())
        {
            for (int i = 0; i < 9000; i++) // several pages, so authors carry over from one to the next
            {
                bool own = embedded > 0 && i % (9000 / embedded) == 0 && theirs.Count < embedded;
                var vector = Unit(random);
                if (own) theirs["m" + i] = vector;
                Message(conn, tx, "m" + i, own ? "i2" : i % 2 == 0 ? "i1" : "i3", i, "text number " + i);
                Embed(conn, tx, "m" + i, vector);
            }
            Embed(conn, tx, "gone", query); // its message no longer exists: nobody's
            tx.Commit();
        }
        Run("INSERT INTO person_message_counts(person_id,message_count,updated_at) VALUES('p2',50000,0)");
        var search = new EmbeddingSearch(db);

        var hits = await search.SearchAsync(query, "p2", 5, default);

        var expected = theirs.Select(v => (v.Key, ReplicaEmbedder.CosineSimilarity(query, v.Value))).OrderByDescending(v => v.Item2).Take(5);
        Assert.Equal(expected, hits);
        Assert.Equal(9001, search.LoadedCount);
        Assert.Equal(lookedUp, search.LookedUpRows);
    }

    [Fact]
    public async Task Search_ForOnePerson_FindsWhatWasEmbeddedAfterTheIndexWasRead()
    {
        var query = Unit(new Random(4));
        Message("a", "i1", 1, "by somebody else");
        Embed("a", query);
        Run("INSERT INTO person_message_counts(person_id,message_count,updated_at) VALUES('p2',50000,0)");
        var search = new EmbeddingSearch(db);
        Assert.Empty(await search.SearchAsync(query, "p2", 5, default));

        Message("b", "i2", 2, "their first embedded message");
        Embed("b", query);
        Assert.Equal("b", Assert.Single(await search.SearchAsync(query, "p2", 5, default)).MessageId);
        Assert.False(search.IsLoading);
    }

    [Fact]
    public void TimeoutText_SaysTheIndexIsLoadingOnlyWhileItIs()
    {
        Assert.Contains("still being read into memory", SearchRoutes.TooSlowMessage(true));
        Assert.DoesNotContain("still being read", SearchRoutes.TooSlowMessage(false));
        Assert.Contains("took too long", SearchRoutes.TooSlowMessage(false));
    }

    [Fact]
    public async Task Search_StopsWhenTheCallerGivesUp()
    {
        Embed("a", Unit(new Random(1)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new EmbeddingSearch(db).SearchAsync(Unit(new Random(2)), null, 5, new CancellationToken(true)));
    }

    private async Task<List<string>> DrainAsync(EmbeddingBacklog backlog, int size)
    {
        var found = new List<string>();
        while (true)
        {
            var batch = backlog.Next(size, default);
            foreach (var (id, _) in batch.Rows) Embed(id, new float[ReplicaEmbedder.EmbeddingDim]);
            await backlog.CommitAsync(batch, default);
            found.AddRange(batch.Rows.Select(r => r.MessageId));
            if (batch.Rows.Count < size) return found;
        }
    }

    private static float[] Unit(Random random)
    {
        var v = Enumerable.Range(0, ReplicaEmbedder.EmbeddingDim).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray();
        float length = MathF.Sqrt(v.Sum(x => x * x));
        return v.Select(x => x / length).ToArray();
    }

    private void Embed(string id, float[] vector)
    {
        using var conn = db.Open();
        Embed(conn, null, id, vector);
    }

    private static void Embed(SqliteConnection conn, SqliteTransaction? tx, string id, float[] vector)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO message_embeddings(message_id,embedding,embedded_at) VALUES($m,$e,0)";
        cmd.Parameters.AddWithValue("$m", id);
        cmd.Parameters.AddWithValue("$e", ReplicaEmbedder.PackEmbedding(vector));
        cmd.ExecuteNonQuery();
    }

    private void Message(string id, string author, long sentAt, string content)
    {
        using var conn = db.Open();
        Message(conn, null, id, author, sentAt, content);
    }

    private static void Message(SqliteConnection conn, SqliteTransaction? tx, string id, string author, long sentAt, string content) =>
        Run(conn, tx, $"INSERT INTO messages(message_id,platform,platform_message_id,conversation_id,author_identity_id,sent_at,content,captured_at) VALUES('{id}','test','{id}','c1','{author}',{sentAt},'{content}',0)");

    private void Run(string sql)
    {
        using var conn = db.Open();
        Run(conn, null, sql);
    }

    private static void Run(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
