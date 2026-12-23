using Omnipotent.Services.KliveRAG;
using Omnipotent.Tests.AuditFixes.P103;

namespace Omnipotent.Tests.KliveRAG
{
    /// <summary>The lexical leg returns what the statement that joined every match to its chunk before ranking returned.</summary>
    public class KliveRAGLexicalRankTests : RagLegTestBase
    {
        private readonly RagEmbedQueue embed;
        private readonly HybridRetriever retriever;

        public KliveRAGLexicalRankTests()
        {
            embed = new RagEmbedQueue(Db, OfflineHttp.Refused(), _ => { });
            var closed = new RagEmbedGate();
            closed.Close(() => { }); // no query is embedded, so the vector leg finds nothing
            retriever = new HybridRetriever(Db, embed, closed);
        }

        public override void Dispose()
        {
            embed.Dispose();
            base.Dispose();
        }

        /// <summary>Short texts of few words, so that many share a score.</summary>
        private void Fill(int seed)
        {
            var random = new Random(seed);
            string[] words = ["quokka", "ledger", "harbour", "violet", "copper", "meadow"];
            for (int i = 0; i < 900; i++)
            {
                string source = random.Next(20) switch { 0 => RagSource.RepoDocs, < 8 => RagSource.AgentMemories, _ => RagSource.OmniLogs };
                if (i % 75 == 7) source = RagSource.Web; // rare enough for the statement that filters first
                Add("doc:" + i, source, string.Join(" ", Enumerable.Range(0, random.Next(1, 7)).Select(_ => words[random.Next(words.Length)])));
            }
        }

        private List<string> Before(string query, int window, HashSet<string>? include, HashSet<string>? exclude)
        {
            using var conn = Db.Open();
            using var top = conn.CreateCommand();
            top.CommandText = "SELECT max(rowid) FROM rag_chunks";
            long floor = window > 0 && top.ExecuteScalar() is long max ? Math.Max(0, max - window) : 0;
            static string Quoted(HashSet<string> names) => string.Join(",", names.Select(n => "'" + n + "'"));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT c.chunk_id
FROM rag_chunks_fts f JOIN rag_chunks c ON c.rowid = f.rowid
WHERE rag_chunks_fts MATCH $q" + (floor > 0 ? " AND f.rowid > " + floor : "")
                + (include == null ? "" : $" AND c.source IN ({Quoted(include)})")
                + (exclude == null ? "" : $" AND c.source NOT IN ({Quoted(exclude)})") + @"
ORDER BY bm25(rag_chunks_fts) LIMIT 50";
            cmd.Parameters.AddWithValue("$q", HybridRetriever.BuildFtsMatch(query));
            var ids = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }

        private async Task AssertSameAsBefore()
        {
            string?[] includes = [null, RagSource.RepoDocs, RagSource.OmniLogs, RagSource.RepoDocs + "," + RagSource.AgentMemories, RagSource.Web];
            string?[] excludes = [null, RagSource.OmniLogs, RagSource.RepoDocs + "," + RagSource.AgentMemories];
            foreach (string query in new[] { "quokka", "quokka ledger harbour", "nowhere" })
                foreach (int window in new[] { 0, 60, 400 })
                    foreach (string? include in includes)
                        foreach (string? exclude in excludes)
                        {
                            var hits = await retriever.SearchAsync(query, new RagSearchOptions
                            {
                                MaxResults = 200, RecentWindow = window, Sources = Set(include), ExcludeSources = Set(exclude),
                            });
                            AssertLeg(Before(query, window, Set(include), Set(exclude)), hits);
                        }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task EveryFilter_ReturnsTheSameChunks_InTheSameOrder(int seed)
        {
            Fill(seed);
            Assert.Equal(50, Before("quokka", 0, null, null).Count);
            await AssertSameAsBefore();
        }

        [Fact]
        public async Task WithoutCounters_ASourceIsStillFound()
        {
            Fill(4);
            Exec("ALTER TABLE rag_counters RENAME TO gone");
            Assert.NotEmpty(Before("quokka", 0, Set(RagSource.Web), null));
            await AssertSameAsBefore();
        }

        [Fact]
        public async Task AnIndexRowWhoseChunkIsGone_TakesNoPlace()
        {
            Fill(3);
            Exec("DROP TRIGGER rag_chunks_ad; DELETE FROM rag_chunks WHERE rowid % 3 = 0;");
            await AssertSameAsBefore();
        }

        [Fact]
        public async Task AWriteAChangedSourceAndADelete_AreSeenByTheNextSearch()
        {
            Fill(4);
            var opts = new RagSearchOptions { MaxResults = 200, Sources = new[] { RagSource.RepoDocs } };
            Add("doc:new", RagSource.RepoDocs, "quokka zeppelin");
            Assert.Equal("doc:new#0", Assert.Single(await retriever.SearchAsync("zeppelin", opts)).ChunkId);

            Exec("UPDATE rag_chunks SET source=$s WHERE chunk_id='doc:new#0'", ("$s", RagSource.OmniLogs));
            Assert.Empty(await retriever.SearchAsync("zeppelin", opts));
            Exec("UPDATE rag_chunks SET source=$s WHERE chunk_id='doc:new#0'", ("$s", RagSource.RepoDocs));

            await new RagIndexWriter(Db).DeleteAsync("doc:new");
            Assert.Empty(await retriever.SearchAsync("zeppelin", opts));
        }

        [Fact]
        public async Task AnExcludedStewardsOwnEvents_StayOut()
        {
            foreach (string id in new[] { "projevt:s1:1", "projdigest:s1", "projevt:s2:1" }) Add(id, RagSource.RepoDocs, "quokka");
            var hits = await retriever.SearchAsync("quokka", new RagSearchOptions { ExcludeStewardId = "s1" });
            Assert.Equal("projevt:s2:1#0", Assert.Single(hits).ChunkId);
        }

        [Fact]
        public async Task ACancelledSearchThrows_AndOnePastItsDeadlineReturnsTheWholeAnswerOrNone()
        {
            Fill(5);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => retriever.SearchAsync("quokka ledger", new RagSearchOptions(), cancelled.Token));

            var expected = Before("quokka ledger", 0, null, null);
            var cut = await retriever.SearchAsync("quokka ledger", new RagSearchOptions { MaxResults = 200, Deadline = TimeSpan.FromMilliseconds(1) });
            if (cut.Count > 0) AssertLeg(expected, cut);
            AssertLeg(expected, await retriever.SearchAsync("quokka ledger", new RagSearchOptions { MaxResults = 200 }));
        }
    }
}
