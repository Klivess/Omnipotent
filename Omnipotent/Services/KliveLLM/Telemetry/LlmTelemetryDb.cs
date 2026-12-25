using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using System.Text;

namespace Omnipotent.Services.KliveLLM.Telemetry
{
    public enum LlmTier { M1 = 0, H1 = 1, D1 = 2 }

    public static class LlmTiers
    {
        public static readonly LlmTier[] All = { LlmTier.M1, LlmTier.H1, LlmTier.D1 };
        public static long WidthMs(LlmTier tier) => tier switch { LlmTier.M1 => 60_000, LlmTier.H1 => 3_600_000, _ => 86_400_000 };
        public static string Table(LlmTier tier) => tier switch { LlmTier.M1 => "agg_1m", LlmTier.H1 => "agg_1h", _ => "agg_1d" };
        public static string Name(LlmTier tier) => tier switch { LlmTier.M1 => "1m", LlmTier.H1 => "1h", _ => "1d" };
        public static long Align(long ms, LlmTier tier) => Align(ms, WidthMs(tier));
        public static long Align(long ms, long width) => ms - (((ms % width) + width) % width);
    }

    /// <summary>The dimensions every aggregate row is kept by.</summary>
    public readonly record struct LlmAggKey(LlmTier Tier, long Ts, string Service, string Lane, string Router, string Provider, string Model, string Kind);

    public readonly record struct LlmSubjectKey(long Ts, string Service, string Lane, string Subject);

    public sealed class LlmAggRow
    {
        public long Ts;
        public string Service = "", Lane = "", Router = "", Provider = "", Model = "", Kind = "";
        public LlmAggregate Agg = new();

        public string Dimension(string name) => name switch
        {
            "service" => Service,
            "lane" => Service + "/" + Lane,
            "router" => Router,
            "provider" => Provider,
            "model" => Model,
            "kind" => Kind,
            _ => "",
        };
    }

    /// <summary>What router_hours keeps of one router_1h row: its counts, without the histogram and gauges.</summary>
    public readonly record struct LlmRouterHourCounts(long Ts, string Router, int Up, int Degraded, int Down, int NoData, long ProbeOk, long ProbeFail);

    public sealed class LlmCallFilter
    {
        public long FromMs;
        public long ToMs = long.MaxValue;
        public string[]? Services;
        /// <summary>"Service/lane" keys.</summary>
        public string[]? Lanes;
        public string[]? Routers;
        public string[]? Models;
        public string[]? Outcomes;
        public string[]? Kinds;
        public string? Subject;
        public string? Session;
        public bool FailedOnly;
        public bool FallbackOnly;
        public bool ContentOnly;
        /// <summary>False leaves <see cref="LlmCallRecord.AttemptLog"/> out: a list does not show it.</summary>
        public bool WithAttemptLog = true;
        public long? MinTotalMs;
        /// <summary>newest, oldest, slowest, largest, costliest or ttft.</summary>
        public string Sort = "newest";
        /// <summary>Keyset cursor for newest-first paging: the last row's end time and id.</summary>
        public long? BeforeMs;
        public long? BeforeId;
        public int Offset;
        public int Limit = 100;
    }

    /// <summary>
    /// The ledger's SQLite file. Its own file and connections (never another service's), WAL, one
    /// serialised writer. Every query against <c>calls</c> is bounded by time and driven by an index
    /// named in the query, so a long history can never turn a page load into a table walk.
    /// </summary>
    public sealed class LlmTelemetryDb
    {
        public string Path { get; }
        private readonly string connectionString;
        public readonly SemaphoreSlim WriteLock = new(1, 1);

        public LlmTelemetryDb(string path)
        {
            Path = path;
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                DefaultTimeout = 30,
            }.ToString();
            Recent = new LlmRecentAggregates(this);
        }

        /// <summary>The newest summary rows in memory; off until <see cref="LlmRecentAggregates.Enabled"/> is set.</summary>
        internal LlmRecentAggregates Recent { get; }

        public SqliteConnection Open()
        {
            var conn = new SqliteConnection(connectionString);
            conn.Open();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
            return conn;
        }

        private const string CallColumns =
            "id, started_ms, ended_ms, service, lane, subject, operation, session, kind, work_class, router, router_name, provider, " +
            "model_requested, model, stream, outcome, http_status, finish, attempts, prompt, cached, cache_write, completion, reasoning, " +
            "cache_metrics, cost, upstream_cost, est_cost, billing, queue_ms, provider_ms, total_ms, ttft_ms, request_bytes, tool_calls, " +
            "flags, fallback_from, epoch, epoch_turn, revision, error, attempt_log";

        public void Migrate()
        {
            using var conn = Open();
            using (var wal = conn.CreateCommand()) { wal.CommandText = "PRAGMA journal_mode=WAL;"; wal.ExecuteNonQuery(); }
            int version;
            using (var cmd = conn.CreateCommand()) { cmd.CommandText = "PRAGMA user_version;"; version = Convert.ToInt32(cmd.ExecuteScalar()); }
            if (version < 1) CreateSchema(conn);
            if (version < 2) RenameServices(conn);
            Recent.DropAll();
        }

