using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Search
{
    /// <summary>
    /// Finds the messages that still need an embedding without re-reading the corpus each time. Three
    /// cursors: messages stored since the last pass (by rowid), the history of each tracked identity not
    /// read yet (a person promoted to tracked brings new ones), and new stimulus/reply pairs. Once a week
    /// every history is read again, for what no cursor sees: a short message edited into a long one.
    /// The cursors live in omniscience_meta, so a restart does not start over. Used by one caller at a time.
    /// </summary>
    internal sealed class EmbeddingBacklog
    {
        internal const string MetaKey = "message_embedding_cursor_v1";
        internal static readonly TimeSpan SweepEvery = TimeSpan.FromDays(7);
        private const int MinContentChars = 8;
        private const long Window = 5000; // rows looked at per statement, so no single read runs long

        internal sealed class Cursor
        {
            public long MessagesThrough;      // messages.rowid: every newer row is still to be looked at
            public long PairsThrough;         // stimulus_reply_pairs.pair_id, likewise
            public long SweptAt;
            public HashSet<string> Covered = new(StringComparer.Ordinal); // identities whose history has been read
            public string? Scanning;          // the identity being read, and how far
            public long ScanSentAt = long.MinValue;
            public long ScanRowId = long.MinValue;

            public Cursor Copy()
            {
                var copy = (Cursor)MemberwiseClone();
                copy.Covered = new HashSet<string>(Covered, StringComparer.Ordinal);
                return copy;
            }
        }

        internal sealed record Batch(List<(string MessageId, string Content)> Rows, Cursor After);

        private readonly OmniscienceDb db;
        private readonly Func<DateTimeOffset> utcNow;
        private Cursor? cursor;
        private string? saved;

        internal EmbeddingBacklog(OmniscienceDb db, Func<DateTimeOffset>? utcNow = null)
        {
            this.db = db;
            this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>
        /// Up to <paramref name="size"/> messages to embed (fewer = caught up). The cursors only move once
        /// <see cref="CommitAsync"/> is told the batch was stored.
        /// </summary>
        internal Batch Next(int size, CancellationToken ct)
        {
            using var conn = db.Open();
            long newest = Scalar(conn, "SELECT COALESCE(MAX(rowid),0) FROM messages");
            long now = utcNow().ToUnixTimeMilliseconds();
            var at = (cursor ??= Load(conn))?.Copy();
            // No cursor yet, or rowids went backwards (another database file): begin again.
            if (at == null || at.MessagesThrough > newest)
                at = new Cursor { MessagesThrough = newest, SweptAt = now };
            else if (now - at.SweptAt >= (long)SweepEvery.TotalMilliseconds)
            {
                at.Covered.Clear();
                at.Scanning = null;
                at.PairsThrough = 0;
                at.SweptAt = now;
            }

            var tracked = TrackedIdentities(conn);
            at.Covered.IntersectWith(tracked);
            var rows = new Dictionary<string, string>(StringComparer.Ordinal);
            NewMessages(conn, at, newest, rows, size, ct);
            Histories(conn, at, tracked, rows, size, ct);
            NewStimuli(conn, at, rows, size, ct);
            return new Batch(rows.Select(row => (row.Key, row.Value)).ToList(), at);
        }

        internal async Task CommitAsync(Batch batch, CancellationToken ct)
        {
            cursor = batch.After;
            string json = JsonConvert.SerializeObject(batch.After);
            if (json == saved) return;
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO omniscience_meta(key, value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                cmd.Parameters.AddWithValue("$k", MetaKey);
                cmd.Parameters.AddWithValue("$v", json);
                cmd.ExecuteNonQuery();
                saved = json;
            }
            finally { db.WriteLock.Release(); }
        }

        private static void NewMessages(SqliteConnection conn, Cursor at, long newest, Dictionary<string, string> rows, int size, CancellationToken ct)
        {
            while (at.MessagesThrough < newest && rows.Count < size)
            {
                ct.ThrowIfCancellationRequested();
                long upTo = Math.Min(newest, at.MessagesThrough + Window);
                using var cmd = conn.CreateCommand();
                // The + keeps SQLite on the rowid range: through the author index it would read every tracked message.
                cmd.CommandText = @"SELECT m.message_id, m.content, m.rowid FROM messages m
                    WHERE m.rowid > $after AND m.rowid <= $upTo
                      AND +m.author_identity_id IN (SELECT pi.identity_id FROM platform_identities pi
                            JOIN persons p ON p.person_id = pi.person_id WHERE p.tier = 'tracked')
                      AND m.content IS NOT NULL AND length(m.content) >= $min
                      AND NOT EXISTS (SELECT 1 FROM message_embeddings e WHERE e.message_id = m.message_id)
                    ORDER BY m.rowid LIMIT $n";
                cmd.Parameters.AddWithValue("$after", at.MessagesThrough);
                cmd.Parameters.AddWithValue("$upTo", upTo);
                int wanted = size - rows.Count;
                var (read, last, _) = Collect(cmd, rows, wanted);
                at.MessagesThrough = read == wanted ? last : upTo;
            }
        }

        private static void Histories(SqliteConnection conn, Cursor at, HashSet<string> tracked, Dictionary<string, string> rows, int size, CancellationToken ct)
        {
            if (at.Scanning != null && !tracked.Contains(at.Scanning)) at.Scanning = null;
            while (rows.Count < size)
            {
                ct.ThrowIfCancellationRequested();
                if (at.Scanning == null)
                {
                    at.Scanning = tracked.FirstOrDefault(id => !at.Covered.Contains(id));
                    at.ScanSentAt = at.ScanRowId = long.MinValue;
                    if (at.Scanning == null) return;
                }
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT m.message_id, m.content, m.rowid, m.sent_at FROM messages m
                    WHERE m.author_identity_id = $author
                      AND (m.sent_at > $sentAt OR (m.sent_at = $sentAt AND m.rowid > $rowId)) AND m.sent_at >= $sentAt
                      AND m.content IS NOT NULL AND length(m.content) >= $min
                      AND NOT EXISTS (SELECT 1 FROM message_embeddings e WHERE e.message_id = m.message_id)
                    ORDER BY m.sent_at, m.rowid LIMIT $n";
                cmd.Parameters.AddWithValue("$author", at.Scanning);
                cmd.Parameters.AddWithValue("$sentAt", at.ScanSentAt);
                cmd.Parameters.AddWithValue("$rowId", at.ScanRowId);
                int wanted = size - rows.Count;
                var (read, last, lastSentAt) = Collect(cmd, rows, wanted);
                if (read == wanted) { at.ScanRowId = last; at.ScanSentAt = lastSentAt; }
                else { at.Covered.Add(at.Scanning); at.Scanning = null; }
            }
        }

        // The messages tracked people replied to. Their authors are usually other people, but replica
        // stimulus matching needs them in the index.
        private static void NewStimuli(SqliteConnection conn, Cursor at, Dictionary<string, string> rows, int size, CancellationToken ct)
        {
            long newest = Scalar(conn, "SELECT COALESCE(MAX(pair_id),0) FROM stimulus_reply_pairs");
            while (at.PairsThrough < newest && rows.Count < size)
            {
                ct.ThrowIfCancellationRequested();
                long upTo = Math.Min(newest, at.PairsThrough + Window);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT m.message_id, m.content, srp.pair_id FROM stimulus_reply_pairs srp
                    CROSS JOIN messages m ON m.message_id = srp.stimulus_message_id
                    WHERE srp.pair_id > $after AND srp.pair_id <= $upTo
                      AND m.content IS NOT NULL AND length(m.content) >= $min
                      AND NOT EXISTS (SELECT 1 FROM message_embeddings e WHERE e.message_id = m.message_id)
                    ORDER BY srp.pair_id LIMIT $n";
                cmd.Parameters.AddWithValue("$after", at.PairsThrough);
                cmd.Parameters.AddWithValue("$upTo", upTo);
                int wanted = size - rows.Count;
                var (read, last, _) = Collect(cmd, rows, wanted);
                at.PairsThrough = read == wanted ? last : upTo;
            }
        }

        private static (int Read, long LastId, long LastSentAt) Collect(SqliteCommand cmd, Dictionary<string, string> rows, int wanted)
        {
            cmd.Parameters.AddWithValue("$min", MinContentChars);
            cmd.Parameters.AddWithValue("$n", wanted);
            int read = 0;
            long lastId = 0, lastSentAt = 0;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows[r.GetString(0)] = r.GetString(1);
                lastId = r.GetInt64(2);
                if (r.FieldCount > 3) lastSentAt = r.GetInt64(3);
                read++;
            }
            return (read, lastId, lastSentAt);
        }

        private static HashSet<string> TrackedIdentities(SqliteConnection conn)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT pi.identity_id FROM platform_identities pi
                JOIN persons p ON p.person_id = pi.person_id WHERE p.tier = 'tracked'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }

        private Cursor? Load(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM omniscience_meta WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", MetaKey);
            saved = cmd.ExecuteScalar() as string;
            // An unreadable cursor costs one full read of the tracked histories, nothing else.
            try { return saved == null ? null : JsonConvert.DeserializeObject<Cursor>(saved); }
            catch (JsonException) { return null; }
        }

        private static long Scalar(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }
}
