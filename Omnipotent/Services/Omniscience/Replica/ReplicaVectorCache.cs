using Microsoft.Data.Sqlite;

namespace Omnipotent.Services.Omniscience.Replica;

/// <summary>
/// The embeddings of one person's own messages, held in memory between Replica replies. Each reply, each side of a
/// compare and each fidelity pair read them all from SQLite, through a join that fetches every message the person
/// ever wrote (the author index holds no message_id; see <see cref="ReplicaReadinessCounts"/>, which timed it at
/// 71–149 s). Now that read happens once per person; after it only embeddings stored since are read.
/// Vectors are kept as one byte per dimension, a quarter of their size, which moves a cosine by well under 0.01.
/// </summary>
internal sealed class ReplicaVectorCache
{
    internal readonly record struct Hit(string MessageId, string Conversation, string? Kind, long SentAt, float Cosine);

    private const int Dim = ReplicaEmbedder.EmbeddingDim;
    private const int BlockRows = 8192;
    private const long DefaultMaxBytes = 256L * 1024 * 1024;

    /// <summary>A run of rows, never changed once it is in a <see cref="Vectors"/>.</summary>
    private sealed record Block(string[] Ids, string[] Conversations, string?[] Kinds, long[] SentAt, float[] Scales, sbyte[] Values)
    {
        public int Count => Ids.Length;
    }

    /// <summary>What is loaded for one person: their identities then, and the last embedding row seen.</summary>
    private sealed record Vectors(string Identities, long ThroughRowid, IReadOnlyList<Block> Blocks)
    {
        public long Bytes => Blocks.Sum(b => (long)b.Count * (Dim + 120)); // vector plus ids, times and references
    }

    private sealed class Entry
    {
        public Vectors? Current;
        public Task<Vectors>? Loading;
        public long LastUsed;
    }

    private readonly OmniscienceDb db;
    private readonly long maxBytes;
    private readonly Action<Exception>? onError;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private long uses;

    /// <param name="onError">Told when a load fails: whoever asked for it may have stopped waiting.</param>
    internal ReplicaVectorCache(OmniscienceDb db, Action<Exception>? onError = null, long maxBytes = DefaultMaxBytes)
    {
        this.db = db;
        this.onError = onError;
        this.maxBytes = maxBytes;
    }

