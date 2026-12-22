using Microsoft.Data.Sqlite;
using Omnipotent.Services.Omniscience.Analytics;
using Omnipotent.Services.Omniscience.Replica;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Search
{
    /// <summary>
    /// Nearest messages to a query vector. The stored vectors are kept in memory at one byte per dimension
    /// (about 0.4 KB a message, a quarter of the stored size), read once and then only topped up with what
    /// was embedded since; the best candidates are scored again from the stored vectors, so the scores are
    /// exact. One read serves every waiting search and goes on when a caller gives up, so abandoned
    /// requests never pile up on the disk. Released again when nobody searches.
    /// </summary>
    internal sealed class EmbeddingSearch
    {
        private const int Dim = ReplicaEmbedder.EmbeddingDim;
        private const int ChunkRows = 4096;
        /// <summary>Someone with this few messages is searched through their own messages, not the whole index.</summary>
        private const long OwnMessagesScan = 20_000;

        /// <summary>Authors holds, for each vector, the number AuthorNumbers gives the identity that wrote the message (-1 if the message is gone).</summary>
        private sealed record Vectors(sbyte[][] Values, float[][] InverseNorms, long[][] RowIds, int[][] Authors,
            ImmutableDictionary<string, int> AuthorNumbers, int Count, long LastRowId)
        {
            public static readonly Vectors None = new(Array.Empty<sbyte[]>(), Array.Empty<float[]>(), Array.Empty<long[]>(), Array.Empty<int[]>(),
                ImmutableDictionary<string, int>.Empty, 0, 0);
        }

        private readonly OmniscienceDb db;
        private readonly CancellationToken shutdown;
        private readonly object gate = new();
        private Vectors vectors = Vectors.None;
        private Task<Vectors>? refresh;
        private DateTime lastUsedUtc = DateTime.UtcNow;

        internal EmbeddingSearch(OmniscienceDb db, CancellationToken shutdown = default)
        {
            this.db = db;
            this.shutdown = shutdown;
        }

        internal int LoadedCount { get { lock (gate) return vectors.Count; } }
        /// <summary>True while vectors are being read into memory.</summary>
        internal bool IsLoading { get { lock (gate) return refresh is { IsCompleted: false }; } }
        /// <summary>How many stored vectors searches over the index have asked the database for.</summary>
        internal long LookedUpRows => Interlocked.Read(ref lookedUpRows);
        private long lookedUpRows;

        internal async Task<List<(string MessageId, float Score)>> SearchAsync(float[] query, string? personId, int limit, CancellationToken ct)
        {
            List<string>? identities = null;
            if (!string.IsNullOrEmpty(personId))
            {
                using var conn = db.Open();
                identities = AnalyticHelpers.GetPersonIdentityIds(conn, personId);
                if (identities.Count == 0) return new();
                if (MessageCount(conn, personId) <= OwnMessagesScan) return ScanOwnMessages(conn, query, identities, limit, ct);
            }

            var all = await GetVectorsAsync().WaitAsync(ct);
            HashSet<int>? authors = null;
            if (identities != null)
            {
                authors = new();
                foreach (var identity in identities)
                    if (all.AuthorNumbers.TryGetValue(identity, out int number)) authors.Add(number);
                if (authors.Count == 0) return new(); // nothing of theirs is embedded
            }
            // Rounding to a byte moves scores by well under 0.01, so a few spare candidates hold every true hit.
            int wanted = limit * 4 + 50;
            var (rows, scores) = Score(all, query, authors, ct);
            Array.Sort(scores, rows);
            Array.Reverse(rows);

            var found = new List<(string MessageId, float Score)>();
            using (var conn = db.Open())
            {
                // One round, unless some of the rows were embedded again since the read.
                for (int start = 0; start < rows.Length && found.Count < wanted; start += wanted)
                {
                    ct.ThrowIfCancellationRequested();
                    var candidates = rows.AsSpan(start, Math.Min(wanted, rows.Length - start));
                    Interlocked.Add(ref lookedUpRows, candidates.Length);
                    Lookup(conn, query, candidates, found);
                }
            }
            return Best(found, limit);
        }

        /// <summary>Gives the memory back once no search has run for <paramref name="idleFor"/>.</summary>
        internal void ReleaseIfIdle(TimeSpan idleFor)
        {
            lock (gate)
                if (refresh is null or { IsCompleted: true } && DateTime.UtcNow - lastUsedUtc >= idleFor)
                {
                    vectors = Vectors.None;
                    refresh = null; // its result holds the vectors too
                }
        }

        private Task<Vectors> GetVectorsAsync()
        {
            lock (gate)
            {
                lastUsedUtc = DateTime.UtcNow;
                if (refresh is null or { IsCompleted: true })
                {
                    // The request's ambient state (trace, cache scope) must not follow the read into the background.
                    using (ExecutionContext.SuppressFlow()) refresh = Task.Run(Refresh);
                    _ = refresh.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // seen even if every caller left
                }
                return refresh;
            }
        }

        private Vectors Refresh()
        {
            Vectors have;
            lock (gate) have = vectors;
            using (var conn = db.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(MAX(rowid),0) FROM message_embeddings";
                if (Convert.ToInt64(cmd.ExecuteScalar()) < have.LastRowId) have = Vectors.None;
            }
            // Read a page at a time: one long reader would hold the write-ahead log open for the whole load.
            while (true)
            {
                shutdown.ThrowIfCancellationRequested();
                var next = AppendPage(have);
                if (next.LastRowId == have.LastRowId) break;
                have = next;
                lock (gate) vectors = have; // kept even if a later page fails
            }
            lock (gate) vectors = have;
            return have;
        }

        // Rows are only ever written past Count, so searches still holding the previous value are unaffected.
        private Vectors AppendPage(Vectors have)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT e.rowid, e.embedding, m.author_identity_id FROM message_embeddings e
                LEFT JOIN messages m ON m.message_id = e.message_id
                WHERE e.rowid > $after ORDER BY e.rowid LIMIT $n";
            cmd.Parameters.AddWithValue("$after", have.LastRowId);
            cmd.Parameters.AddWithValue("$n", ChunkRows);
            var (values, norms, rowIds, authors, authorNumbers, count, last) = have;
            var numbers = authorNumbers.ToBuilder();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                last = r.GetInt64(0);
                var blob = (byte[])r.GetValue(1);
                if (blob.Length != Dim * sizeof(float)) continue;
                int chunk = count / ChunkRows, slot = count % ChunkRows;
                if (chunk == values.Length)
                {
                    values = values.Append(new sbyte[ChunkRows * Dim]).ToArray();
                    norms = norms.Append(new float[ChunkRows]).ToArray();
                    rowIds = rowIds.Append(new long[ChunkRows]).ToArray();
                    authors = authors.Append(new int[ChunkRows]).ToArray();
                }
                norms[chunk][slot] = Quantise(MemoryMarshal.Cast<byte, float>(blob), values[chunk].AsSpan(slot * Dim, Dim));
                rowIds[chunk][slot] = last;
                int author = -1;
                if (!r.IsDBNull(2) && !numbers.TryGetValue(r.GetString(2), out author)) numbers.Add(r.GetString(2), author = numbers.Count);
                authors[chunk][slot] = author;
                count++;
            }
            return new Vectors(values, norms, rowIds, authors, numbers.ToImmutable(), count, last);
        }

        /// <summary>Scores every vector, or only those written by <paramref name="authors"/>.</summary>
        private static (long[] Rows, float[] Scores) Score(Vectors all, float[] query, HashSet<int>? authors, CancellationToken ct)
        {
            var q = new sbyte[Dim];
            Quantise(query, q);
            var rows = new long[all.Count];
            var scores = new float[all.Count];
            int kept = 0;
            for (int i = 0; i < all.Count; i++)
            {
                int chunk = i / ChunkRows, slot = i % ChunkRows;
                if (slot == 0) ct.ThrowIfCancellationRequested();
                if (authors != null && !authors.Contains(all.Authors[chunk][slot])) continue;
                rows[kept] = all.RowIds[chunk][slot];
                scores[kept++] = Dot(q, all.Values[chunk].AsSpan(slot * Dim, Dim)) * all.InverseNorms[chunk][slot];
            }
            Array.Resize(ref rows, kept); // no copy when nothing was left out
            Array.Resize(ref scores, kept);
            return (rows, scores);
        }

        /// <summary>Scales the vector to signed bytes and returns 1/length of the result (0 for an empty vector).</summary>
        private static float Quantise(ReadOnlySpan<float> vector, Span<sbyte> into)
        {
            float most = 0;
            foreach (float v in vector) most = Math.Max(most, Math.Abs(v));
            if (!(most > 0) || !float.IsFinite(most)) { into.Clear(); return 0; }
            long squares = 0;
            for (int i = 0; i < vector.Length; i++)
            {
                int b = (int)MathF.Round(vector[i] * 127f / most);
                into[i] = (sbyte)b;
                squares += b * b;
            }
            return 1f / MathF.Sqrt(squares);
        }

        private static int Dot(ReadOnlySpan<sbyte> a, ReadOnlySpan<sbyte> b)
        {
            var sums = Vector<int>.Zero;
            int i = 0;
            for (; i <= a.Length - Vector<sbyte>.Count; i += Vector<sbyte>.Count)
            {
                Vector.Widen(new Vector<sbyte>(a[i..]), out var aLow, out var aHigh);
                Vector.Widen(new Vector<sbyte>(b[i..]), out var bLow, out var bHigh);
                Vector.Widen(aLow * bLow, out var s0, out var s1);
                Vector.Widen(aHigh * bHigh, out var s2, out var s3);
                sums += s0 + s1 + s2 + s3;
            }
            int sum = Vector.Sum(sums);
            for (; i < a.Length; i++) sum += a[i] * b[i];
            return sum;
        }

        // A vector embedded again since the read has a new row, so its old rowid simply finds nothing.
        private static void Lookup(SqliteConnection conn, float[] query, ReadOnlySpan<long> rowIds, List<(string MessageId, float Score)> found)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT message_id, embedding FROM message_embeddings WHERE rowid IN ({string.Join(',', rowIds.ToArray())})";
            ReadScores(cmd, query, found, default);
        }

        private static List<(string MessageId, float Score)> ScanOwnMessages(SqliteConnection conn, float[] query, List<string> identities, int limit, CancellationToken ct)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"SELECT e.message_id, e.embedding FROM messages m
                CROSS JOIN message_embeddings e ON e.message_id = m.message_id
                WHERE m.author_identity_id IN ({AnalyticHelpers.BindInClause(cmd, "i", identities)})";
            var found = new List<(string MessageId, float Score)>();
            ReadScores(cmd, query, found, ct);
            return Best(found, limit);
        }

        private static void ReadScores(SqliteCommand cmd, float[] query, List<(string MessageId, float Score)> found, CancellationToken ct)
        {
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                var vector = ReplicaEmbedder.UnpackEmbedding((byte[])r.GetValue(1));
                if (vector.Length == query.Length) found.Add((r.GetString(0), ReplicaEmbedder.CosineSimilarity(query, vector)));
            }
        }

        private static List<(string MessageId, float Score)> Best(List<(string MessageId, float Score)> found, int limit) =>
            found.OrderByDescending(hit => hit.Score).Take(limit).ToList();

        private static long MessageCount(SqliteConnection conn, string personId)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT COALESCE(SUM(message_count),0) FROM person_message_counts
                WHERE person_id=$p OR person_id IN (SELECT person_id FROM persons WHERE merged_into_person_id=$p)";
            cmd.Parameters.AddWithValue("$p", personId);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }
}
