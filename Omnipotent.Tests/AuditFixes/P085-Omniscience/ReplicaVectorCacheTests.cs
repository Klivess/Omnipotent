using Omnipotent.Services.Omniscience.Replica;

namespace Omnipotent.Tests.AuditFixes.P085Omniscience;

/// <summary>One person's embeddings are read once and then only added to (I0715).</summary>
public sealed class ReplicaVectorCacheTests : OmniscienceDbTest
{
    private static readonly Random Rng = new(85);

    private static float[] Vector()
    {
        var v = new float[ReplicaEmbedder.EmbeddingDim];
        for (int i = 0; i < v.Length; i++) v[i] = (float)(Rng.NextDouble() * 2 - 1);
        float norm = MathF.Sqrt(v.Sum(x => x * x));
        return v.Select(x => x / norm).ToArray();
    }

    private float[] Embedded(string id, string identity, long sentAt)
    {
        var v = Vector();
        Message(id, identity, sentAt);
        Exec("INSERT INTO message_embeddings(message_id,embedding,embedded_at) VALUES($m,$e,0)", ("$m", id), ("$e", ReplicaEmbedder.PackEmbedding(v)));
        return v;
    }

    private static async Task<string[]> Ids(ReplicaVectorCache cache, string person, float[] query, long asOf = long.MaxValue, IReadOnlySet<string>? exclude = null)
    {
        var hits = await cache.SearchAsync(person, query, asOf, -1f, exclude, null, CancellationToken.None);
        return hits!.Select(h => h.MessageId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task Hits_CarryTheCosineTheStoredVectorGives()
    {
        Person("p", "i1");
        Exec("INSERT INTO conversations(conversation_id,platform,kind,channel_id) VALUES('c1','test','dm','c1')");
        var stored = Enumerable.Range(0, 50).ToDictionary(i => "m" + i, i => Embedded("m" + i, "i1", i));
        var query = Vector();
        var cache = new ReplicaVectorCache(Db);
        var hits = await cache.SearchAsync("p", query, long.MaxValue, -1f, null, null, CancellationToken.None);
        Assert.Equal(50, hits!.Count);
        Assert.All(hits, h => Assert.InRange(h.Cosine - ReplicaEmbedder.CosineSimilarity(query, stored[h.MessageId]), -0.005f, 0.005f));
        Assert.All(hits, h => Assert.Equal(("c1", "dm"), (h.Conversation, h.Kind)));

        var self = await cache.SearchAsync("p", stored["m7"], long.MaxValue, 0.9f, null, null, CancellationToken.None);
        Assert.Equal("m7", Assert.Single(self!).MessageId);
    }

    [Fact]
    public async Task LaterMessages_Exclusions_AndTheCutoff_AreHonoured()
    {
        Person("p", "i1");
        Person("q", "i2");
        Embedded("m1", "i1", 10);
        Embedded("other", "i2", 10);
        var cache = new ReplicaVectorCache(Db);
        var query = Vector();
        Assert.Equal(new[] { "m1" }, await Ids(cache, "p", query));

        Embedded("m2", "i1", 20); // embedded after the load
        Embedded("other2", "i2", 20);
        Assert.Equal(new[] { "m1", "m2" }, await Ids(cache, "p", query));
        Assert.Equal(new[] { "m1" }, await Ids(cache, "p", query, asOf: 15));
        Assert.Equal(new[] { "m2" }, await Ids(cache, "p", query, exclude: new HashSet<string> { "m1" }));

        Exec("UPDATE platform_identities SET person_id='p' WHERE identity_id='i2'"); // merged: their messages come too
        Assert.Equal(new[] { "m1", "m2", "other", "other2" }, await Ids(cache, "p", query));
        Assert.Empty(await Ids(cache, "q", query));
    }

    [Fact]
    public async Task AMessageEmbeddedAgain_IsOneHit_WithItsLatestVector()
    {
        Person("p", "i1");
        Embedded("m1", "i1", 10);
        Embedded("m2", "i1", 20);
        var cache = new ReplicaVectorCache(Db);
        var query = Vector();
        Assert.Equal(new[] { "m1", "m2" }, await Ids(cache, "p", query));

        // REPLACE on the text key: the same message under a new rowid, past the cache's high-water mark.
        Exec("INSERT OR REPLACE INTO message_embeddings(message_id,embedding,embedded_at) VALUES('m1',$e,1)", ("$e", ReplicaEmbedder.PackEmbedding(query)));
        var hits = await cache.SearchAsync("p", query, long.MaxValue, -1f, null, null, CancellationToken.None);
        Assert.Equal(2, hits!.Count);
        Assert.InRange(Assert.Single(hits, h => h.MessageId == "m1").Cosine, 0.99f, 1.01f);
    }

    [Fact]
    public async Task OverItsMemoryCap_TheOldestPersonGoes_AndIsReadAgain()
    {
        Person("p", "i1");
        Person("q", "i2");
        Embedded("m1", "i1", 1);
        Embedded("m2", "i2", 1);
        var cache = new ReplicaVectorCache(Db, maxBytes: 1);
        var query = Vector();
        for (int round = 0; round < 3; round++)
        {
            Assert.Equal(new[] { "m1" }, await Ids(cache, "p", query));
            Assert.Equal(new[] { "m2" }, await Ids(cache, "q", query));
        }
    }

    [Fact]
    public async Task ABoundedWait_GivesUp_AndTheLoadStillFinishes()
    {
        Person("p", "i1");
        for (int i = 0; i < 200; i++) Embedded("m" + i, "i1", i);
        var cache = new ReplicaVectorCache(Db);
        var query = Vector();
        // Null (still loading) or complete, never a partial answer.
        var first = await cache.SearchAsync("p", query, long.MaxValue, -1f, null, TimeSpan.Zero, CancellationToken.None);
        Assert.True(first == null || first.Count == 200);
        Assert.Equal(200, (await Ids(cache, "p", query)).Length);
    }
}
