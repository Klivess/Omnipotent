using Microsoft.ML.Tokenizers;
using Omnipotent.Benchmarks;
using Omnipotent.Services.KliveRAG;
using System.Reflection;

namespace Omnipotent.Tests.KliveRAG
{
    /// <summary>An embed queue whose model is a table of word vectors, so a text can be made to fail in the model itself:
    /// the tokenizer knows words the table has no row for.</summary>
    public abstract class RagEmbedTestBase : RagLegTestBase
    {
        private static readonly string[] Known = { "[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]", "good" };
        private protected readonly RagEmbedQueue Queue;

        protected RagEmbedTestBase()
        {
            Queue = WordVectorEmbedder.Create(Db, Folder, new[] { ("good", Enumerable.Repeat(0.05f, ReplicaEmbedder.EmbeddingDim).ToArray()) });
            UseVocabulary(Known.Append("poison"));
        }

        public override void Dispose()
        {
            Queue.Dispose();
            base.Dispose();
        }

        /// <summary>"poison" becomes an unknown word like any other.</summary>
        protected void PoisonIsCured() => UseVocabulary(Known);

        /// <summary>No word has a row, so every text fails.</summary>
        protected void ModelIsDown() => UseVocabulary(Enumerable.Range(0, 1000).Select(i => "filler" + i).Concat(Known));

        protected void ModelIsBack() => UseVocabulary(Known.Append("poison"));

        private void UseVocabulary(IEnumerable<string> words)
        {
            string file = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(file, string.Join("\n", words) + "\n");
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            object embedder = typeof(RagEmbedQueue).GetField("embedder", hidden)!.GetValue(Queue)!;
            typeof(ReplicaEmbedder).GetField("tokenizer", hidden)!.SetValue(embedder,
                BertTokenizer.Create(file, new BertOptions { LowerCaseBeforeTokenization = true, ApplyBasicTokenization = true }));
        }

        /// <summary>The passes the service's loop makes: a failed one is logged and the next follows.</summary>
        protected async Task Passes(int count)
        {
            for (int i = 0; i < count; i++)
                try { await Queue.EmbedNextBatchAsync(CancellationToken.None); } catch (Exception) { }
        }

        protected long Count(string sql)
        {
            using var conn = Db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        protected long Embedded(string docs) => Count($"SELECT COUNT(*) FROM rag_chunks c JOIN rag_chunk_embeddings e ON e.chunk_id=c.chunk_id WHERE c.embedded_at IS NOT NULL AND c.doc_id LIKE '{docs}%'");
    }

    /// <summary>Uses only members the queue had before chunks could be set aside, so it also runs on that version, and
    /// fails there: the batch is chosen the same way every time, so one bad text at its head stopped all the others.</summary>
    public class KliveRAGEmbedStallTests : RagEmbedTestBase
    {
        [Fact]
        public async Task OneBadText_DoesNotStopTheOthers()
        {
            Add("bad", RagSource.AgentMemories, "poison");
            for (int i = 0; i < 200; i++) Add("good:" + i, RagSource.AgentMemories, "good");

            await Passes(4);

            Assert.Equal(200, Embedded("good:"));
            Assert.Equal(0, Embedded("bad"));
        }
    }
}
