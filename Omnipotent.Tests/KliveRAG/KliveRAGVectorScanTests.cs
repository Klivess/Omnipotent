using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Omnipotent.Benchmarks;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.Omniscience.Replica;

namespace Omnipotent.Tests.KliveRAG
{
    /// <summary>A knowledge store filled with plain SQL, one chunk per document, whose searches run on one leg at a time.</summary>
    public abstract class RagLegTestBase : IDisposable
    {
        protected readonly string Folder = Path.Combine(Path.GetTempPath(), "kliverag_legs_" + Guid.NewGuid().ToString("N"));
        private protected readonly KliveRAGDb Db;

        protected RagLegTestBase()
        {
            Directory.CreateDirectory(Folder);
            Db = new KliveRAGDb(Path.Combine(Folder, "rag.db"));
            Db.Migrate();
        }

        public virtual void Dispose()
        {
            TestSqlitePools.ClearUnder(Folder);
            try { Directory.Delete(Folder, recursive: true); } catch { }
        }

        protected void Exec(string sql, params (string Name, object Value)[] values)
        {
            using var conn = Db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
            cmd.ExecuteNonQuery();
        }

        protected void Add(string docId, string source, string text, byte[]? embedding = null)
        {
            Exec(@"INSERT INTO rag_documents(doc_id, source, title, content, content_hash, created_at, indexed_at) VALUES($d,$s,'t','c','h',0,0);
INSERT INTO rag_chunks(chunk_id, doc_id, seq, source, created_at, text, content_hash, token_estimate) VALUES($d||'#0',$d,0,$s,0,$x,'h',1);",
                ("$d", docId), ("$s", source), ("$x", text));
            if (embedding != null)
                Exec("INSERT INTO rag_chunk_embeddings(chunk_id, embedding) VALUES($d||'#0',$e)", ("$d", docId), ("$e", embedding));
        }

        protected static HashSet<string>? Set(string? names) => names == null ? null : new(names.Split(','), StringComparer.Ordinal);

        protected static bool Allowed(string source, HashSet<string>? include, HashSet<string>? exclude)
            => (include == null || include.Contains(source)) && (exclude == null || !exclude.Contains(source));

        /// <summary>The hits of a search on one leg are that leg's list, each scored by its place in it.</summary>
        protected static void AssertLeg(List<string> expected, List<RagHit> hits)
        {
            Assert.Equal(expected, hits.Select(h => h.ChunkId));
            Assert.All(hits, (h, i) => Assert.Equal(1.0 / (60 + i + 1), h.Score));
        }
    }

    /// <summary>The vector leg returns what it returned when it read the source of every row it scored.</summary>
    public class KliveRAGVectorScanTests : RagLegTestBase
    {
        private const int Dims = ReplicaEmbedder.EmbeddingDim;
        private readonly RagEmbedQueue embed;
        private readonly HybridRetriever retriever;

        public KliveRAGVectorScanTests()
        {
            // Sixteen entries of 3 embed to exactly 0.25 each, and the stored vectors are small whole numbers, so
            // every score is exact and its ties are real ones. Stopwords, so the lexical leg finds nothing.
            var random = new Random(11);
            var word = new float[Dims];
            for (int i = 0; i < 16; i++) word[i * 24] = random.Next(2) == 0 ? 3 : -3;
            embed = WordVectorEmbedder.Create(Db, Folder, [("the", word), ("and", new float[Dims])]);
            retriever = new HybridRetriever(Db, embed);
        }

        public override void Dispose()
        {
            embed.Dispose();
            base.Dispose();
        }

        private static byte[] Vector(Random random)
        {
            var v = new float[Dims];
            for (int i = 0; i < Dims; i++) v[i] = random.Next(-2, 3);
            return ReplicaEmbedder.PackEmbedding(v);
        }

        /// <summary>The vector of "the" times <paramref name="factor"/>: the higher, the better the match.</summary>
        private async Task<byte[]> Like(float factor)
            => ReplicaEmbedder.PackEmbedding((await embed.EmbedQueryAsync("the", default)).Select(x => x * factor).ToArray());

        private void Fill(int seed, bool withNaN = false)
        {
            var random = new Random(seed);
            for (int i = 0; i < 900; i++)
            {
                string source = random.Next(20) switch { 0 => RagSource.RepoDocs, < 8 => RagSource.AgentMemories, _ => RagSource.OmniLogs };
                if (i % 75 == 7) source = RagSource.Web; // rare enough for the statement that filters first
                byte[] blob = random.Next(12) switch
                {
                    0 => new byte[Dims * sizeof(float)],
                    1 => Vector(random)[..random.Next(1, 40)],
                    2 => new byte[(Dims + 1) * sizeof(float)],
                    3 when withNaN => ReplicaEmbedder.PackEmbedding(Enumerable.Repeat(float.NaN, Dims).ToArray()),
                    _ => Vector(random),
                };
                Add("doc:" + i, source, "x", blob);
            }
            // An embedding whose chunk is gone.
            Exec("PRAGMA foreign_keys=OFF; INSERT INTO rag_chunk_embeddings(chunk_id, embedding) VALUES('gone#0',$e);", ("$e", Vector(random)));
        }

