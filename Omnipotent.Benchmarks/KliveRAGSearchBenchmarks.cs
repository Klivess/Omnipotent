using System.Text;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.Omniscience.Replica;

namespace Omnipotent.Benchmarks;

/// <summary>One leg of a knowledge search over 100,000 one-chunk documents. The other leg is kept idle: "the" is a
/// stopword, so it has no lexical match, and a closed gate leaves the vector leg without an embedding.</summary>
public abstract class KliveRAGSearchBenchmark(string name, string query, bool vectorLeg, string[]? sources, string[]? excluded) : IBenchmark
{
    private const int Rows = 100_000, WordsPerChunk = 90;
    private RagEmbedQueue embed = null!;
    private HybridRetriever retriever = null!;
    private List<RagHit> hits = new();

    public string Name => "data/kliverag/" + name;
    public string DataSize => $"{Rows:N0} chunks of about 600 characters, half of them omni-logs, a tenth repo-docs";
    public int WarmIterations => 20;

    public Task SetupAsync(string workDirectory)
    {
        var db = new KliveRAGDb(Path.Combine(workDirectory, "rag.db"));
        db.Migrate();
        var random = new Random(1);
        string[] vocabulary = Enumerable.Range(0, 3000).Select(i => "w" + (i * 7919L + 100_003)).ToArray();
        using (var conn = db.Open())
        using (var tx = conn.BeginTransaction())
        {
            using var doc = Command(conn, tx, "INSERT INTO rag_documents(doc_id, source, title, content, content_hash, created_at, indexed_at) VALUES('doc:'||$i,$s,'t','c','h',$i,$i)");
            using var chunk = Command(conn, tx, "INSERT INTO rag_chunks(chunk_id, doc_id, seq, source, created_at, text, content_hash, token_estimate, embedded_at) VALUES('doc:'||$i||'#0','doc:'||$i,0,$s,$i,$x,'h',150,1)");
            using var vector = Command(conn, tx, "INSERT INTO rag_chunk_embeddings(chunk_id, embedding) VALUES('doc:'||$i||'#0',$e)");
            var text = new StringBuilder();
            for (int i = 0; i < Rows; i++)
            {
                string source = i % 5000 == 4999 ? RagSource.Web : (i % 10) switch { 0 => RagSource.RepoDocs, < 5 => RagSource.AgentMemories, _ => RagSource.OmniLogs };
                text.Clear();
                if (random.Next(2) == 0) text.Append("scheduler ");
                if (random.Next(10) == 0) text.Append("backtester ");
                for (int w = random.Next(WordsPerChunk / 2, WordsPerChunk); w > 0; w--) text.Append(vocabulary[random.Next(vocabulary.Length)]).Append(' ');

                Run(doc, ("$i", i), ("$s", source));
                Run(chunk, ("$i", i), ("$s", source), ("$x", text.ToString()));
                Run(vector, ("$i", i), ("$e", ReplicaEmbedder.PackEmbedding(RandomVector(random))));
            }
            tx.Commit();
        }

        var gate = new RagEmbedGate();
        if (!vectorLeg) gate.Close(() => { });
        embed = WordVectorEmbedder.Create(db, workDirectory, [("the", RandomVector(random))]);
        retriever = new HybridRetriever(db, embed, gate);
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration)
        => hits = await retriever.SearchAsync(query, new RagSearchOptions { MaxResults = 100, Sources = sources, ExcludeSources = excluded });

    public Task<string> OutputDigestAsync()
        => Task.FromResult(hits.Count + " " + Harness.Digest(Encoding.UTF8.GetBytes(string.Join("\n",
            hits.Select(h => $"{h.ChunkId} {h.VectorRank} {h.LexicalRank} {h.Score:R}")))));

    public Task CleanupAsync()
    {
        embed?.Dispose();
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }

    private static float[] RandomVector(Random random)
    {
        var v = new float[ReplicaEmbedder.EmbeddingDim];
        double norm = 0;
        for (int i = 0; i < v.Length; i++) { v[i] = random.NextSingle() * 2 - 1; norm += v[i] * v[i]; }
        for (int i = 0; i < v.Length; i++) v[i] /= (float)Math.Sqrt(norm);
        return v;
    }

    private static SqliteCommand Command(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    private static void Run(SqliteCommand cmd, params (string Name, object Value)[] values)
    {
        cmd.Parameters.Clear();
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }
}

/// <summary>Every embedding scored, no filter: the scan alone.</summary>
public sealed class KliveRAGVectorBenchmark() : KliveRAGSearchBenchmark("vector-all", "the", true, null, null);

/// <summary>Every embedding scored for one source that holds a tenth of them.</summary>
public sealed class KliveRAGVectorOneSourceBenchmark() : KliveRAGSearchBenchmark("vector-one-source", "the", true, [RagSource.RepoDocs], null);

/// <summary>Every embedding scored for a source of 20 chunks.</summary>
public sealed class KliveRAGVectorRareSourceBenchmark() : KliveRAGSearchBenchmark("vector-rare-source", "the", true, [RagSource.Web], null);

/// <summary>The common words for a source of 20 chunks.</summary>
public sealed class KliveRAGLexicalRareSourceBenchmark() : KliveRAGSearchBenchmark("lexical-rare-source", "scheduler backtester", false, [RagSource.Web], null);

/// <summary>Two words that about half of the chunks contain, no filter.</summary>
public sealed class KliveRAGLexicalBenchmark() : KliveRAGSearchBenchmark("lexical-common-words", "scheduler backtester", false, null, null);

/// <summary>The same with a source left out, as every automatic prompt search has.</summary>
public sealed class KliveRAGLexicalExcludingBenchmark() : KliveRAGSearchBenchmark("lexical-excluding-a-source", "scheduler backtester", false, null, [RagSource.OmniLogs]);

/// <summary>The same for one source that holds a tenth of the chunks.</summary>
public sealed class KliveRAGLexicalOneSourceBenchmark() : KliveRAGSearchBenchmark("lexical-one-source", "scheduler backtester", false, [RagSource.RepoDocs], null);
