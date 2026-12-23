using Microsoft.Data.Sqlite;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG
{
    /// <summary>
    /// Owns the local MiniLM embedder and the background loop that embeds pending chunks.
    /// Shares Omniscience's <see cref="ReplicaEmbedder"/> type (and its on-disk model files, which
    /// resolve to the same shared directory), so no model is downloaded twice. Loop shape is cloned
    /// from Omniscience's MessageEmbeddingIndex: fast cadence while catching up, slow while idle.
    /// </summary>
    public sealed class RagEmbedQueue : IDisposable
    {
        private const string CurrentModel = "all-MiniLM-L6-v2";
        private const int BatchSize = 128;

        private readonly KliveRAGDb db;
        private readonly ReplicaEmbedder embedder;
        private readonly Action<string> log;
        private readonly SemaphoreSlim embedGate = new(1, 1);
        private readonly CancellationTokenSource cts = new();

        /// <summary>How long a chunk the model could not embed is left out of the batches before it is tried again.</summary>
        internal static readonly TimeSpan SetAsideFor = TimeSpan.FromHours(6);
        /// <summary>Chunks left out of the batches because their own text fails: chunk id → that text's hash, and when it is
        /// tried again. In memory only: a restart tries them all again, and a rewritten chunk is tried at once.</summary>
        private readonly ConcurrentDictionary<string, (string ContentHash, long RetryAtMs)> setAside = new(StringComparer.Ordinal);
        /// <summary>A monotonic clock; a test moves it.</summary>
        internal Func<long> NowMs = () => Environment.TickCount64;
        /// <summary>Embedded to see whether the model works at all. Past the token cap, so it takes as much as any chunk.</summary>
        private static readonly string ProbeText = string.Concat(Enumerable.Repeat("knowledge ", 300));

        /// <summary>Set while chunks have arrived that no batch has looked for yet.</summary>
        private readonly SemaphoreSlim arrived = new(0, 1);

        public RagEmbedQueue(KliveRAGDb db, HttpClient http, Action<string> log)
        {
            this.db = db;
            this.log = log;
            embedder = new ReplicaEmbedder(http, log);
        }

        public void Dispose()
        {
            cts.Cancel();
            embedder.Dispose();
        }

        /// <summary>True once the ONNX session has been built at least once (model present + loaded).</summary>
        public bool IsWarm { get; private set; }

        /// <summary>Warms the ONNX session (first call downloads the ~25 MB model if absent).</summary>
        public async Task EnsureReadyAsync(CancellationToken ct)
        {
            await embedder.EnsureReadyAsync(ct);
            IsWarm = true;
        }

        /// <summary>Embeds a query string for the retriever's semantic leg.</summary>
        public async Task<float[]> EmbedQueryAsync(string query, CancellationToken ct)
        {
            await embedder.EnsureReadyAsync(ct);
            return await embedder.EmbedAsync(query, ct);
        }

        /// <summary>Tells the embed loop that chunks are waiting (<see cref="RagIndexWriter.ChunksAdded"/>).</summary>
        public void Wake()
        {
            if (arrived.CurrentCount > 0) return;
            try { arrived.Release(); } catch (SemaphoreFullException) { /* another arrival has said so */ }
        }

        /// <summary>Returns when chunks have arrived since the last call (true), or after <paramref name="longest"/>.</summary>
        public Task<bool> WaitForChunksAsync(TimeSpan longest, CancellationToken ct) => arrived.WaitAsync(longest, ct);

        public void StartBackgroundEmbedding()
        {
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), cts.Token); } catch { return; }
                while (!cts.IsCancellationRequested)
                {
                    int embedded = 0;
                    try { embedded = await EmbedNextBatchAsync(cts.Token); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { log($"[KliveRAG] embed batch failed: {ex.Message}"); }
                    try { await Task.Delay(embedded >= BatchSize ? TimeSpan.FromSeconds(2) : TimeSpan.FromMinutes(5), cts.Token); }
                    catch { break; }
                }
            });
        }

        /// <summary>Embeds the next batch of pending chunks. Returns how many were read (0 = caught up). Throws when the
        /// model is not working; a text it cannot embed while it works is set aside, so it does not hold up the rest.</summary>
        public async Task<int> EmbedNextBatchAsync(CancellationToken ct)
        {
            var rows = ReadPending();
            if (rows.Count == 0) return 0;

            await embedGate.WaitAsync(ct);
            try
            {
                await embedder.EnsureReadyAsync(ct);
                IReadOnlyList<PendingChunk> embedded = rows;
                IReadOnlyList<float[]> vecs;
                try { vecs = await embedder.EmbedBatchAsync(rows.Select(r => r.Text).ToList(), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    (embedded, vecs) = await EmbedOneByOneAsync(rows, ex, ct);
                }
                await StoreBatchAsync(embedded, vecs, ct);
            }
            finally { embedGate.Release(); }

            return rows.Count;
        }

        /// <summary>The first pending chunks that are not set aside.</summary>
        private List<PendingChunk> ReadPending()
        {
            long now = NowMs();
            foreach (var (id, aside) in setAside)
                if (now >= aside.RetryAtMs) setAside.TryRemove(id, out _);

            var rows = new List<PendingChunk>();
            var stillPending = new HashSet<string>(StringComparer.Ordinal);
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT chunk_id, text, content_hash FROM rag_chunks WHERE embedded_at IS NULL LIMIT $n";
            cmd.Parameters.AddWithValue("$n", BatchSize + setAside.Count);
            using var r = cmd.ExecuteReader();
            while (rows.Count < BatchSize && r.Read())
            {
                string id = r.GetString(0), hash = r.GetString(2);
                if (setAside.TryGetValue(id, out var aside) && aside.ContentHash == hash) stillPending.Add(id);
                else rows.Add(new PendingChunk(id, r.GetString(1), hash));
            }
            // A short batch has seen every pending chunk: what it did not meet was deleted or rewritten.
            if (rows.Count < BatchSize)
                foreach (string id in setAside.Keys)
                    if (!stillPending.Contains(id)) setAside.TryRemove(id, out _);
            return rows;
        }

        /// <summary>Embeds the chunks of a failed batch singly. One that fails twice, with the model working after each
        /// failure, is set aside; when the model is not working nothing is, and the batch's own error is thrown.</summary>
        private async Task<(IReadOnlyList<PendingChunk> Rows, IReadOnlyList<float[]> Vecs)> EmbedOneByOneAsync(List<PendingChunk> rows, Exception batchError, CancellationToken ct)
        {
            await EnsureModelWorksAsync(batchError, ct);
            var embedded = new List<PendingChunk>();
            var vecs = new List<float[]>();
            var failed = new List<PendingChunk>();
            string why = "";
            foreach (var row in rows)
            {
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        vecs.Add(await embedder.EmbedAsync(row.Text, ct));
                        embedded.Add(row);
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { why = ex.Message; }
                    await EnsureModelWorksAsync(batchError, ct);
                    if (attempt < 2) continue;
                    failed.Add(row);
                    break;
                }
            }

            long retryAt = NowMs() + (long)SetAsideFor.TotalMilliseconds;
            foreach (var row in failed) setAside[row.ChunkId] = (row.ContentHash, retryAt);
            if (failed.Count > 0)
                log($"[KliveRAG] {failed.Count} chunk(s) could not be embedded while the model embeds others; set aside for {SetAsideFor.TotalHours:0} h ({setAside.Count} in all, found by keywords only until then): "
                    + $"{string.Join(", ", failed.Take(5).Select(f => f.ChunkId))}{(failed.Count > 5 ? ", …" : "")}. {why}");
            return (embedded, vecs);
        }

        /// <summary>Throws <paramref name="batchError"/> unless the model embeds an ordinary text now.</summary>
        private async Task EnsureModelWorksAsync(Exception batchError, CancellationToken ct)
        {
            try { await embedder.EmbedAsync(ProbeText, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { ExceptionDispatchInfo.Capture(batchError).Throw(); }
        }

        internal readonly record struct PendingChunk(string ChunkId, string Text, string ContentHash);

        /// <summary>Saves the vectors of a batch. The batch was read and embedded without the write lock, and a
        /// changed chunk keeps its id, so a chunk rewritten or deleted since then is skipped: the new text is
        /// still pending and gets its own vector in a later batch. Returns how many were stored.</summary>
        internal async Task<int> StoreBatchAsync(IReadOnlyList<PendingChunk> rows, IReadOnlyList<float[]> vecs, CancellationToken ct)
        {
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();

                using var markCmd = conn.CreateCommand();
                markCmd.Transaction = tx;
                markCmd.CommandText = "UPDATE rag_chunks SET embedded_at=$t WHERE chunk_id=$c AND content_hash=$h AND embedded_at IS NULL";
                var mt = markCmd.Parameters.Add("$t", SqliteType.Integer);
                var mc = markCmd.Parameters.Add("$c", SqliteType.Text);
                var mh = markCmd.Parameters.Add("$h", SqliteType.Text);

                using var embCmd = conn.CreateCommand();
                embCmd.Transaction = tx;
                embCmd.CommandText = "INSERT OR REPLACE INTO rag_chunk_embeddings(chunk_id, embedding, model) VALUES($c,$e,$m)";
                var pc = embCmd.Parameters.Add("$c", SqliteType.Text);
                var pe = embCmd.Parameters.Add("$e", SqliteType.Blob);
                var pm = embCmd.Parameters.Add("$m", SqliteType.Text);
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                int stored = 0;
                for (int i = 0; i < rows.Count; i++)
                {
                    mt.Value = now;
                    mc.Value = rows[i].ChunkId;
                    mh.Value = rows[i].ContentHash;
                    if (markCmd.ExecuteNonQuery() == 0) continue;

                    pc.Value = rows[i].ChunkId;
                    pe.Value = ReplicaEmbedder.PackEmbedding(vecs[i]);
                    pm.Value = CurrentModel;
                    embCmd.ExecuteNonQuery();
                    stored++;
                }
                tx.Commit();
                return stored;
            }
            finally { db.WriteLock.Release(); }
        }

        /// <summary>Count of chunks still awaiting an embedding (for /stats).</summary>
        public int PendingCount()
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM rag_chunks WHERE embedded_at IS NULL";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }
}