        /// <summary>The leg as it was: the source read with every row, the filter applied before the score.</summary>
        private async Task<List<string>> BeforeAsync(string query, int window, HashSet<string>? include, HashSet<string>? exclude)
        {
            float[] qv = await embed.EmbedQueryAsync(query, default);
            int poolLimit = include == null ? 200 : 50, scanned = 0;
            var pool = new List<(string ChunkId, float Score)>();
            var sources = new Dictionary<string, string?>();
            float worst = float.MinValue;
            using var conn = Db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT e.chunk_id, e.embedding, (SELECT c.source FROM rag_chunks c WHERE c.chunk_id = e.chunk_id) "
                + "FROM rag_chunk_embeddings e ORDER BY e.rowid DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (window > 0 && ++scanned > window) break;
                string id = r.GetString(0);
                string? source = sources[id] = r.IsDBNull(2) ? null : r.GetString(2);
                if (include != null && (source == null || !Allowed(source, include, exclude))) continue;
                var blob = (byte[])r.GetValue(1);
                if (blob.Length != qv.Length * sizeof(float)) continue;
                float score = TensorPrimitives.Dot(qv, MemoryMarshal.Cast<byte, float>(blob));
                if (pool.Count < poolLimit)
                {
                    pool.Add((id, score));
                    if (pool.Count == poolLimit) worst = pool.Min(t => t.Score);
                }
                else if (score > worst)
                {
                    int wi = 0; float w = float.MaxValue;
                    for (int i = 0; i < pool.Count; i++) if (pool[i].Score < w) { w = pool[i].Score; wi = i; }
                    pool[wi] = (id, score);
                    worst = pool.Min(t => t.Score);
                }
            }
            return pool.OrderByDescending(p => p.Score).Where(p => sources[p.ChunkId] is { } s && Allowed(s, include, exclude))
                .Select(p => p.ChunkId).Take(50).ToList();
        }

        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(3, true)]
        public async Task EveryFilter_ReturnsTheSameChunks_InTheSameOrder(int seed, bool withNaN)
        {
            Fill(seed, withNaN);
            string?[] includes = [null, RagSource.RepoDocs, RagSource.OmniLogs, RagSource.RepoDocs + "," + RagSource.AgentMemories, RagSource.Web];
            string?[] excludes = [null, RagSource.OmniLogs, RagSource.RepoDocs + "," + RagSource.AgentMemories];
            foreach (string query in new[] { "the", "and" }) // "and" is all zeros: every score ties
                foreach (int window in new[] { 0, 60, 400 })
                    foreach (string? include in includes)
                        foreach (string? exclude in excludes)
                        {
                            var hits = await retriever.SearchAsync(query, new RagSearchOptions
                            {
                                MaxResults = 200, RecentWindow = window, Sources = Set(include), ExcludeSources = Set(exclude),
                            });
                            AssertLeg(await BeforeAsync(query, window, Set(include), Set(exclude)), hits);
                        }
        }

        [Fact]
        public async Task AWriteAChangedSourceAndADelete_AreSeenByTheNextSearch()
        {
            Fill(4);
            var opts = new RagSearchOptions { MaxResults = 200, Sources = new[] { RagSource.RepoDocs } };
            Add("doc:best", RagSource.RepoDocs, "x", await Like(1000));
            Assert.Equal("doc:best#0", (await retriever.SearchAsync("the", opts))[0].ChunkId);

            Exec("UPDATE rag_chunks SET source=$s WHERE chunk_id='doc:best#0'", ("$s", RagSource.OmniLogs));
            Assert.DoesNotContain(await retriever.SearchAsync("the", opts), h => h.ChunkId == "doc:best#0");
            Exec("UPDATE rag_chunks SET source=$s WHERE chunk_id='doc:best#0'", ("$s", RagSource.RepoDocs));

            await new RagIndexWriter(Db).DeleteAsync("doc:best");
            Assert.DoesNotContain(await retriever.SearchAsync("the", opts), h => h.ChunkId == "doc:best#0");
        }

        [Fact]
        public async Task AnExcludedStewardsOwnEvents_StayOut()
        {
            Add("projevt:s1:1", RagSource.RepoDocs, "x", await Like(3));
            Add("projdigest:s1", RagSource.RepoDocs, "x", await Like(2));
            Add("projevt:s2:1", RagSource.RepoDocs, "x", await Like(1));
            foreach (var sources in new[] { null, new[] { RagSource.RepoDocs } })
            {
                var hits = await retriever.SearchAsync("the", new RagSearchOptions { Sources = sources, ExcludeStewardId = "s1" });
                Assert.Equal("projevt:s2:1#0", Assert.Single(hits).ChunkId);
            }
        }

        [Fact]
        public async Task ACancelledSearchThrows_AndOnePastItsDeadlineReturnsOnlyAllowedChunks()
        {
            Fill(5);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var sources = new[] { RagSource.AgentMemories };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => retriever.SearchAsync("the", new RagSearchOptions { Sources = sources }, cancelled.Token));

            var cut = await retriever.SearchAsync("the", new RagSearchOptions { MaxResults = 200, Sources = sources, Deadline = TimeSpan.FromMilliseconds(1) });
            Assert.All(cut, h => Assert.Equal(RagSource.AgentMemories, h.Source));

            AssertLeg(await BeforeAsync("the", 0, sources.ToHashSet(), null),
                await retriever.SearchAsync("the", new RagSearchOptions { MaxResults = 200, Sources = sources }));
        }
    }
}