        /// <summary>
        /// Version 2: calls recorded under a service's old name move to its new one
        /// (<see cref="LlmConsumerCatalog.RenamedServices"/>: Projects became Demiurge), so
        /// history, the page and every budget read one continuous service. An aggregate bucket that
        /// somehow already exists under the new name keeps its row; the old one is left beside it.
        /// </summary>
        private static void RenameServices(SqliteConnection conn)
        {
            var sql = new StringBuilder();
            foreach (var (oldName, newName) in LlmConsumerCatalog.RenamedServices)
            {
                string from = oldName.Replace("'", "''"), to = newName.Replace("'", "''");
                sql.AppendLine($"UPDATE calls SET service = '{to}' WHERE service = '{from}';");
                sql.AppendLine($"UPDATE OR IGNORE subject_1d SET service = '{to}' WHERE service = '{from}';");
                foreach (var tier in LlmTiers.All)
                    sql.AppendLine($"UPDATE OR IGNORE {LlmTiers.Table(tier)} SET service = '{to}' WHERE service = '{from}';");
            }
            sql.Append("PRAGMA user_version = 2;");
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = sql.ToString();
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        private static void CreateSchema(SqliteConnection conn)
        {

            var sql = new StringBuilder(@"
CREATE TABLE IF NOT EXISTS calls (
    id INTEGER PRIMARY KEY,
    started_ms INTEGER NOT NULL, ended_ms INTEGER NOT NULL,
    service TEXT NOT NULL, lane TEXT NOT NULL, subject TEXT, operation TEXT, session TEXT,
    kind TEXT NOT NULL, work_class TEXT,
    router TEXT NOT NULL, router_name TEXT, provider TEXT, model_requested TEXT, model TEXT,
    stream INTEGER NOT NULL, outcome TEXT NOT NULL, http_status INTEGER, finish TEXT, attempts INTEGER NOT NULL,
    prompt INTEGER NOT NULL, cached INTEGER NOT NULL, cache_write INTEGER NOT NULL, completion INTEGER NOT NULL, reasoning INTEGER NOT NULL,
    cache_metrics INTEGER NOT NULL, cost REAL, upstream_cost REAL, est_cost REAL, billing TEXT NOT NULL,
    queue_ms INTEGER NOT NULL, provider_ms INTEGER NOT NULL, total_ms INTEGER NOT NULL, ttft_ms INTEGER,
    request_bytes INTEGER NOT NULL, tool_calls INTEGER NOT NULL, flags INTEGER NOT NULL,
    fallback_from TEXT, epoch TEXT, epoch_turn INTEGER NOT NULL, revision INTEGER NOT NULL,
    error TEXT, attempt_log TEXT
);
CREATE INDEX IF NOT EXISTS ix_calls_ended ON calls(ended_ms, id);
CREATE INDEX IF NOT EXISTS ix_calls_service ON calls(service, ended_ms, id);
CREATE INDEX IF NOT EXISTS ix_calls_router ON calls(router, ended_ms, id);
CREATE INDEX IF NOT EXISTS ix_calls_subject ON calls(subject, ended_ms, id);
CREATE INDEX IF NOT EXISTS ix_calls_session ON calls(session, ended_ms, id);
CREATE TABLE IF NOT EXISTS subject_1d (ts INTEGER NOT NULL, service TEXT NOT NULL, lane TEXT NOT NULL, subject TEXT NOT NULL, payload BLOB NOT NULL,
    PRIMARY KEY (ts, service, lane, subject)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS router_1m (ts INTEGER NOT NULL, router TEXT NOT NULL, payload TEXT NOT NULL, PRIMARY KEY (ts, router)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS router_1h (ts INTEGER NOT NULL, router TEXT NOT NULL, payload TEXT NOT NULL, PRIMARY KEY (ts, router)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS marks (id INTEGER PRIMARY KEY AUTOINCREMENT, ts INTEGER NOT NULL, kind TEXT NOT NULL, title TEXT NOT NULL, detail TEXT);
CREATE INDEX IF NOT EXISTS ix_marks_ts ON marks(ts);
CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
");
            foreach (var tier in LlmTiers.All)
                sql.Append($"CREATE TABLE IF NOT EXISTS {LlmTiers.Table(tier)} (ts INTEGER NOT NULL, service TEXT NOT NULL, lane TEXT NOT NULL, router TEXT NOT NULL, " +
                           "provider TEXT NOT NULL, model TEXT NOT NULL, kind TEXT NOT NULL, payload BLOB NOT NULL, " +
                           "PRIMARY KEY (ts, service, lane, router, provider, model, kind)) WITHOUT ROWID;\n");
            sql.Append("PRAGMA user_version = 1;");

            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = sql.ToString();
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        // ── writes ──

        public sealed class Batch
        {
            public List<LlmCallRecord> Calls { get; } = new();
            public List<(LlmAggKey Key, LlmAggregate Agg)> Aggregates { get; } = new();
            public List<(LlmSubjectKey Key, LlmAggregate Agg)> Subjects { get; } = new();
            public List<(string Table, long Ts, string Router, string Json)> Routers { get; } = new();
            public List<(long Ts, string Kind, string Title, string? Detail)> Marks { get; } = new();
            public bool IsEmpty => Calls.Count == 0 && Aggregates.Count == 0 && Subjects.Count == 0 && Routers.Count == 0 && Marks.Count == 0;
        }

        public void Write(Batch batch)
        {
            if (batch.IsEmpty) return;
            // The rows as they are stored, for the copy in memory once they are committed.
            var changes = new List<LlmRecentAggregates.Change>();
            bool committing = false;
            WriteLock.Wait();
            try
            {
                using var conn = Open();
                using var tx = conn.BeginTransaction();
                if (batch.Calls.Count > 0) InsertCalls(conn, tx, batch.Calls);
                NoteImported(conn, tx, batch.Calls);
                if (batch.Aggregates.Count > 0)
                {
                    var commands = new Dictionary<string, SqliteCommand>();
                    try
                    {
                        foreach (var (key, agg) in batch.Aggregates)
                        {
                            string table = LlmTiers.Table(key.Tier);
                            if (!commands.TryGetValue(table, out var cmd))
                            {
                                cmd = conn.CreateCommand();
                                cmd.Transaction = tx;
                                cmd.CommandText = $"INSERT OR REPLACE INTO {table}(ts, service, lane, router, provider, model, kind, payload) VALUES ($ts, $s, $l, $r, $p, $m, $k, $payload);";
                                foreach (string n in new[] { "$ts", "$s", "$l", "$r", "$p", "$m", "$k", "$payload" }) cmd.Parameters.Add(new SqliteParameter { ParameterName = n });
                                commands[table] = cmd;
                            }
                            cmd.Parameters["$ts"].Value = key.Ts;
                            cmd.Parameters["$s"].Value = key.Service;
                            cmd.Parameters["$l"].Value = key.Lane;
                            cmd.Parameters["$r"].Value = key.Router;
                            cmd.Parameters["$p"].Value = key.Provider;
                            cmd.Parameters["$m"].Value = key.Model;
                            cmd.Parameters["$k"].Value = key.Kind;
                            byte[] payload = agg.ToBytes();
                            cmd.Parameters["$payload"].Value = payload;
                            cmd.ExecuteNonQuery();
                            changes.Add(LlmRecentAggregates.Change.Put(table, key.Ts,
                                new(key.Service, key.Lane, key.Router, key.Provider, key.Model, key.Kind), payload));
                        }
                    }
                    finally { foreach (var c in commands.Values) c.Dispose(); }
                }
                if (batch.Subjects.Count > 0)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT OR REPLACE INTO subject_1d(ts, service, lane, subject, payload) VALUES ($ts, $s, $l, $sub, $payload);";
                    foreach (string n in new[] { "$ts", "$s", "$l", "$sub", "$payload" }) cmd.Parameters.Add(new SqliteParameter { ParameterName = n });
                    foreach (var (key, agg) in batch.Subjects)
                    {
                        cmd.Parameters["$ts"].Value = key.Ts;
                        cmd.Parameters["$s"].Value = key.Service;
                        cmd.Parameters["$l"].Value = key.Lane;
                        cmd.Parameters["$sub"].Value = key.Subject;
                        cmd.Parameters["$payload"].Value = agg.ToBytes();
                        cmd.ExecuteNonQuery();
                    }
                }
                foreach (var (table, ts, router, json) in batch.Routers)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = $"INSERT OR REPLACE INTO {(table == "router_1h" ? "router_1h" : "router_1m")}(ts, router, payload) VALUES ($ts, $r, $p);";
                    cmd.Parameters.AddWithValue("$ts", ts);
                    cmd.Parameters.AddWithValue("$r", router);
                    cmd.Parameters.AddWithValue("$p", json);
                    cmd.ExecuteNonQuery();
                    if (table != "router_1h") continue;
                    var counts = StoreRouterHour(conn, tx, ts, router, json);
                    changes.Add(LlmRecentAggregates.Change.Put(LlmRecentAggregates.RouterHourRows, ts, LlmRecentAggregates.RowName.OfRouter(router), json));
                    if (counts is { } h) changes.Add(LlmRecentAggregates.Change.Put(LlmRecentAggregates.RouterHours, ts, LlmRecentAggregates.RowName.OfRouter(router), h));
                }
                foreach (var (ts, kind, title, detail) in batch.Marks)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO marks(ts, kind, title, detail) VALUES ($ts, $k, $t, $d); SELECT last_insert_rowid();";
                    cmd.Parameters.AddWithValue("$ts", ts);
                    cmd.Parameters.AddWithValue("$k", kind);
                    cmd.Parameters.AddWithValue("$t", title);
                    cmd.Parameters.AddWithValue("$d", (object?)detail ?? DBNull.Value);
                    long id = (long)cmd.ExecuteScalar()!;
                    changes.Add(LlmRecentAggregates.Change.Put(LlmRecentAggregates.Marks, ts, LlmRecentAggregates.RowName.OfMark(id),
                        new LlmRecentAggregates.MarkText(kind, title, detail)));
                }
                committing = true;
                tx.Commit();
                Recent.Apply(changes);
            }
            catch when (committing)
            {
                // A commit that failed may or may not be in the file.
                Recent.Drop(changes.Select(c => c.Table).Distinct());
                throw;
            }
            finally { WriteLock.Release(); }
        }

        // ── router_hours: the counts of router_1h ──

        // The routers list adds up 30 days of hours and a router's page shows 90: four to six numbers from a row whose
        // JSON also holds a histogram and gauges. router_hours keeps only those numbers, by router.
        //
        // router_1h is the source of truth. It is written by Write (LlmTelemetry.Process: closed minutes, those held
        // through a fault included) and Prune, and both change router_hours in the same transaction. Recovered and
        // imported calls and renamed services do not touch it. An older build writes router_1h alone; CheckRouterHours
        // finds that at the next start. A router_1h row changed by hand is not noticed: drop router_hours and restart,
        // and it is filled again. Nothing else reads it, so it can be dropped at any time.
        //
        // The row with no router says from when it is complete. Without that row it is not used.

        /// <summary>Days of router_1h copied when router_hours is filled: the longest any page reads, and a day.</summary>
        private const int RouterHoursDays = 91;
        /// <summary>One seek for each router there is, not a walk of every hour kept.</summary>
        private const string EachRouter = "WITH RECURSIVE r(router) AS (SELECT MIN(router) FROM router_hours WHERE router > '' " +
            "UNION ALL SELECT (SELECT MIN(router) FROM router_hours WHERE router > r.router) FROM r WHERE r.router IS NOT NULL) ";
        private volatile bool routerHoursChecked;
        private volatile bool routerHoursDamaged;
        private volatile bool routerHoursComplete;
        /// <summary>Whether router_hours has everything it should, so that it may be read into memory.</summary>
        internal bool RouterHoursReady => routerHoursChecked && routerHoursComplete && !routerHoursDamaged;

        private static void CreateRouterHours(SqliteConnection conn, SqliteTransaction tx)
            => Execute(conn, tx, "CREATE TABLE IF NOT EXISTS router_hours (router TEXT NOT NULL, ts INTEGER NOT NULL, up INTEGER NOT NULL, degraded INTEGER NOT NULL, " +
                                 "down INTEGER NOT NULL, nodata INTEGER NOT NULL, probe_ok INTEGER NOT NULL, probe_fail INTEGER NOT NULL, PRIMARY KEY (router, ts)) WITHOUT ROWID;");

        private static void Execute(SqliteConnection conn, SqliteTransaction tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        /// <summary>The counts in a router_1h payload; null for an empty one. Throws <see cref="JsonException"/> when it is damaged.</summary>
        private static LlmRouterHourCounts? CountsOf(long ts, string router, string json)
        {
            var hour = JsonConvert.DeserializeObject<LlmRouterHour>(json);
            if (hour == null) return null;
            if (hour.Ts != ts) throw new JsonSerializationException($"The hour of {router} at {ts} says it is {hour.Ts}.");
            return new LlmRouterHourCounts(ts, router, hour.Up, hour.Degraded, hour.Down, hour.NoData, hour.ProbeOk, hour.ProbeFail);
        }

        private static void PutRouterHour(SqliteConnection conn, SqliteTransaction tx, LlmRouterHourCounts h, bool replace)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT OR {(replace ? "REPLACE" : "IGNORE")} INTO router_hours(router, ts, up, degraded, down, nodata, probe_ok, probe_fail) VALUES ($r, $ts, $up, $deg, $down, $none, $ok, $fail);";
            cmd.Parameters.AddWithValue("$r", h.Router);
            cmd.Parameters.AddWithValue("$ts", h.Ts);
            cmd.Parameters.AddWithValue("$up", h.Up);
            cmd.Parameters.AddWithValue("$deg", h.Degraded);
            cmd.Parameters.AddWithValue("$down", h.Down);
            cmd.Parameters.AddWithValue("$none", h.NoData);
            cmd.Parameters.AddWithValue("$ok", h.ProbeOk);
            cmd.Parameters.AddWithValue("$fail", h.ProbeFail);
            cmd.ExecuteNonQuery();
        }

        /// <summary>Returns the counts it stored, or null when there were none to store.</summary>
        private LlmRouterHourCounts? StoreRouterHour(SqliteConnection conn, SqliteTransaction tx, long ts, string router, string json)
        {
            CreateRouterHours(conn, tx);
            // The check at this run's start failed: this hour would hide from the next one what an older build wrote.
            if (!routerHoursChecked) Execute(conn, tx, "DELETE FROM router_hours WHERE router = '';");
            LlmRouterHourCounts? counts = null;
            try { counts = CountsOf(ts, router, json); } catch (JsonException) { }
            if (counts is { } h && router.Length > 0) { PutRouterHour(conn, tx, h, replace: true); return h; }
            // An hour that cannot be copied: from here on only router_1h has everything.
            routerHoursDamaged = true;
            Execute(conn, tx, "DELETE FROM router_hours WHERE router = '';");
            return null;
        }

        /// <summary>
        /// Whether router_hours is complete and in step. Call it before this run's first write: an older build that
        /// ran in between always leaves its last write in the newest hour of router_1h, as a row router_hours lacks or
        /// one with more minutes in it. When it is not in step it is emptied, for <see cref="FillRouterHours"/>.
        /// </summary>
        public bool CheckRouterHours()
        {
            WriteLock.Wait();
            try
            {
                routerHoursComplete = false;
                Recent.Drop(new[] { LlmRecentAggregates.RouterHours });
                using var conn = Open();
                using var tx = conn.BeginTransaction();
                CreateRouterHours(conn, tx);
                bool complete = CoveredFrom(conn, tx) != null && NewestRouterHoursMatch(conn, tx);
                if (!complete) Execute(conn, tx, "DELETE FROM router_hours;");
                tx.Commit();
                routerHoursChecked = true;
                routerHoursComplete = complete;
                return complete;
            }
            finally { WriteLock.Release(); }
        }

        private static long? CoveredFrom(SqliteConnection conn, SqliteTransaction tx)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT ts FROM router_hours WHERE router = '';";
            return cmd.ExecuteScalar() is long from ? from : null;
        }

        private static bool NewestRouterHoursMatch(SqliteConnection conn, SqliteTransaction tx)
        {
            var newest = new List<(long Ts, string Router, string Json)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT ts, router, payload FROM router_1h WHERE ts = (SELECT MAX(ts) FROM router_1h);";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) newest.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            }
            foreach (var (ts, router, json) in newest)
            {
                LlmRouterHourCounts? counts;
                try { counts = CountsOf(ts, router, json); } catch (JsonException) { return false; }
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT ts, router, up, degraded, down, nodata, probe_ok, probe_fail FROM router_hours WHERE router = $r AND ts = $ts;";
                cmd.Parameters.AddWithValue("$r", router);
                cmd.Parameters.AddWithValue("$ts", ts);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read() || ReadCounts(reader) != counts) return false;
            }
            return newest.Count > 0;
        }

        private static LlmRouterHourCounts ReadCounts(SqliteDataReader r)
            => new(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt64(6), r.GetInt64(7));

        /// <summary>
        /// Copies the counts of the last <see cref="RouterHoursDays"/> days into the emptied router_hours, a day at a
        /// time. router_1h is read without the write lock, and a row <see cref="Write"/> has put there meanwhile is
        /// newer and stays. Throws on a damaged hour; router_hours then stays unused.
        /// </summary>
        public void FillRouterHours(CancellationToken ct)
        {
            const long day = 86_400_000;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long from = LlmTiers.Align(now - RouterHoursDays * day, LlmTier.H1);
            routerHoursComplete = false;
            Recent.Drop(new[] { LlmRecentAggregates.RouterHours });
            for (long start = from; ; start += day)
            {
                ct.ThrowIfCancellationRequested();
                bool last = start + day > now;
                var hours = new List<LlmRouterHourCounts>();
                foreach (var (ts, router, json) in ReadRouterRowsFromFile("router_1h", start, last ? long.MaxValue : start + day))
                    if (router.Length > 0 && CountsOf(ts, router, json) is { } h) hours.Add(h);
                if (hours.Count > 0 || last)
                {
                    WriteLock.Wait(ct);
                    try
                    {
                        using var conn = Open();
                        using var tx = conn.BeginTransaction();
                        foreach (var h in hours) PutRouterHour(conn, tx, h, replace: false);
                        if (last && !routerHoursDamaged) PutRouterHour(conn, tx, new LlmRouterHourCounts(from, "", 0, 0, 0, 0, 0, 0), replace: true);
                        tx.Commit();
                        if (last && !routerHoursDamaged) routerHoursComplete = true;
                    }
                    finally { WriteLock.Release(); }
                }
                if (last) return;
            }
        }

        /// <summary>The counts of router_1h's hours in [from, to), each router's in time order, or null when
        /// router_hours cannot answer: then read router_1h itself.</summary>
        public List<LlmRouterHourCounts>? ReadRouterHours(long fromMs, long toMs, string? router = null)
        {
            if (!routerHoursChecked || routerHoursDamaged) return null;
            if (RouterHoursReady && (router == null || LlmRecentAggregates.IsPlain(router)) && Recent.TryRead(LlmRecentAggregates.RouterHours, fromMs, toMs, out var kept))
            {
                var hours = new List<LlmRouterHourCounts>();
                foreach (var row in kept)
                    if (router == null || row.Name.Router == router) hours.Add((LlmRouterHourCounts)row.Value);
                // Each router's hours together, as the table has them; within one they are in time order already.
                return router == null ? hours.OrderBy(h => h.Router, StringComparer.Ordinal).ToList() : hours;
            }
            try
            {
                using var conn = Open();
                using var tx = conn.BeginTransaction(deferred: true);
                if (CoveredFrom(conn, tx) is not { } covered || covered > fromMs) return null;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                const string columns = "h.ts, h.router, h.up, h.degraded, h.down, h.nodata, h.probe_ok, h.probe_fail";
                cmd.CommandText = router == null
                    ? EachRouter + $"SELECT {columns} FROM r CROSS JOIN router_hours h WHERE h.router = r.router AND h.ts >= $from AND h.ts < $to;"
                    : $"SELECT {columns} FROM router_hours h WHERE h.router = $r AND h.router > '' AND h.ts >= $from AND h.ts < $to ORDER BY h.ts;";
                cmd.Parameters.AddWithValue("$from", fromMs);
                cmd.Parameters.AddWithValue("$to", toMs);
                if (router != null) cmd.Parameters.AddWithValue("$r", router);
                var rows = new List<LlmRouterHourCounts>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) rows.Add(ReadCounts(reader));
                return rows;
            }
            catch (SqliteException) { return null; }
        }

