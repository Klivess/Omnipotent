using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Omnipotent.Services.ServerHealth
{
    /// <summary>Every metric over one minute or one hour.</summary>
    internal sealed class MetricRow
    {
        /// <summary>When it begins.</summary>
        public long Ts;
        /// <summary>How much of it was watched. Less than the whole where Omnipotent was not running.</summary>
        public double Seconds;
        /// <summary>By <see cref="HealthMetric"/>; NaN where not known.</summary>
        public float[] Avg = [], Peak = [];
    }

    /// <summary>One user of the processor, shared by everything that mentions it, so it can be told apart by reference.</summary>
    internal sealed class UsageName
    {
        public required string Key;
        public required string Kind;
        public volatile string Name = "";
        /// <summary>Row in the file; 0 until it has one.</summary>
        public int Id;
        /// <summary>The name in the file is this one.</summary>
        public volatile bool Stored;
    }

    internal sealed class UsageNames
    {
        private readonly ConcurrentDictionary<string, UsageName> byKey = new(StringComparer.Ordinal);

        public UsageName Get(string key, string name, string kind)
        {
            var who = byKey.GetOrAdd(key, static (k, a) => new UsageName { Key = k, Kind = a.kind, Name = a.name }, (name, kind));
            if (who.Name != name) { who.Name = name; who.Stored = false; }
            return who;
        }

        public IEnumerable<UsageName> All => byKey.Values;
    }

    /// <summary>What one user did in a block of time. NaN where it does not apply or is not known.</summary>
    internal struct UsageEntry
    {
        public UsageName Who;
        /// <summary>% of the whole machine, over the whole block.</summary>
        public float Cpu, CpuPeak;
        /// <summary>MB, over the whole block like the processor: someone who was there for a tenth of it counts for a tenth
        /// of what they held. Only then does everyone together come to what was held.</summary>
        public float Memory, MemoryPeak;
        /// <summary>MB a second, over the whole block.</summary>
        public float Alloc, Io;
    }

    internal sealed class UsageBlock
    {
        public long Ts;
        public double Seconds;
        public UsageEntry[] Entries = [];
    }

    internal readonly record struct VolumePoint(long Ts, string Drive, double TotalGB, double FreeGB);

    internal sealed class FolderScan
    {
        public long AtMs;
        public double Seconds;
        public int Skipped;
        public List<FolderSize> Folders = new();
    }

    /// <summary>An incident with what only the tracker needs to know.</summary>
    internal sealed class IncidentRow
    {
        public Incident Incident = new();
        /// <summary>The last time it was found to be wrong.</summary>
        public long SeenMs;
        /// <summary>It was over by the time it was noticed: a crash, a freeze.</summary>
        public bool Past;
        /// <summary>How often it happened, for something over at once. Else more than 1 means that it went on and off.</summary>
        public int Times = 1;
        /// <summary>How serious it was when Discord was told: 0 not told, 1 a warning, 2 critical. <see cref="Incident.Notified"/> follows it.</summary>
        public int Told;
        public long? ToldMs;
        /// <summary>The figure it was told with.</summary>
        public double? ToldValue;
        public string? ToldUnit;
        /// <summary>What is said about it at its worst, so that a restart does not forget it. Not to be changed afterwards.</summary>
        public IncidentAccount? Worst;
    }

    /// <summary>What is said about an incident. All of it comes from one finding, so title, detail and causes never
    /// contradict each other. The title is as the rule gave it, before how long it lasted is filled in.</summary>
    internal sealed record IncidentAccount(string Title, string Tone, string Detail, string? Advice, List<IncidentCause> Causes);

    /// <summary>
    /// The history file. Its own file and connections, one writer at a time, readers never wait for it (WAL).
    /// Once a minute everything new goes in as one short transaction; metrics are float32 blobs in enum order with
    /// their count beside them, so a metric added later reads as "not known" in older rows.
    /// </summary>
    internal sealed class HealthStore : IDisposable
    {
        public const string Minutes = "minutes", Hours = "hours", Usage5 = "usage5", UsageHours = "usage_hours";
        private const int UsageFields = 6;
        private const int UsageEntryBytes = 4 + UsageFields * 4;
        private const long DayMs = 86_400_000;
        private const long Version = 1;
        /// <summary>How long a file that something else has open is waited for at the start.</summary>
        private static readonly TimeSpan WaitForFile = TimeSpan.FromMinutes(1);

        // One slice of each table goes at a time: a slice covers more time than passes between two rounds.
        private static readonly (string Table, string Time, long KeepMs, long SliceMs)[] Kept =
        {
            (Minutes, "ts", 14 * DayMs, DayMs / 2),
            (Usage5, "ts", 14 * DayMs, DayMs),
            (Hours, "ts", 730 * DayMs, 30 * DayMs),
            (UsageHours, "ts", 730 * DayMs, 30 * DayMs),
            ("volumes", "ts", 730 * DayMs, 30 * DayMs),
            ("starts", "ts", 730 * DayMs, 60 * DayMs),
            ("folders", "at", 365 * DayMs, 30 * DayMs),
            ("scans", "at", 365 * DayMs, 30 * DayMs),
            // By its end, so one that is still open is never dropped.
            ("incidents", "ended", 730 * DayMs, 60 * DayMs),
        };

        private static readonly JsonSerializerOptions CauseJson = new()
        {
            IncludeFields = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly object writing = new();
        private readonly string connectionString;
        private readonly ConcurrentDictionary<int, UsageName> namesById = new();
        private readonly Dictionary<long, IncidentRow> waitingIncidents = new();
        private int lastNameId;
        /// <summary>The file was put out of the way, or was about to be, and the new one is not ready yet.</summary>
        private bool unprepared;
        private bool disposed;

        public string DbPath { get; }
        public UsageNames Names { get; } = new();
        /// <summary>Where the damaged file went, when there was one.</summary>
        public string? SetAside { get; private set; }

        /// <param name="stopping">A backup or a virus scanner may have the file just now, or the disk may be full. It is
        /// tried again for about a minute, on the caller's thread, unless this ends the wait.</param>
        public HealthStore(string dbPath, CancellationToken stopping = default)
        {
            DbPath = dbPath;
            string? dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                // Never shared: readers of a shared cache wait for its writer, 30 seconds at a time.
                Cache = SqliteCacheMode.Private,
                Pooling = true,
                DefaultTimeout = 30,
            }.ToString();

            var clock = Stopwatch.StartNew();
            for (int wait = 250; ; wait = Math.Min(2 * wait, 5000))
            {
                try { OpenOrStartAfresh(); return; }
                catch (Exception ex) when ((IsHeld(ex) || IsFull(ex)) && clock.Elapsed < WaitForFile)
                {
                    CloseConnections();
                    stopping.WaitHandle.WaitOne(wait);
                    stopping.ThrowIfCancellationRequested();
                }
            }
        }

        private void OpenOrStartAfresh()
        {
            // Looked at before anything is written, so a damaged file is set aside exactly as it was found.
            bool sound;
            try
            {
                sound = LooksSound();
                if (sound) Prepare();
            }
            catch (Exception ex) when (IsDamage(ex)) { sound = false; }
            if (sound) return;
            MoveAside();
            Prepare();
        }

        private SqliteConnection Open()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var conn = new SqliteConnection(connectionString);
            try
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout=5000;";
                pragma.ExecuteNonQuery();
                return conn;
            }
            catch { conn.Dispose(); throw; }
        }

        private void Prepare()
        {
            using var conn = Open();
            // An hour of usage is a little over 2 KB. Smaller pages would hold one each and be half empty. Only a new file takes this.
            Run(conn, null, "PRAGMA page_size=8192; PRAGMA journal_mode=WAL;");
            if (Scalar(conn, null, "PRAGMA user_version;") is not >= Version)
            {
                using var tx = conn.BeginTransaction();
                string rows = "(ts INTEGER PRIMARY KEY, secs REAL NOT NULL, n INTEGER NOT NULL, avg BLOB NOT NULL, peak BLOB NOT NULL)";
                string usage = "(ts INTEGER PRIMARY KEY, secs REAL NOT NULL, fields INTEGER NOT NULL, data BLOB NOT NULL)";
                Run(conn, tx, $@"
CREATE TABLE IF NOT EXISTS {Minutes} {rows};
CREATE TABLE IF NOT EXISTS {Hours} {rows};
CREATE TABLE IF NOT EXISTS {Usage5} {usage};
CREATE TABLE IF NOT EXISTS {UsageHours} {usage};
CREATE TABLE IF NOT EXISTS names (id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, name TEXT NOT NULL, kind TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS volumes (ts INTEGER NOT NULL, drive TEXT NOT NULL, total REAL NOT NULL, free REAL NOT NULL, PRIMARY KEY (ts, drive)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS scans (at INTEGER PRIMARY KEY, secs REAL NOT NULL, skipped INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS folders (at INTEGER NOT NULL, name TEXT NOT NULL, gb REAL NOT NULL, files INTEGER NOT NULL, PRIMARY KEY (at, name)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS starts (ts INTEGER PRIMARY KEY);
CREATE TABLE IF NOT EXISTS incidents (
    id INTEGER PRIMARY KEY, kind TEXT NOT NULL, subject TEXT NOT NULL, severity TEXT NOT NULL,
    title TEXT NOT NULL, detail TEXT NOT NULL, advice TEXT,
    started INTEGER NOT NULL, ended INTEGER, seen INTEGER NOT NULL,
    peak REAL, unit TEXT, causes TEXT, told INTEGER NOT NULL, told_at INTEGER, told_value REAL, told_unit TEXT, past INTEGER NOT NULL, times INTEGER NOT NULL, worst TEXT);
CREATE INDEX IF NOT EXISTS ix_incidents_started ON incidents(started, ended);
CREATE INDEX IF NOT EXISTS ix_incidents_ended ON incidents(ended);
PRAGMA user_version = {Version};");
                tx.Commit();
            }

            // Who has a number in another file has none in this one.
            foreach (var who in Names.All) { who.Id = 0; who.Stored = false; }
            namesById.Clear();
            lastNameId = 0;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, key, name, kind FROM names;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var who = Names.Get(reader.GetString(1), reader.GetString(2), reader.GetString(3));
                who.Id = reader.GetInt32(0);
                who.Stored = true;
                namesById[who.Id] = who;
                lastNameId = Math.Max(lastNameId, who.Id);
            }
            unprepared = false;
        }

        // ───────────────────────── damage ─────────────────────────

        private bool LooksSound()
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check(1);";
            if (cmd.ExecuteScalar() as string != "ok") return false;
            // A file from before the service was finished says the same version and has other columns.
            return Scalar(conn, null, "PRAGMA user_version;") is not >= Version
                || Scalar(conn, null, "SELECT COUNT(*) FROM pragma_table_info('incidents') WHERE name IN ('told', 'told_at', 'told_value', 'told_unit', 'worst');") == 5;
        }

        /// <summary>The file itself is broken (malformed, or not a database): waiting and trying again will not help.</summary>
        internal static bool IsDamage(Exception ex) => ex is SqliteException { SqliteErrorCode: 11 or 26 };

        /// <summary>Something else has the file for now (busy, locked, read-only, cannot be opened): it may well work a little later.</summary>
        internal static bool IsHeld(Exception ex) => ex is SqliteException { SqliteErrorCode: 5 or 6 or 8 or 14 };

        /// <summary>No room on the disk. When the file is opened that comes as an input or output error. Unlike with
        /// <see cref="IsHeld"/> the open connections must stay: without room there would be no new ones to read with.</summary>
        internal static bool IsFull(Exception ex) => ex is SqliteException { SqliteErrorCode: 10 or 13 };

        /// <summary>Whoever needs the file next opens it anew.</summary>
        public void CloseConnections()
        {
            using var conn = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(conn);
        }

        /// <summary>Puts a file that broke while in use out of the way. False when a reader still holds it: try again later.
        /// A new one that cannot be made just now is made before the next write.</summary>
        public bool TryStartAfresh()
        {
            lock (writing)
            {
                if (disposed) return false;
                unprepared = true;
                try { MoveAside(); }
                catch (IOException) when (File.Exists(DbPath)) { return false; }
                Prepare();
                return true;
            }
        }

        private void MoveAside()
        {
            CloseConnections();
            string stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture);
            string target = Path.Combine(Path.GetDirectoryName(DbPath) ?? "",
                $"{Path.GetFileNameWithoutExtension(DbPath)}.damaged-{stamp}{Path.GetExtension(DbPath)}");
            for (int n = 2; File.Exists(target); n++)
                target = Path.Combine(Path.GetDirectoryName(DbPath) ?? "",
                    $"{Path.GetFileNameWithoutExtension(DbPath)}.damaged-{stamp}-{n}{Path.GetExtension(DbPath)}");
            if (File.Exists(DbPath)) File.Move(DbPath, target);
            SetAside = target;
            // A log left behind would be played into the new file.
            foreach (string suffix in new[] { "-wal", "-shm" })
                if (File.Exists(DbPath + suffix)) File.Move(DbPath + suffix, target + suffix, overwrite: true);
        }

        // ───────────────────────── writing ─────────────────────────

        /// <summary>One transaction: what <paramref name="work"/> writes, and every incident that changed. All of it or none.</summary>
        public void Write(Action<Writer> work)
        {
            lock (writing)
            {
                if (unprepared) Prepare();
                IncidentRow[] incidents;
                lock (waitingIncidents) incidents = waitingIncidents.Values.ToArray();
                using var conn = Open();
                using var tx = conn.BeginTransaction();
                using var writer = new Writer(this, conn, tx);
                work(writer);
                foreach (var row in incidents) writer.Incident(row);
                tx.Commit();
                writer.Committed();
                lock (waitingIncidents)
                {
                    foreach (var row in incidents)
                        if (waitingIncidents.TryGetValue(row.Incident.Id, out var waiting) && ReferenceEquals(waiting, row)) waitingIncidents.Remove(row.Incident.Id);
                }
            }
        }

        /// <summary>Saved with the next write; reads see it straight away. The row must not be changed afterwards.</summary>
        public void SaveSoon(IncidentRow row)
        {
            lock (waitingIncidents) waitingIncidents[row.Incident.Id] = row;
        }

        public sealed class Writer : IDisposable
        {
            private readonly HealthStore store;
            private readonly SqliteConnection conn;
            private readonly SqliteTransaction tx;
            private readonly Dictionary<string, SqliteCommand> commands = new(StringComparer.Ordinal);
            private readonly Dictionary<UsageName, (int Id, string Name)> newNames = new();
            private readonly Dictionary<int, UsageName> newIds = new();
            private int lastNameId;

            internal Writer(HealthStore store, SqliteConnection conn, SqliteTransaction tx)
            {
                this.store = store;
                this.conn = conn;
                this.tx = tx;
                lastNameId = store.lastNameId;
            }

            public void Metrics(string table, MetricRow row) =>
                Do($"INSERT OR REPLACE INTO {table}(ts, secs, n, avg, peak) VALUES ($0, $1, $2, $3, $4);",
                    row.Ts, Math.Round(row.Seconds, 1), row.Avg.Length, Bytes(row.Avg), Bytes(row.Peak));

            public void Usage(string table, UsageBlock block)
            {
                var data = new byte[block.Entries.Length * UsageEntryBytes];
                int at = 0;
                foreach (var entry in block.Entries)
                {
                    int id = IdOf(entry.Who);
                    MemoryMarshal.Write(data.AsSpan(at), in id);
                    var fields = MemoryMarshal.Cast<byte, float>(data.AsSpan(at + 4, UsageFields * 4));
                    fields[0] = entry.Cpu; fields[1] = entry.CpuPeak;
                    fields[2] = entry.Memory; fields[3] = entry.MemoryPeak;
                    fields[4] = entry.Alloc; fields[5] = entry.Io;
                    at += UsageEntryBytes;
                }
                Do($"INSERT OR REPLACE INTO {table}(ts, secs, fields, data) VALUES ($0, $1, $2, $3);", block.Ts, Math.Round(block.Seconds, 1), UsageFields, data);
            }

            private int IdOf(UsageName who)
            {
                if (who.Id != 0 && who.Stored) return who.Id;
                if (newNames.TryGetValue(who, out var known)) return known.Id;
                string name = who.Name;
                int id = who.Id != 0 ? who.Id : ++lastNameId;
                Do("INSERT INTO names(id, key, name, kind) VALUES ($0, $1, $2, $3) ON CONFLICT(id) DO UPDATE SET name = excluded.name;", id, who.Key, name, who.Kind);
                newNames[who] = (id, name);
                newIds[id] = who;
                return id;
            }

            public void Volume(VolumePoint point) =>
                Do("INSERT OR IGNORE INTO volumes(ts, drive, total, free) VALUES ($0, $1, $2, $3);", point.Ts, point.Drive, point.TotalGB, point.FreeGB);

            public void Scan(FolderScan scan)
            {
                Do("INSERT OR REPLACE INTO scans(at, secs, skipped) VALUES ($0, $1, $2);", scan.AtMs, scan.Seconds, scan.Skipped);
                foreach (var folder in scan.Folders)
                    Do("INSERT OR REPLACE INTO folders(at, name, gb, files) VALUES ($0, $1, $2, $3);", scan.AtMs, folder.Name, folder.SizeGB, folder.Files);
            }

            public void Start(long startedMs) => Do("INSERT OR IGNORE INTO starts(ts) VALUES ($0);", startedMs);

            internal void Incident(IncidentRow row)
            {
                var i = row.Incident;
                Do(@"INSERT OR REPLACE INTO incidents(id, kind, subject, severity, title, detail, advice, started, ended, seen, peak, unit, causes, told, told_at, told_value, told_unit, past, times, worst)
VALUES ($0, $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19);",
                    i.Id, i.Kind, i.Subject, i.Severity, i.Title, i.Detail, i.Advice, i.StartedMs, i.EndedMs, row.SeenMs,
                    i.Peak is { } peak && double.IsFinite(peak) ? peak : null, i.Unit,
                    i.Causes.Count == 0 ? null : JsonSerializer.Serialize(i.Causes, CauseJson),
                    row.Told, row.ToldMs, row.ToldValue is { } told && double.IsFinite(told) ? told : null, row.ToldUnit, row.Past ? 1 : 0, row.Times,
                    row.Worst == null ? null : JsonSerializer.Serialize(row.Worst, CauseJson));
            }

            /// <summary>The rows of a table from <paramref name="fromMs"/> up to <paramref name="toMs"/>, including those just written.</summary>
            public IEnumerable<MetricRow> ReadMetrics(string table, long fromMs, long toMs) => store.ReadMetrics(conn, tx, table, fromMs, toMs);
            public IEnumerable<UsageBlock> ReadUsage(string table, long fromMs, long toMs) => store.ReadUsage(conn, tx, table, fromMs, toMs, newIds);
            public long? FirstMinute(long fromMs) => Scalar(conn, tx, $"SELECT MIN(ts) FROM {Minutes} WHERE ts >= $0;", fromMs);

            private void Do(string sql, params object?[] values)
            {
                if (!commands.TryGetValue(sql, out var cmd))
                {
                    cmd = Command(conn, tx, sql, values);
                    commands[sql] = cmd;
                }
                for (int i = 0; i < values.Length; i++) cmd.Parameters[i].Value = values[i] ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }

            // Only now is an id real: a write that failed must not leave one behind that points at nothing.
            internal void Committed()
            {
                foreach (var (who, (id, name)) in newNames)
                {
                    who.Id = id;
                    who.Stored = who.Name == name;
                    store.namesById[id] = who;
                }
                store.lastNameId = lastNameId;
            }

            public void Dispose()
            {
                foreach (var cmd in commands.Values) cmd.Dispose();
            }
        }

        /// <summary>Drops one slice of what is too old from each table. The caller decides how often.</summary>
        public void Prune(long nowMs)
        {
            lock (writing)
            {
                using var conn = Open();
                foreach (var (table, time, keep, slice) in Kept)
                {
                    if (Scalar(conn, null, $"SELECT MIN({time}) FROM {table};") is not { } oldest || oldest >= nowMs - keep) continue;
                    using var cmd = Command(conn, null, $"DELETE FROM {table} WHERE {time} < $0;", Math.Min(nowMs - keep, oldest + slice));
                    cmd.ExecuteNonQuery();
                }
            }
        }

        // ───────────────────────── reading ─────────────────────────

        public IEnumerable<MetricRow> ReadMetrics(string table, long fromMs, long toMs)
        {
            using var conn = Open();
            foreach (var row in ReadMetrics(conn, null, table, fromMs, toMs)) yield return row;
        }

        public IEnumerable<UsageBlock> ReadUsage(string table, long fromMs, long toMs)
        {
            using var conn = Open();
            foreach (var block in ReadUsage(conn, null, table, fromMs, toMs)) yield return block;
        }

        private IEnumerable<MetricRow> ReadMetrics(SqliteConnection conn, SqliteTransaction? tx, string table, long fromMs, long toMs)
        {
            using var cmd = Command(conn, tx, $"SELECT ts, secs, n, avg, peak FROM {table} WHERE ts >= $0 AND ts < $1 ORDER BY ts;", fromMs, toMs);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                int count = reader.GetInt32(2);
                yield return new MetricRow
                {
                    Ts = reader.GetInt64(0),
                    Seconds = reader.GetDouble(1),
                    Avg = Floats((byte[])reader.GetValue(3), count),
                    Peak = Floats((byte[])reader.GetValue(4), count),
                };
            }
        }

        /// <param name="newIds">Whom the write going on has given a number: nobody else knows them before it is done.</param>
        private IEnumerable<UsageBlock> ReadUsage(SqliteConnection conn, SqliteTransaction? tx, string table, long fromMs, long toMs, Dictionary<int, UsageName>? newIds = null)
        {
            using var cmd = Command(conn, tx, $"SELECT ts, secs, fields, data FROM {table} WHERE ts >= $0 AND ts < $1 ORDER BY ts;", fromMs, toMs);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                yield return new UsageBlock { Ts = reader.GetInt64(0), Seconds = reader.GetDouble(1), Entries = Entries((byte[])reader.GetValue(3), reader.GetInt32(2), newIds) };
        }

        private UsageEntry[] Entries(byte[] data, int fieldCount, Dictionary<int, UsageName>? newIds)
        {
            int size = 4 + fieldCount * 4;
            var entries = new UsageEntry[data.Length / size];
            int filled = 0;
            for (int at = 0; at + size <= data.Length; at += size)
            {
                int id = MemoryMarshal.Read<int>(data.AsSpan(at));
                if (!namesById.TryGetValue(id, out var who) && (newIds == null || !newIds.TryGetValue(id, out who))) continue;
                var f = MemoryMarshal.Cast<byte, float>(data.AsSpan(at + 4, fieldCount * 4));
                float Field(ReadOnlySpan<float> fields, int i) => i < fields.Length ? fields[i] : float.NaN;
                entries[filled++] = new UsageEntry
                {
                    Who = who, Cpu = Field(f, 0), CpuPeak = Field(f, 1), Memory = Field(f, 2), MemoryPeak = Field(f, 3), Alloc = Field(f, 4), Io = Field(f, 5),
                };
            }
            if (filled < entries.Length) Array.Resize(ref entries, filled);
            return entries;
        }

        /// <summary>Whole hours are written up to here; what follows is only in minutes.</summary>
        public long? LastHourBefore(long nowMs)
        {
            using var conn = Open();
            return Scalar(conn, null, $"SELECT MAX(ts) FROM {Hours} WHERE ts < $0;", nowMs);
        }

        public long? FirstMinute()
        {
            using var conn = Open();
            return Scalar(conn, null, $"SELECT MIN(ts) FROM {Minutes};");
        }

        /// <summary>The oldest sign of having watched: a minute, a start or an hour. An hour counts from its end, since it
        /// may have been watched only in part.</summary>
        public long? FirstWatched()
        {
            using var conn = Open();
            return Scalar(conn, null, $"SELECT MIN(ts) FROM (SELECT MIN(ts) AS ts FROM {Minutes} UNION ALL SELECT MIN(ts) + 3600000 FROM {Hours} UNION ALL SELECT MIN(ts) FROM starts);");
        }

        public List<VolumePoint> ReadVolumes(long fromMs, long toMs)
        {
            using var conn = Open();
            using var cmd = Command(conn, null, "SELECT ts, drive, total, free FROM volumes WHERE ts >= $0 AND ts < $1 ORDER BY ts;", fromMs, toMs);
            using var reader = cmd.ExecuteReader();
            var points = new List<VolumePoint>();
            while (reader.Read()) points.Add(new VolumePoint(reader.GetInt64(0), reader.GetString(1), reader.GetDouble(2), reader.GetDouble(3)));
            return points;
        }

        /// <summary>The scan nearest to <paramref name="aimMs"/> between the two times, or null.</summary>
        public FolderScan? ReadScan(long aimMs, long fromMs, long toMs)
        {
            using var conn = Open();
            FolderScan scan;
            using (var cmd = Command(conn, null, "SELECT at, secs, skipped FROM scans WHERE at >= $1 AND at <= $2 ORDER BY ABS(at - $0) LIMIT 1;", aimMs, fromMs, toMs))
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read()) return null;
                scan = new FolderScan { AtMs = reader.GetInt64(0), Seconds = reader.GetDouble(1), Skipped = reader.GetInt32(2) };
            }
            using (var cmd = Command(conn, null, "SELECT name, gb, files FROM folders WHERE at = $0 ORDER BY gb DESC;", scan.AtMs))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) scan.Folders.Add(new FolderSize { Name = reader.GetString(0), SizeGB = reader.GetDouble(1), Files = reader.GetInt64(2) });
            return scan;
        }

        public List<long> ReadStarts(long fromMs, long toMs)
        {
            using var conn = Open();
            using var cmd = Command(conn, null, "SELECT ts FROM starts WHERE ts >= $0 AND ts <= $1 ORDER BY ts;", fromMs, toMs);
            using var reader = cmd.ExecuteReader();
            var starts = new List<long>();
            while (reader.Read()) starts.Add(reader.GetInt64(0));
            return starts;
        }

        /// <summary>Incidents going on at any moment between the two times, newest first, including those not saved yet.</summary>
        public List<IncidentRow> ReadIncidents(long fromMs, long toMs, int limit)
        {
            var found = new Dictionary<long, IncidentRow>();
            // Before the file, not after: one that is saved in between is then seen twice rather than not at all.
            lock (waitingIncidents) foreach (var row in waitingIncidents.Values) found[row.Incident.Id] = row;
            using (var conn = Open())
            using (var cmd = Command(conn, null, $"SELECT {IncidentColumns} FROM incidents WHERE started <= $1 AND (ended IS NULL OR ended >= $0) ORDER BY started DESC LIMIT $2;", fromMs, toMs, limit))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) { var row = ReadIncident(reader); found.TryAdd(row.Incident.Id, row); }
            return found.Values
                .Where(row => row.Incident.StartedMs <= toMs && (row.Incident.EndedMs is not { } ended || ended >= fromMs))
                .OrderByDescending(row => row.Incident.StartedMs).ThenByDescending(row => row.Incident.Id).Take(limit).ToList();
        }

        public IncidentRow? ReadIncident(long id)
        {
            lock (waitingIncidents) if (waitingIncidents.TryGetValue(id, out var waiting)) return waiting;
            using var conn = Open();
            using var cmd = Command(conn, null, $"SELECT {IncidentColumns} FROM incidents WHERE id = $0;", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadIncident(reader) : null;
        }

        public long LastIncidentId()
        {
            using var conn = Open();
            return Scalar(conn, null, "SELECT MAX(id) FROM incidents;") ?? 0;
        }

        private const string IncidentColumns = "id, kind, subject, severity, title, detail, advice, started, ended, seen, peak, unit, causes, told, told_at, told_value, told_unit, past, times, worst";

        private static IncidentRow ReadIncident(SqliteDataReader r) => new()
        {
            Incident = new Incident
            {
                Id = r.GetInt64(0),
                Kind = r.GetString(1),
                Subject = r.GetString(2),
                Severity = r.GetString(3),
                Title = r.GetString(4),
                Detail = r.GetString(5),
                Advice = r.IsDBNull(6) ? null : r.GetString(6),
                StartedMs = r.GetInt64(7),
                EndedMs = r.IsDBNull(8) ? null : r.GetInt64(8),
                Peak = r.IsDBNull(10) ? null : r.GetDouble(10),
                Unit = r.IsDBNull(11) ? null : r.GetString(11),
                Causes = r.IsDBNull(12) ? new() : JsonSerializer.Deserialize<List<IncidentCause>>(r.GetString(12), CauseJson) ?? new(),
                Notified = r.GetInt32(13) != 0,
            },
            SeenMs = r.GetInt64(9),
            Told = r.GetInt32(13),
            ToldMs = r.IsDBNull(14) ? null : r.GetInt64(14),
            ToldValue = r.IsDBNull(15) ? null : r.GetDouble(15),
            ToldUnit = r.IsDBNull(16) ? null : r.GetString(16),
            Past = r.GetInt32(17) != 0,
            Times = r.GetInt32(18),
            Worst = r.IsDBNull(19) ? null : JsonSerializer.Deserialize<IncidentAccount>(r.GetString(19), CauseJson),
        };

        public long FileBytes
        {
            get
            {
                long total = 0;
                foreach (string suffix in new[] { "", "-wal", "-shm" })
                {
                    try { var file = new FileInfo(DbPath + suffix); if (file.Exists) total += file.Length; } catch { }
                }
                return total;
            }
        }

        // ───────────────────────── plumbing ─────────────────────────

        private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

        private static float[] Floats(byte[] blob, int count)
        {
            var values = new float[HealthMetrics.Count];
            Array.Fill(values, float.NaN);
            var stored = MemoryMarshal.Cast<byte, float>(blob);
            stored[..Math.Min(Math.Min(count, stored.Length), values.Length)].CopyTo(values);
            return values;
        }

        private static readonly string[] ParameterNames = Enumerable.Range(0, 24).Select(i => "$" + i.ToString(CultureInfo.InvariantCulture)).ToArray();

        private static SqliteCommand Command(SqliteConnection conn, SqliteTransaction? tx, string sql, params object?[] values)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            for (int i = 0; i < values.Length; i++) cmd.Parameters.Add(new SqliteParameter(ParameterNames[i], values[i] ?? DBNull.Value));
            return cmd;
        }

        private static void Run(SqliteConnection conn, SqliteTransaction? tx, string sql)
        {
            using var cmd = Command(conn, tx, sql);
            cmd.ExecuteNonQuery();
        }

        private static long? Scalar(SqliteConnection conn, SqliteTransaction? tx, string sql, params object?[] values)
        {
            using var cmd = Command(conn, tx, sql, values);
            return cmd.ExecuteScalar() is long value ? value : null;
        }

        /// <summary>Saves what is waiting and lets go of the file.</summary>
        public void Dispose()
        {
            lock (writing)
            {
                if (disposed) return;
                bool waiting;
                lock (waitingIncidents) waiting = waitingIncidents.Count > 0;
                if (waiting)
                {
                    // Nothing to be done about a failure here: the program is on its way out.
                    try { Write(static _ => { }); } catch { }
                }
                disposed = true;
                CloseConnections();
            }
        }
    }
}
