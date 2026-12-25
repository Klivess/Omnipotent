using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using System.Collections.Concurrent;
using System.Data;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// SQLite-backed persistence for OmniDefence: requests, auth events,
    /// profile actions, IP records and IP events.
    ///
    /// Writes funnel through a single connection serialized by <c>writeLock</c> to keep
    /// things simple and avoid SQLITE_BUSY. Reads deliberately do NOT take that lock:
    /// every API request queues an audit row here, so the write lock is fed at the rate
    /// of total site traffic. A reader sharing it waits behind the whole backlog — which
    /// is what made <c>/omnidefence/ip</c> (four separate acquisitions) one of the
    /// slowest routes on the server despite being fully indexed. WAL permits concurrent
    /// readers, so reads run on their own connections against a small semaphore instead.
    /// </summary>
    public class OmniDefenceStore
    {
        private readonly string dbPath;
        private readonly string connectionString;
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private SqliteConnection? sharedConnection;
        internal bool SensitiveAuditMigrationChangedRows { get; private set; }

        // ── read path ──
        // Separate connections so a SELECT never queues behind the audit-write backlog.
        // Bounded because unbounded readers would just move thread-pool pressure around.
        private static readonly int ReadPoolSize = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        private readonly SemaphoreSlim readGate = new(ReadPoolSize, ReadPoolSize);
        private readonly string readConnectionString;

        // Long reads nobody is waiting for take turns on one slot of their own. At a start the
        // overview's count of the week and the fingerprint loading used to hold both slots above for
        // minutes, and every read for a person was refused or queued behind them.
        private readonly SemaphoreSlim backgroundReadGate = new(1, 1);

        public OmniDefenceStore(string dbPath)
        {
            this.dbPath = dbPath;
            OverviewCounts = new OmniDefenceOverviewCounts(this);
            // Single shared connection serialised via writeLock; SqliteCacheMode.Shared
            // would needlessly add SQLite's process-global shared-cache mutex on top of
            // that, which historically contributed to thread-pool starvation when several
            // request finalisers wrote here concurrently with Omniscience reads.
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                DefaultTimeout = 30,
            }.ToString();

            // ReadWrite rather than ReadOnly: the file always exists by the time reads
            // start (InitializeAsync creates it), and a ReadOnly handle cannot create the
            // -shm file if it is ever missing, which would turn a cold read into a hard
            // failure. Pooling makes acquiring one of these effectively free.
            readConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = true,
                DefaultTimeout = 30,
            }.ToString();
        }

        /// <summary>
        /// Opens the database, brings the schema up to date and scrubs legacy settings audits.
        /// <paramref name="step"/> runs each of the three under its name so the caller can time them:
        /// together they took 68 s of one start-up (11 Nov 2026) and it is not known which it was.
        /// </summary>
        public async Task InitializeAsync(Func<string, Func<Task>, Task>? step = null)
        {
            step ??= (_, run) => run();
            // The store is reachable (auth events, IP events) before this returns, so every step runs
            // under the write lock: a write arriving now waits for an open, up-to-date connection
            // instead of failing ("not initialized", or a command outside the scrub's transaction).
            await writeLock.WaitAsync();
            try
            {
                await InitializeLockedAsync(step);
            }
            finally
            {
                writeLock.Release();
            }
            StartAuditFlusher();
            StartUpkeep();
        }

        private async Task InitializeLockedAsync(Func<string, Func<Task>, Task> step)
        {
            await step("opening the database", async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
                sharedConnection = new SqliteConnection(connectionString);
                await sharedConnection.OpenAsync();

                using var pragma = sharedConnection.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA secure_delete=ON;";
                await pragma.ExecuteNonQueryAsync();
            });

            string[] schema = new[]
            {
                @"CREATE TABLE IF NOT EXISTS requests (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    utc_ts INTEGER NOT NULL,
                    ip TEXT,
                    method TEXT,
                    route TEXT,
                    query TEXT,
                    status_code INTEGER,
                    duration_ms REAL,
                    profile_id TEXT,
                    profile_name TEXT,
                    profile_rank INTEGER,
                    perm_required INTEGER,
                    matched_route INTEGER,
                    body_hash TEXT,
                    body_length INTEGER,
                    user_agent TEXT,
                    deny_reason TEXT,
                    request_origin TEXT,
                    client_page TEXT
                );",
                "CREATE INDEX IF NOT EXISTS ix_requests_ts ON requests(utc_ts);",
                "CREATE INDEX IF NOT EXISTS ix_requests_ip ON requests(ip);",
                "CREATE INDEX IF NOT EXISTS ix_requests_ip_ts ON requests(ip, utc_ts DESC);",
                "CREATE INDEX IF NOT EXISTS ix_requests_profile ON requests(profile_id);",
                "CREATE INDEX IF NOT EXISTS ix_requests_route ON requests(route);",

                @"CREATE TABLE IF NOT EXISTS auth_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    utc_ts INTEGER NOT NULL,
                    ip TEXT,
                    type TEXT,
                    profile_id TEXT,
                    profile_name TEXT,
                    route TEXT,
                    user_agent TEXT,
                    detail TEXT
                );",
                "CREATE INDEX IF NOT EXISTS ix_auth_ts ON auth_events(utc_ts);",
                "CREATE INDEX IF NOT EXISTS ix_auth_ip ON auth_events(ip);",
                "CREATE INDEX IF NOT EXISTS ix_auth_ip_ts ON auth_events(ip, utc_ts DESC);",
                "CREATE INDEX IF NOT EXISTS ix_auth_type ON auth_events(type);",

                @"CREATE TABLE IF NOT EXISTS profile_actions (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    utc_ts INTEGER NOT NULL,
                    profile_id TEXT,
                    profile_name TEXT,
                    ip TEXT,
                    category TEXT,
                    action TEXT,
                    detail_json TEXT
                );",
                "CREATE INDEX IF NOT EXISTS ix_pa_ts ON profile_actions(utc_ts);",
                "CREATE INDEX IF NOT EXISTS ix_pa_profile ON profile_actions(profile_id);",
                "CREATE INDEX IF NOT EXISTS ix_pa_category ON profile_actions(category);",

                @"CREATE TABLE IF NOT EXISTS ip_records (
                    ip TEXT PRIMARY KEY,
                    first_seen INTEGER,
                    last_seen INTEGER,
                    total_requests INTEGER DEFAULT 0,
                    successful_requests INTEGER DEFAULT 0,
                    unauth_attempts INTEGER DEFAULT 0,
                    deny_count INTEGER DEFAULT 0,
                    threat_score REAL DEFAULT 0,
                    status TEXT DEFAULT 'Normal',
                    country TEXT,
                    asn TEXT,
                    city TEXT,
                    region TEXT,
                    isp TEXT,
                    org TEXT,
                    latitude REAL,
                    longitude REAL,
                    notes TEXT,
                    associated_profile_id TEXT,
                    associated_profile_name TEXT,
                    associated_profile_rank INTEGER,
                    associated_profile_last_seen_utc INTEGER,
                    first_alerted_utc INTEGER,
                    last_alerted_utc INTEGER,
                    escalation_level INTEGER DEFAULT 0,
                    last_block_reason TEXT,
                    last_scanned_utc INTEGER
                );",
                "CREATE INDEX IF NOT EXISTS ix_ipr_status ON ip_records(status);",
                "CREATE INDEX IF NOT EXISTS ix_ipr_score ON ip_records(threat_score);",

                @"CREATE TABLE IF NOT EXISTS ip_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    utc_ts INTEGER NOT NULL,
                    ip TEXT,
                    kind TEXT,
                    actor_profile_id TEXT,
                    actor_profile_name TEXT,
                    detail TEXT
                );",
                "CREATE INDEX IF NOT EXISTS ix_ipe_ts ON ip_events(utc_ts);",
                "CREATE INDEX IF NOT EXISTS ix_ipe_ip ON ip_events(ip);",
                "CREATE INDEX IF NOT EXISTS ix_ipe_ip_ts ON ip_events(ip, utc_ts DESC);",

                @"CREATE TABLE IF NOT EXISTS honeypot_routes (
                    route TEXT PRIMARY KEY,
                    created_utc INTEGER,
                    response_kind TEXT,
                    note TEXT
                );",

                @"CREATE TABLE IF NOT EXISTS blocked_regions (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    lat_min REAL NOT NULL,
                    lat_max REAL NOT NULL,
                    lon_min REAL NOT NULL,
                    lon_max REAL NOT NULL,
                    reason TEXT,
                    created_utc INTEGER NOT NULL,
                    created_by TEXT
                );",

                // Fingerprinting: full per-IP aggregate as JSON; class/confidence broken out for queries.
                @"CREATE TABLE IF NOT EXISTS ip_fingerprints (
                    ip TEXT PRIMARY KEY,
                    updated_utc INTEGER NOT NULL,
                    class TEXT,
                    confidence REAL,
                    json TEXT NOT NULL
                );",
                "CREATE INDEX IF NOT EXISTS ix_ipf_class ON ip_fingerprints(class);",

                // Keyed/slow intel lookups (AbuseIPDB, GreyNoise, rDNS), cached per provider.
                @"CREATE TABLE IF NOT EXISTS ip_intel (
                    ip TEXT NOT NULL,
                    provider TEXT NOT NULL,
                    fetched_utc INTEGER NOT NULL,
                    json TEXT,
                    PRIMARY KEY (ip, provider)
                );",

                // Browser-beacon devices: one row per (device, ip) pairing.
                @"CREATE TABLE IF NOT EXISTS fp_devices (
                    device_id TEXT NOT NULL,
                    ip TEXT NOT NULL,
                    first_seen INTEGER NOT NULL,
                    last_seen INTEGER NOT NULL,
                    beacons INTEGER DEFAULT 1,
                    beacon_json TEXT,
                    PRIMARY KEY (device_id, ip)
                );",
                "CREATE INDEX IF NOT EXISTS ix_fpd_ip ON fp_devices(ip);",

                // The overview's running counts between starts (OmniDefenceOverviewCounts). Not in
                // od_settings: every start reads all of that table before the routes open.
                @"CREATE TABLE IF NOT EXISTS overview_counts (
                    key TEXT PRIMARY KEY,
                    value TEXT
                );",

                // Durable OmniDefence settings (key/value, JSON values).
                @"CREATE TABLE IF NOT EXISTS od_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT
                );"
            };

            await step("checking the schema", () => ApplySchemaAsync(schema));
            await step("scrubbing settings audits", async () =>
            {
                SensitiveAuditMigrationChangedRows = await ScrubLegacySensitiveSettingsAuditsAsync();
            });
            await SetNewStoreRetentionAsync();
        }

        /// <summary>
        /// Gives a database that has recorded nothing yet the standard retention, in its saved settings. One that already
        /// holds requests or IPs is left alone, so it keeps everything until a retention is set. Caller holds the write lock.
        /// </summary>
        private async Task SetNewStoreRetentionAsync()
        {
            using var read = sharedConnection!.CreateCommand();
            read.CommandText = "SELECT EXISTS(SELECT 1 FROM requests) OR EXISTS(SELECT 1 FROM ip_records)";
            if (Convert.ToInt64(await read.ExecuteScalarAsync()) != 0) return;
            read.CommandText = "SELECT value FROM od_settings WHERE key = $k";
            read.Parameters.AddWithValue("$k", OmniDefenceSettings.StorageKey);
            string? json = await read.ExecuteScalarAsync() as string;
            Newtonsoft.Json.Linq.JObject saved;
            try { saved = string.IsNullOrWhiteSpace(json) ? new() : Newtonsoft.Json.Linq.JObject.Parse(json); }
            catch (JsonException) { return; }
            bool changed = false;
            foreach (var (name, days) in OmniDefenceSettings.NewStoreRetention)
            {
                if (saved.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out _)) continue;
                saved[name] = days;
                changed = true;
            }
            if (!changed) return;
            using var write = sharedConnection.CreateCommand();
            write.CommandText = "INSERT INTO od_settings (key, value) VALUES ($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            write.Parameters.AddWithValue("$k", OmniDefenceSettings.StorageKey);
            write.Parameters.AddWithValue("$v", saved.ToString(Formatting.None));
            await write.ExecuteNonQueryAsync();
        }

        private async Task ApplySchemaAsync(string[] schema)
        {
            foreach (var stmt in schema)
            {
                using var cmd = Connection.CreateCommand();
                cmd.CommandText = stmt;
                await cmd.ExecuteNonQueryAsync();
            }

            await EnsureColumnAsync("requests", "request_origin", "TEXT");
            await EnsureColumnAsync("requests", "client_page", "TEXT");
            await EnsureColumnAsync("requests", "profile_rank", "INTEGER");
            await EnsureColumnAsync("requests", "body_text", "TEXT");
            await EnsureColumnAsync("requests", "body_truncated", "INTEGER");
            await EnsureColumnAsync("requests", "headers_json", "TEXT");
            // The permission key that gated the request (replaces the retired numeric perm_required).
            await EnsureColumnAsync("requests", "perm_key", "TEXT");
            await EnsureColumnAsync("ip_records", "latitude", "REAL");
            await EnsureColumnAsync("ip_records", "longitude", "REAL");
            await EnsureColumnAsync("ip_records", "city", "TEXT");
            await EnsureColumnAsync("ip_records", "region", "TEXT");
            await EnsureColumnAsync("ip_records", "isp", "TEXT");
            await EnsureColumnAsync("ip_records", "org", "TEXT");
            await EnsureColumnAsync("ip_records", "associated_profile_id", "TEXT");
            await EnsureColumnAsync("ip_records", "associated_profile_name", "TEXT");
            await EnsureColumnAsync("ip_records", "associated_profile_rank", "INTEGER");
            await EnsureColumnAsync("ip_records", "associated_profile_last_seen_utc", "INTEGER");
            await EnsureColumnAsync("ip_records", "classification", "TEXT");
            await EnsureColumnAsync("ip_records", "class_confidence", "REAL");
            await EnsureColumnAsync("ip_records", "class_tags", "TEXT");
            await EnsureColumnAsync("ip_records", "class_updated_utc", "INTEGER");
            await EnsureColumnAsync("ip_records", "is_hosting", "INTEGER");
            await EnsureColumnAsync("ip_records", "is_proxy", "INTEGER");
            await EnsureColumnAsync("ip_records", "is_mobile", "INTEGER");
            await EnsureColumnAsync("ip_records", "reverse_dns", "TEXT");
            await EnsureColumnAsync("ip_records", "timezone", "TEXT");
            await EnsureColumnAsync("ip_records", "as_name", "TEXT");
        }

        /// <summary>
        /// od_settings key holding the highest request id the scrub has already examined. Bump the
        /// version when <see cref="KliveAPI.KliveAPI.ShouldRedactSensitiveSettingsAudit"/> learns a
        /// new pattern, so the next start re-examines every historical row once under the new rule.
        /// </summary>
        internal const string ScrubWatermarkKey = "audit_scrub_v1_through_id";

        private async Task<bool> ScrubLegacySensitiveSettingsAuditsAsync()
        {
            const int batchSize = 500;
            // Rows written by this build are redacted before they are queued, so only rows that
            // already existed when it started can need scrubbing. The scan used to walk the whole
            // request log on every start (its route filters cannot use an index), and OmniDefence
            // gates every API request but only becomes ready after this returns. Each start now
            // resumes from where the previous one finished.
            long afterId = await ReadScrubWatermarkAsync();
            long throughId;
            using (var max = Connection.CreateCommand())
            {
                max.CommandText = "SELECT COALESCE(MAX(id), 0) FROM requests";
                throughId = Convert.ToInt64(await max.ExecuteScalarAsync() ?? 0L);
            }
            if (afterId > throughId) afterId = 0; // the log was rebuilt under a kept settings table
            if (throughId <= afterId) return false;

            bool changed = false;
            while (true)
            {
                var redactIds = new List<long>(batchSize);
                int scanned = 0;
                using (var select = Connection.CreateCommand())
                {
                    select.CommandText = @"SELECT id, route, body_text FROM requests
                        WHERE id > $after AND id <= $through AND
                            (route = '/OmniGlobalSettings' COLLATE NOCASE OR route LIKE '/OmniGlobalSettings/%'
                             OR route = '/batch' COLLATE NOCASE) AND
                            (query IS NOT NULL OR body_text IS NOT NULL OR body_hash IS NOT NULL OR body_length != 0
                             OR body_truncated != 0 OR headers_json IS NOT NULL OR user_agent IS NOT NULL OR client_page IS NOT NULL)
                        ORDER BY id LIMIT $limit";
                    select.Parameters.AddWithValue("$after", afterId);
                    select.Parameters.AddWithValue("$through", throughId);
                    select.Parameters.AddWithValue("$limit", batchSize);
                    using var reader = await select.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        afterId = reader.GetInt64(0);
                        scanned++;
                        string? route = reader.IsDBNull(1) ? null : reader.GetString(1);
                        string? body = reader.IsDBNull(2) ? null : reader.GetString(2);
                        if (KliveAPI.KliveAPI.ShouldRedactSensitiveSettingsAudit(route, body)) redactIds.Add(afterId);
                    }
                }
                if (scanned == 0) break;
                if (redactIds.Count == 0) continue;

                // Each transaction touches at most 500 rows. Do not hold a large
                // transaction or copy the entire historical request table in memory.
                using var transaction = (SqliteTransaction)await Connection.BeginTransactionAsync();
                using var update = Connection.CreateCommand();
                update.Transaction = transaction;
                string[] parameterNames = redactIds.Select((_, index) => "$id" + index).ToArray();
                update.CommandText = @"UPDATE requests SET query=NULL, body_text=NULL, body_hash=NULL,
                    body_length=0, body_truncated=0, headers_json=NULL, user_agent=NULL, client_page=NULL
                    WHERE id IN (" + string.Join(",", parameterNames) + ")";
                for (int index = 0; index < redactIds.Count; index++)
                    update.Parameters.AddWithValue(parameterNames[index], redactIds[index]);
                await update.ExecuteNonQueryAsync();
                // The overview counts origins by client_page, which these rows have just lost.
                await ForgetSavedOverviewCountsAsync(Connection, transaction);
                await transaction.CommitAsync();
                changed = true;
            }
            if (changed)
            {
                // This runs before audit workers and readers start. Checkpoint the
                // scrubbed pages and truncate the old WAL; backups remain external.
                using var checkpoint = Connection.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                await checkpoint.ExecuteNonQueryAsync();
            }
            using (var mark = Connection.CreateCommand())
            {
                mark.CommandText = "INSERT INTO od_settings (key, value) VALUES ($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                mark.Parameters.AddWithValue("$k", ScrubWatermarkKey);
                mark.Parameters.AddWithValue("$v", throughId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await mark.ExecuteNonQueryAsync();
            }
            return changed;
        }

        private async Task<long> ReadScrubWatermarkAsync()
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = "SELECT value FROM od_settings WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", ScrubWatermarkKey);
            return await cmd.ExecuteScalarAsync() is string text
                && long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long id)
                && id > 0 ? id : 0;
        }

        /// <summary>
        /// Stops the flusher and commits whatever is still queued, so a clean shutdown
        /// does not discard the tail of the audit log.
        /// </summary>
        public async Task ShutdownAsync()
        {
            try { flushCts?.Cancel(); } catch { }
            if (flushLoop != null)
            {
                try { await flushLoop; } catch { }
            }
            if (upkeepLoop != null)
            {
                try { await upkeepLoop; } catch { }
            }
            try { await FlushRequestsAsync(); } catch { }
            try { await OverviewCounts.SaveOnStopAsync(); } catch { }
        }

        private async Task EnsureColumnAsync(string table, string column, string type)
        {
            using var check = Connection.CreateCommand();
            check.CommandText = $"PRAGMA table_info({table})";
            using var rdr = await check.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                if (string.Equals(rdr["name"] as string, column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            using var alter = Connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
            await alter.ExecuteNonQueryAsync();
        }

        public SqliteConnection Connection => sharedConnection ?? throw new InvalidOperationException("OmniDefenceStore not initialized.");

        public async Task<T> WithLockAsync<T>(Func<SqliteConnection, Task<T>> work)
        {
            await writeLock.WaitAsync();
            try
            {
                return await work(Connection);
            }
            finally
            {
                writeLock.Release();
            }
        }

        public async Task WithLockAsync(Func<SqliteConnection, Task> work)
        {
            await writeLock.WaitAsync();
            try
            {
                await work(Connection);
            }
            finally
            {
                writeLock.Release();
            }
        }

        /// <summary>
        /// Runs a read on its own connection, never touching <c>writeLock</c>. Use this
        /// for every SELECT: it is what keeps read latency independent of how much audit
        /// traffic is queued behind the writer.
        /// </summary>
        public async Task<T> WithReadAsync<T>(Func<SqliteConnection, Task<T>> work)
        {
            await readGate.WaitAsync();
            try
            {
                using var conn = new SqliteConnection(readConnectionString);
                await conn.OpenAsync();
                return await work(conn);
            }
            finally
            {
                readGate.Release();
            }
        }

        /// <summary>
        /// <see cref="WithReadAsync"/> for long reads nobody waits for: one at a time, on a slot of
        /// their own. Never call either from inside the other. <paramref name="cancellationToken"/>
        /// ends the wait for the slot, not the read.
        /// </summary>
        internal async Task<T> WithBackgroundReadAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken cancellationToken = default)
        {
            await backgroundReadGate.WaitAsync(cancellationToken);
            try
            {
                using var conn = new SqliteConnection(readConnectionString);
                await conn.OpenAsync();
                return await work(conn);
            }
            finally
            {
                backgroundReadGate.Release();
            }
        }

        private long readPoolTimeouts;

        /// <summary>Snapshot reads refused because every read slot stayed busy past the deadline.</summary>
        public long ReadPoolTimeouts => Interlocked.Read(ref readPoolTimeouts);

        /// <summary>Read for background snapshots. A saturated pool or slow scan has a firm
        /// deadline, so one search cannot monopolize readers for minutes. Cancelling interrupts the
        /// running statement: Microsoft.Data.Sqlite looks at the token only before a statement and
        /// between rows, and a grouping or sort does all its work before the first row.</summary>
        private async Task<T> WithBoundedReadAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> work,
            CancellationToken cancellationToken)
        {
            if (!await readGate.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken))
            {
                Interlocked.Increment(ref readPoolTimeouts);
                throw new OmniDefenceReadPoolBusyException();
            }
            try
            {
                using var conn = new SqliteConnection(readConnectionString);
                await conn.OpenAsync(cancellationToken);
                // Disposed before the connection goes back to the pool; Dispose waits for a running
                // callback, so an interrupt can never reach the connection's next reader.
                using var interrupt = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));
                return await work(conn, cancellationToken);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("OmniDefence read passed its deadline.", ex, cancellationToken);
            }
            finally { readGate.Release(); }
        }

        // ---------- Request audit queue ----------
        // Every API request records one row here. Inserting them one at a time meant one
        // lock acquisition, transaction and WAL fsync per request, feeding the write lock
        // at the rate of total site traffic and starving readers behind it. Rows are
        // queued instead and committed in batches: the same durability for the audit log
        // (it is telemetry, not a ledger), a fraction of the lock pressure.

        private readonly ConcurrentQueue<RequestRow> pendingRequests = new();
        private readonly SemaphoreSlim flushSignal = new(0);
        private CancellationTokenSource? flushCts;
        private Task? flushLoop;
        private long droppedAuditRows;

        /// <summary>Cap on unflushed rows; beyond this the oldest are dropped rather than
        /// letting a stalled writer grow the queue without bound.</summary>
        private const int MaxPendingRequests = 20_000;

        /// <summary>Rows committed per transaction.</summary>
        private const int FlushBatchSize = 256;

        /// <summary>How long a row may sit unflushed when traffic is light.</summary>
        private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

        /// <summary>Audit rows discarded: the queue was saturated, or a batch failed to commit twice.</summary>
        public long DroppedAuditRows => Interlocked.Read(ref droppedAuditRows);

        private long auditFlushFailures;
        private volatile string? lastAuditFlushError;
        private long lastAuditFlushErrorLoggedTicks;

        /// <summary>Batches of audit rows that failed to commit.</summary>
        public long AuditFlushFailures => Interlocked.Read(ref auditFlushFailures);

        /// <summary>When and why the last batch failed to commit, or null if none has.</summary>
        public string? LastAuditFlushError => lastAuditFlushError;

        /// <summary>Rows waiting to be committed.</summary>
        public int PendingAuditRows => pendingRequests.Count;

        /// <summary>
        /// Queues an audit row. Returns immediately — never touches the write lock, so a
        /// slow or backed-up writer cannot show up as request latency.
        /// </summary>
        public void EnqueueRequest(RequestRow row)
        {
            if (row == null) return;
            if (pendingRequests.Count >= MaxPendingRequests)
            {
                if (pendingRequests.TryDequeue(out _)) Interlocked.Increment(ref droppedAuditRows);
            }
            pendingRequests.Enqueue(row);
            try { flushSignal.Release(); } catch (SemaphoreFullException) { }
        }

        private void StartAuditFlusher()
        {
            flushCts = new CancellationTokenSource();
            CancellationToken ct = flushCts.Token;
            flushLoop = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        // Wake on either a queued row or the idle interval, so a lone row
                        // during quiet traffic still lands promptly.
                        await flushSignal.WaitAsync(FlushInterval, ct);
                        await FlushRequestsAsync();
                    }
                    catch (OperationCanceledException) { return; }
                    catch { /* a failed batch must never kill the flusher */ }
                }
            }, ct);
        }

        /// <summary>Drains the queue into batched transactions. Safe to call directly (tests).</summary>
        public async Task FlushRequestsAsync()
        {
            while (!pendingRequests.IsEmpty)
            {
                var batch = new List<RequestRow>(FlushBatchSize);
                while (batch.Count < FlushBatchSize && pendingRequests.TryDequeue(out RequestRow? queued))
                {
                    batch.Add(queued);
                }
                if (batch.Count == 0) return;
                try
                {
                    await InsertRequestsAsync(batch);
                }
                catch (Exception ex)
                {
                    NoteFailedFlush(batch, ex);
                    throw;
                }
            }
        }

        /// <summary>
        /// A failed batch is rolled back whole. Its rows go back on the queue once (a disk that
        /// was full or busy may have recovered by the next pass); a row that fails a second time
        /// is counted as dropped. The batch used to vanish with no log line and no count.
        /// </summary>
        private void NoteFailedFlush(List<RequestRow> batch, Exception ex)
        {
            Interlocked.Increment(ref auditFlushFailures);
            lastAuditFlushError = DateTime.UtcNow.ToString("O") + " " + ex.GetType().Name + ": " + ex.Message;
            foreach (var row in batch)
            {
                if (row.FlushAttempts++ == 0 && pendingRequests.Count < MaxPendingRequests) pendingRequests.Enqueue(row);
                else Interlocked.Increment(ref droppedAuditRows);
            }
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref lastAuditFlushErrorLoggedTicks);
            if (now - last >= TimeSpan.FromMinutes(5).Ticks
                && Interlocked.CompareExchange(ref lastAuditFlushErrorLoggedTicks, now, last) == last)
            {
                try { Omnipotent.Logging.OmniLogging.LogErrorStatic("OmniDefence", ex, $"Request audit batch of {batch.Count} rows failed to commit."); } catch { }
            }
        }

        /// <summary>Commits a batch of audit rows in one transaction on one prepared command.</summary>
        public Task InsertRequestsAsync(IReadOnlyCollection<RequestRow> rows) => WithLockAsync(async conn =>
        {
            if (rows == null || rows.Count == 0) return;

            using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = RequestInsertSql;
            BindRequestParameters(cmd, rows.First());
            foreach (var row in rows)
            {
                SetRequestParameters(cmd, row);
                await cmd.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        });

        // ---------- Request log upkeep ----------
        // The request log had no retention: every row was kept for good with up to 32 KB of headers
        // and, for public and unknown routes, up to 64 KB of body, so anyone posting large bodies to
        // made-up paths grew the file without limit. A background pass, first run some minutes after
        // a start (never during it), now drops bodies and headers after RequestBodyRetentionDays and
        // whole rows after RequestRetentionDays (OmniDefenceSettings; 0 keeps them for good, as a
        // database from before retention does until it is set). The same pass blanks credential
        // values in the queries and bodies of rows written before they were redacted on the way in,
        // and adds the (profile_id, utc_ts) index that /omnidefence/profile reads. Each step works through id ranges in short transactions on the write lock, and
        // marks its progress in od_settings so a restart resumes where it stopped.

        internal const string QueryScrubWatermarkKey = "query_scrub_v1_through_id";
        internal const string BodyScrubWatermarkKey = "body_scrub_v2_through_id";
        internal const string BodyStripWatermarkKey = "request_body_strip_through_id";
        private static readonly TimeSpan UpkeepFirstDelay = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan UpkeepInterval = TimeSpan.FromHours(6);
        private static readonly TimeSpan UpkeepYield = TimeSpan.FromMilliseconds(20);
        private const int UpkeepBatch = 2000;
        private const int BodyScrubBatch = 500; // up to 64 KB of body a row
        private Task? upkeepLoop;
        private volatile string? lastUpkeepError;

        /// <summary>When and why the last request-log upkeep pass failed, or null.</summary>
        public string? LastUpkeepError => lastUpkeepError;

        private void StartUpkeep()
        {
            CancellationToken ct = flushCts!.Token;
            upkeepLoop = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(UpkeepFirstDelay, ct);
                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            await RunUpkeepAsync(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct);
                            lastUpkeepError = null;
                        }
                        catch (OperationCanceledException) { return; }
                        catch (Exception ex)
                        {
                            lastUpkeepError = DateTime.UtcNow.ToString("O") + " " + ex.GetType().Name + ": " + ex.Message;
                            try { Omnipotent.Logging.OmniLogging.LogErrorStatic("OmniDefence", ex, "Request log upkeep failed."); } catch { }
                        }
                        await Task.Delay(UpkeepInterval, ct);
                    }
                }
                catch (OperationCanceledException) { }
            }, ct);
        }

        /// <summary>One upkeep pass (see above). Public to the tests, which run it with their own clock.</summary>
        internal async Task RunUpkeepAsync(long nowUtc, CancellationToken ct)
        {
            await WithLockAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE INDEX IF NOT EXISTS ix_requests_profile_ts ON requests(profile_id, utc_ts DESC)";
                await cmd.ExecuteNonQueryAsync(ct);
            });
            await ScrubStoredQueriesAsync(ct);
            await ScrubStoredBodiesAsync(ct);

            var settings = OmniDefenceSettings.Parse(await GetSettingAsync(OmniDefenceSettings.StorageKey));
            int bodyDays = OmniDefenceSettings.RetentionDays(settings.RequestBodyRetentionDays);
            int rowDays = OmniDefenceSettings.RetentionDays(settings.RequestRetentionDays);
            if (bodyDays > 0) await StripOldBodiesAsync(nowUtc - bodyDays * 86_400L, ct);
            if (rowDays > 0) await DeleteOldRequestsAsync(nowUtc - rowDays * 86_400L, ct);
        }

        private async Task<long> ReadWatermarkAsync(string key) =>
            await GetSettingAsync(key) is string text
                && long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long id)
                && id > 0 ? id : 0;

        private Task WriteWatermarkAsync(string key, long id) =>
            SetSettingAsync(key, id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        /// <summary>The id of the newest row logged before <paramref name="cutoff"/>, from the utc_ts index; 0 if none.</summary>
        private Task<long> LastIdBeforeAsync(long cutoff) => ScalarLongAsync(
            "SELECT COALESCE((SELECT id FROM requests INDEXED BY ix_requests_ts WHERE utc_ts < $cut ORDER BY utc_ts DESC LIMIT 1), 0)",
            new() { ["$cut"] = cutoff });

        private async Task ScrubStoredQueriesAsync(CancellationToken ct)
        {
            long through = await ScalarLongAsync("SELECT COALESCE(MAX(id), 0) FROM requests", new());
            long after = await ReadWatermarkAsync(QueryScrubWatermarkKey);
            if (after > through) after = 0; // the log was rebuilt under a kept settings table
            while (after < through)
            {
                ct.ThrowIfCancellationRequested();
                long upTo = Math.Min(after + UpkeepBatch, through);
                var changed = await WithBackgroundReadAsync(async conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT id, query FROM requests WHERE id > $a AND id <= $b AND query IS NOT NULL AND query <> ''";
                    cmd.Parameters.AddWithValue("$a", after);
                    cmd.Parameters.AddWithValue("$b", upTo);
                    var list = new List<(long Id, string Query)>();
                    using var rdr = await cmd.ExecuteReaderAsync(ct);
                    while (await rdr.ReadAsync(ct))
                    {
                        if (rdr.IsDBNull(1)) continue;
                        string query = rdr.GetString(1);
                        string? redacted = RedactSensitiveQuery(query);
                        if (redacted != null && !string.Equals(redacted, query, StringComparison.Ordinal)) list.Add((rdr.GetInt64(0), redacted));
                    }
                    return list;
                }, ct);
                if (changed.Count > 0)
                {
                    await WithLockAsync(async conn =>
                    {
                        using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = transaction;
                        cmd.CommandText = "UPDATE requests SET query=$q WHERE id=$id";
                        var q = cmd.Parameters.Add("$q", SqliteType.Text);
                        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
                        foreach (var row in changed)
                        {
                            q.Value = row.Query;
                            id.Value = row.Id;
                            await cmd.ExecuteNonQueryAsync(ct);
                        }
                        await transaction.CommitAsync(ct);
                    });
                }
                after = upTo;
                await WriteWatermarkAsync(QueryScrubWatermarkKey, after);
                await Task.Delay(UpkeepYield, ct);
            }
        }

        /// <summary>
        /// A stored body as it may be kept: what KliveAPI does to a new one, on a row from before it did.
        /// <c>Redacted</c>: the body's hash must go too, also where only the hash is left of a login body.
        /// </summary>
        internal static (string? Text, bool Redacted) RedactStoredBody(string? route, string? body, string? hash)
        {
            if (KliveAPI.KliveAPI.IsSensitiveSettingsRoute(route)) return (null, true);
            if (string.IsNullOrEmpty(body)) return (body, KliveAPI.KliveAPI.RedactRequestBodyForAudit(route, "-", null).Redacted);
            // Masked on the way in: a form body no longer parses as one without its content type.
            if (string.IsNullOrEmpty(hash) && body.Contains(KliveAPI.KliveAPI.RedactedValue, StringComparison.Ordinal)) return (body, false);
            return KliveAPI.KliveAPI.RedactRequestBodyForAudit(route, body, null);
        }

        /// <summary>
        /// Passwords and other secrets in the bodies of rows written before KliveAPI masked them (every
        /// sign-in was logged verbatim). Its own watermark, so it runs once over the log, whatever the
        /// query scrub has already covered. Bump the version when RedactRequestBodyForAudit learns more.
        /// </summary>
        private async Task ScrubStoredBodiesAsync(CancellationToken ct)
        {
            long through = await ScalarLongAsync("SELECT COALESCE(MAX(id), 0) FROM requests", new());
            long after = await ReadWatermarkAsync(BodyScrubWatermarkKey);
            if (after > through) after = 0; // the log was rebuilt under a kept settings table
            bool scrubbed = false;
            while (after < through)
            {
                ct.ThrowIfCancellationRequested();
                long upTo = Math.Min(after + BodyScrubBatch, through);
                var changed = await WithBackgroundReadAsync(async conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT id, route, body_text, body_hash FROM requests
                        WHERE id > $a AND id <= $b AND (body_text IS NOT NULL OR body_hash IS NOT NULL)";
                    cmd.Parameters.AddWithValue("$a", after);
                    cmd.Parameters.AddWithValue("$b", upTo);
                    var list = new List<(long Id, string? Body)>();
                    using var rdr = await cmd.ExecuteReaderAsync(ct);
                    while (await rdr.ReadAsync(ct))
                    {
                        string? body = rdr.IsDBNull(2) ? null : rdr.GetString(2);
                        string? hash = rdr.IsDBNull(3) ? null : rdr.GetString(3);
                        var (kept, redacted) = RedactStoredBody(rdr.IsDBNull(1) ? null : rdr.GetString(1), body, hash);
                        if (redacted && (kept != body || hash != null)) list.Add((rdr.GetInt64(0), kept));
                    }
                    return list;
                }, ct);
                if (changed.Count > 0)
                {
                    await WithLockAsync(async conn =>
                    {
                        using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = transaction;
                        cmd.CommandText = "UPDATE requests SET body_text=$body, body_hash=NULL WHERE id=$id";
                        var body = cmd.Parameters.Add("$body", SqliteType.Text);
                        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
                        foreach (var row in changed)
                        {
                            body.Value = (object?)row.Body ?? DBNull.Value;
                            id.Value = row.Id;
                            await cmd.ExecuteNonQueryAsync(ct);
                        }
                        await transaction.CommitAsync(ct);
                    });
                    scrubbed = true;
                }
                after = upTo;
                await WriteWatermarkAsync(BodyScrubWatermarkKey, after);
                await Task.Delay(UpkeepYield, ct);
            }
            if (!scrubbed) return;
            // The write-ahead log still holds the pages as they were.
            await WithLockAsync(async conn =>
            {
                using var checkpoint = conn.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                await checkpoint.ExecuteNonQueryAsync(ct);
            });
        }

        private async Task StripOldBodiesAsync(long cutoff, CancellationToken ct)
        {
            long boundary = await LastIdBeforeAsync(cutoff);
            long after = await ReadWatermarkAsync(BodyStripWatermarkKey);
            long maxId = await ScalarLongAsync("SELECT COALESCE(MAX(id), 0) FROM requests", new());
            if (after > maxId) after = 0;
            while (after < boundary)
            {
                ct.ThrowIfCancellationRequested();
                long upTo = Math.Min(after + UpkeepBatch, boundary);
                await WithLockAsync(async conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"UPDATE requests SET body_text=NULL, headers_json=NULL,
                            body_truncated = CASE WHEN body_text IS NOT NULL THEN 1 ELSE body_truncated END
                        WHERE id > $a AND id <= $b AND utc_ts < $cut AND (body_text IS NOT NULL OR headers_json IS NOT NULL)";
                    cmd.Parameters.AddWithValue("$a", after);
                    cmd.Parameters.AddWithValue("$b", upTo);
                    cmd.Parameters.AddWithValue("$cut", cutoff);
                    await cmd.ExecuteNonQueryAsync(ct);
                });
                after = upTo;
                await WriteWatermarkAsync(BodyStripWatermarkKey, after);
                await Task.Delay(UpkeepYield, ct);
            }
        }

        private long requestLogDeletes;

        /// <summary>
        /// Moves when request rows are deleted: odd while a delete pass runs, even between passes (one runs
        /// at a time). The overview's running counts are good only for the value they were counted under, or where <see cref="RequestLogDeletedBefore"/>
        /// shows that no deleted row was in their windows.
        /// </summary>
        internal long RequestLogDeletes => Interlocked.Read(ref requestLogDeletes);

        private long requestLogDeletedBefore = long.MinValue;

        /// <summary>
        /// Since this store opened, only rows with a utc_ts below this have been deleted. Set before a
        /// pass deletes its first row, so whoever can see a deleted row missing can see this too.
        /// </summary>
        internal long RequestLogDeletedBefore => Interlocked.Read(ref requestLogDeletedBefore);

        /// <summary>The overview's windowed counts, carried from build to build.</summary>
        internal OmniDefenceOverviewCounts OverviewCounts { get; }

        private async Task DeleteOldRequestsAsync(long cutoff, CancellationToken ct)
        {
            long boundary = await LastIdBeforeAsync(cutoff);
            long after = await ScalarLongAsync("SELECT COALESCE(MIN(id), 0) FROM requests", new()) - 1;
            if (after >= boundary) return;
            // One pass runs at a time, so nothing else writes this in between.
            if (cutoff > RequestLogDeletedBefore) Interlocked.Exchange(ref requestLogDeletedBefore, cutoff);
            Interlocked.Increment(ref requestLogDeletes);
            try
            {
                bool first = true;
                while (after < boundary)
                {
                    ct.ThrowIfCancellationRequested();
                    long upTo = Math.Min(after + UpkeepBatch, boundary);
                    await WithLockAsync(async conn =>
                    {
                        using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
                        // Gone before, or with, the first row: a start must never carry on from counts
                        // that still hold rows this pass took.
                        if (first) await ForgetSavedOverviewCountsAsync(conn, transaction);
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = transaction;
                        cmd.CommandText = "DELETE FROM requests WHERE id > $a AND id <= $b AND utc_ts < $cut";
                        cmd.Parameters.AddWithValue("$a", after);
                        cmd.Parameters.AddWithValue("$b", upTo);
                        cmd.Parameters.AddWithValue("$cut", cutoff);
                        await cmd.ExecuteNonQueryAsync(ct);
                        await transaction.CommitAsync(ct);
                    });
                    first = false;
                    after = upTo;
                    await Task.Delay(UpkeepYield, ct);
                }
            }
            finally { Interlocked.Increment(ref requestLogDeletes); }
        }

        private const string SavedOverviewCountsKey = "running_v1";
        internal const string SavedOverviewCountsSql = "SELECT value FROM overview_counts WHERE key = '" + SavedOverviewCountsKey + "'";

        private static async Task ForgetSavedOverviewCountsAsync(SqliteConnection conn, SqliteTransaction transaction)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "DELETE FROM overview_counts";
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Saves the overview's running counts, unless a delete pass has begun since they were made
        /// (<paramref name="deletes"/>). Checked under the write lock: a pass moves the counter before it
        /// takes the lock for its first rows, so either it is seen here or it removes this copy.
        /// </summary>
        internal Task<bool> SaveOverviewCountsAsync(string text, long deletes) => WithLockAsync(async conn =>
        {
            if (deletes % 2 != 0 || RequestLogDeletes != deletes) return false;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO overview_counts (key, value) VALUES ($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            cmd.Parameters.AddWithValue("$k", SavedOverviewCountsKey);
            cmd.Parameters.AddWithValue("$v", text);
            await cmd.ExecuteNonQueryAsync();
            return true;
        });

        // ---------- Overview totals ----------
        // The overview's all-time counters, carried forward from a rowid watermark. It used to recount
        // the whole audit table on every 15 s refresh: ~17 s per pass on the 1.65M-row production
        // table, holding one of the two read slots more than half the time. Each refresh now reads
        // only the rows added since the last one; the full pass happens once per database.

        internal const string AuditTotalsKey = "overview_totals_v1";
        private static readonly TimeSpan AuditTotalsPersistInterval = TimeSpan.FromMinutes(5);
        private const string DeniedRequestSql = "(deny_reason IS NOT NULL OR status_code >= 400)";
        private readonly SemaphoreSlim auditTotalsGate = new(1, 1);
        private AuditTotals? auditTotals;
        private DateTime auditTotalsPersistedUtc;

        /// <summary>Requests ever audited (and how many were denied or errored), through row <see cref="ThroughId"/>.</summary>
        public sealed record AuditTotals(long ThroughId, long Requests, long Denied);

        public async Task<AuditTotals> ReadAuditTotalsAsync()
        {
            await auditTotalsGate.WaitAsync();
            try
            {
                AuditTotals totals = auditTotals ?? await LoadAuditTotalsAsync();
                AuditTotals delta = await CountRequestsAfterAsync(totals.ThroughId);
                if (delta.Requests > 0)
                    totals = new AuditTotals(delta.ThroughId, totals.Requests + delta.Requests, totals.Denied + delta.Denied);
                auditTotals = totals;
                if (DateTime.UtcNow - auditTotalsPersistedUtc >= AuditTotalsPersistInterval)
                {
                    await SetSettingAsync(AuditTotalsKey, JsonConvert.SerializeObject(totals));
                    auditTotalsPersistedUtc = DateTime.UtcNow;
                }
                return totals;
            }
            finally { auditTotalsGate.Release(); }
        }

        private async Task<AuditTotals> LoadAuditTotalsAsync()
        {
            var settings = await LoadSettingsAsync();
            if (settings.TryGetValue(AuditTotalsKey, out string? json))
            {
                try
                {
                    var saved = JsonConvert.DeserializeObject<AuditTotals>(json);
                    long maxId = await ScalarLongAsync("SELECT COALESCE(MAX(id), 0) FROM requests", new());
                    // A watermark past the end means the log was rebuilt under a kept settings table.
                    if (saved != null && saved.ThroughId >= 0 && saved.ThroughId <= maxId)
                    {
                        auditTotalsPersistedUtc = DateTime.UtcNow;
                        return saved;
                    }
                }
                catch (JsonException) { /* recount below */ }
            }
            AuditTotals seeded = await CountRequestsAfterAsync(0);
            await SetSettingAsync(AuditTotalsKey, JsonConvert.SerializeObject(seeded));
            auditTotalsPersistedUtc = DateTime.UtcNow;
            return seeded;
        }

        /// <summary>Counts rows with id &gt; <paramref name="afterId"/> by rowid range (one statement, so consistent).</summary>
        private Task<AuditTotals> CountRequestsAfterAsync(long afterId) => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"SELECT COALESCE(MAX(id), $after), COUNT(*),
                    COALESCE(SUM(CASE WHEN {DeniedRequestSql} THEN 1 ELSE 0 END), 0)
                FROM requests WHERE id > $after";
            cmd.Parameters.AddWithValue("$after", afterId);
            using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return new AuditTotals(afterId, 0, 0);
            return new AuditTotals(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        });

        private const string RequestInsertSql = @"INSERT INTO requests
                (utc_ts, ip, method, route, query, status_code, duration_ms, profile_id, profile_name, profile_rank, perm_required, perm_key, matched_route, body_hash, body_length, user_agent, deny_reason, request_origin, client_page, body_text, body_truncated, headers_json)
                VALUES ($ts,$ip,$method,$route,$query,$status,$dur,$pid,$pname,$prank,$perm,$pkey,$matched,$bh,$blen,$ua,$deny,$origin,$page,$btext,$btrunc,$hdrs)";

        private static void BindRequestParameters(SqliteCommand cmd, RequestRow row)
        {
            PrepareForStorage(row);
            cmd.Parameters.AddWithValue("$ts", row.UtcTimestamp);
            cmd.Parameters.AddWithValue("$ip", (object?)row.Ip ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$method", (object?)row.Method ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$route", (object?)row.Route ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$query", (object?)row.Query ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", row.StatusCode);
            cmd.Parameters.AddWithValue("$dur", row.DurationMs);
            cmd.Parameters.AddWithValue("$pid", (object?)row.ProfileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pname", (object?)row.ProfileName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$prank", (object?)row.ProfileRank ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$perm", row.PermRequired);
            cmd.Parameters.AddWithValue("$pkey", (object?)row.PermKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$matched", row.MatchedRoute ? 1 : 0);
            cmd.Parameters.AddWithValue("$bh", (object?)row.BodyHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$blen", row.BodyLength);
            cmd.Parameters.AddWithValue("$ua", (object?)row.UserAgent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$deny", (object?)row.DenyReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$origin", (object?)row.RequestOrigin ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$page", (object?)row.ClientPage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$btext", (object?)row.BodyText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$btrunc", row.BodyTruncated ? 1 : 0);
            cmd.Parameters.AddWithValue("$hdrs", (object?)row.HeadersJson ?? DBNull.Value);
        }

        private static void SetRequestParameters(SqliteCommand cmd, RequestRow row)
        {
            PrepareForStorage(row);
            cmd.Parameters["$ts"].Value = row.UtcTimestamp;
            cmd.Parameters["$ip"].Value = (object?)row.Ip ?? DBNull.Value;
            cmd.Parameters["$method"].Value = (object?)row.Method ?? DBNull.Value;
            cmd.Parameters["$route"].Value = (object?)row.Route ?? DBNull.Value;
            cmd.Parameters["$query"].Value = (object?)row.Query ?? DBNull.Value;
            cmd.Parameters["$status"].Value = row.StatusCode;
            cmd.Parameters["$dur"].Value = row.DurationMs;
            cmd.Parameters["$pid"].Value = (object?)row.ProfileId ?? DBNull.Value;
            cmd.Parameters["$pname"].Value = (object?)row.ProfileName ?? DBNull.Value;
            cmd.Parameters["$prank"].Value = (object?)row.ProfileRank ?? DBNull.Value;
            cmd.Parameters["$perm"].Value = row.PermRequired;
            cmd.Parameters["$pkey"].Value = (object?)row.PermKey ?? DBNull.Value;
            cmd.Parameters["$matched"].Value = row.MatchedRoute ? 1 : 0;
            cmd.Parameters["$bh"].Value = (object?)row.BodyHash ?? DBNull.Value;
            cmd.Parameters["$blen"].Value = row.BodyLength;
            cmd.Parameters["$ua"].Value = (object?)row.UserAgent ?? DBNull.Value;
            cmd.Parameters["$deny"].Value = (object?)row.DenyReason ?? DBNull.Value;
            cmd.Parameters["$origin"].Value = (object?)row.RequestOrigin ?? DBNull.Value;
            cmd.Parameters["$page"].Value = (object?)row.ClientPage ?? DBNull.Value;
            cmd.Parameters["$btext"].Value = (object?)row.BodyText ?? DBNull.Value;
            cmd.Parameters["$btrunc"].Value = row.BodyTruncated ? 1 : 0;
            cmd.Parameters["$hdrs"].Value = (object?)row.HeadersJson ?? DBNull.Value;
        }

        /// <summary>Most of a body kept for a request that matched no route and carried no profile.</summary>
        internal const int UnmatchedBodyKeepChars = 4096;

        /// <summary>
        /// What is removed from an audit row before it is written: settings payloads, the values of
        /// query parameters that carry credentials (the website sends its session token as
        /// <c>?authorization=</c> on socket upgrades, and anyone with traffic.read could read it back),
        /// and all but the start of an anonymous body sent to a path that does not exist.
        /// </summary>
        internal static void PrepareForStorage(RequestRow row)
        {
            KliveAPI.KliveAPI.RedactSensitiveSettingsRequestAudit(row);
            row.Query = RedactSensitiveQuery(row.Query);
            if (!row.MatchedRoute && string.IsNullOrEmpty(row.ProfileId) && row.BodyText != null && row.BodyText.Length > UnmatchedBodyKeepChars)
            {
                int keep = UnmatchedBodyKeepChars;
                if (char.IsHighSurrogate(row.BodyText[keep - 1])) keep--;
                row.BodyText = row.BodyText.Substring(0, keep);
                row.BodyTruncated = true;
            }
        }

        private static readonly string[] SensitiveQueryNameParts =
            { "auth", "token", "password", "passwd", "secret", "apikey", "session", "credential", "signature" };
        private static readonly HashSet<string> SensitiveQueryNames = new(StringComparer.Ordinal) { "key", "pwd", "pass", "sig", "code" };

        internal static bool IsSensitiveQueryName(string name)
        {
            var sb = new System.Text.StringBuilder(name.Length);
            foreach (char c in name)
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            string normalized = sb.ToString();
            if (normalized.Length == 0) return false;
            return SensitiveQueryNames.Contains(normalized) || SensitiveQueryNameParts.Any(normalized.Contains);
        }

        /// <summary>
        /// The query string with the value of every credential-like parameter replaced by
        /// <c>[REDACTED:length]</c>. Names, order and every other value are kept; running it twice changes nothing.
        /// </summary>
        internal static string? RedactSensitiveQuery(string? query)
        {
            if (string.IsNullOrEmpty(query) || query.IndexOf('=') < 0) return query;
            bool leading = query[0] == '?';
            string[] parts = (leading ? query.Substring(1) : query).Split('&');
            bool changed = false;
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                int eq = part.IndexOf('=');
                if (eq <= 0 || eq == part.Length - 1) continue;
                if (part.AsSpan(eq + 1).StartsWith("[REDACTED", StringComparison.Ordinal)) continue;
                string name = Uri.UnescapeDataString(part.Substring(0, eq).Replace('+', ' '));
                if (!IsSensitiveQueryName(name)) continue;
                parts[i] = part.Substring(0, eq + 1) + "[REDACTED:" + (part.Length - eq - 1) + "]";
                changed = true;
            }
            if (!changed) return query;
            return (leading ? "?" : "") + string.Join("&", parts);
        }

        // ---------- Insert helpers ----------

        public Task InsertRequestAsync(RequestRow row) => WithLockAsync(async conn =>
        {
            PrepareForStorage(row);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = RequestInsertSql;
            cmd.Parameters.AddWithValue("$ts", row.UtcTimestamp);
            cmd.Parameters.AddWithValue("$ip", (object?)row.Ip ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$method", (object?)row.Method ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$route", (object?)row.Route ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$query", (object?)row.Query ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", row.StatusCode);
            cmd.Parameters.AddWithValue("$dur", row.DurationMs);
            cmd.Parameters.AddWithValue("$pid", (object?)row.ProfileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pname", (object?)row.ProfileName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$prank", (object?)row.ProfileRank ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$perm", row.PermRequired);
            cmd.Parameters.AddWithValue("$pkey", (object?)row.PermKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$matched", row.MatchedRoute ? 1 : 0);
            cmd.Parameters.AddWithValue("$bh", (object?)row.BodyHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$blen", row.BodyLength);
            cmd.Parameters.AddWithValue("$ua", (object?)row.UserAgent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$deny", (object?)row.DenyReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$origin", (object?)row.RequestOrigin ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$page", (object?)row.ClientPage ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$btext", (object?)row.BodyText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$btrunc", row.BodyTruncated ? 1 : 0);
            cmd.Parameters.AddWithValue("$hdrs", (object?)row.HeadersJson ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        public Task<Dictionary<string, object?>?> GetRequestByIdAsync(long id) => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM requests WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            using var rdr = await cmd.ExecuteReaderAsync();
            if (!await rdr.ReadAsync()) return null;
            var row = new Dictionary<string, object?>(rdr.FieldCount);
            for (int i = 0; i < rdr.FieldCount; i++)
            {
                var v = rdr.GetValue(i);
                row[rdr.GetName(i)] = v is DBNull ? null : v;
            }
            return row;
        });

        public Task InsertAuthEventAsync(AuthEventRow row) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO auth_events
                (utc_ts, ip, type, profile_id, profile_name, route, user_agent, detail)
                VALUES ($ts,$ip,$type,$pid,$pname,$route,$ua,$detail)";
            cmd.Parameters.AddWithValue("$ts", row.UtcTimestamp);
            cmd.Parameters.AddWithValue("$ip", (object?)row.Ip ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$type", row.Type);
            cmd.Parameters.AddWithValue("$pid", (object?)row.ProfileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pname", (object?)row.ProfileName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$route", (object?)row.Route ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ua", (object?)row.UserAgent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$detail", (object?)row.Detail ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        public Task InsertProfileActionAsync(ProfileActionRow row) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO profile_actions
                (utc_ts, profile_id, profile_name, ip, category, action, detail_json)
                VALUES ($ts,$pid,$pname,$ip,$cat,$act,$detail)";
            cmd.Parameters.AddWithValue("$ts", row.UtcTimestamp);
            cmd.Parameters.AddWithValue("$pid", (object?)row.ProfileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pname", (object?)row.ProfileName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ip", (object?)row.Ip ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cat", row.Category);
            cmd.Parameters.AddWithValue("$act", row.Action);
            cmd.Parameters.AddWithValue("$detail", (object?)row.DetailJson ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        public Task InsertIpEventAsync(IpEventRow row) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO ip_events
                (utc_ts, ip, kind, actor_profile_id, actor_profile_name, detail)
                VALUES ($ts,$ip,$kind,$apid,$apname,$detail)";
            cmd.Parameters.AddWithValue("$ts", row.UtcTimestamp);
            cmd.Parameters.AddWithValue("$ip", (object?)row.Ip ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$kind", row.Kind);
            cmd.Parameters.AddWithValue("$apid", (object?)row.ActorProfileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$apname", (object?)row.ActorProfileName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$detail", (object?)row.Detail ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        /// <summary>Many events in one transaction and one turn of the connection lock (a region rule touches thousands of IPs).</summary>
        public Task InsertIpEventsAsync(IReadOnlyCollection<IpEventRow> rows) => WithLockAsync(async conn =>
        {
            if (rows == null || rows.Count == 0) return;
            using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"INSERT INTO ip_events
                (utc_ts, ip, kind, actor_profile_id, actor_profile_name, detail)
                VALUES ($ts,$ip,$kind,$apid,$apname,$detail)";
            var ts = cmd.Parameters.Add("$ts", SqliteType.Integer);
            var ip = cmd.Parameters.Add("$ip", SqliteType.Text);
            var kind = cmd.Parameters.Add("$kind", SqliteType.Text);
            var apid = cmd.Parameters.Add("$apid", SqliteType.Text);
            var apname = cmd.Parameters.Add("$apname", SqliteType.Text);
            var detail = cmd.Parameters.Add("$detail", SqliteType.Text);
            foreach (var row in rows)
            {
                ts.Value = row.UtcTimestamp;
                ip.Value = (object?)row.Ip ?? DBNull.Value;
                kind.Value = row.Kind;
                apid.Value = (object?)row.ActorProfileId ?? DBNull.Value;
                apname.Value = (object?)row.ActorProfileName ?? DBNull.Value;
                detail.Value = (object?)row.Detail ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        });

        // ---------- IP record upsert ----------
        public Task UpsertIpRecordAsync(IpRecord rec) => UpsertIpRecordsAsync(new[] { rec });

        // Geo/intel columns COALESCE so a flush racing an enrichment never erases it;
        // classification columns overwrite because "no class" is a real state.
        private static readonly (string Column, string Param, SqliteType Type, bool Coalesce, Func<IpRecord, object?> Get)[] IpRecordColumns =
        {
            ("ip", "$ip", SqliteType.Text, false, r => r.Ip),
            ("first_seen", "$fs", SqliteType.Integer, false, r => r.FirstSeen),
            ("last_seen", "$ls", SqliteType.Integer, false, r => r.LastSeen),
            ("total_requests", "$tot", SqliteType.Integer, false, r => r.TotalRequests),
            ("successful_requests", "$succ", SqliteType.Integer, false, r => r.SuccessfulRequests),
            ("unauth_attempts", "$ua", SqliteType.Integer, false, r => r.UnauthAttempts),
            ("deny_count", "$dc", SqliteType.Integer, false, r => r.DenyCount),
            ("threat_score", "$ts", SqliteType.Real, false, r => r.ThreatScore),
            ("status", "$st", SqliteType.Text, false, r => r.Status),
            ("country", "$co", SqliteType.Text, true, r => r.Country),
            ("asn", "$asn", SqliteType.Text, true, r => r.Asn),
            ("city", "$city", SqliteType.Text, true, r => r.City),
            ("region", "$region", SqliteType.Text, true, r => r.Region),
            ("isp", "$isp", SqliteType.Text, true, r => r.Isp),
            ("org", "$org", SqliteType.Text, true, r => r.Org),
            ("latitude", "$lat", SqliteType.Real, true, r => r.Latitude),
            ("longitude", "$lon", SqliteType.Real, true, r => r.Longitude),
            ("notes", "$nt", SqliteType.Text, false, r => r.Notes),
            ("associated_profile_id", "$apid", SqliteType.Text, true, r => r.AssociatedProfileId),
            ("associated_profile_name", "$apname", SqliteType.Text, true, r => r.AssociatedProfileName),
            ("associated_profile_rank", "$aprank", SqliteType.Integer, true, r => r.AssociatedProfileRank),
            ("associated_profile_last_seen_utc", "$aplast", SqliteType.Integer, true, r => r.AssociatedProfileLastSeenUtc),
            ("first_alerted_utc", "$fa", SqliteType.Integer, true, r => r.FirstAlertedUtc),
            ("last_alerted_utc", "$la", SqliteType.Integer, false, r => r.LastAlertedUtc),
            ("escalation_level", "$el", SqliteType.Integer, false, r => r.EscalationLevel),
            ("last_block_reason", "$lbr", SqliteType.Text, false, r => r.LastBlockReason),
            ("last_scanned_utc", "$lsc", SqliteType.Integer, true, r => r.LastScannedUtc),
            ("classification", "$cls", SqliteType.Text, false, r => r.Classification),
            ("class_confidence", "$clsc", SqliteType.Real, false, r => r.ClassConfidence),
            ("class_tags", "$clst", SqliteType.Text, false, r => r.ClassTags),
            ("class_updated_utc", "$clsu", SqliteType.Integer, false, r => r.ClassUpdatedUtc),
            ("is_hosting", "$host", SqliteType.Integer, true, r => r.IsHosting.HasValue ? (r.IsHosting.Value ? 1 : 0) : null),
            ("is_proxy", "$prox", SqliteType.Integer, true, r => r.IsProxy.HasValue ? (r.IsProxy.Value ? 1 : 0) : null),
            ("is_mobile", "$mob", SqliteType.Integer, true, r => r.IsMobile.HasValue ? (r.IsMobile.Value ? 1 : 0) : null),
            ("reverse_dns", "$rdns", SqliteType.Text, true, r => r.ReverseDns),
            ("timezone", "$tz", SqliteType.Text, true, r => r.Timezone),
            ("as_name", "$asname", SqliteType.Text, true, r => r.AsName),
        };

        private static readonly string IpRecordUpsertSql = BuildIpRecordUpsertSql();

        private static string BuildIpRecordUpsertSql()
        {
            string cols = string.Join(", ", IpRecordColumns.Select(c => c.Column));
            string vals = string.Join(",", IpRecordColumns.Select(c => c.Param));
            string sets = string.Join(",\n                    ", IpRecordColumns
                .Where(c => c.Column != "ip" && c.Column != "first_seen")
                .Select(c => c.Coalesce
                    ? $"{c.Column}=COALESCE(excluded.{c.Column}, ip_records.{c.Column})"
                    : $"{c.Column}=excluded.{c.Column}"));
            return "INSERT INTO ip_records (" + cols + ")\n                VALUES (" + vals + ")\n                ON CONFLICT(ip) DO UPDATE SET\n                    " + sets;
        }

        /// <summary>
        /// Upserts many IP records inside a single transaction, reusing one prepared
        /// command. This is dramatically faster than one transaction per record — each of
        /// those is its own WAL fsync, so persisting a large IP cache one row at a time took
        /// many minutes and starved every other writer of the shared connection lock
        /// (notably login auditing on startup).
        /// </summary>
        public Task UpsertIpRecordsAsync(IReadOnlyCollection<IpRecord> records) => WithLockAsync(async conn =>
        {
            if (records == null || records.Count == 0) return;

            using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = IpRecordUpsertSql;
            var parameters = IpRecordColumns.Select(c => cmd.Parameters.Add(c.Param, c.Type)).ToArray();

            foreach (var rec in records)
            {
                if (rec == null || string.IsNullOrEmpty(rec.Ip)) continue;
                lock (rec)
                {
                    for (int i = 0; i < IpRecordColumns.Length; i++)
                    {
                        parameters[i].Value = IpRecordColumns[i].Get(rec) ?? DBNull.Value;
                    }
                }
                await cmd.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        });

        // ---------- Fingerprints ----------

        public sealed class FingerprintRow
        {
            public string Ip = "";
            public long UpdatedUtc;
            public string? Class;
            public double Confidence;
            public string Json = "";
        }

        public Task UpsertFingerprintsAsync(IReadOnlyCollection<FingerprintRow> rows) => WithLockAsync(async conn =>
        {
            if (rows == null || rows.Count == 0) return;
            using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"INSERT INTO ip_fingerprints (ip, updated_utc, class, confidence, json)
                VALUES ($ip,$u,$c,$conf,$j)
                ON CONFLICT(ip) DO UPDATE SET updated_utc=excluded.updated_utc, class=excluded.class, confidence=excluded.confidence, json=excluded.json";
            var pIp = cmd.Parameters.Add("$ip", SqliteType.Text);
            var pU = cmd.Parameters.Add("$u", SqliteType.Integer);
            var pC = cmd.Parameters.Add("$c", SqliteType.Text);
            var pConf = cmd.Parameters.Add("$conf", SqliteType.Real);
            var pJ = cmd.Parameters.Add("$j", SqliteType.Text);
            foreach (var row in rows)
            {
                pIp.Value = row.Ip;
                pU.Value = row.UpdatedUtc;
                pC.Value = (object?)row.Class ?? DBNull.Value;
                pConf.Value = row.Confidence;
                pJ.Value = row.Json;
                await cmd.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        });

        public Task<List<FingerprintRow>> LoadFingerprintsAsync() => WithBackgroundReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ip, updated_utc, class, confidence, json FROM ip_fingerprints";
            var list = new List<FingerprintRow>();
            using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                list.Add(new FingerprintRow
                {
                    Ip = rdr.GetString(0),
                    UpdatedUtc = rdr.IsDBNull(1) ? 0 : rdr.GetInt64(1),
                    Class = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                    Confidence = rdr.IsDBNull(3) ? 0 : rdr.GetDouble(3),
                    Json = rdr.IsDBNull(4) ? "{}" : rdr.GetString(4)
                });
            }
            return list;
        });

        public sealed class AuditRowForBackfill
        {
            public long Id;
            public long UtcTs;
            public string Ip = "";
            public string? Method;
            public string? Route;
            public string? Query;
            public int Status;
            public string? UserAgent;
            public string? Origin;
            public string? ProfileId;
            public int? ProfileRank;
            public bool Matched;
            public string? DenyReason;
            public string? HeadersJson;
        }

        /// <summary>Max audit-row id, for sizing the fingerprint backfill window.</summary>
        public Task<long> MaxRequestIdAsync() => ScalarLongAsync("SELECT COALESCE(MAX(id),0) FROM requests", new());

        /// <summary>One chunk of audit rows in id order (fingerprint backfill). Each chunk is its own read.</summary>
        public Task<List<AuditRowForBackfill>> ReadRequestChunkAsync(long afterId, int limit) => WithBackgroundReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT id, utc_ts, ip, method, route, query, status_code, user_agent, request_origin, profile_id, profile_rank, matched_route, deny_reason, headers_json
                FROM requests WHERE id > $after AND ip IS NOT NULL AND ip <> '' ORDER BY id LIMIT $lim";
            cmd.Parameters.AddWithValue("$after", afterId);
            cmd.Parameters.AddWithValue("$lim", limit);
            var list = new List<AuditRowForBackfill>(limit);
            using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                list.Add(new AuditRowForBackfill
                {
                    Id = rdr.GetInt64(0),
                    UtcTs = rdr.IsDBNull(1) ? 0 : rdr.GetInt64(1),
                    Ip = rdr.GetString(2),
                    Method = rdr.IsDBNull(3) ? null : rdr.GetString(3),
                    Route = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                    Query = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                    Status = rdr.IsDBNull(6) ? 0 : rdr.GetInt32(6),
                    UserAgent = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                    Origin = rdr.IsDBNull(8) ? null : rdr.GetString(8),
                    ProfileId = rdr.IsDBNull(9) ? null : rdr.GetString(9),
                    ProfileRank = rdr.IsDBNull(10) ? null : rdr.GetInt32(10),
                    Matched = !rdr.IsDBNull(11) && rdr.GetInt64(11) != 0,
                    DenyReason = rdr.IsDBNull(12) ? null : rdr.GetString(12),
                    HeadersJson = rdr.IsDBNull(13) ? null : rdr.GetString(13)
                });
            }
            return list;
        });

        // ---------- Profile links ----------
        // Which profile last used each IP lives on the IP record, written as requests arrive. After
        // a start the tracker reads the audit rows it has not yet linked: the tail a crash left
        // unflushed. That used to be one query over the whole log, grouped by IP, awaited during
        // start-up: SQLite walked an IP index and fetched every row of the table through it, in IP
        // order, to test profile_id. On 10 Nov 2026 the service's routes were still missing 82 and
        // 92 minutes after two starts. The rows are now read in the order they are stored, from a
        // watermark, so each start reads only the rows added since the one before.

        /// <summary>od_settings key: the highest audit-row id whose profile has been linked to its IP.</summary>
        internal const string ProfileLinkWatermarkKey = "profile_links_through_id";

        /// <summary>
        /// NOT INDEXED pins this to a walk of the table by id, the order the rows are stored in,
        /// whatever indexes exist: a page is read once, and neighbouring rows share it.
        /// </summary>
        internal const string ProfileLinkRowsSql = @"SELECT id, ip, profile_id, profile_name, profile_rank, utc_ts
                FROM requests NOT INDEXED
                WHERE id > $after AND id <= $through
                    AND profile_id IS NOT NULL AND profile_id <> '' AND ip IS NOT NULL AND ip <> ''
                ORDER BY id";

        public sealed record ProfileLinkRow(long Id, string Ip, string ProfileId, string? ProfileName, int? ProfileRank, long UtcTs);

        /// <summary>Audit rows that carry a profile, ids in (afterId, throughId], in id order. One bounded read.</summary>
        public Task<List<ProfileLinkRow>> ReadProfileLinkRowsAsync(long afterId, long throughId) => WithBackgroundReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = ProfileLinkRowsSql;
            cmd.Parameters.AddWithValue("$after", afterId);
            cmd.Parameters.AddWithValue("$through", throughId);
            var list = new List<ProfileLinkRow>();
            using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                list.Add(new ProfileLinkRow(
                    rdr.GetInt64(0),
                    rdr.GetString(1),
                    rdr.GetString(2),
                    rdr.IsDBNull(3) ? null : rdr.GetString(3),
                    rdr.IsDBNull(4) ? null : rdr.GetInt32(4),
                    rdr.IsDBNull(5) ? 0 : rdr.GetInt64(5)));
            }
            return list;
        });

        // ---------- Intel cache ----------

        public Task UpsertIntelAsync(string ip, string provider, long fetchedUtc, string? json) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO ip_intel (ip, provider, fetched_utc, json) VALUES ($ip,$p,$f,$j)
                ON CONFLICT(ip, provider) DO UPDATE SET fetched_utc=excluded.fetched_utc, json=excluded.json";
            cmd.Parameters.AddWithValue("$ip", ip);
            cmd.Parameters.AddWithValue("$p", provider);
            cmd.Parameters.AddWithValue("$f", fetchedUtc);
            cmd.Parameters.AddWithValue("$j", (object?)json ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        public Task<List<(string Ip, string Provider, long FetchedUtc, string? Json)>> LoadIntelAsync(long minFetchedUtc) => WithBackgroundReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ip, provider, fetched_utc, json FROM ip_intel WHERE fetched_utc >= $min";
            cmd.Parameters.AddWithValue("$min", minFetchedUtc);
            var list = new List<(string, string, long, string?)>();
            using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                list.Add((rdr.GetString(0), rdr.GetString(1), rdr.GetInt64(2), rdr.IsDBNull(3) ? null : rdr.GetString(3)));
            }
            return list;
        });

        // ---------- Beacon devices ----------

        /// <summary>
        /// Counts a beacon and keeps the latest one. Two beacons of a device can be written in the other
        /// order than they arrived: the earlier one is counted, but never moves the row back.
        /// </summary>
        public Task UpsertDeviceAsync(string deviceId, string ip, long seenUtc, string? beaconJson) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO fp_devices (device_id, ip, first_seen, last_seen, beacons, beacon_json) VALUES ($d,$ip,$t,$t,1,$j)
                ON CONFLICT(device_id, ip) DO UPDATE SET last_seen=MAX(fp_devices.last_seen, excluded.last_seen), beacons=fp_devices.beacons+1,
                    beacon_json=CASE WHEN excluded.last_seen >= fp_devices.last_seen THEN excluded.beacon_json ELSE fp_devices.beacon_json END";
            cmd.Parameters.AddWithValue("$d", deviceId);
            cmd.Parameters.AddWithValue("$ip", ip);
            cmd.Parameters.AddWithValue("$t", seenUtc);
            cmd.Parameters.AddWithValue("$j", (object?)beaconJson ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        public Task<List<Dictionary<string, object?>>> DevicesForIpAsync(string ip)
            => QueryAsync("SELECT device_id, ip, first_seen, last_seen, beacons, beacon_json FROM fp_devices WHERE ip=$ip ORDER BY last_seen DESC LIMIT 50", new() { ["$ip"] = ip });

        public Task<List<Dictionary<string, object?>>> IpsForDevicesAsync(IEnumerable<string> deviceIds)
        {
            var ids = deviceIds.Take(20).ToList();
            if (ids.Count == 0) return Task.FromResult(new List<Dictionary<string, object?>>());
            var parameters = new Dictionary<string, object?>();
            var names = new List<string>();
            for (int i = 0; i < ids.Count; i++) { names.Add("$d" + i); parameters["$d" + i] = ids[i]; }
            return QueryAsync($"SELECT device_id, ip, first_seen, last_seen, beacons FROM fp_devices WHERE device_id IN ({string.Join(",", names)}) ORDER BY last_seen DESC LIMIT 200", parameters);
        }

        // ---------- Settings ----------

        public Task<Dictionary<string, string>> LoadSettingsAsync() => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM od_settings";
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                if (!rdr.IsDBNull(1)) map[rdr.GetString(0)] = rdr.GetString(1);
            }
            return map;
        });

        /// <summary>One od_settings value, or null when the key has never been written.</summary>
        public Task<string?> GetSettingAsync(string key) => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM od_settings WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return await cmd.ExecuteScalarAsync() as string;
        });

        public Task SetSettingAsync(string key, string? value) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO od_settings (key, value) VALUES ($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", (object?)value ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        /// <summary>What one read cost: waiting for a read slot, opening a connection, reading; the rows and the database pages read.</summary>
        public sealed record ReadCost(long SlotWaitMs, long OpenMs, long ReadMs, long Rows, int PagesRead)
        {
            /// <summary>Readers that shared the table, and how long the slowest took; 1 reader is the whole read.</summary>
            public int Readers { get; init; } = 1;
            public long SlowestReaderMs { get; init; }

            public override string ToString() =>
                $"{Rows:N0} rows, {PagesRead:N0} pages read in {ReadMs:N0} ms; {SlotWaitMs:N0} ms waiting for a read slot, {OpenMs:N0} ms opening"
                + (Readers > 1 ? $"; {Readers} readers side by side, the slowest {SlowestReaderMs:N0} ms" : "");
        }

        /// <summary>
        /// Whether start-up reads a large ip_records table in several ranges at once (setting
        /// OmniDefence_ParallelRecordLoad). Off: one statement on one connection, as before.
        /// </summary>
        internal bool ParallelRecordLoad { get; set; } = true;
        /// <summary>The spread of row ids from which it is worth sharing the table between readers.</summary>
        internal int ParallelRecordLoadFrom { get; set; } = 1000;
        private const int RecordReaders = 8;

        private sealed record RecordRange(List<IpRecord> Records, int Pages, long ReadMs);

        /// <summary>
        /// The table read by several readers, each its own part of the row ids, joined in the order one
        /// read gives. One reader has one page on order at a time, and on a busy disk each waited its turn
        /// behind other programs: 458 pages took 399 s on 25 Dec 2026, with every /omnidefence route shut.
        /// Outside the read slots, because only start-up does this, before the routes open.
        ///
        /// Complete or failed, never partial: blocking and scoring stand on these records. The parts need
        /// no common view of the table: an update keeps its row id, so no row moves between them, and the
        /// first and last have no outer end. Null: too small to share.
        /// </summary>
        private async Task<(List<IpRecord> Records, ReadCost Cost)?> LoadIpRecordsSideBySideAsync()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long lowest, highest;
            using (var conn = new SqliteConnection(readConnectionString))
            {
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                // Two selects: MIN and MAX in one would walk the table.
                cmd.CommandText = "SELECT (SELECT MIN(rowid) FROM ip_records), (SELECT MAX(rowid) FROM ip_records)";
                using var rdr = await cmd.ExecuteReaderAsync();
                if (!await rdr.ReadAsync() || rdr.IsDBNull(0) || rdr.IsDBNull(1)) return null;
                lowest = rdr.GetInt64(0);
                highest = rdr.GetInt64(1);
            }
            long spread = highest - lowest;
            if (spread < Math.Max(RecordReaders, ParallelRecordLoadFrom)) return null;
            long opened = clock.ElapsedMilliseconds;

            using var stop = new CancellationTokenSource();
            Exception? failure = null;
            long StartOf(int part) => lowest + spread / RecordReaders * part;
            var readers = new Task<RecordRange?>[RecordReaders];
            for (int i = 0; i < RecordReaders; i++)
            {
                int part = i;
                // A thread each: SQLite blocks its thread while it reads, and eight pool threads held
                // for minutes would hold up everything else that is starting.
                readers[i] = Task.Factory.StartNew<RecordRange?>(() =>
                {
                    try
                    {
                        return ReadIpRecordRange(part == 0 ? null : StartOf(part), part == RecordReaders - 1 ? null : StartOf(part + 1), stop.Token);
                    }
                    catch (Exception ex)
                    {
                        // The first failure is the one reported; the others only stopped because of it.
                        Interlocked.CompareExchange(ref failure, ex, null);
                        stop.Cancel();
                        return null;
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            RecordRange?[] parts = await Task.WhenAll(readers);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

            var list = new List<IpRecord>(parts.Sum(part => part!.Records.Count));
            foreach (var part in parts) list.AddRange(part!.Records);
            return (list, new ReadCost(0, opened, clock.ElapsedMilliseconds - opened, list.Count, parts.Sum(part => part!.Pages))
            {
                Readers = RecordReaders,
                SlowestReaderMs = parts.Max(part => part!.ReadMs)
            });
        }

        internal const string IpRecordRangeSql = "SELECT * FROM ip_records WHERE rowid >= $from AND rowid < $to ORDER BY rowid";

        /// <summary>The records with a row id from <paramref name="from"/> up to but not including <paramref name="to"/>; null is no end.</summary>
        private RecordRange ReadIpRecordRange(long? from, long? to, CancellationToken cancellationToken)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var conn = new SqliteConnection(readConnectionString);
            conn.Open();
            SQLitePCL.raw.sqlite3_db_status(conn.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_MISS, out _, out _, 1);
            var list = new List<IpRecord>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = IpRecordRangeSql;
                if (to == null) cmd.CommandText = cmd.CommandText.Replace(" AND rowid < $to", "");
                else cmd.Parameters.AddWithValue("$to", to.Value);
                cmd.Parameters.AddWithValue("$from", from ?? long.MinValue);
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    list.Add(ReadIpRecord(rdr));
                }
            }
            SQLitePCL.raw.sqlite3_db_status(conn.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_MISS, out int pages, out _, 0);
            return new RecordRange(list, pages, clock.ElapsedMilliseconds);
        }

        /// <summary>
        /// Every IP record, with what the read cost. Start-up's "IP records" step took 53 s on
        /// 11 Nov 2026 and 182 s on 13 Nov for about 6,000 small rows, which no amount of row work
        /// explains; the split (slot, open, pages read) is what pins it on the next start.
        /// </summary>
        public async Task<(List<IpRecord> Records, ReadCost Cost)> LoadAllIpRecordsMeasuredAsync()
        {
            if (ParallelRecordLoad && await LoadIpRecordsSideBySideAsync() is { } shared) return shared;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            await readGate.WaitAsync();
            long waited = clock.ElapsedMilliseconds;
            try
            {
                using var conn = new SqliteConnection(readConnectionString);
                await conn.OpenAsync();
                long opened = clock.ElapsedMilliseconds;
                // Page-cache misses on this connection = pages that had to come from the file.
                SQLitePCL.raw.sqlite3_db_status(conn.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_MISS, out _, out _, 1);
                var list = new List<IpRecord>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT * FROM ip_records";
                    using var rdr = await cmd.ExecuteReaderAsync();
                    while (await rdr.ReadAsync()) list.Add(ReadIpRecord(rdr));
                }
                SQLitePCL.raw.sqlite3_db_status(conn.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_MISS, out int pages, out _, 0);
                return (list, new ReadCost(waited, opened - waited, clock.ElapsedMilliseconds - opened, list.Count, pages));
            }
            finally
            {
                readGate.Release();
            }
        }

        // ---------- Generic filtered selects ----------
        public Task<List<Dictionary<string, object?>>> QueryAsync(string sql, Dictionary<string, object?> parameters)
            => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var kv in parameters)
            {
                cmd.Parameters.AddWithValue(kv.Key, kv.Value ?? DBNull.Value);
            }
            var list = new List<Dictionary<string, object?>>();
            using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                var row = new Dictionary<string, object?>(rdr.FieldCount);
                for (int i = 0; i < rdr.FieldCount; i++)
                {
                    var v = rdr.GetValue(i);
                    row[rdr.GetName(i)] = v is DBNull ? null : v;
                }
                list.Add(row);
            }
            return list;
        });

        public Task<List<Dictionary<string, object?>>> QueryBoundedAsync(string sql,
            Dictionary<string, object?> parameters, CancellationToken cancellationToken)
            => WithBoundedReadAsync((conn, ct) => QueryOnConnectionAsync(conn, sql, parameters, ct),
                cancellationToken);

        /// <summary>
        /// Runs <paramref name="sql"/> on a bounded read slot and hands the open reader to
        /// <paramref name="consume"/>, so a large result is written out row by row instead of held.
        /// Throws <see cref="TimeoutException"/> before calling it when no read slot frees in time.
        /// </summary>
        public Task StreamBoundedAsync(string sql, Dictionary<string, object?> parameters,
            Func<SqliteDataReader, CancellationToken, Task> consume, CancellationToken cancellationToken)
            => WithBoundedReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                foreach (var kv in parameters) cmd.Parameters.AddWithValue(kv.Key, kv.Value ?? DBNull.Value);
                using var reader = await cmd.ExecuteReaderAsync(ct);
                await consume(reader, ct);
                return true;
            }, cancellationToken);

        /// <summary>
        /// All IP detail reads share one bounded pool slot and one SQLite connection. For public IPv6 they
        /// cover the whole /64 its record stands for: the logs hold each caller's full address.
        /// </summary>
        public Task<(IpRecord? Record, List<Dictionary<string, object?>> RecentRequests,
            List<Dictionary<string, object?>> Events, List<Dictionary<string, object?>> Auth)>
            GetIpDetailBoundedAsync(string ip, string requestSelectSql, CancellationToken cancellationToken)
            => WithBoundedReadAsync(async (conn, ct) =>
            {
                IpRecord? record = null;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT * FROM ip_records WHERE ip=$ip";
                    cmd.CommandTimeout = 10;
                    cmd.Parameters.AddWithValue("$ip", IpThreatTracker.NetworkKey(ip));
                    using var reader = await cmd.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct)) record = ReadIpRecord(reader);
                }
                var parameters = new Dictionary<string, object?>();
                string where = IpThreatTracker.NetworkFilterSql(ip, parameters) ?? "ip=$ip";
                if (parameters.Count == 0) parameters["$ip"] = ip;
                var recentRequests = await QueryOnConnectionAsync(conn,
                    requestSelectSql + $" WHERE {where} ORDER BY utc_ts DESC LIMIT 200", parameters, ct);
                var events = await QueryOnConnectionAsync(conn,
                    $"SELECT * FROM ip_events WHERE {where} ORDER BY utc_ts DESC LIMIT 200", parameters, ct);
                var auth = await QueryOnConnectionAsync(conn,
                    $"SELECT * FROM auth_events WHERE {where} ORDER BY utc_ts DESC LIMIT 200", parameters, ct);
                return (record, recentRequests, events, auth);
            }, cancellationToken);

        private static async Task<List<Dictionary<string, object?>>> QueryOnConnectionAsync(
            SqliteConnection conn, string sql, Dictionary<string, object?> parameters,
            CancellationToken cancellationToken)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 10;
            foreach (var kv in parameters) cmd.Parameters.AddWithValue(kv.Key, kv.Value ?? DBNull.Value);
            var list = new List<Dictionary<string, object?>>();
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new Dictionary<string, object?>(reader.FieldCount);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    object value = reader.GetValue(i);
                    row[reader.GetName(i)] = value is DBNull ? null : value;
                }
                list.Add(row);
            }
            return list;
        }

        public Task<long> ScalarLongAsync(string sql, Dictionary<string, object?> parameters)
            => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var kv in parameters)
            {
                cmd.Parameters.AddWithValue(kv.Key, kv.Value ?? DBNull.Value);
            }
            var res = await cmd.ExecuteScalarAsync();
            if (res == null || res is DBNull) return 0;
            return Convert.ToInt64(res);
        });

        // ---------- Honeypot routes ----------
        public Task<List<HoneypotRouteRow>> ListHoneypotRoutesAsync() => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT route, created_utc, response_kind, note FROM honeypot_routes";
            using var rdr = await cmd.ExecuteReaderAsync();
            var list = new List<HoneypotRouteRow>();
            while (await rdr.ReadAsync())
            {
                list.Add(new HoneypotRouteRow
                {
                    Route = rdr.GetString(0),
                    CreatedUtc = rdr.IsDBNull(1) ? 0 : rdr.GetInt64(1),
                    ResponseKind = rdr.IsDBNull(2) ? "" : rdr.GetString(2),
                    Note = rdr.IsDBNull(3) ? null : rdr.GetString(3)
                });
            }
            return list;
        });

        public Task UpsertHoneypotRouteAsync(HoneypotRouteRow row) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO honeypot_routes (route, created_utc, response_kind, note)
                VALUES ($r,$c,$k,$n)
                ON CONFLICT(route) DO UPDATE SET response_kind=excluded.response_kind, note=excluded.note";
            cmd.Parameters.AddWithValue("$r", row.Route);
            cmd.Parameters.AddWithValue("$c", row.CreatedUtc);
            cmd.Parameters.AddWithValue("$k", row.ResponseKind);
            cmd.Parameters.AddWithValue("$n", (object?)row.Note ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        });

        public Task DeleteHoneypotRouteAsync(string route) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM honeypot_routes WHERE route=$r";
            cmd.Parameters.AddWithValue("$r", route);
            await cmd.ExecuteNonQueryAsync();
        });

        // ---------- Blocked regions ----------
        public Task<List<BlockedRegionRow>> ListBlockedRegionsAsync() => WithReadAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, lat_min, lat_max, lon_min, lon_max, reason, created_utc, created_by FROM blocked_regions ORDER BY id DESC";
            using var rdr = await cmd.ExecuteReaderAsync();
            var list = new List<BlockedRegionRow>();
            while (await rdr.ReadAsync())
            {
                list.Add(new BlockedRegionRow
                {
                    Id = rdr.GetInt64(0),
                    LatMin = rdr.GetDouble(1),
                    LatMax = rdr.GetDouble(2),
                    LonMin = rdr.GetDouble(3),
                    LonMax = rdr.GetDouble(4),
                    Reason = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                    CreatedUtc = rdr.IsDBNull(6) ? 0 : rdr.GetInt64(6),
                    CreatedBy = rdr.IsDBNull(7) ? null : rdr.GetString(7)
                });
            }
            return list;
        });

        public Task<long> InsertBlockedRegionAsync(BlockedRegionRow row) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO blocked_regions (lat_min, lat_max, lon_min, lon_max, reason, created_utc, created_by)
                VALUES ($lmin,$lmax,$omin,$omax,$reason,$ts,$by);
                SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$lmin", row.LatMin);
            cmd.Parameters.AddWithValue("$lmax", row.LatMax);
            cmd.Parameters.AddWithValue("$omin", row.LonMin);
            cmd.Parameters.AddWithValue("$omax", row.LonMax);
            cmd.Parameters.AddWithValue("$reason", (object?)row.Reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", row.CreatedUtc);
            cmd.Parameters.AddWithValue("$by", (object?)row.CreatedBy ?? DBNull.Value);
            var res = await cmd.ExecuteScalarAsync();
            return res == null || res is DBNull ? 0L : Convert.ToInt64(res);
        });

        public Task DeleteBlockedRegionAsync(long id) => WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM blocked_regions WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
        });

        private static IpRecord ReadIpRecord(SqliteDataReader rdr)
        {
            return new IpRecord
            {
                Ip = rdr["ip"] as string ?? string.Empty,
                FirstSeen = rdr["first_seen"] is long fs ? fs : Convert.ToInt64(rdr["first_seen"] ?? 0L),
                LastSeen = rdr["last_seen"] is long ls ? ls : Convert.ToInt64(rdr["last_seen"] ?? 0L),
                TotalRequests = Convert.ToInt64(rdr["total_requests"] ?? 0L),
                SuccessfulRequests = Convert.ToInt64(rdr["successful_requests"] ?? 0L),
                UnauthAttempts = Convert.ToInt64(rdr["unauth_attempts"] ?? 0L),
                DenyCount = Convert.ToInt64(rdr["deny_count"] ?? 0L),
                ThreatScore = Convert.ToDouble(rdr["threat_score"] ?? 0d),
                Status = rdr["status"] as string ?? "Normal",
                Country = rdr["country"] as string,
                Asn = rdr["asn"] as string,
                City = rdr["city"] as string,
                Region = rdr["region"] as string,
                Isp = rdr["isp"] as string,
                Org = rdr["org"] as string,
                Latitude = rdr["latitude"] is DBNull ? null : Convert.ToDouble(rdr["latitude"]),
                Longitude = rdr["longitude"] is DBNull ? null : Convert.ToDouble(rdr["longitude"]),
                Notes = rdr["notes"] as string,
                AssociatedProfileId = rdr["associated_profile_id"] as string,
                AssociatedProfileName = rdr["associated_profile_name"] as string,
                AssociatedProfileRank = rdr["associated_profile_rank"] is DBNull ? null : Convert.ToInt32(rdr["associated_profile_rank"]),
                AssociatedProfileLastSeenUtc = rdr["associated_profile_last_seen_utc"] is DBNull ? null : Convert.ToInt64(rdr["associated_profile_last_seen_utc"]),
                FirstAlertedUtc = rdr["first_alerted_utc"] is DBNull ? null : Convert.ToInt64(rdr["first_alerted_utc"]),
                LastAlertedUtc = rdr["last_alerted_utc"] is DBNull ? null : Convert.ToInt64(rdr["last_alerted_utc"]),
                EscalationLevel = Convert.ToInt32(rdr["escalation_level"] ?? 0),
                LastBlockReason = rdr["last_block_reason"] as string,
                LastScannedUtc = rdr["last_scanned_utc"] is DBNull ? null : Convert.ToInt64(rdr["last_scanned_utc"]),
                Classification = rdr["classification"] as string,
                ClassConfidence = rdr["class_confidence"] is DBNull ? null : Convert.ToDouble(rdr["class_confidence"]),
                ClassTags = rdr["class_tags"] as string,
                ClassUpdatedUtc = rdr["class_updated_utc"] is DBNull ? null : Convert.ToInt64(rdr["class_updated_utc"]),
                IsHosting = rdr["is_hosting"] is DBNull ? null : Convert.ToInt64(rdr["is_hosting"]) != 0,
                IsProxy = rdr["is_proxy"] is DBNull ? null : Convert.ToInt64(rdr["is_proxy"]) != 0,
                IsMobile = rdr["is_mobile"] is DBNull ? null : Convert.ToInt64(rdr["is_mobile"]) != 0,
                ReverseDns = rdr["reverse_dns"] as string,
                Timezone = rdr["timezone"] as string,
                AsName = rdr["as_name"] as string
            };
        }
    }

    /// <summary>
    /// No read slot came free in time: the read never started. A type of its own, so that "not now" is
    /// told apart from a read that timed out. Still a <see cref="TimeoutException"/> to those who catch that.
    /// </summary>
    internal sealed class OmniDefenceReadPoolBusyException : TimeoutException
    {
        public OmniDefenceReadPoolBusyException() : base("OmniDefence read pool is busy.") { }
    }

    public class RequestRow
    {
        public long UtcTimestamp;
        public string? Ip;
        public string? Method;
        public string? Route;
        public string? Query;
        public int StatusCode;
        public double DurationMs;
        public string? ProfileId;
        public string? ProfileName;
        public int? ProfileRank;
        /// <summary>Retired numeric rank requirement; written as 0 since permissions replaced ranks.</summary>
        public int PermRequired;
        /// <summary>The permission key that gated the request (e.g. <c>omnitrader.orders.read</c>).</summary>
        public string? PermKey;
        public bool MatchedRoute;
        public string? BodyHash;
        public long BodyLength;
        public string? UserAgent;
        public string? DenyReason;
        public string? RequestOrigin;
        public string? ClientPage;
        public string? BodyText;
        public bool BodyTruncated;
        public string? HeadersJson;
        /// <summary>Failed commits of this row; a row that fails twice is dropped and counted.</summary>
        internal int FlushAttempts;
    }

    public class AuthEventRow
    {
        public long UtcTimestamp;
        public string? Ip;
        public string Type = "";
        public string? ProfileId;
        public string? ProfileName;
        public string? Route;
        public string? UserAgent;
        public string? Detail;
    }

    public class ProfileActionRow
    {
        public long UtcTimestamp;
        public string? ProfileId;
        public string? ProfileName;
        public string? Ip;
        public string Category = "";
        public string Action = "";
        public string? DetailJson;
    }

    public class IpEventRow
    {
        public long UtcTimestamp;
        public string? Ip;
        public string Kind = "";
        public string? ActorProfileId;
        public string? ActorProfileName;
        public string? Detail;
    }

    public class IpRecord
    {
        public string Ip = "";
        public long FirstSeen;
        public long LastSeen;
        public long TotalRequests;
        public long SuccessfulRequests;
        public long UnauthAttempts;
        public long DenyCount;
        public double ThreatScore;
        public string Status = "Normal"; // Normal, Watch, Blocked, Tarpit, Honeypot
        public string? Country;
        public string? Asn;
        public string? City;
        public string? Region;
        public string? Isp;
        public string? Org;
        public double? Latitude;
        public double? Longitude;
        public string? Notes;
        public string? AssociatedProfileId;
        public string? AssociatedProfileName;
        public int? AssociatedProfileRank;
        public long? AssociatedProfileLastSeenUtc;
        public long? FirstAlertedUtc;
        public long? LastAlertedUtc;
        public int EscalationLevel;
        public string? LastBlockReason;
        public long? LastScannedUtc;

        // Fingerprint classification (written by FingerprintEngine).
        public string? Classification;
        public double? ClassConfidence;
        /// <summary>Comma-separated tags, e.g. "Datacenter:AWS,SpoofedUA".</summary>
        public string? ClassTags;
        public long? ClassUpdatedUtc;

        // Network intel from ip-api (hosting/proxy/mobile flags, reverse DNS, tz).
        public bool? IsHosting;
        public bool? IsProxy;
        public bool? IsMobile;
        public string? ReverseDns;
        public string? Timezone;
        public string? AsName;
    }

    public class HoneypotRouteRow
    {
        public string Route = "";
        public long CreatedUtc;
        public string ResponseKind = "JunkJson";
        public string? Note;
    }

    public class BlockedRegionRow
    {
        public long Id;
        public double LatMin;
        public double LatMax;
        public double LonMin;
        public double LonMax;
        public string? Reason;
        public long CreatedUtc;
        public string? CreatedBy;
    }
}
