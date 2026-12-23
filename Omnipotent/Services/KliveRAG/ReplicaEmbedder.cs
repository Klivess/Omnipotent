using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using Omnipotent.Data_Handling;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;

namespace Omnipotent.Services.KliveRAG
{
    /// <summary>
    /// Local sentence embedding via the all-MiniLM-L6-v2 ONNX model.
    /// Produces 384-dim L2-normalised embeddings used by the Replica system to
    /// retrieve topic-matched message exemplars at chat time.
    ///
    /// Model + vocab are auto-downloaded on first use into
    /// SavedData/Omniscience/Replicas/_models/, from one pinned revision, and are
    /// loaded only if they are exactly the pinned files.
    ///
    /// One <see cref="InferenceSession"/> per instance, built once behind
    /// <c>sessionGate</c>. Embedding calls are not serialised: ORT allows concurrent
    /// Run() on a session, and every call builds its own input tensors.
    /// </summary>
    public class ReplicaEmbedder : IDisposable
    {
        // Pinned model assets from the official sentence-transformers/all-MiniLM-L6-v2 repository.
        // A different model file would silently change every embedding, so anything else is refused.
        private const string PinnedRevision = "1110a243fdf4706b3f48f1d95db1a4f5529b4d41";
        private const string ModelUrl = "https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/" + PinnedRevision + "/onnx/model.onnx";
        private const string VocabUrl = "https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/" + PinnedRevision + "/vocab.txt";
        private const string ModelSha256 = "6fd5d72fe4589f189f8ebc006442dbb529bb7ce38f8082112682524616046452";
        // The hub publishes a git blob id, not a SHA-256, for files it does not keep in LFS.
        private const string VocabGitBlobId = "fb140275c155a9c7c5a3b3e0e77a9e839594a938";

        public const int EmbeddingDim = 384;
        public const int MaxTokens = 256; // MiniLM-L6 supports 512; we cap at 256 to keep batch latency low

        private readonly string modelPath;
        private readonly string vocabPath;
        private readonly HttpClient http;
        private readonly Action<string> log;
        private readonly SemaphoreSlim sessionGate = new(1, 1);
        // Every instance in the process shares the files on disk, so only one may check or fetch them at a time.
        private static readonly SemaphoreSlim assetGate = new(1, 1);

        private InferenceSession? session;
        private BertTokenizer? tokenizer;

        public ReplicaEmbedder(HttpClient http, Action<string>? log = null)
        {
            this.http = http;
            this.log = log ?? (_ => { });
            string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniscienceReplicaModelsDirectory);
            Directory.CreateDirectory(dir);
            modelPath = Path.Combine(dir, "all-MiniLM-L6-v2.onnx");
            vocabPath = Path.Combine(dir, "all-MiniLM-L6-v2.vocab.txt");
        }

