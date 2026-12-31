using Microsoft.Data.Sqlite;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Disk-backed FTS5 retrieval over each Steward's complete event log. JSONL remains the
    /// authoritative audit log; this SQLite database is a rebuildable search projection. Keeping
    /// the projection on disk avoids retaining one object and term dictionary per event forever.
    /// A contiguous per-Steward cursor makes out-of-order push delivery safe.
    /// </summary>
    public class StewardRetrievalIndex
    {
        private const int SnippetChars = 400;
        private readonly StewardEventLogStore eventLog;
        private readonly string connectionString;
        // Serialises writers only. WAL lets each search read on its own connection while a write
        // commits, so a slow fleet-wide search never holds up an event append.
        private readonly WatchedLock gate = new("shared index lock");
        private readonly System.Collections.Concurrent.ConcurrentQueue<StewardEvent> pushed = new();
        private int draining;

        public record RetrievalHit(long Sequence, string EventID, string Type, DateTime Timestamp, string Snippet, double Score);

        public record SearchHit(long Sequence, string EventID, string Type, DateTime Timestamp, string Snippet, double Score, string StewardID);

        public StewardRetrievalIndex(StewardEventLogStore eventLog)
            : this(eventLog, Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "retrieval.sqlite")) { }

        internal StewardRetrievalIndex(StewardEventLogStore eventLog, string path)
        {
            this.eventLog = eventLog;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Private cache: shared mode's table-level locks made searches wait out ingest writes.
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
            }.ToString();
            try { EnsureSchema(); }
            catch (SqliteException) when (File.Exists(path))
            {
                // The index is derived from the event logs: an index that cannot be opened or migrated
                // is set aside and rebuilt, rather than stopping Demiurge from starting.
                SqliteConnection.ClearPool(new SqliteConnection(connectionString));
                string aside = path + $".unreadable-{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(path, aside);
                foreach (string suffix in new[] { "-wal", "-shm" })
                    if (File.Exists(path + suffix)) File.Move(path + suffix, aside + suffix);
                EnsureSchema();
            }
        }

        /// <summary>
        /// Push path, raised from inside each Steward's event-append lock. It only queues the event:
        /// the write happens on a pool thread, so an append never waits on the index. A queued event
        /// not yet written is still found, because every search first pulls the log past the cursor.
        /// </summary>
        public void Ingest(StewardEvent evt)
        {
            if (evt == null || string.IsNullOrWhiteSpace(evt.StewardID) || evt.Sequence <= 0) return;
            pushed.Enqueue(evt);
            if (Interlocked.CompareExchange(ref draining, 1, 0) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(_ => DrainPushed(), null);
        }

        private void DrainPushed()
        {
            while (true)
            {
                try
                {
                    var batch = new List<StewardEvent>();
                    while (batch.Count < 500 && pushed.TryDequeue(out var evt)) batch.Add(evt);
                    if (batch.Count > 0)
                    {
                        using (gate.Enter())
                        {
                            using var conn = OpenForWrite();
                            using var tx = conn.BeginTransaction();
                            foreach (var evt in batch) Insert(conn, tx, evt);
                            foreach (string stewardID in batch.Select(e => e.StewardID).Distinct(StringComparer.Ordinal))
                                AdvanceContiguousCursor(conn, tx, stewardID);
                            tx.Commit();
                        }
                        continue;
                    }
                }
                catch
                {
                    // The index is a rebuildable projection: an event lost here is pulled from the
                    // log by the next EnsureFresh for its Steward.
                }
                Volatile.Write(ref draining, 0);
                if (pushed.IsEmpty || Interlocked.CompareExchange(ref draining, 1, 0) != 0) return;
            }
        }

        public void EnsureFresh(string stewardID, CancellationToken cancellationToken = default)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Its writes would wait minutes for that, once in the life of an index. The next search adds them.
                if (Volatile.Read(ref indexingTimes) != 0) return;
                long cursor;
                using (var conn = Open()) cursor = GetCursor(conn, stewardID);
                // Append publishes Ingest while holding the event-log lock. Never acquire that
                // lock while holding gate, or a refresh and an append can deadlock the fleet.
                var newer = eventLog.ReadSince(stewardID, cursor, max: 2000);
                if (newer.Count == 0) break;

                using (gate.Enter())
                {
                    using var write = OpenForWrite();
                    using var tx = write.BeginTransaction();
                    // A concurrent Ingest/refresh may already have inserted these rows. Inserts
                    // are idempotent and the cursor is recalculated from the committed rows.
                    foreach (var evt in newer) Insert(write, tx, evt);
                    // ReadSince returns the oldest events after the cursor, so what is missing before the first of
                    // them cannot be read at all, now or later. The cursor goes past it: stuck there, every search
                    // read everything after it again, and with 2,000 events after it this loop never ended.
                    AdvanceContiguousCursor(write, tx, stewardID, unreadableUpTo: newer[0].Sequence - 1);
                    tx.Commit();
                }
                if (newer.Count < 2000) break;
            }
        }

        public List<RetrievalHit> Search(string stewardID, string query, int topK = 12)
        {
            EnsureFresh(stewardID);
            return SearchIndexed(stewardID, query, topK);
        }

        /// <summary>The search of <see cref="Search"/> over what is indexed already. Cancelling stops the query itself.</summary>
        /// <remarks>The inner query touches only the full-text index and the covering index on (steward_id, sequence):
        /// the event rows, bodies and all, are read for the hits alone and not for every match of a common word. With few
        /// matches it is quicker to look at the row of each than to list every event of the Steward, so those are counted first.</remarks>
        internal List<RetrievalHit> SearchIndexed(string stewardID, string query, int topK = 12, CancellationToken cancellationToken = default)
        {
            var terms = Tokenize(query).Distinct(StringComparer.Ordinal).Take(24).ToList();
            if (terms.Count == 0) return new();
            string ftsQuery = BuildFtsQuery(terms);

            using var conn = Open();
            // Disposed before the connection goes back to the pool, and Dispose waits for a running callback, so an
            // interrupt never reaches the connection's next user.
            using var interrupt = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));
            try { return ReadHits(conn, stewardID, ftsQuery, topK, cancellationToken); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("The log search was given up.", ex, cancellationToken);
            }
        }

        /// <summary>Up to this many matches of all Stewards, each is looked up by itself.</summary>
        internal const int FewMatches = 1_000;

        private static bool HasFewMatches(SqliteConnection conn, string ftsQuery, CancellationToken cancellationToken)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM (SELECT 1 FROM steward_event_fts WHERE steward_event_fts MATCH $query LIMIT $limit);";
            cmd.Parameters.AddWithValue("$query", ftsQuery);
            cmd.Parameters.AddWithValue("$limit", FewMatches + 1);
            cancellationToken.ThrowIfCancellationRequested();
            return Convert.ToInt64(cmd.ExecuteScalar()) <= FewMatches;
        }

        private static List<RetrievalHit> ReadHits(SqliteConnection conn, string stewardID, string ftsQuery, int topK, CancellationToken cancellationToken)
        {
            string ofThisSteward = HasFewMatches(conn, ftsQuery, cancellationToken)
                ? "EXISTS (SELECT 1 FROM steward_events o WHERE o.id = steward_event_fts.rowid AND o.steward_id = $steward)"
                : "+rowid IN (SELECT id FROM steward_events WHERE steward_id = $steward)";
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT e.sequence, e.event_id, e.type, e.timestamp_utc, e.snippet, best.score
FROM (
    SELECT rowid AS id, bm25(steward_event_fts) AS score
    FROM steward_event_fts
    WHERE steward_event_fts MATCH $query
      AND " + ofThisSteward + @"
    ORDER BY score, id
    LIMIT $limit
) AS best
JOIN steward_events e ON e.id = best.id
ORDER BY best.score, best.id;";
            cmd.Parameters.AddWithValue("$query", ftsQuery);
            cmd.Parameters.AddWithValue("$steward", stewardID);
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(topK, 1, 100));
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = cmd.ExecuteReader();
            var hits = new List<RetrievalHit>();
            while (reader.Read())
            {
                double rank = reader.IsDBNull(5) ? 0 : reader.GetDouble(5);
                hits.Add(new RetrievalHit(
                    reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    DateTime.Parse(reader.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                    reader.GetString(4), -rank));
            }
            return hits;
        }

        /// <summary>Bring the shared index up to date for every Steward that has an event log (per-Steward cursors are preserved).</summary>
        public void EnsureAllFresh() => EnsureAllFresh(default);

        /// <summary>Returns how many Stewards it did not get to before it was cancelled.</summary>
        private int EnsureAllFresh(CancellationToken cancellationToken)
        {
            var cursors = new Dictionary<string, long>(StringComparer.Ordinal);
            using (var conn = Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT steward_id, contiguous_sequence FROM steward_retrieval_cursors;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) cursors[reader.GetString(0)] = reader.GetInt64(1);
            }
            int behind = 0;
            foreach (var stewardID in eventLog.AllStewardIDsWithLogs())
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    if (eventLog.GetLastSequence(stewardID) <= cursors.GetValueOrDefault(stewardID)) continue;
                    EnsureFresh(stewardID, cancellationToken);
                }
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref indexingTimes) != 0) behind++;
            }
            return behind;
        }

        public List<SearchHit> SearchAll(string query, int topK = 20, DateTime? sinceUtc = null) =>
            SearchAll(query, topK, sinceUtc, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan).Hits;

        /// <summary>What a search over all Stewards found. <paramref name="Behind"/> Stewards may have newer events than it
        /// saw; when <paramref name="GaveUp"/>, the search itself took too long and there are no hits to show.</summary>
        public sealed record AllHits(List<SearchHit> Hits, int Behind, bool GaveUp);

        /// <summary>Cross-Steward FTS/BM25 search over the whole shared index: the same query as Search but without the per-Steward filter, each hit annotated with its Steward id. Timestamps are ISO-8601 UTC, so the optional window filters by string comparison.</summary>
        /// <remarks>As in <see cref="SearchIndexed"/>, only the rows of the hits are read. With a row for every match of a
        /// common word, one search took twelve minutes on the server.</remarks>
        public AllHits SearchAll(string query, int topK, DateTime? sinceUtc, TimeSpan forFreshness, TimeSpan forSearch)
        {
            int behind;
            using (var catchUp = new CancellationTokenSource(forFreshness)) behind = EnsureAllFresh(catchUp.Token);
            var terms = Tokenize(query).Distinct(StringComparer.Ordinal).Take(24).ToList();
            if (terms.Count == 0) return new([], behind, false);
            using var limit = new CancellationTokenSource(forSearch);
            using var conn = Open();
            using var interrupt = limit.Token.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));
            try { return new(ReadAllHits(conn, BuildFtsQuery(terms), topK, sinceUtc, limit.Token), behind, false); }
            catch (Exception ex) when (limit.IsCancellationRequested
                && ex is OperationCanceledException or SqliteException { SqliteErrorCode: SQLitePCL.raw.SQLITE_INTERRUPT })
            {
                return new([], behind, true);
            }
        }

        private const string TimeIndex = "ix_steward_events_time";
        /// <summary>Up to this many events, an index that lacks the one on time gets it at the start of the service.</summary>
        internal const int FewEvents = 20_000;
        private int indexingTimes;
        private long triedIndexingAt = -RetryIndexingMs;
        private const long RetryIndexingMs = 3_600_000;

        /// <summary>Adds the index on time to an index of before it had one, in the background: that reads every event
        /// once. Until then a search with 'since' looks at the row of each match.</summary>
        private void IndexTimesInBackground()
        {
            if (Environment.TickCount64 - Volatile.Read(ref triedIndexingAt) < RetryIndexingMs || Interlocked.CompareExchange(ref indexingTimes, 1, 0) != 0) return;
            Volatile.Write(ref triedIndexingAt, Environment.TickCount64);
            _ = Task.Factory.StartNew(() =>
            {
                try
                {
                    using (gate.Enter())
                    {
                        using var conn = OpenForWrite();
                        using var cmd = conn.CreateCommand();
                        cmd.CommandTimeout = 0;
                        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS {TimeIndex} ON steward_events(timestamp_utc);";
                        cmd.ExecuteNonQuery();
                    }
                }
                catch { } // a search with 'since' tries again in an hour
                finally { Volatile.Write(ref indexingTimes, 0); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private static bool HasTimeIndex(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = $name;";
            cmd.Parameters.AddWithValue("$name", TimeIndex);
            return cmd.ExecuteScalar() != null;
        }

        private List<SearchHit> ReadAllHits(SqliteConnection conn, string ftsQuery, int topK, DateTime? sinceUtc, CancellationToken cancellationToken)
        {
            string inTime = "";
            if (sinceUtc != null)
            {
                bool indexed = HasTimeIndex(conn);
                if (!indexed) IndexTimesInBackground();
                inTime = !indexed || HasFewMatches(conn, ftsQuery, cancellationToken)
                    ? "AND EXISTS (SELECT 1 FROM steward_events o WHERE o.id = steward_event_fts.rowid AND o.timestamp_utc >= $since)"
                    : "AND +rowid IN (SELECT id FROM steward_events WHERE timestamp_utc >= $since)";
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT e.sequence, e.event_id, e.type, e.timestamp_utc, e.snippet, e.steward_id, best.score
FROM (
    SELECT rowid AS id, bm25(steward_event_fts) AS score
    FROM steward_event_fts
    WHERE steward_event_fts MATCH $query " + inTime + @"
    ORDER BY score, id
    LIMIT $limit
) AS best
JOIN steward_events e ON e.id = best.id
ORDER BY best.score, best.id;";
            cmd.Parameters.AddWithValue("$query", ftsQuery);
            if (sinceUtc != null) cmd.Parameters.AddWithValue("$since", sinceUtc.Value.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(topK, 1, 100));
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = cmd.ExecuteReader();
            var hits = new List<SearchHit>();
            while (reader.Read())
            {
                double rank = reader.IsDBNull(6) ? 0 : reader.GetDouble(6);
                hits.Add(new SearchHit(
                    reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    DateTime.Parse(reader.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                    reader.GetString(4), -rank, reader.GetString(5)));
            }
            return hits;
        }

        /// <summary>Each term as a quoted FTS5 phrase, so no token can be read as query syntax.</summary>
        private static string BuildFtsQuery(IEnumerable<string> terms) =>
            string.Join(" OR ", terms.Select(t => "\"" + t.Replace("\"", "\"\"") + "\""));

        internal SqliteConnection Open()
        {
            var conn = new SqliteConnection(connectionString);
            conn.Open();
            return conn;
        }

        /// <summary>
        /// A connection for adding events, whose commits do not wait for the disk one by one. A power cut
        /// can then take the last commits back, but the rows and the cursor go together, and the event log,
        /// which is flushed for every event, still has them: the next <see cref="EnsureFresh"/> adds them again.
        /// Only for writers: setting this reads the schema, which a search could not be stopped during.
        /// </summary>
        internal SqliteConnection OpenForWrite()
        {
            var conn = Open();
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA synchronous=NORMAL;";
                cmd.ExecuteNonQuery();
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        private void EnsureSchema()
        {
            using (gate.Enter())
            {
                using var conn = Open();
                bool rebuildFullText = RenameLegacySchema(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS steward_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    steward_id TEXT NOT NULL,
    sequence INTEGER NOT NULL,
    event_id TEXT NOT NULL,
    type TEXT NOT NULL,
    timestamp_utc TEXT NOT NULL,
    body TEXT NOT NULL,
    snippet TEXT NOT NULL,
    UNIQUE(steward_id, sequence)
);
CREATE INDEX IF NOT EXISTS ix_steward_events_sequence ON steward_events(steward_id, sequence);
CREATE TABLE IF NOT EXISTS steward_retrieval_cursors (
    steward_id TEXT PRIMARY KEY,
    contiguous_sequence INTEGER NOT NULL DEFAULT 0
);
CREATE VIRTUAL TABLE IF NOT EXISTS steward_event_fts USING fts5(body, content='steward_events', content_rowid='id');
CREATE TRIGGER IF NOT EXISTS steward_events_ai AFTER INSERT ON steward_events BEGIN
    INSERT INTO steward_event_fts(rowid, body) VALUES (new.id, new.body);
END;
CREATE TRIGGER IF NOT EXISTS steward_events_ad AFTER DELETE ON steward_events BEGIN
    INSERT INTO steward_event_fts(steward_event_fts, rowid, body) VALUES ('delete', old.id, old.body);
END;";
                cmd.ExecuteNonQuery();
                using (var events = conn.CreateCommand())
                {
                    events.CommandText = "SELECT COALESCE(MAX(id), 0) FROM steward_events;";
                    if (Convert.ToInt64(events.ExecuteScalar()) <= FewEvents)
                    {
                        events.CommandText = $"CREATE INDEX IF NOT EXISTS {TimeIndex} ON steward_events(timestamp_utc);";
                        events.ExecuteNonQuery();
                    }
                }
                if (rebuildFullText)
                {
                    using var rebuild = conn.CreateCommand();
                    rebuild.CommandText = "INSERT INTO steward_event_fts(steward_event_fts) VALUES('rebuild');";
                    rebuild.ExecuteNonQuery();
                }
            }
        }

        /// <summary>
        /// An index built before Projects became Demiurge holds project_events (owner column
        /// project_id), project_retrieval_cursors and a project_event_fts full-text table. Its rows are
        /// kept: the triggers, the full-text table and the old index are dropped, the tables and
        /// columns renamed, all in one transaction; the caller recreates the full-text table and
        /// rebuilds it from the kept rows. Returns true when that rebuild is needed.
        /// </summary>
        internal static bool RenameLegacySchema(SqliteConnection conn)
        {
            bool Exists(SqliteTransaction tx, string type, string name)
            {
                using var probe = conn.CreateCommand();
                probe.Transaction = tx;
                probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = $type AND name = $name";
                probe.Parameters.AddWithValue("$type", type);
                probe.Parameters.AddWithValue("$name", name);
                return Convert.ToInt64(probe.ExecuteScalar()) > 0;
            }
            void Run(SqliteTransaction tx, string sql)
            {
                using var command = conn.CreateCommand();
                command.Transaction = tx;
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            using var transaction = conn.BeginTransaction();
            if (!Exists(transaction, "table", "project_events") || Exists(transaction, "table", "steward_events"))
                return false;
            Run(transaction, "DROP TRIGGER IF EXISTS project_events_ai");
            Run(transaction, "DROP TRIGGER IF EXISTS project_events_ad");
            Run(transaction, "DROP TABLE IF EXISTS project_event_fts");
            Run(transaction, "DROP INDEX IF EXISTS ix_project_events_sequence");
            Run(transaction, "ALTER TABLE project_events RENAME TO steward_events");
            Run(transaction, "ALTER TABLE steward_events RENAME COLUMN project_id TO steward_id");
            if (Exists(transaction, "table", "project_retrieval_cursors") && !Exists(transaction, "table", "steward_retrieval_cursors"))
            {
                Run(transaction, "ALTER TABLE project_retrieval_cursors RENAME TO steward_retrieval_cursors");
                Run(transaction, "ALTER TABLE steward_retrieval_cursors RENAME COLUMN project_id TO steward_id");
            }
            transaction.Commit();
            return true;
        }

        private static void Insert(SqliteConnection conn, SqliteTransaction tx, StewardEvent evt)
        {
            string body = ComposeText(evt);
            string snippet = body.Length <= SnippetChars ? body : body[..SnippetChars] + "…";
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT OR IGNORE INTO steward_events(steward_id, sequence, event_id, type, timestamp_utc, body, snippet)
VALUES($steward, $sequence, $event, $type, $timestamp, $body, $snippet);";
            cmd.Parameters.AddWithValue("$steward", evt.StewardID);
            cmd.Parameters.AddWithValue("$sequence", evt.Sequence);
            cmd.Parameters.AddWithValue("$event", string.IsNullOrWhiteSpace(evt.EventID) ? $"seq-{evt.Sequence}" : evt.EventID);
            cmd.Parameters.AddWithValue("$type", evt.Type ?? "");
            cmd.Parameters.AddWithValue("$timestamp", evt.Timestamp.ToString("O"));
            cmd.Parameters.AddWithValue("$body", body);
            cmd.Parameters.AddWithValue("$snippet", snippet);
            cmd.ExecuteNonQuery();
        }

        private static long GetCursor(SqliteConnection conn, string stewardID)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT contiguous_sequence FROM steward_retrieval_cursors WHERE steward_id=$steward;";
            cmd.Parameters.AddWithValue("$steward", stewardID);
            return cmd.ExecuteScalar() is long value ? value : 0;
        }

        private static void AdvanceContiguousCursor(SqliteConnection conn, SqliteTransaction tx, string stewardID, long unreadableUpTo = 0)
        {
            long cursor;
            using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = "SELECT contiguous_sequence FROM steward_retrieval_cursors WHERE steward_id=$steward;";
                get.Parameters.AddWithValue("$steward", stewardID);
                cursor = Math.Max(unreadableUpTo, get.ExecuteScalar() is long value ? value : 0);
            }
            while (true)
            {
                using var exists = conn.CreateCommand();
                exists.Transaction = tx;
                exists.CommandText = "SELECT 1 FROM steward_events WHERE steward_id=$steward AND sequence=$sequence LIMIT 1;";
                exists.Parameters.AddWithValue("$steward", stewardID);
                exists.Parameters.AddWithValue("$sequence", cursor + 1);
                if (exists.ExecuteScalar() == null) break;
                cursor++;
            }
            using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = @"
INSERT INTO steward_retrieval_cursors(steward_id, contiguous_sequence) VALUES($steward, $cursor)
ON CONFLICT(steward_id) DO UPDATE SET contiguous_sequence=excluded.contiguous_sequence;";
            upsert.Parameters.AddWithValue("$steward", stewardID);
            upsert.Parameters.AddWithValue("$cursor", cursor);
            upsert.ExecuteNonQuery();
        }

        private static string ComposeText(StewardEvent evt)
        {
            var parts = new List<string> { evt.Type, evt.Author, evt.Text };
            if (!string.IsNullOrWhiteSpace(evt.ToolName)) parts.Add(evt.ToolName);
            if (!string.IsNullOrWhiteSpace(evt.PayloadJson))
                parts.Add(evt.PayloadJson!.Length > 600 ? evt.PayloadJson[..600] : evt.PayloadJson);
            return string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        private static List<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return tokens;
            var current = new System.Text.StringBuilder();
            foreach (char c in text)
            {
                if (char.IsLetterOrDigit(c)) current.Append(char.ToLowerInvariant(c));
                else Flush();
            }
            Flush();
            return tokens;

            void Flush()
            {
                if (current.Length > 2) tokens.Add(current.ToString());
                current.Clear();
            }
        }
    }
}