    /// <summary>
    /// Every message of the person sent by <paramref name="asOf"/> whose cosine to the query reaches
    /// <paramref name="minCosine"/>. Null when the first load outlasts <paramref name="wait"/>: it carries on, and a
    /// later call finds it done. A null <paramref name="wait"/> waits for it.
    /// </summary>
    internal async Task<List<Hit>?> SearchAsync(string personId, float[] query, long asOf, float minCosine,
        IReadOnlySet<string>? exclusions, TimeSpan? wait, CancellationToken ct)
    {
        Task<Vectors> loading = Refresh(personId);
        if (wait is { } limit && !loading.IsCompleted)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(loading, Task.Delay(limit, stop.Token));
            stop.Cancel();
            ct.ThrowIfCancellationRequested();
            if (!loading.IsCompleted) return null;
        }
        Vectors vectors = await loading.WaitAsync(ct);
        return query.Length == Dim ? await Task.Run(() => Scan(vectors, query, asOf, minCosine, exclusions, ct), ct) : new List<Hit>();
    }

    private static List<Hit> Scan(Vectors vectors, float[] query, long asOf, float minCosine, IReadOnlySet<string>? exclusions, CancellationToken ct)
    {
        var hits = new List<Hit>();
        foreach (var block in vectors.Blocks)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < block.Count; i++)
            {
                if (block.SentAt[i] > asOf) continue;
                var row = block.Values.AsSpan(i * Dim, Dim);
                float dot = 0f;
                for (int d = 0; d < Dim; d++) dot += query[d] * row[d];
                float cosine = dot * block.Scales[i];
                if (cosine < minCosine || exclusions?.Contains(block.Ids[i]) == true) continue;
                hits.Add(new Hit(block.Ids[i], block.Conversations[i], block.Kinds[i], block.SentAt[i], cosine));
            }
        }
        // Embedding a message again gives its row a new rowid, so it is read a second time: the later copy counts.
        hits.Reverse();
        return hits.DistinctBy(h => h.MessageId).ToList();
    }

    /// <summary>Brings the person's vectors up to date, sharing a load that is already running.</summary>
    private Task<Vectors> Refresh(string personId)
    {
        lock (entries)
        {
            if (!entries.TryGetValue(personId, out var entry)) entries[personId] = entry = new Entry();
            entry.LastUsed = ++uses;
            if (entry.Loading is { } running) return running;
            // The request's ambient state must not follow a load that may outlive it.
            using (ExecutionContext.SuppressFlow())
                return entry.Loading = Task.Run(() => Load(personId, entry));
        }
    }

    private Vectors Load(string personId, Entry entry)
    {
        try
        {
            var loaded = Read(personId, entry.Current);
            lock (entries)
            {
                entry.Current = loaded;
                // The least recently used go until the rest fit; the one just asked for always stays.
                foreach (var (key, old) in entries.OrderBy(e => e.Value.LastUsed).ToList())
                {
                    if (entries.Values.Sum(e => e.Current?.Bytes ?? 0) <= maxBytes) break;
                    if (old != entry && old.Loading == null) entries.Remove(key);
                }
            }
            return loaded;
        }
        catch (Exception ex) { onError?.Invoke(ex); throw; }
        finally { lock (entries) entry.Loading = null; }
    }

    private Vectors Read(string personId, Vectors? have)
    {
        using var conn = db.Open();
        var identities = Analytics.AnalyticHelpers.GetPersonIdentityIds(conn, personId);
        string key = string.Join("|", identities.OrderBy(i => i, StringComparer.Ordinal));
        // One snapshot for the high-water mark and the rows, so nothing stored meanwhile is missed or read twice.
        using var tx = conn.BeginTransaction(deferred: true);
        long through;
        using (var max = conn.CreateCommand())
        {
            max.Transaction = tx;
            max.CommandText = "SELECT COALESCE(MAX(rowid),0) FROM message_embeddings";
            through = Convert.ToInt64(max.ExecuteScalar());
        }
        // A merge changes whose messages these are: start again.
        if (have != null && have.Identities != key) have = null;
        if (identities.Count == 0) return new Vectors(key, through, Array.Empty<Block>());
        if (have != null && through <= have.ThroughRowid) return have;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        string authors = Analytics.AnalyticHelpers.BindInClause(cmd, "i", identities);
        // CROSS JOIN fixes the order: new embeddings first, each finding its message by key.
        string from = have == null
            ? "messages m CROSS JOIN message_embeddings e ON e.message_id=m.message_id"
            : "message_embeddings e CROSS JOIN messages m ON m.message_id=e.message_id";
        cmd.CommandText = $@"SELECT e.message_id, m.conversation_id, c.kind, m.sent_at, e.embedding
            FROM {from} LEFT JOIN conversations c ON c.conversation_id=m.conversation_id
            WHERE m.author_identity_id IN ({authors})" + (have == null ? "" : " AND e.rowid > $after");
        if (have != null) cmd.Parameters.AddWithValue("$after", have.ThroughRowid);

        var blocks = have?.Blocks.ToList() ?? new List<Block>();
        var conversations = new Dictionary<string, string>(StringComparer.Ordinal); // one string per conversation, not per message
        var rows = new List<(string Id, string Conversation, string? Kind, long SentAt, float Scale, sbyte[] Values)>();
        void Flush()
        {
            if (rows.Count == 0) return;
            var next = Build(rows);
            // Small additions join the last block, so many of them do not become many blocks.
            if (blocks.Count > 0 && blocks[^1].Count + next.Count <= BlockRows) blocks[^1] = Join(blocks[^1], next);
            else blocks.Add(next);
            rows.Clear();
        }
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var blob = (byte[])r.GetValue(4);
                if (blob.Length != Dim * sizeof(float)) continue;
                var (scale, values) = Quantise(ReplicaEmbedder.UnpackEmbedding(blob));
                string conversation = r.GetString(1);
                if (!conversations.TryGetValue(conversation, out var shared)) conversations[conversation] = shared = conversation;
                rows.Add((r.GetString(0), shared, r.IsDBNull(2) ? null : string.Intern(r.GetString(2)), r.GetInt64(3), scale, values));
                if (rows.Count == BlockRows) Flush();
            }
        }
        Flush();
        return new Vectors(key, through, blocks);
    }

    private static (float Scale, sbyte[] Values) Quantise(float[] vector)
    {
        float max = 0f;
        foreach (float v in vector) max = Math.Max(max, Math.Abs(v));
        var values = new sbyte[vector.Length];
        if (max == 0f) return (0f, values);
        for (int i = 0; i < vector.Length; i++) values[i] = (sbyte)MathF.Round(vector[i] / max * 127f);
        return (max / 127f, values);
    }

    private static Block Build(List<(string Id, string Conversation, string? Kind, long SentAt, float Scale, sbyte[] Values)> rows)
    {
        var values = new sbyte[rows.Count * Dim];
        for (int i = 0; i < rows.Count; i++) rows[i].Values.CopyTo(values, i * Dim);
        return new Block(rows.Select(x => x.Id).ToArray(), rows.Select(x => x.Conversation).ToArray(), rows.Select(x => x.Kind).ToArray(),
            rows.Select(x => x.SentAt).ToArray(), rows.Select(x => x.Scale).ToArray(), values);
    }

    private static Block Join(Block a, Block b) => new(a.Ids.Concat(b.Ids).ToArray(), a.Conversations.Concat(b.Conversations).ToArray(),
        a.Kinds.Concat(b.Kinds).ToArray(), a.SentAt.Concat(b.SentAt).ToArray(), a.Scales.Concat(b.Scales).ToArray(), a.Values.Concat(b.Values).ToArray());
}