        /// <summary>
        /// Ensures the model + vocab are present locally and the InferenceSession
        /// is built. Safe to call repeatedly; first call downloads (~90MB).
        /// </summary>
        public async Task EnsureReadyAsync(CancellationToken ct)
        {
            if (session != null && tokenizer != null) return;
            await sessionGate.WaitAsync(ct);
            try
            {
                if (session != null && tokenizer != null) return;

                await assetGate.WaitAsync(ct);
                try
                {
                    await EnsureAssetAsync(http, ModelUrl, modelPath, Sha256, ModelSha256, log, ct);
                    await EnsureAssetAsync(http, VocabUrl, vocabPath, GitBlobId, VocabGitBlobId, log, ct);
                }
                finally { assetGate.Release(); }

                tokenizer = BertTokenizer.Create(vocabPath, new BertOptions
                {
                    LowerCaseBeforeTokenization = true,
                    ApplyBasicTokenization = true,
                });

                var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
                };
                // Helper threads sleep between runs instead of busy-waiting for the next one.
                sessionOptions.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                session = new InferenceSession(modelPath, sessionOptions);
            }
            finally { sessionGate.Release(); }
        }

        /// <summary>
        /// Embeds a single piece of text. Result is L2-normalised; use
        /// <see cref="CosineSimilarity"/> as a plain dot product.
        /// </summary>
        public async Task<float[]> EmbedAsync(string text, CancellationToken ct)
        {
            var batch = await EmbedBatchAsync(new[] { text ?? string.Empty }, ct);
            return batch[0];
        }

        /// <summary>
        /// Batch-embed many texts. Internally chunks into <paramref name="batchSize"/>-sized
        /// ONNX runs to keep peak memory bounded. Returns one L2-normalised
        /// float[<see cref="EmbeddingDim"/>] per input.
        /// </summary>
        public async Task<float[][]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct, int batchSize = 16)
        {
            await EnsureReadyAsync(ct);
            if (session == null || tokenizer == null)
                throw new InvalidOperationException("ReplicaEmbedder failed to initialise.");

            var results = new float[texts.Count][];
            for (int start = 0; start < texts.Count; start += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                int end = Math.Min(start + batchSize, texts.Count);
                int n = end - start;

                // Tokenize each text up to MaxTokens; pad to the batch's longest sequence.
                var tokenIds = new List<long>[n];
                int maxLen = 0;
                for (int i = 0; i < n; i++)
                {
                    string t = texts[start + i] ?? string.Empty;
                    if (t.Length > 4000) t = t.Substring(0, 4000); // safety cap before tokenizing huge messages
                    var ids = tokenizer.EncodeToIds(t, addSpecialTokens: true, considerPreTokenization: true);
                    var trimmed = ids.Count > MaxTokens ? new List<int>(ids).GetRange(0, MaxTokens) : new List<int>(ids);
                    var asLong = new List<long>(trimmed.Count);
                    foreach (var id in trimmed) asLong.Add(id);
                    tokenIds[i] = asLong;
                    if (asLong.Count > maxLen) maxLen = asLong.Count;
                }
                if (maxLen == 0) maxLen = 1;

                // Build dense [batch, seqLen] tensors, padded with token id 0 (the [PAD] token in BERT vocab).
                var inputIds = new DenseTensor<long>(new[] { n, maxLen });
                var attentionMask = new DenseTensor<long>(new[] { n, maxLen });
                var tokenTypeIds = new DenseTensor<long>(new[] { n, maxLen });
                for (int i = 0; i < n; i++)
                {
                    var ids = tokenIds[i];
                    for (int j = 0; j < maxLen; j++)
                    {
                        if (j < ids.Count)
                        {
                            inputIds[i, j] = ids[j];
                            attentionMask[i, j] = 1;
                        }
                        else
                        {
                            inputIds[i, j] = 0;
                            attentionMask[i, j] = 0;
                        }
                        tokenTypeIds[i, j] = 0;
                    }
                }

                var inputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
                    NamedOnnxValue.CreateFromTensor("attention_mask", attentionMask),
                    NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypeIds),
                };

                using var outputs = session.Run(inputs);
                // The model has output name "last_hidden_state" of shape [batch, seq, hidden=384].
                // We mean-pool over tokens using the attention mask, then L2-normalise.
                var hidden = outputs.First(o => o.Name == "last_hidden_state").AsTensor<float>();
                int hiddenDim = hidden.Dimensions[2];
                if (hiddenDim != EmbeddingDim)
                    throw new InvalidOperationException($"Unexpected MiniLM hidden dim {hiddenDim}; expected {EmbeddingDim}.");

                for (int i = 0; i < n; i++)
                {
                    var pooled = new float[EmbeddingDim];
                    long maskSum = 0;
                    for (int j = 0; j < maxLen; j++)
                    {
                        long m = attentionMask[i, j];
                        if (m == 0) continue;
                        maskSum += m;
                        for (int k = 0; k < EmbeddingDim; k++)
                            pooled[k] += hidden[i, j, k];
                    }
                    if (maskSum == 0) maskSum = 1;
                    double norm = 0.0;
                    for (int k = 0; k < EmbeddingDim; k++)
                    {
                        pooled[k] /= maskSum;
                        norm += pooled[k] * pooled[k];
                    }
                    norm = Math.Sqrt(norm);
                    if (norm > 0)
                    {
                        float invNorm = (float)(1.0 / norm);
                        for (int k = 0; k < EmbeddingDim; k++) pooled[k] *= invNorm;
                    }
                    results[start + i] = pooled;
                }
            }
            return results;
        }

        /// <summary>
        /// Cosine similarity, assuming both vectors are already L2-normalised
        /// (which everything from this class is).
        /// </summary>
        public static float CosineSimilarity(float[] a, float[] b)
        {
            if (a.Length != b.Length) return 0f;
            float dot = 0f;
            for (int i = 0; i < a.Length; i++) dot += a[i] * b[i];
            return dot;
        }

        /// <summary>Pack a float[] into a byte[] for storing as a SQLite BLOB.</summary>
        public static byte[] PackEmbedding(float[] vec)
        {
            var bytes = new byte[vec.Length * sizeof(float)];
            Buffer.BlockCopy(vec, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        /// <summary>Unpack a SQLite BLOB back into a float[].</summary>
        public static float[] UnpackEmbedding(byte[] bytes)
        {
            if (bytes.Length % sizeof(float) != 0)
                throw new ArgumentException("Embedding blob length not a multiple of 4.");
            var vec = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, vec, 0, bytes.Length);
            return vec;
        }

        /// <summary>
        /// Leaves exactly the pinned file at <paramref name="path"/>: a missing or different file is fetched
        /// again, and a download that is not the pinned file is deleted and refused.
        /// </summary>
        internal static async Task EnsureAssetAsync(HttpClient http, string url, string path,
            Func<string, string> fingerprint, string expected, Action<string> log, CancellationToken ct)
        {
            string name = Path.GetFileName(path);
            if (!File.Exists(path)) log($"[ReplicaEmbedder] downloading {name} ...");
            else
            {
                string found = fingerprint(path);
                if (found == expected) return;
                log($"[ReplicaEmbedder] {name} on disk is not the pinned file (its hash is {found}); downloading the pinned one ...");
            }

            string tmp = path + ".part";
            using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(tmp);
                await src.CopyToAsync(dst, ct);
            }
            string got = fingerprint(tmp);
            if (got != expected)
            {
                File.Delete(tmp);
                throw new InvalidOperationException($"The downloaded {name} is not the pinned file (expected hash {expected}, got {got}); it was not loaded.");
            }
            File.Move(tmp, path, overwrite: true);
            log($"[ReplicaEmbedder] {name} downloaded and verified ({new FileInfo(path).Length / 1024:N0} KB).");
        }

        internal static string Sha256(string path)
        {
            using var sha = SHA256.Create();
            using var s = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(s)).ToLowerInvariant();
        }

        internal static string GitBlobId(string path)
        {
            byte[] content = File.ReadAllBytes(path);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            sha.AppendData(System.Text.Encoding.ASCII.GetBytes($"blob {content.Length}\0"));
            sha.AppendData(content);
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        public void Dispose()
        {
            session?.Dispose();
            sessionGate.Dispose();
        }
    }
}