        // ── a one-time import's progress ──

        /// <summary>Notes imported calls in the transaction that counts them, so an interrupted import knows
        /// exactly what is already in the aggregates (the calls themselves may be pruned by then).</summary>
        private static void NoteImported(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<LlmCallRecord> calls)
        {
            SqliteCommand? cmd = null;
            try
            {
                foreach (var call in calls)
                {
                    if (call.ImportKey == null) continue;
                    if (cmd == null)
                    {
                        CreateImported(conn, tx);
                        cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "INSERT OR IGNORE INTO imported(key) VALUES ($k);";
                        cmd.Parameters.Add(new SqliteParameter { ParameterName = "$k" });
                    }
                    cmd.Parameters["$k"].Value = call.ImportKey;
                    cmd.ExecuteNonQuery();
                }
            }
            finally { cmd?.Dispose(); }
        }

        private static void CreateImported(SqliteConnection conn, SqliteTransaction? tx)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS imported (key TEXT PRIMARY KEY) WITHOUT ROWID;";
            cmd.ExecuteNonQuery();
        }

        /// <summary>The <see cref="LlmCallRecord.ImportKey"/> of every imported call written so far.</summary>
        public HashSet<string> ImportedKeys()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            WriteLock.Wait();
            try
            {
                using var conn = Open();
                CreateImported(conn, null);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT key FROM imported;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) keys.Add(reader.GetString(0));
            }
            finally { WriteLock.Release(); }
            return keys;
        }

        /// <summary>Drops the import's progress once the import is marked done.</summary>
        public void ForgetImported()
        {
            WriteLock.Wait();
            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS imported;";
                cmd.ExecuteNonQuery();
            }
            finally { WriteLock.Release(); }
        }

        /// <summary>Which of these calls are already written.</summary>
        public HashSet<long> WrittenIds(IEnumerable<long> ids)
        {
            var written = new HashSet<long>();
            using var conn = Open();
            foreach (long[] chunk in ids.Chunk(500))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT id FROM calls WHERE id IN ({string.Join(",", chunk)});";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) written.Add(reader.GetInt64(0));
            }
            return written;
        }

        private static readonly JsonSerializerSettings CompactJson = new() { NullValueHandling = NullValueHandling.Ignore };

        private static void InsertCalls(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<LlmCallRecord> calls)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            string[] names = CallColumns.Split(',').Select(c => "$" + c.Trim()).ToArray();
            cmd.CommandText = $"INSERT OR REPLACE INTO calls({CallColumns}) VALUES ({string.Join(", ", names)});";
            foreach (string n in names) cmd.Parameters.Add(new SqliteParameter { ParameterName = n });
            object V(object? value) => value ?? DBNull.Value;
            foreach (var r in calls)
            {
                var p = cmd.Parameters;
                p["$id"].Value = r.Id;
                p["$started_ms"].Value = r.StartedMs;
                p["$ended_ms"].Value = r.EndedMs;
                p["$service"].Value = r.Service;
                p["$lane"].Value = r.Lane;
                p["$subject"].Value = V(r.Subject);
                p["$operation"].Value = V(r.Operation);
                p["$session"].Value = V(r.SessionId);
                p["$kind"].Value = r.Kind;
                p["$work_class"].Value = V(r.WorkClass);
                p["$router"].Value = r.Router ?? "";
                p["$router_name"].Value = V(r.RouterName);
                p["$provider"].Value = V(r.Provider);
                p["$model_requested"].Value = V(r.ModelRequested);
                p["$model"].Value = V(r.ModelServed);
                p["$stream"].Value = r.Stream ? 1 : 0;
                p["$outcome"].Value = r.Outcome;
                p["$http_status"].Value = V(r.HttpStatus);
                p["$finish"].Value = V(r.FinishReason);
                p["$attempts"].Value = r.Attempts;
                p["$prompt"].Value = r.PromptTokens;
                p["$cached"].Value = r.CachedTokens;
                p["$cache_write"].Value = r.CacheWriteTokens;
                p["$completion"].Value = r.CompletionTokens;
                p["$reasoning"].Value = r.ReasoningTokens;
                p["$cache_metrics"].Value = r.CacheMetrics ? 1 : 0;
                p["$cost"].Value = V(r.CostUsd);
                p["$upstream_cost"].Value = V(r.UpstreamCostUsd);
                p["$est_cost"].Value = V(r.EstimatedCostUsd);
                p["$billing"].Value = r.Billing;
                p["$queue_ms"].Value = r.QueueMs;
                p["$provider_ms"].Value = r.ProviderMs;
                p["$total_ms"].Value = r.TotalMs;
                p["$ttft_ms"].Value = V(r.TtftMs);
                p["$request_bytes"].Value = r.RequestBytes;
                p["$tool_calls"].Value = r.ToolCalls;
                p["$flags"].Value = (int)r.Flags;
                p["$fallback_from"].Value = V(r.FallbackFrom);
                p["$epoch"].Value = V(r.CacheEpoch);
                p["$epoch_turn"].Value = r.CacheEpochTurn;
                p["$revision"].Value = r.RoutingRevision;
                p["$error"].Value = V(r.Error);
                p["$attempt_log"].Value = r.AttemptLog is { Count: > 0 } log ? JsonConvert.SerializeObject(log, CompactJson) : DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        // ── reads: aggregates ──

        public LlmAggregate? ReadAggregate(LlmAggKey key)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT payload FROM {LlmTiers.Table(key.Tier)} WHERE ts = $ts AND service = $s AND lane = $l AND router = $r AND provider = $p AND model = $m AND kind = $k;";
            cmd.Parameters.AddWithValue("$ts", key.Ts);
            cmd.Parameters.AddWithValue("$s", key.Service);
            cmd.Parameters.AddWithValue("$l", key.Lane);
            cmd.Parameters.AddWithValue("$r", key.Router);
            cmd.Parameters.AddWithValue("$p", key.Provider);
            cmd.Parameters.AddWithValue("$m", key.Model);
            cmd.Parameters.AddWithValue("$k", key.Kind);
            return cmd.ExecuteScalar() is byte[] blob ? LlmAggregate.FromBytes(blob) : null;
        }

        public LlmAggregate? ReadSubject(LlmSubjectKey key)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload FROM subject_1d WHERE ts = $ts AND service = $s AND lane = $l AND subject = $sub;";
            cmd.Parameters.AddWithValue("$ts", key.Ts);
            cmd.Parameters.AddWithValue("$s", key.Service);
            cmd.Parameters.AddWithValue("$l", key.Lane);
            cmd.Parameters.AddWithValue("$sub", key.Subject);
            return cmd.ExecuteScalar() is byte[] blob ? LlmAggregate.FromBytes(blob) : null;
        }

        /// <summary>Aggregate rows in [from, to), filtered by any of the dimensions (values are OR'd within one
        /// dimension and AND'd across them), from <see cref="Recent"/> when it has the window. For what is shown: a
        /// budget reads <see cref="ReadAggregatesFromFile"/>.</summary>
        public List<LlmAggRow> ReadAggregates(LlmTier tier, long fromMs, long toMs, IReadOnlyDictionary<string, string[]>? filters = null)
        {
            if (!Recent.Enabled || !TryFilters(filters, out var wanted) || !Recent.TryRead(LlmTiers.Table(tier), fromMs, toMs, out var kept))
                return ReadAggregatesFromFile(tier, fromMs, toMs, filters);
            var rows = new List<LlmAggRow>();
            foreach (var (ts, name, value) in kept)
            {
                if (!wanted.TrueForAll(w => w.Values.Contains(name.Dimension(w.Dimension)))) continue;
                rows.Add(new LlmAggRow
                {
                    Ts = ts,
                    Service = name.Service,
                    Lane = name.Lane,
                    Router = name.Router,
                    Provider = name.Provider,
                    Model = name.Model,
                    Kind = name.Kind,
                    // Decoded for each reader: it writes its costs into the row.
                    Agg = LlmAggregate.FromBytes((byte[])value),
                });
            }
            return rows;
        }

        /// <summary>The filters as <see cref="AppendFilters"/> reads them; false when only SQLite compares a value rightly.</summary>
        private static bool TryFilters(IReadOnlyDictionary<string, string[]>? filters, out List<(string Dimension, HashSet<string> Values)> wanted)
        {
            wanted = new();
            if (filters == null) return true;
            foreach (var (dimension, values) in filters)
            {
                if (values == null || values.Length == 0 || !FilterColumns.ContainsKey(dimension)) continue;
                var set = new HashSet<string>(values.Take(50).Select(v => v ?? ""), StringComparer.Ordinal);
                if (!set.All(LlmRecentAggregates.IsPlain)) return false;
                wanted.Add((dimension.ToLowerInvariant(), set));
            }
            return true;
        }

        /// <summary>As <see cref="ReadAggregates"/>, always from the file. The primary key starts with ts, so the range is an index seek.</summary>
        internal List<LlmAggRow> ReadAggregatesFromFile(LlmTier tier, long fromMs, long toMs, IReadOnlyDictionary<string, string[]>? filters = null)
        {
            var rows = new List<LlmAggRow>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            var where = new StringBuilder("ts >= $from AND ts < $to");
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$to", toMs);
            AppendFilters(cmd, where, filters);
            cmd.CommandText = $"SELECT ts, service, lane, router, provider, model, kind, payload FROM {LlmTiers.Table(tier)} WHERE {where} ORDER BY ts;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new LlmAggRow
                {
                    Ts = reader.GetInt64(0),
                    Service = reader.GetString(1),
                    Lane = reader.GetString(2),
                    Router = reader.GetString(3),
                    Provider = reader.GetString(4),
                    Model = reader.GetString(5),
                    Kind = reader.GetString(6),
                    Agg = LlmAggregate.FromBytes((byte[])reader.GetValue(7)),
                });
            }
            return rows;
        }

        /// <summary>Calls and tokens of each router in [from, to), without decoding the rows' histograms.</summary>
        public Dictionary<string, (long Calls, long Tokens)> ReadTraffic(LlmTier tier, long fromMs, long toMs)
        {
            var traffic = new Dictionary<string, (long Calls, long Tokens)>(StringComparer.OrdinalIgnoreCase);
            void Count(string router, byte[] payload)
            {
                var (calls, tokens) = LlmAggregate.CallsAndTokens(payload);
                traffic.TryGetValue(router, out var t);
                traffic[router] = (t.Calls + calls, t.Tokens + tokens);
            }
            if (Recent.TryRead(LlmTiers.Table(tier), fromMs, toMs, out var kept))
            {
                foreach (var row in kept) Count(row.Name.Router, (byte[])row.Value);
                return traffic;
            }
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT router, payload FROM {LlmTiers.Table(tier)} WHERE ts >= $from AND ts < $to;";
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$to", toMs);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) Count(reader.GetString(0), (byte[])reader.GetValue(1));
            return traffic;
        }

        private static readonly Dictionary<string, string> FilterColumns = new(StringComparer.OrdinalIgnoreCase)
        {
            ["service"] = "service",
            ["lane"] = "(service || '/' || lane)",
            ["router"] = "router",
            ["provider"] = "provider",
            ["model"] = "model",
            ["kind"] = "kind",
        };

        private static void AppendFilters(SqliteCommand cmd, StringBuilder where, IReadOnlyDictionary<string, string[]>? filters)
        {
            if (filters == null) return;
            int n = 0;
            foreach (var (dimension, values) in filters)
            {
                if (values == null || values.Length == 0 || !FilterColumns.TryGetValue(dimension, out string? column)) continue;
                var names = new List<string>();
                foreach (string value in values.Take(50))
                {
                    string name = "$f" + n++;
                    names.Add(name);
                    cmd.Parameters.AddWithValue(name, value ?? "");
                }
                where.Append($" AND {column} IN ({string.Join(", ", names)})");
            }
        }

        public List<(long Ts, string Service, string Lane, string Subject, LlmAggregate Agg)> ReadSubjects(long fromMs, long toMs, string? service = null, string? lane = null, string? subject = null)
        {
            var rows = new List<(long, string, string, string, LlmAggregate)>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            var where = new StringBuilder("ts >= $from AND ts < $to");
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$to", toMs);
            if (service != null) { where.Append(" AND service = $s"); cmd.Parameters.AddWithValue("$s", service); }
            if (lane != null) { where.Append(" AND lane = $l"); cmd.Parameters.AddWithValue("$l", lane); }
            if (subject != null) { where.Append(" AND subject = $sub"); cmd.Parameters.AddWithValue("$sub", subject); }
            cmd.CommandText = $"SELECT ts, service, lane, subject, payload FROM subject_1d WHERE {where};";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), LlmAggregate.FromBytes((byte[])reader.GetValue(4))));
            return rows;
        }

        public string? ReadRouterRow(string table, long ts, string router)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT payload FROM {(table == "router_1h" ? "router_1h" : "router_1m")} WHERE ts = $ts AND router = $r;";
            cmd.Parameters.AddWithValue("$ts", ts);
            cmd.Parameters.AddWithValue("$r", router);
            return cmd.ExecuteScalar() as string;
        }

        public List<(long Ts, string Router, string Json)> ReadRouterRows(string table, long fromMs, long toMs, string? router = null)
        {
            if (table != LlmRecentAggregates.RouterHourRows || (router != null && !LlmRecentAggregates.IsPlain(router)) || !Recent.TryRead(table, fromMs, toMs, out var kept))
                return ReadRouterRowsFromFile(table, fromMs, toMs, router);
            var rows = new List<(long, string, string)>();
            foreach (var row in kept)
                if (router == null || row.Name.Router == router) rows.Add((row.Ts, row.Name.Router, (string)row.Value));
            return rows;
        }

        private List<(long Ts, string Router, string Json)> ReadRouterRowsFromFile(string table, long fromMs, long toMs, string? router = null)
        {
            var rows = new List<(long, string, string)>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            string t = table == "router_1h" ? "router_1h" : "router_1m";
            cmd.CommandText = router == null
                ? $"SELECT ts, router, payload FROM {t} WHERE ts >= $from AND ts < $to ORDER BY ts;"
                : $"SELECT ts, router, payload FROM {t} WHERE ts >= $from AND ts < $to AND router = $r ORDER BY ts;";
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$to", toMs);
            if (router != null) cmd.Parameters.AddWithValue("$r", router);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            return rows;
        }

        /// <summary>
        /// Every row of a summary table from a time on, as <see cref="Recent"/> keeps them. Returns the time from which
        /// the table itself is complete. One transaction, so all of it is one state of the file.
        /// </summary>
        internal long ReadForMemory(string table, long fromMs, Action<LlmRecentAggregates.Row> add, CancellationToken ct)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction(deferred: true);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$from", fromMs);
            long complete = long.MinValue;
            Func<SqliteDataReader, LlmRecentAggregates.Row> read;
            switch (table)
            {
                case LlmRecentAggregates.Marks:
                    cmd.CommandText = "SELECT ts, id, kind, title, detail FROM marks WHERE ts >= $from ORDER BY ts;";
                    read = r => new(r.GetInt64(0), LlmRecentAggregates.RowName.OfMark(r.GetInt64(1)), new LlmRecentAggregates.MarkText(r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
                    break;
                case LlmRecentAggregates.RouterHourRows:
                    cmd.CommandText = "SELECT ts, router, payload FROM router_1h WHERE ts >= $from ORDER BY ts;";
                    read = r => new(r.GetInt64(0), LlmRecentAggregates.RowName.OfRouter(r.GetString(1)), r.GetString(2));
                    break;
                case LlmRecentAggregates.RouterHours:
                    complete = CoveredFrom(conn, tx) ?? throw new InvalidOperationException("router_hours is not complete.");
                    cmd.CommandText = EachRouter + "SELECT h.ts, h.router, h.up, h.degraded, h.down, h.nodata, h.probe_ok, h.probe_fail " +
                        "FROM r CROSS JOIN router_hours h WHERE h.router = r.router AND h.ts >= $from;";
                    read = r => new(r.GetInt64(0), LlmRecentAggregates.RowName.OfRouter(r.GetString(1)), ReadCounts(r));
                    break;
                default:
                    if (!LlmTiers.All.Any(t => LlmTiers.Table(t) == table)) throw new ArgumentException($"{table} is not kept in memory.", nameof(table));
                    cmd.CommandText = $"SELECT ts, service, lane, router, provider, model, kind, payload FROM {table} WHERE ts >= $from ORDER BY ts;";
                    read = r => new(r.GetInt64(0), new(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)), (byte[])r.GetValue(7));
                    break;
            }
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                add(read(reader));
            }
            return complete;
        }

        // ── reads: calls ──

        /// <summary>The longest window a sort other than newest/oldest may cover: it reads every row in range.</summary>
        public const long MaxSortedWindowMs = 31L * 86_400_000;

        /// <summary>What <see cref="LlmCallFilter.FailedOnly"/> asks. ix_calls_failed holds the rows it is true for, and SQLite uses that index only
        /// for a query with the same condition.</summary>
        private const string FailedCondition = "outcome NOT IN ('ok', 'cancelled')";

        /// <summary>
        /// Indexes for one lane's calls and for the failed ones, which are otherwise looked for among every call in the
        /// window. The failed one also holds the columns that narrow failures down, so a lane's or router's few are found
        /// in the index alone. They are not in the schema: on a long ledger they are built beside the running writer.
        /// </summary>
        private static readonly (string Name, string Sql)[] CallIndexes =
        {
            // The small one first.
            ("ix_calls_failed", $"CREATE INDEX IF NOT EXISTS ix_calls_failed ON calls(ended_ms, id, service, lane, router) WHERE {FailedCondition};"),
            ("ix_calls_lane", "CREATE INDEX IF NOT EXISTS ix_calls_lane ON calls(service, lane, ended_ms, id);"),
        };

        private static bool HasIndex(SqliteConnection conn, string name)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = $n;";
            cmd.Parameters.AddWithValue("$n", name);
            return cmd.ExecuteScalar() != null;
        }

        /// <summary>
        /// Builds the <see cref="CallIndexes"/> that are missing. A build reads every call and nothing can be written
        /// meanwhile, so right before each one the file is read without any lock: the build then finds its pages in the
        /// system's file cache rather than on the disk. One that still takes longer than <paramref name="longestHold"/>
        /// is undone and noted (<see cref="IndexAttempt"/>), and the next one is still tried; the calls recorded meanwhile
        /// wait in the queue. With <paramref name="skipFailed"/>, one that failed lately is left alone. Returns each one
        /// tried, how long it kept writers waiting, and what stopped it if it was not built.
        /// </summary>
        public List<(string Index, TimeSpan Held, string? Error)> BuildCallIndexes(TimeSpan longestHold, CancellationToken ct, bool skipFailed = false, Action<string>? log = null)
        {
            var tried = new List<(string, TimeSpan, string?)>();
            var missing = new List<(string Name, string Sql)>();
            using (var conn = Open())
                foreach (var index in CallIndexes)
                    if (!HasIndex(conn, index.Name)) missing.Add(index);
            if (missing.Count == 0) return tried;

            foreach (var (name, sql) in missing)
            {
                var failed = ReadIndexAttempt(name);
                if (skipFailed && failed != null && failed.NextTryUtc > DateTime.UtcNow && failed.Utc <= DateTime.UtcNow)
                {
                    log?.Invoke($"KliveLLM ledger: {name} is not tried before {failed.NextTryUtc:yyyy-MM-dd HH:mm} UTC; it failed {failed.Tries} times, last with: {failed.Error}");
                    continue;
                }
                var (bytes, took) = ReadIntoFileCache(ct);
                log?.Invoke($"KliveLLM ledger: read {bytes / 1_048_576.0:0.0} MB in {took.TotalMilliseconds:N0} ms before building {name}.");
                WriteLock.Wait(ct);
                TimeSpan waited;
                string? error = null;
                try
                {
                    using var conn = Open();
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(longestHold);
                    using var deadline = KliveRAG.KliveRAGDb.BindDeadline(conn, limit.Token);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    var held = System.Diagnostics.Stopwatch.StartNew();
                    try { cmd.ExecuteNonQuery(); }
                    catch (SqliteException ex) when (!ct.IsCancellationRequested) { error = ex.Message; }
                    waited = held.Elapsed;
                }
                finally { WriteLock.Release(); }
                tried.Add((name, waited, error));
                try
                {
                    if (error != null)
                        SetMeta(IndexAttemptKey(name), JsonConvert.SerializeObject(new IndexAttempt { Utc = DateTime.UtcNow, Tries = (failed?.Tries ?? 0) + 1, HeldMs = (long)waited.TotalMilliseconds, Error = error }));
                    else if (failed != null) DeleteMeta(IndexAttemptKey(name));
                }
                // Then the next start only tries it sooner than it should.
                catch (SqliteException ex) { log?.Invoke($"KliveLLM ledger: how building {name} went could not be noted ({ex.Message})."); }
            }
            return tried;
        }

        /// <summary>
        /// The last failed build of an index, kept in meta so that the reading and the wait for writers are not repeated
        /// at every start. It only says when to try again; whether the index is there is always asked of the file.
        /// </summary>
        internal sealed class IndexAttempt
        {
            public DateTime Utc;
            public int Tries;
            public long HeldMs;
            public string? Error;
            [JsonIgnore] public DateTime NextTryUtc => Utc + (Tries >= 3 ? TimeSpan.FromDays(7) : TimeSpan.FromHours(24));
        }

        internal static string IndexAttemptKey(string index) => "call_index_attempt:" + index;

        internal IndexAttempt? ReadIndexAttempt(string index)
        {
            if (GetMeta(IndexAttemptKey(index)) is not { } json) return null;
            try { return JsonConvert.DeserializeObject<IndexAttempt>(json); }
            catch (JsonException) { return null; }
        }

        /// <summary>
        /// Reads the ledger's file, and what is still in its write-ahead log, from front to back, so that the system has
        /// its pages in memory: one large read at a time, where SQLite would ask a busy disk for every page by itself.
        /// Takes no lock. A file that cannot be read is left: whoever comes next is only slower.
        /// </summary>
        internal (long Bytes, TimeSpan Took) ReadIntoFileCache(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Elsewhere, closing a second handle to the file would let go of SQLite's own locks on it.
            if (!OperatingSystem.IsWindows()) return default;
            var took = System.Diagnostics.Stopwatch.StartNew();
            long bytes = 0;
            byte[] buffer = new byte[1024 * 1024];
            foreach (string suffix in new[] { "", "-wal" })
            {
                try
                {
                    // Not SequentialScan: that lets the system drop the pages behind the reader.
                    using var file = new FileStream(Path + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                    // Up to where it ends now: the log may go on growing.
                    for (long left = file.Length; left > 0;)
                    {
                        ct.ThrowIfCancellationRequested();
                        int read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                        if (read == 0) break;
                        left -= read;
                        bytes += read;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return (bytes, took.Elapsed);
        }

        public List<LlmCallRecord> QueryCalls(LlmCallFilter f, out bool capped)
        {
            using var conn = Open();
            using var cmd = CallsCommand(conn, f, out capped);
            var result = new List<LlmCallRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) result.Add(ReadCall(reader));
            return result;
        }

        internal static SqliteCommand CallsCommand(SqliteConnection conn, LlmCallFilter f, out bool capped)
        {
            capped = false;
            string sort = (f.Sort ?? "newest").ToLowerInvariant();
            bool keyset = sort is "newest" or "oldest";
            long from = f.FromMs, to = f.ToMs;
            if (!keyset && to - from > MaxSortedWindowMs)
            {
                from = to - MaxSortedWindowMs;
                capped = true;
            }

            var cmd = conn.CreateCommand();
            var where = new StringBuilder("ended_ms >= $from AND ended_ms < $to");
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            string index = "ix_calls_ended";
            if (!string.IsNullOrWhiteSpace(f.Session)) { index = "ix_calls_session"; where.Append(" AND session = $session"); cmd.Parameters.AddWithValue("$session", f.Session); }
            else if (!string.IsNullOrWhiteSpace(f.Subject)) { index = "ix_calls_subject"; where.Append(" AND subject = $subject"); cmd.Parameters.AddWithValue("$subject", f.Subject); }
            else if (f.Services is { Length: 1 }) index = "ix_calls_service";
            else if (f.Routers is { Length: 1 }) index = "ix_calls_router";
            if (index is not ("ix_calls_session" or "ix_calls_subject"))
            {
                // Every condition below still applies; these only decide which rows are looked at.
                if (f.FailedOnly && HasIndex(conn, "ix_calls_failed")) index = "ix_calls_failed";
                else if (f.Lanes is { Length: 1 } && f.Lanes[0]?.Split('/') is { Length: 2 } lane && HasIndex(conn, "ix_calls_lane"))
                {
                    index = "ix_calls_lane";
                    where.Append(" AND service = $lservice AND lane = $llane");
                    cmd.Parameters.AddWithValue("$lservice", lane[0]);
                    cmd.Parameters.AddWithValue("$llane", lane[1]);
                }
            }
            if (!string.IsNullOrWhiteSpace(f.Session) && !string.IsNullOrWhiteSpace(f.Subject)) { where.Append(" AND subject = $subject"); cmd.Parameters.AddWithValue("$subject", f.Subject); }

            int n = 0;
            void In(string column, string[]? values)
            {
                if (values == null || values.Length == 0) return;
                var names = new List<string>();
                foreach (string v in values.Take(50)) { string name = "$v" + n++; names.Add(name); cmd.Parameters.AddWithValue(name, v ?? ""); }
                where.Append($" AND {column} IN ({string.Join(", ", names)})");
            }
            In("service", f.Services);
            In("(service || '/' || lane)", f.Lanes);
            In("router", f.Routers);
            In("model", f.Models);
            In("outcome", f.Outcomes);
            In("kind", f.Kinds);
            if (f.FailedOnly) where.Append($" AND {FailedCondition}");
            if (f.FallbackOnly) where.Append($" AND (flags & {(int)LlmCallFlags.Fallback}) <> 0");
            if (f.ContentOnly) where.Append($" AND (flags & {(int)LlmCallFlags.ContentKept}) <> 0");
            if (f.MinTotalMs is > 0) { where.Append(" AND total_ms >= $min"); cmd.Parameters.AddWithValue("$min", f.MinTotalMs.Value); }
            if (keyset && f.BeforeMs.HasValue)
            {
                where.Append(sort == "newest"
                    ? " AND (ended_ms < $bms OR (ended_ms = $bms AND id < $bid))"
                    : " AND (ended_ms > $bms OR (ended_ms = $bms AND id > $bid))");
                cmd.Parameters.AddWithValue("$bms", f.BeforeMs.Value);
                cmd.Parameters.AddWithValue("$bid", f.BeforeId ?? (sort == "newest" ? long.MaxValue : long.MinValue));
            }
            string order = sort switch
            {
                "oldest" => "ended_ms ASC, id ASC",
                "slowest" => "total_ms DESC, id DESC",
                "largest" => "(prompt + completion) DESC, id DESC",
                "costliest" => "COALESCE(cost, est_cost, 0) DESC, id DESC",
                "ttft" => "COALESCE(ttft_ms, 0) DESC, id DESC",
                _ => "ended_ms DESC, id DESC",
            };
            // The service/router indexes lead with that column; give SQLite the equality so it can seek.
            if (index == "ix_calls_service") { where.Append(" AND service = $only"); cmd.Parameters.AddWithValue("$only", f.Services![0]); }
            if (index == "ix_calls_router") { where.Append(" AND router = $only"); cmd.Parameters.AddWithValue("$only", f.Routers![0]); }
            string columns = f.WithAttemptLog ? CallColumns : CallColumns.Replace(", attempt_log", ", NULL");
            cmd.CommandText = $"SELECT {columns} FROM calls INDEXED BY {index} WHERE {where} ORDER BY {order} LIMIT $limit OFFSET $offset;";
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(f.Limit, 1, 1000));
            cmd.Parameters.AddWithValue("$offset", keyset ? 0 : Math.Clamp(f.Offset, 0, 100_000));
            return cmd;
        }

        public LlmCallRecord? GetCall(long id)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {CallColumns} FROM calls WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadCall(reader) : null;
        }

        private static LlmCallRecord ReadCall(SqliteDataReader r)
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            long? L(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
            double? D(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
            var record = new LlmCallRecord
            {
                Id = r.GetInt64(0),
                StartedMs = r.GetInt64(1),
                EndedMs = r.GetInt64(2),
                Service = r.GetString(3),
                Lane = r.GetString(4),
                Subject = S(5),
                Operation = S(6),
                SessionId = S(7),
                Kind = r.GetString(8),
                WorkClass = S(9),
                Router = r.GetString(10),
                RouterName = S(11),
                Provider = S(12),
                ModelRequested = S(13),
                ModelServed = S(14),
                Stream = r.GetInt64(15) != 0,
                Outcome = r.GetString(16),
                HttpStatus = (int?)L(17),
                FinishReason = S(18),
                Attempts = (int)r.GetInt64(19),
                PromptTokens = r.GetInt64(20),
                CachedTokens = r.GetInt64(21),
                CacheWriteTokens = r.GetInt64(22),
                CompletionTokens = r.GetInt64(23),
                ReasoningTokens = r.GetInt64(24),
                CacheMetrics = r.GetInt64(25) != 0,
                CostUsd = D(26),
                UpstreamCostUsd = D(27),
                EstimatedCostUsd = D(28),
                Billing = r.GetString(29),
                QueueMs = r.GetInt64(30),
                ProviderMs = r.GetInt64(31),
                TotalMs = r.GetInt64(32),
                TtftMs = L(33),
                RequestBytes = r.GetInt64(34),
                ToolCalls = (int)r.GetInt64(35),
                Flags = (LlmCallFlags)r.GetInt64(36),
                FallbackFrom = S(37),
                CacheEpoch = S(38),
                CacheEpochTurn = (int)r.GetInt64(39),
                RoutingRevision = r.GetInt64(40),
                Error = S(41),
            };
            string? log = S(42);
            if (log != null)
            {
                try { record.AttemptLog = JsonConvert.DeserializeObject<List<LlmAttempt>>(log); } catch { }
            }
            return record;
        }

        public long MaxCallId()
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(id) FROM calls;";
            object? v = cmd.ExecuteScalar();
            return v == null || v is DBNull ? 0 : Convert.ToInt64(v);
        }

        public long? EarliestMs(string table)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = table == "calls" ? "SELECT MIN(ended_ms) FROM calls INDEXED BY ix_calls_ended;" : $"SELECT MIN(ts) FROM {table};";
            object? v = cmd.ExecuteScalar();
            return v == null || v is DBNull ? null : Convert.ToInt64(v);
        }

        public List<(long Id, long Ts, string Kind, string Title, string? Detail)> ReadMarks(long fromMs, long toMs, int limit = 500)
        {
            var rows = new List<(long, long, string, string, string?)>();
            if (Recent.TryRead(LlmRecentAggregates.Marks, fromMs, toMs, out var kept))
            {
                // Newest first, and of the same time the one written last.
                for (int i = kept.Count - 1; i >= 0 && rows.Count < Math.Clamp(limit, 1, 5000); i--)
                {
                    var mark = (LlmRecentAggregates.MarkText)kept[i].Value;
                    rows.Add((kept[i].Name.Id, kept[i].Ts, mark.Kind, mark.Title, mark.Detail));
                }
                return rows;
            }
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, ts, kind, title, detail FROM marks WHERE ts >= $from AND ts < $to ORDER BY ts DESC LIMIT $n;";
            cmd.Parameters.AddWithValue("$from", fromMs);
            cmd.Parameters.AddWithValue("$to", toMs);
            cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 5000));
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
            return rows;
        }

        // ── maintenance ──

        public int Prune(string table, string column, long olderThanMs)
        {
            var changes = new List<LlmRecentAggregates.Change> { LlmRecentAggregates.Change.Pruned(table, olderThanMs) };
            if (table == "router_1h") changes.Add(LlmRecentAggregates.Change.Pruned(LlmRecentAggregates.RouterHours, olderThanMs));
            bool committing = false;
            WriteLock.Wait();
            try
            {
                using var conn = Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$cut", olderThanMs);
                if (table == "router_1h")
                {
                    CreateRouterHours(conn, tx);
                    cmd.CommandText = $"DELETE FROM router_hours WHERE router IN ({EachRouter}SELECT router FROM r WHERE router IS NOT NULL) AND ts < $cut;";
                    cmd.ExecuteNonQuery();
                }
                cmd.CommandText = $"DELETE FROM {table} WHERE {column} < $cut;";
                int removed = cmd.ExecuteNonQuery();
                committing = true;
                tx.Commit();
                Recent.Apply(changes);
                return removed;
            }
            catch when (committing)
            {
                Recent.Drop(changes.Select(c => c.Table));
                throw;
            }
            finally { WriteLock.Release(); }
        }

        /// <summary>Refreshes planner statistics, bounded so it stays cheap on a large file.</summary>
        public void Optimize()
        {
            WriteLock.Wait();
            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA analysis_limit=2000; ANALYZE; PRAGMA optimize;";
                cmd.ExecuteNonQuery();
            }
            finally { WriteLock.Release(); }
        }

        public string? GetMeta(string key)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }

        public void SetMeta(string key, string value)
        {
            WriteLock.Wait();
            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES ($k, $v);";
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$v", value);
                cmd.ExecuteNonQuery();
            }
            finally { WriteLock.Release(); }
        }

        private void DeleteMeta(string key)
        {
            WriteLock.Wait();
            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM meta WHERE key = $k;";
                cmd.Parameters.AddWithValue("$k", key);
                cmd.ExecuteNonQuery();
            }
            finally { WriteLock.Release(); }
        }

        public long FileBytes
        {
            get
            {
                long n = 0;
                foreach (string suffix in new[] { "", "-wal", "-shm" })
                {
                    try { var fi = new FileInfo(Path + suffix); if (fi.Exists) n += fi.Length; } catch { }
                }
                return n;
            }
        }
    }
}
