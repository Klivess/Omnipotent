using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox.Assets
{
    public static class AssetStatus
    {
        /// <summary>Found by search; metadata only.</summary>
        public const string Discovered = "discovered";
        /// <summary>Official thumbnail fetched; still not downloaded (no API key yet, or queued).</summary>
        public const string Previewed = "previewed";
        /// <summary>Downloaded, cleaned, measured and rendered.</summary>
        public const string Analyzed = "analyzed";
        /// <summary>Described by the vision model: ready for the builder.</summary>
        public const string Labeled = "labeled";
        public const string Rejected = "rejected";
        public const string Failed = "failed";
    }

    /// <summary>What the vision model says about an asset.</summary>
    public sealed class AssetLabel
    {
        public string What { get; set; } = "";
        public string Category { get; set; } = "";
        public string Subcategory { get; set; } = "";
        public string Style { get; set; } = "";
        public List<string> Themes { get; set; } = new();
        public string Description { get; set; } = "";
        public List<string> GoodFor { get; set; } = new();
        public List<string> PairsWith { get; set; } = new();
        /// <summary>Degrees to add to a placement's yaw so the asset's real front faces −Z (0, 90, 180 or 270).</summary>
        public float FrontYaw { get; set; }
        public bool Walkable { get; set; }
        public double Quality { get; set; }
        public List<string> Issues { get; set; } = new();
        public string Model { get; set; } = "";
    }

    public sealed class AssetRecord
    {
        public long AssetId { get; set; }
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string CreatorName { get; set; } = "";
        public bool CreatorVerified { get; set; }
        public string CategoryPath { get; set; } = "";
        public long UpVotes { get; set; }
        public long DownVotes { get; set; }
        public int UpVotePercent { get; set; }
        public bool HasScripts { get; set; }
        public int ScriptCount { get; set; }
        public long Triangles { get; set; }
        public int MeshParts { get; set; }
        public string Status { get; set; } = AssetStatus.Discovered;
        public string? StatusReason { get; set; }
        public int Attempts { get; set; }
        public bool Placeable { get; set; }
        public AssetMeasurements? Measurements { get; set; }
        public List<string> ScriptFlags { get; set; } = new();
        public int ScriptsRemoved { get; set; }
        public AssetLabel? Label { get; set; }
        public bool HasThumbnail { get; set; }
        public List<string> Renders { get; set; } = new();
        /// <summary>The labeller's quality-scale version the label was made on (0: before calibrated anchors).</summary>
        public int LabelVersion { get; set; }
        public int TimesUsed { get; set; }
        public List<string> UsageNotes { get; set; } = new();
        public string DiscoveredQuery { get; set; } = "";
        public int Priority { get; set; }
        public DateTime DiscoveredUtc { get; set; }
        public DateTime? AnalyzedUtc { get; set; }
        public DateTime? LabeledUtc { get; set; }

        /// <summary>One line for a tool result: what it is, how big, where it came from.</summary>
        public string Summary()
        {
            var sb = new StringBuilder();
            sb.Append($"#{AssetId} \"{Name}\"");
            if (Label != null && Label.What.Length > 0) sb.Append($" — {Label.What}");
            if (Measurements is { } m) sb.Append(FormattableString.Invariant($" · {m.SizeX:0.#}×{m.SizeY:0.#}×{m.SizeZ:0.#} studs"));
            if (Label != null && Label.Style.Length > 0) sb.Append($" · {Label.Style}");
            if (Measurements?.Colors.Count > 0) sb.Append(" · " + string.Join("/", Measurements.Colors.Take(2).Select(c => c.Name)));
            if (Label != null && Label.Quality > 0) sb.Append(FormattableString.Invariant($" · quality {Label.Quality:0.#}/10"));
            if (Status != AssetStatus.Labeled) sb.Append($" · [{Status}]");
            if (TimesUsed > 0) sb.Append($" · used {TimesUsed}×");
            return sb.ToString();
        }
    }

    public sealed class AssetSearchQuery
    {
        public string Text { get; set; } = "";
        public string? Category { get; set; }
        public string? Style { get; set; }
        public float? MinHeight { get; set; }
        public float? MaxHeight { get; set; }
        public float? MaxFootprint { get; set; }
        public bool PlaceableOnly { get; set; } = true;
        public int Limit { get; set; } = 10;
    }

    public sealed record CategoryCount(string Category, long Count);

    public sealed class LibraryStats
    {
        public Dictionary<string, long> ByStatus { get; set; } = new();
        public long Total { get; set; }
        public long Placeable { get; set; }
        public List<CategoryCount> TopCategories { get; set; } = new();
        /// <summary>Found or previewed models the download step will actually take (<see cref="AssetLibrary.DownloadableWhere"/>).</summary>
        public long Downloadable { get; set; }
        /// <summary>When the newest model was found, analysed or labelled: the library's last progress.</summary>
        public DateTime? NewestUtc { get; set; }
        /// <summary>No counts yet: the library was busy when they were first asked for, and they are being worked out.</summary>
        public bool Counting { get; set; }
    }

    /// <summary>
    /// The labelled shelf of free models: SQLite rows (metadata, measurements, label) with an FTS5 index
    /// over everything a builder might type, plus per-asset files (the original download, the cleaned
    /// model as XML, Roblox's thumbnail and the schematic renders).
    /// </summary>
    public sealed class AssetLibrary : IDisposable
    {
        private readonly string directory;
        // Guards db: every write, and the few reads that belong to one. Lookups and lists never take it (see Read).
        private readonly object sync = new();
        private volatile SqliteConnection? db;
        private readonly string readConnection;

        /// <summary>
        /// Runs a read on a pooled read-only connection of its own. The database is in WAL mode, so a read sees the last
        /// committed state and waits for no writer or other read. They all used to share one connection and its lock: a
        /// compile looks up every model it places, so each playtest, picture of a world and map report stood behind
        /// whatever held the library (a re-rating scan, a catalog rebuild, a cold count after a start), for minutes,
        /// with nothing to show for it (23 Dec 2026).
        /// </summary>
        private T Read<T>(Func<SqliteConnection, T> work)
        {
            if (db == null) throw NotOpen();
            using var conn = new SqliteConnection(readConnection);
            conn.Open();
            return work(conn);
        }

        private static InvalidOperationException NotOpen() => new("The asset library is not open.");

        // The studio overview reads these counts on every poll. They are kept until a write that can move
        // them (statsVersion, bumped after the commit). They were counted under the library lock until Dec 2026,
        // so the harvester's writes waited for every count; now one counts at a time on a read
        // connection (countGate). A page never counts: it is shown the last copy while a background task makes the
        // next (Stats). Background work waits for the figures (CurrentStats). A count never takes the library lock,
        // and no write takes countGate.
        // The kept copy: its source of truth is the assets table, its writers are the methods that call CountsChanged,
        // and it has no fixed age, because a reader who finds it behind always starts a new count (at most one, and not
        // before MinCountGap or the last count's own length has passed). CurrentStats is the way straight to the table.
        private readonly object countGate = new();
        private sealed record StatsSnapshot(long Version, LibraryStats Stats);
        private volatile StatsSnapshot? statsCache;
        private long statsVersion;

        // How long a reader of the counts waits for another's count. Before there were cached counts the first reader
        // after a start waited without limit: the studio overview's first poll queued behind a cold scan or an
        // Assets page load for 4 to 19 minutes (11 Nov 2026), and every later poll piled up behind it.
        internal static readonly TimeSpan StatsWaitCached = TimeSpan.FromMilliseconds(100);
        internal static readonly TimeSpan StatsWaitCold = TimeSpan.FromSeconds(2);

        /// <summary>How long a page waits for a count when there is an older copy to show (tests that write and then read wait longer).</summary>
        internal TimeSpan CachedWait { get; set; } = StatsWaitCached;
        /// <summary>How long a page waits for the first count of all.</summary>
        internal TimeSpan ColdWait { get; set; } = StatsWaitCold;
        /// <summary>
        /// The least time between a count and the next one a page starts; as long as the last count took, if that is
        /// more. The harvester writes every half minute, so on a disk where a count takes minutes the dashboard's polls
        /// would otherwise keep one running all day.
        /// </summary>
        internal TimeSpan MinCountGap { get; set; } = TimeSpan.FromSeconds(5);

        private readonly object countStart = new();
        private Task<Exception?>? counting;   // guarded by countStart; the count a page waits for, or the start-up's
        private readonly System.Diagnostics.Stopwatch sinceCount = new(); // guarded by countStart
        private TimeSpan lastCountTook;

        /// <summary>How long the last count took.</summary>
        public TimeSpan LastCountTook { get { lock (countStart) return lastCountTook; } }

        /// <summary>Hears of a count for a page that failed (the page keeps its older copy, so nothing else would say so).</summary>
        public Action<Exception>? CountFailed { get; set; }

        /// <summary>
        /// The rows the download step takes. The harvester's backlog is counted with the same test: counting rows
        /// it never takes (too many triangles or scripts, three failed tries) stopped discovery for good once 4,740
        /// of them had piled up (4 Nov 2026), with nothing else left to do.
        /// </summary>
        internal const string DownloadableWhere = "status IN ('discovered','previewed') AND attempts < 3 AND triangles <= 120000 AND script_count <= 12";

        /// <summary>The order "newest first" lists use; the recency indexes are built on exactly this expression.</summary>
        internal const string RecencyExpr = "COALESCE(labeled_utc, analyzed_utc, discovered_utc)";

        /// <summary>Set by <see cref="Open"/> when it built the library's indexes (the first start after they were added).</summary>
        public string? OpenNote { get; private set; }

        /// <summary>Called under the lock by every write that can change a count in <see cref="Stats"/>.</summary>
        private void CountsChanged() => Interlocked.Increment(ref statsVersion);

        /// <summary>Changes whenever a model is added, analysed, labelled or rejected (what caches of the library key on).</summary>
        public long Version => Interlocked.Read(ref statsVersion);

        // The world catalog holds labelled models only. Keyed on Version it was thrown away by every thumbnail,
        // discovery and failed download too: the harvester writes several a step, and a rebuild reads every
        // labelled row's JSON (23,596 rows: 1.6 s on an idle workstation).
        private long catalogVersion;
        private void CatalogChanged() => Interlocked.Increment(ref catalogVersion);

        /// <summary>Changes only when a labelled model is added, re-rated or changes status: what the world catalog keys on.</summary>
        public long CatalogVersion => Interlocked.Read(ref catalogVersion);

        /// <summary>Every labelled, placeable model (the world generator's catalog is built from these).</summary>
        public List<AssetRecord> Labeled() => Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM assets WHERE status = 'labeled' AND placeable = 1";
            return ReadRecords(cmd);
        });

        private static readonly JsonSerializerSettings Json = new() { NullValueHandling = NullValueHandling.Ignore };

        public AssetLibrary(string directory)
        {
            this.directory = Path.GetFullPath(directory);
            readConnection = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
            }.ToString();
        }

        private string DatabasePath => Path.Combine(directory, "library.db");

        public string FilesDirectory(long assetId) => Path.Combine(directory, "files", assetId.ToString(CultureInfo.InvariantCulture));
        public string ThumbnailPath(long assetId) => Path.Combine(FilesDirectory(assetId), "thumb.png");
        public string RenderPath(long assetId, string view) => Path.Combine(FilesDirectory(assetId), $"render_{view}.png");
        public string SourcePath(long assetId) => Path.Combine(FilesDirectory(assetId), "source.rbxm");
        public string CleanModelPath(long assetId) => Path.Combine(FilesDirectory(assetId), "clean.rbxmx");

        public void Open()
        {
            Directory.CreateDirectory(directory);
            var conn = new SqliteConnection($"Data Source={DatabasePath};Cache=Shared");
            conn.Open();
            Exec(conn, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
            Exec(conn, @"
CREATE TABLE IF NOT EXISTS assets (
  asset_id INTEGER PRIMARY KEY,
  name TEXT NOT NULL DEFAULT '',
  description TEXT NOT NULL DEFAULT '',
  creator_name TEXT NOT NULL DEFAULT '',
  creator_verified INTEGER NOT NULL DEFAULT 0,
  category_path TEXT NOT NULL DEFAULT '',
  up_votes INTEGER NOT NULL DEFAULT 0,
  down_votes INTEGER NOT NULL DEFAULT 0,
  up_percent INTEGER NOT NULL DEFAULT 0,
  has_scripts INTEGER NOT NULL DEFAULT 0,
  script_count INTEGER NOT NULL DEFAULT 0,
  triangles INTEGER NOT NULL DEFAULT 0,
  mesh_parts INTEGER NOT NULL DEFAULT 0,
  status TEXT NOT NULL DEFAULT 'discovered',
  status_reason TEXT,
  attempts INTEGER NOT NULL DEFAULT 0,
  placeable INTEGER NOT NULL DEFAULT 0,
  size_x REAL, size_y REAL, size_z REAL,
  measurements TEXT,
  script_flags TEXT,
  scripts_removed INTEGER NOT NULL DEFAULT 0,
  label TEXT,
  label_version INTEGER NOT NULL DEFAULT 0,
  category TEXT NOT NULL DEFAULT '',
  style TEXT NOT NULL DEFAULT '',
  quality REAL NOT NULL DEFAULT 0,
  has_thumbnail INTEGER NOT NULL DEFAULT 0,
  renders TEXT,
  times_used INTEGER NOT NULL DEFAULT 0,
  usage_notes TEXT,
  discovered_query TEXT NOT NULL DEFAULT '',
  priority INTEGER NOT NULL DEFAULT 0,
  discovered_utc TEXT NOT NULL,
  analyzed_utc TEXT,
  labeled_utc TEXT
);
CREATE INDEX IF NOT EXISTS ix_assets_status ON assets(status, priority DESC, up_votes DESC);
CREATE VIRTUAL TABLE IF NOT EXISTS assets_fts USING fts5(asset_id UNINDEXED, name, what, body, tokenize='porter unicode61');
");
            // Libraries created before labels were versioned: their labels are on the old, uncalibrated scale (0).
            if (!HasColumn(conn, "assets", "label_version"))
                Exec(conn, "ALTER TABLE assets ADD COLUMN label_version INTEGER NOT NULL DEFAULT 0");
            EnsureReadIndexes(conn);
            RequeueCutOffLabels(conn);
            RequeueOutageLabels(conn);
            lock (sync) db = conn;
        }

        /// <summary>
        /// Once per library (PRAGMA user_version 0 → 1): models failed by their label go back to the labeller. The
        /// label answer had a 900-token budget, thinking included, and the long tail was cut off mid-thought or
        /// mid-JSON; 1,017 placeable models on the server were failed for it (Nov 2026). Another try costs a call each.
        /// </summary>
        private void RequeueCutOffLabels(SqliteConnection conn)
        {
            using (var get = conn.CreateCommand())
            {
                get.CommandText = "PRAGMA user_version";
                if (Convert.ToInt64(get.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) >= 1) return;
            }
            int requeued;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE assets SET status = 'analyzed', attempts = 0, status_reason = NULL WHERE status = 'failed' AND placeable = 1 AND status_reason LIKE 'label:%'";
                requeued = cmd.ExecuteNonQuery();
            }
            Exec(conn, "PRAGMA user_version = 1");
            if (requeued > 0) AddOpenNote($"{requeued} model(s) failed by a cut-off label answer are queued to be labelled again");
        }

        /// <summary>
        /// Once per library (PRAGMA user_version 1 → 2): models failed because the labelling call itself failed go
        /// back to the labeller. A provider outage was charged to the models it hit, on the same three tries as
        /// their download, and failed them for good; it no longer is.
        /// </summary>
        private void RequeueOutageLabels(SqliteConnection conn)
        {
            using (var get = conn.CreateCommand())
            {
                get.CommandText = "PRAGMA user_version";
                if (Convert.ToInt64(get.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) >= 2) return;
            }
            int requeued;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE assets SET status = 'analyzed', attempts = 0, status_reason = NULL WHERE status = 'failed' AND placeable = 1 AND status_reason LIKE 'label: Labelling call failed%'";
                requeued = cmd.ExecuteNonQuery();
            }
            Exec(conn, "PRAGMA user_version = 2");
            if (requeued > 0) AddOpenNote($"{requeued} model(s) failed by a labelling outage are queued to be labelled again");
        }

        private void AddOpenNote(string note) => OpenNote = OpenNote == null ? note : OpenNote + "; " + note;

        /// <summary>
        /// Indexes for the reads the dashboard makes on every visit. Without them the Assets page's "newest first"
        /// list sorted every row (SELECT * over 43,677 rows, the JSON columns included) and the overview's counts
        /// walked the whole table, both under the library lock: the default view took over 60 s on the server.
        /// Built once, the first time a library opens without them.
        /// </summary>
        private void EnsureReadIndexes(SqliteConnection conn)
        {
            var wanted = new (string Name, string Sql)[]
            {
                ("ix_assets_recency", $"CREATE INDEX ix_assets_recency ON assets({RecencyExpr})"),
                ("ix_assets_status_recency", $"CREATE INDEX ix_assets_status_recency ON assets(status, {RecencyExpr})"),
                ("ix_assets_counts", "CREATE INDEX ix_assets_counts ON assets(status, placeable, category)"),
            }.ToList();
            // Nothing to read in an empty library; one with models gets it from BuildDownloadableIndex, once it is in use.
            if (IsEmpty(conn)) wanted.Add((DownloadableIndex, DownloadableIndexSql));
            var missing = wanted.Where(w => !HasIndex(conn, w.Name)).ToList();
            if (missing.Count == 0) return;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            foreach (var (_, sql) in missing) Exec(conn, sql);
            AddOpenNote($"built {missing.Count} asset library index(es) ({string.Join(", ", missing.Select(m => m.Name))}) in {timer.Elapsed.TotalSeconds:0.0} s");
        }

        private const string DownloadableIndex = "ix_assets_downloadable";

        /// <summary>
        /// Holds only the rows the download step takes. SQLite uses it only for a query with the same condition, word
        /// for word; its columns are the condition's, or the planner prefers an index on status alone and looks up every row.
        /// </summary>
        private const string DownloadableIndexSql = $"CREATE INDEX IF NOT EXISTS {DownloadableIndex} ON assets(status, attempts, triangles, script_count) WHERE {DownloadableWhere}";

        // The table is read for at most the first of these with nothing held, and writes wait at most about the second.
        private static readonly TimeSpan IndexReadLimit = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan IndexWriteLimit = TimeSpan.FromSeconds(10);
        private readonly CancellationTokenSource closing = new();
        internal bool IsClosing => closing.IsCancellationRequested;

        /// <summary>
        /// Gives a library that has models the index its download backlog is counted from (run in the background after
        /// <see cref="Open"/>). Building it reads every row, which on the server's cold disk could take minutes, so the
        /// rows are first read on a read connection, while the library is in use, and only the build itself, by then
        /// from the file cache, makes writes wait. Without it the counts and lists are the same, only slower. Out of
        /// time, it is left to the next start; <see cref="Dispose"/> stops it. Returns what to log, if anything.
        /// </summary>
        public string? BuildDownloadableIndex() => BuildDownloadableIndex(IndexReadLimit, IndexWriteLimit);

        internal string? BuildDownloadableIndex(TimeSpan readLimit, TimeSpan writeLimit)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                bool built = Read(conn =>
                {
                    if (HasIndex(conn, DownloadableIndex)) return true;
                    ExecBounded(conn, $"SELECT COUNT(*) FROM assets NOT INDEXED WHERE {DownloadableWhere}", readLimit);
                    return false;
                });
                if (built) return null;
                var read = timer.Elapsed;
                lock (sync) ExecBounded(Db, DownloadableIndexSql, writeLimit);
                return $"built {DownloadableIndex}: {read.TotalSeconds:0.0} s reading the library, {(timer.Elapsed - read).TotalSeconds:0.0} s building it";
            }
            catch (Exception) when (IsClosing) { return null; }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
            {
                return $"{DownloadableIndex} was not built in time ({timer.Elapsed.TotalSeconds:0.0} s); the next start tries again";
            }
        }

        /// <summary>Runs a statement that is given up (SQLITE_INTERRUPT) after <paramref name="limit"/>, or when the library closes.</summary>
        private void ExecBounded(SqliteConnection conn, string sql, TimeSpan limit)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            if (limit > TimeSpan.Zero) stop.CancelAfter(limit);
            else stop.Cancel();
            using (KliveRAG.KliveRAGDb.BindDeadline(conn, stop.Token)) Exec(conn, sql);
        }

        private static bool IsEmpty(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM assets LIMIT 1";
            return cmd.ExecuteScalar() == null;
        }

        private static bool HasIndex(SqliteConnection conn, string name)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = $n";
            cmd.Parameters.AddWithValue("$n", name);
            return cmd.ExecuteScalar() != null;
        }

        private static bool HasColumn(SqliteConnection conn, string table, string column)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({table})";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public void Dispose()
        {
            closing.Cancel(); // an index being built holds the lock: it stops
            lock (sync)
            {
                if (db is { } open)
                {
                    db = null;
                    open.Dispose();
                    SqliteConnection.ClearPool(open); // a disposed connection waits in its pool with the file open
                }
            }
            // The same for the reads'; one still reading closes when it finishes.
            using var pooled = new SqliteConnection(readConnection);
            SqliteConnection.ClearPool(pooled);
        }

        private SqliteConnection Db => db ?? throw NotOpen();

        private static void Exec(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        // ─────────────── Discovery ───────────────

        /// <summary>Adds newly found assets and refreshes votes on known ones. Returns how many were new.</summary>
        public int UpsertDiscovered(IEnumerable<CreatorStoreAsset> found, string query, int priority, DateTime nowUtc)
        {
            int added = 0;
            lock (sync)
            {
                using var tx = Db.BeginTransaction();
                foreach (var a in found)
                {
                    if (!a.IsFree || a.AssetTypeId != 10) continue; // free Models only
                    using var cmd = Db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"
INSERT INTO assets (asset_id, name, description, creator_name, creator_verified, category_path, up_votes, down_votes, up_percent,
  has_scripts, script_count, triangles, mesh_parts, discovered_query, priority, discovered_utc)
VALUES ($id, $name, $desc, $creator, $verified, $cat, $up, $down, $pct, $hs, $sc, $tri, $mp, $q, $prio, $now)
ON CONFLICT(asset_id) DO UPDATE SET up_votes = excluded.up_votes, down_votes = excluded.down_votes, up_percent = excluded.up_percent,
  priority = MAX(assets.priority, excluded.priority);";
                    cmd.Parameters.AddWithValue("$id", a.AssetId);
                    cmd.Parameters.AddWithValue("$name", Clip(a.Name, 200));
                    cmd.Parameters.AddWithValue("$desc", Clip(a.Description, 1000));
                    cmd.Parameters.AddWithValue("$creator", Clip(a.CreatorName, 100));
                    cmd.Parameters.AddWithValue("$verified", a.CreatorVerified ? 1 : 0);
                    cmd.Parameters.AddWithValue("$cat", a.CategoryPath);
                    cmd.Parameters.AddWithValue("$up", a.UpVotes);
                    cmd.Parameters.AddWithValue("$down", a.DownVotes);
                    cmd.Parameters.AddWithValue("$pct", a.UpVotePercent);
                    cmd.Parameters.AddWithValue("$hs", a.HasScripts ? 1 : 0);
                    cmd.Parameters.AddWithValue("$sc", a.ScriptCount);
                    cmd.Parameters.AddWithValue("$tri", a.Triangles);
                    cmd.Parameters.AddWithValue("$mp", a.MeshPartCount);
                    cmd.Parameters.AddWithValue("$q", Clip(query, 120));
                    cmd.Parameters.AddWithValue("$prio", priority);
                    cmd.Parameters.AddWithValue("$now", Iso(nowUtc));
                    bool isNew = !Exists(a.AssetId, tx);
                    cmd.ExecuteNonQuery();
                    if (isNew)
                    {
                        added++;
                        IndexText(a.AssetId, a.Name, "", a.Description + " " + a.CategoryPath.Replace("__", " ").Replace('-', ' '), tx);
                    }
                }
                tx.Commit();
                if (added > 0) CountsChanged();
            }
            return added;
        }

        private bool Exists(long assetId, SqliteTransaction? tx = null)
        {
            using var cmd = Db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT 1 FROM assets WHERE asset_id = $id";
            cmd.Parameters.AddWithValue("$id", assetId);
            return cmd.ExecuteScalar() != null;
        }

        /// <summary>Assets that still need Roblox's thumbnail (any status before analysis).</summary>
        public List<long> NeedingThumbnails(int limit) => Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT asset_id FROM assets WHERE has_thumbnail = 0 AND status IN ('discovered','previewed','analyzed','labeled') ORDER BY priority DESC, up_votes DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", limit);
            return ReadIds(cmd);
        });

        public void SaveThumbnail(long assetId, byte[] png)
        {
            string path = ThumbnailPath(assetId);
            Core.OmniBloxStore.WriteAtomic(path, png);
            lock (sync)
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = "UPDATE assets SET has_thumbnail = 1, status = CASE WHEN status = 'discovered' THEN 'previewed' ELSE status END WHERE asset_id = $id";
                cmd.Parameters.AddWithValue("$id", assetId);
                cmd.ExecuteNonQuery();
                CountsChanged();
            }
        }

        /// <summary>
        /// The next downloads, best first: priority (what an upcoming game needs), then models that look
        /// cheap and clean (no scripts, verified creator, well liked, modest triangle count).
        /// </summary>
        public List<AssetRecord> NextForDownload(int limit) => Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            // The index is named because rows that rank the same come out in its order, and SQLite would now pick
            // ix_assets_downloadable, which holds them in another.
            cmd.CommandText = $@"
SELECT * FROM assets INDEXED BY ix_assets_counts
WHERE {DownloadableWhere}
ORDER BY priority DESC,
  (CASE WHEN has_scripts = 0 THEN 2 ELSE 0 END) + creator_verified + (CASE WHEN up_percent >= 80 AND up_votes >= 5 THEN 1 ELSE 0 END) DESC,
  up_votes DESC
LIMIT $n";
            cmd.Parameters.AddWithValue("$n", limit);
            return ReadRecords(cmd);
        });

        /// <param name="exclude">Models to skip for now (their labelling calls keep failing).</param>
        public List<AssetRecord> NextForLabel(int limit, IReadOnlyCollection<long>? exclude = null)
        {
            string notIn = NotIn(exclude);
            return Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM assets WHERE status = 'analyzed' AND placeable = 1" + notIn + " ORDER BY priority DESC, up_votes DESC LIMIT $n";
                cmd.Parameters.AddWithValue("$n", limit);
                return ReadRecords(cmd);
            });
        }

        private static string NotIn(IReadOnlyCollection<long>? exclude) => exclude is { Count: > 0 }
            ? " AND asset_id NOT IN (" + string.Join(",", exclude.Select(id => id.ToString(CultureInfo.InvariantCulture))) + ")"
            : "";

        /// <summary>
        /// Labelled models whose label was made on an older quality scale, the most used first: the
        /// labeller re-rates them when it has nothing new to do.
        /// </summary>
        /// <param name="exclude">Models to skip (re-rates that keep failing this run).</param>
        public List<AssetRecord> NextForRelabel(int limit, int scaleVersion, IReadOnlyCollection<long>? exclude = null)
        {
            if (limit <= 0) return new List<AssetRecord>();
            string notIn = NotIn(exclude);
            return Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM assets WHERE status = 'labeled' AND label_version < $v AND has_thumbnail = 1 AND renders IS NOT NULL" + notIn + " " +
                                  "ORDER BY times_used DESC, priority DESC, up_votes DESC LIMIT $n";
                cmd.Parameters.AddWithValue("$v", scaleVersion);
                cmd.Parameters.AddWithValue("$n", limit);
                return ReadRecords(cmd);
            });
        }

        /// <summary>
        /// Labelled models with a thumbnail and renders (a low label also survives rejection), from both ends
        /// of their stored quality AND of their popularity, since stored scores may all sit in the middle:
        /// what the labeller's calibration pool and reference examples are picked from.
        /// </summary>
        public List<AssetRecord> ReferenceCandidates(int each = 30) => Read(conn =>
        {
            var found = new List<AssetRecord>();
            foreach (string order in new[] { "quality DESC", "quality ASC", "creator_verified DESC, up_percent DESC", "up_percent ASC" })
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM assets WHERE label IS NOT NULL AND has_thumbnail = 1 AND renders IS NOT NULL AND status IN ('labeled','rejected') " +
                                  $"ORDER BY {order}, up_votes DESC, asset_id LIMIT $n";
                cmd.Parameters.AddWithValue("$n", each);
                foreach (var record in ReadRecords(cmd))
                    if (!found.Any(r => r.AssetId == record.AssetId)) found.Add(record);
            }
            return found;
        });

        // ─────────────── Analysis and labels ───────────────

        public void SaveAnalysis(long assetId, byte[] source, AssetAnalysis analysis, IReadOnlyList<(string View, byte[] Png)> renders, long triangles, DateTime nowUtc)
        {
            var cleanDoc = new RbxDocument();
            cleanDoc.AddRoot(analysis.Model);
            byte[] clean = RbxXmlWriter.WriteBytes(cleanDoc, RbxXmlWriter.MaxModelBytes); // refuses an outsized model before anything is saved
            Directory.CreateDirectory(FilesDirectory(assetId));
            Core.OmniBloxStore.WriteAtomic(SourcePath(assetId), source);
            Core.OmniBloxStore.WriteAtomic(CleanModelPath(assetId), clean);
            foreach (var (view, png) in renders) Core.OmniBloxStore.WriteAtomic(RenderPath(assetId, view), png);

            var m = analysis.Measurements;
            m.PerformanceCost = AssetAnalyzer.PerformanceCost(m.PartCount, triangles);
            string status = analysis.Placeable ? AssetStatus.Analyzed : AssetStatus.Rejected;
            string? reason = analysis.Placeable ? null : string.Join("; ", analysis.Problems);
            lock (sync)
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = @"
UPDATE assets SET status = $status, status_reason = $reason, attempts = 0, placeable = $placeable, size_x = $sx, size_y = $sy, size_z = $sz,
  measurements = $m, script_flags = $flags, scripts_removed = $removed, renders = $renders, analyzed_utc = $now
WHERE asset_id = $id";
                cmd.Parameters.AddWithValue("$status", status);
                cmd.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$placeable", analysis.Placeable ? 1 : 0);
                cmd.Parameters.AddWithValue("$sx", m.SizeX);
                cmd.Parameters.AddWithValue("$sy", m.SizeY);
                cmd.Parameters.AddWithValue("$sz", m.SizeZ);
                cmd.Parameters.AddWithValue("$m", JsonConvert.SerializeObject(m, Json));
                cmd.Parameters.AddWithValue("$flags", JsonConvert.SerializeObject(analysis.RemovedScripts.SelectMany(s => s.Flags).Distinct().ToList()));
                cmd.Parameters.AddWithValue("$removed", analysis.RemovedScripts.Count);
                cmd.Parameters.AddWithValue("$renders", JsonConvert.SerializeObject(renders.Select(r => r.View).ToList()));
                cmd.Parameters.AddWithValue("$now", Iso(nowUtc));
                cmd.Parameters.AddWithValue("$id", assetId);
                cmd.ExecuteNonQuery();
                CountsChanged();
            }
        }

        /// <param name="scaleVersion">The labeller's quality-scale version (AssetLabeler.ScaleVersion) the label was made on.</param>
        public void SaveLabel(long assetId, AssetLabel label, DateTime nowUtc, int scaleVersion)
        {
            lock (sync)
            {
                using var tx = Db.BeginTransaction();
                using (var cmd = Db.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE assets SET status = 'labeled', label = $label, label_version = $v, category = $cat, style = $style, quality = $q, labeled_utc = $now WHERE asset_id = $id";
                    cmd.Parameters.AddWithValue("$label", JsonConvert.SerializeObject(label, Json));
                    cmd.Parameters.AddWithValue("$v", scaleVersion);
                    cmd.Parameters.AddWithValue("$cat", label.Category.ToLowerInvariant());
                    cmd.Parameters.AddWithValue("$style", label.Style.ToLowerInvariant());
                    cmd.Parameters.AddWithValue("$q", label.Quality);
                    cmd.Parameters.AddWithValue("$now", Iso(nowUtc));
                    cmd.Parameters.AddWithValue("$id", assetId);
                    cmd.ExecuteNonQuery();
                }
                var record = GetLocked(assetId, tx);
                if (record != null)
                {
                    string colours = string.Join(" ", record.Measurements?.Colors.Select(c => c.Name) ?? Enumerable.Empty<string>());
                    string materials = string.Join(" ", record.Measurements?.Materials.Select(c => c.Material) ?? Enumerable.Empty<string>());
                    string body = string.Join(" ", new[]
                    {
                        label.Description, label.Category, label.Subcategory, label.Style, string.Join(" ", label.Themes),
                        string.Join(" ", label.GoodFor), string.Join(" ", label.PairsWith), colours, materials, record.Description,
                        record.CategoryPath.Replace("__", " ").Replace('-', ' '), record.Measurements?.Proportions ?? "",
                    });
                    IndexText(assetId, record.Name, label.What, body, tx);
                }
                tx.Commit();
                CountsChanged();
                CatalogChanged();
            }
        }

        public void MarkRejected(long assetId, string reason) => SetStatus(assetId, AssetStatus.Rejected, reason, incrementAttempts: false);

        public void MarkFailed(long assetId, string reason)
        {
            lock (sync)
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = "UPDATE assets SET attempts = attempts + 1, status_reason = $r, status = CASE WHEN attempts + 1 >= 3 THEN 'failed' ELSE status END WHERE asset_id = $id";
                cmd.Parameters.AddWithValue("$r", Clip(reason, 400));
                cmd.Parameters.AddWithValue("$id", assetId);
                cmd.ExecuteNonQuery();
                CountsChanged();
            }
        }

        private void SetStatus(long assetId, string status, string? reason, bool incrementAttempts)
        {
            lock (sync)
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = "UPDATE assets SET status = $s, status_reason = $r" + (incrementAttempts ? ", attempts = attempts + 1" : "") + " WHERE asset_id = $id";
                cmd.Parameters.AddWithValue("$s", status);
                cmd.Parameters.AddWithValue("$r", (object?)reason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$id", assetId);
                cmd.ExecuteNonQuery();
                CountsChanged();
                CatalogChanged(); // a labelled model can be rejected
            }
        }

        public void RecordUse(long assetId, string gameId, string? note)
        {
            lock (sync)
            {
                var rec = GetLocked(assetId, null);
                if (rec == null) return;
                var notes = rec.UsageNotes;
                notes.Add($"{gameId}: {note ?? "placed"}");
                if (notes.Count > 20) notes.RemoveRange(0, notes.Count - 20);
                using var cmd = Db.CreateCommand();
                cmd.CommandText = "UPDATE assets SET times_used = times_used + 1, usage_notes = $n WHERE asset_id = $id";
                cmd.Parameters.AddWithValue("$n", JsonConvert.SerializeObject(notes));
                cmd.Parameters.AddWithValue("$id", assetId);
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>Raises the download priority of assets that match what an upcoming game needs.</summary>
        public int Prioritize(string text, int priority)
        {
            string match = FtsQuery(text);
            if (match.Length == 0) return 0;
            lock (sync)
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = "UPDATE assets SET priority = MAX(priority, $p) WHERE asset_id IN (SELECT asset_id FROM assets_fts WHERE assets_fts MATCH $q LIMIT 200)";
                cmd.Parameters.AddWithValue("$p", priority);
                cmd.Parameters.AddWithValue("$q", match);
                return cmd.ExecuteNonQuery();
            }
        }

        // ─────────────── Reads ───────────────

        public AssetRecord? Get(long assetId) => Read(conn => GetOn(conn, assetId, null));

        /// <summary>
        /// Reads the whole database file once, front to back in large pieces, so that the scans after it find it in the
        /// file cache. On the server's disk (busy all day, about half a second a request) the first catalog after a start
        /// fetched its rows one page at a time in index order, beside a count and an index build doing the same: it took
        /// 34 minutes, and the index was given up every time (25 Dec 2026). Returns the bytes read; 0 when the file is
        /// too large for the memory there is, or gone.
        /// </summary>
        public long ReadAhead()
        {
            try
            {
                var file = new FileInfo(DatabasePath);
                if (!file.Exists || file.Length > GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8) return 0;
                using var handle = File.OpenHandle(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // without SequentialScan, which lets go of what was read
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ReadAheadPiece);
                try
                {
                    long at = 0;
                    while (!IsClosing)
                    {
                        int read = RandomAccess.Read(handle, buffer.AsSpan(0, ReadAheadPiece), at);
                        if (read == 0) break;
                        at += read;
                    }
                    return at;
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; } // the scans read it themselves
        }

        private const int ReadAheadPiece = 4 * 1024 * 1024;

        private AssetRecord? GetLocked(long assetId, SqliteTransaction? tx) => GetOn(Db, assetId, tx);

        private static AssetRecord? GetOn(SqliteConnection conn, long assetId, SqliteTransaction? tx)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT * FROM assets WHERE asset_id = $id";
            cmd.Parameters.AddWithValue("$id", assetId);
            return ReadRecords(cmd).FirstOrDefault();
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (DateTime Stamp, byte[] Bytes)> modelBytes = new();
        private const int MaxModelBytes = 600;
        private int prefetches;
        /// <summary>How many times models were fetched ahead (tests check that every kind of build does it).</summary>
        internal int Prefetches => Volatile.Read(ref prefetches);

        /// <summary>
        /// Fetches the files of models about to be placed, several at a time. A disk that takes half a second a request
        /// takes hardly longer for eight at once. What cannot be read is left for <see cref="LoadModel"/> to report.
        /// </summary>
        public void Prefetch(IEnumerable<long> assetIds)
        {
            Interlocked.Increment(ref prefetches);
            var wanted = assetIds.Distinct().Take(MaxModelBytes).ToList();
            var missing = wanted.Where(id => !modelBytes.ContainsKey(id)).ToList();
            // Make room first: clearing on the way would throw away what was just fetched.
            if (modelBytes.Count + missing.Count > MaxModelBytes) { modelBytes.Clear(); missing = wanted; }
            if (missing.Count < 2) return;
            Parallel.ForEach(missing, new ParallelOptions { MaxDegreeOfParallelism = 8 }, id =>
            {
                try
                {
                    Get(id);
                    Bytes(id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException) { }
            });
        }

        /// <summary>
        /// The cleaned model, ready to place (scripts and unsafe instances already removed). A fresh copy every call
        /// (the compiler moves its parts); the file's bytes are kept in memory, since a forest of 80 trees is 80
        /// loads of the same model.
        /// </summary>
        public RbxInstance? LoadModel(long assetId) => Bytes(assetId) is { } bytes ? RbxFile.Read(bytes).Roots.FirstOrDefault() : null;

        private byte[]? Bytes(long assetId)
        {
            string path = CleanModelPath(assetId);
            if (!File.Exists(path)) return null;
            var stamp = File.GetLastWriteTimeUtc(path);
            if (!modelBytes.TryGetValue(assetId, out var cached) || cached.Stamp != stamp)
            {
                cached = (stamp, File.ReadAllBytes(path));
                if (modelBytes.Count > MaxModelBytes) modelBytes.Clear();
                modelBytes[assetId] = cached;
            }
            return cached.Bytes;
        }

        public List<AssetRecord> Search(AssetSearchQuery q)
        {
            string match = FtsQuery(q.Text);
            var where = new List<string>();
            if (q.PlaceableOnly) where.Add("a.placeable = 1 AND a.status IN ('analyzed','labeled')");
            if (!string.IsNullOrWhiteSpace(q.Category)) where.Add("a.category = $cat");
            if (!string.IsNullOrWhiteSpace(q.Style)) where.Add("a.style LIKE $style");
            if (q.MinHeight is float minH) where.Add("a.size_y >= $minh");
            if (q.MaxHeight is float maxH) where.Add("a.size_y <= $maxh");
            if (q.MaxFootprint is float maxF) where.Add("MAX(a.size_x, a.size_z) <= $maxf");
            string filter = where.Count > 0 ? " AND " + string.Join(" AND ", where) : "";
            string sql = match.Length > 0
                ? $@"SELECT a.*, bm25(assets_fts, 0, 8.0, 10.0, 2.0) AS rank FROM assets_fts JOIN assets a ON a.asset_id = assets_fts.asset_id
                     WHERE assets_fts MATCH $match{filter}
                     ORDER BY rank - (a.quality * 0.35) - (CASE WHEN a.status = 'labeled' THEN 1.5 ELSE 0 END) - MIN(a.times_used, 5) * 0.2 LIMIT $n"
                : $@"SELECT a.* FROM assets a WHERE 1=1{filter} ORDER BY a.quality DESC, a.up_votes DESC LIMIT $n";
            return Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                if (match.Length > 0) cmd.Parameters.AddWithValue("$match", match);
                if (!string.IsNullOrWhiteSpace(q.Category)) cmd.Parameters.AddWithValue("$cat", q.Category.Trim().ToLowerInvariant());
                if (!string.IsNullOrWhiteSpace(q.Style)) cmd.Parameters.AddWithValue("$style", "%" + q.Style.Trim().ToLowerInvariant() + "%");
                if (q.MinHeight is float a) cmd.Parameters.AddWithValue("$minh", a);
                if (q.MaxHeight is float b) cmd.Parameters.AddWithValue("$maxh", b);
                if (q.MaxFootprint is float c) cmd.Parameters.AddWithValue("$maxf", c);
                cmd.Parameters.AddWithValue("$n", Math.Clamp(q.Limit, 1, 50));
                return ReadRecords(cmd);
            });
        }

        public List<AssetRecord> Recent(string? status, int limit, int offset = 0) => Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            // Walks ix_assets_recency / ix_assets_status_recency, so only the rows shown are read.
            cmd.CommandText = "SELECT * FROM assets" + (status == null ? "" : " WHERE status = $s") + $" ORDER BY {RecencyExpr} DESC LIMIT $n OFFSET $o";
            if (status != null) cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 200));
            cmd.Parameters.AddWithValue("$o", Math.Max(0, offset));
            return ReadRecords(cmd);
        });

        /// <summary>How many usable assets exist for a theme — the research loop's feasibility signal.</summary>
        public (long Labeled, long Analyzed, long Discovered) Coverage(string text)
        {
            string match = FtsQuery(text);
            if (match.Length == 0) return (0, 0, 0);
            return Read<(long, long, long)>(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT
  SUM(CASE WHEN a.status = 'labeled' THEN 1 ELSE 0 END),
  SUM(CASE WHEN a.status = 'analyzed' AND a.placeable = 1 THEN 1 ELSE 0 END),
  COUNT(*)
FROM assets_fts JOIN assets a ON a.asset_id = assets_fts.asset_id WHERE assets_fts MATCH $q";
                cmd.Parameters.AddWithValue("$q", match);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return (0, 0, 0);
                return (r.IsDBNull(0) ? 0 : r.GetInt64(0), r.IsDBNull(1) ? 0 : r.GetInt64(1), r.IsDBNull(2) ? 0 : r.GetInt64(2));
            });
        }

        /// <summary>
        /// The counts for a page, which must not wait: when they are behind it starts a count in the background, gives it
        /// a moment, and otherwise shows the last ones, however old, or says they are coming. The reader used to count
        /// for itself, which on the server's busy disk held overview polls for up to 9 minutes (24 Dec 2026).
        /// What decides or reports something from them reads <see cref="CurrentStats"/>.
        /// </summary>
        public LibraryStats Stats()
        {
            if (db == null) throw NotOpen();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var cached = statsCache;
                if (cached != null && cached.Version == Interlocked.Read(ref statsVersion)) return cached.Stats;
                if (EnsureCounting(haveCounts: cached != null) is not { } count) return cached!.Stats; // counted a moment ago
                var left = (cached != null ? CachedWait : ColdWait) - waited.Elapsed;
                // A wait with a limit never runs the task on this thread.
                if (left <= TimeSpan.Zero || !count.Wait(left)) return statsCache?.Stats ?? new LibraryStats { Counting = true };
                if (count.Result is { } failed)
                {
                    if (statsCache is { } kept) return kept.Stats;
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
                }
                // Counted, but perhaps from before the last write: look again.
            }
        }

        /// <summary>
        /// The count in progress for the pages, or a new one; null when there are counts to show and the last was made too
        /// short a time ago. Its result is what went wrong, if anything.
        /// </summary>
        private Task<Exception?>? EnsureCounting(bool haveCounts)
        {
            lock (countStart)
            {
                if (counting is { IsCompleted: false }) return counting;
                // Zero means no gap at all (tests).
                var gap = MinCountGap > TimeSpan.Zero && lastCountTook > MinCountGap ? lastCountTook : MinCountGap;
                if (haveCounts && sinceCount.IsRunning && sinceCount.Elapsed < gap) return null;
                return counting = Task.Run(CountIfBehind);
            }
        }

        private Exception? CountIfBehind()
        {
            try
            {
                lock (countGate)
                {
                    // Background work may have counted while this waited for its turn.
                    if (statsCache is not { } cached || cached.Version != Interlocked.Read(ref statsVersion)) Count();
                }
                return null;
            }
            catch (Exception ex)
            {
                if (!IsClosing)
                {
                    try { CountFailed?.Invoke(ex); } catch (Exception) { } // a log that fails must not hide the count's own error
                }
                return ex;
            }
        }

        /// <summary>
        /// The counts with every write in them that finished before this call: it waits for a count in progress, and
        /// counts again when that one began too early. Never "counting". For background work (the harvester, agents'
        /// tools), which can wait: the harvester steers by its own last write.
        /// </summary>
        public LibraryStats CurrentStats()
        {
            long finished = Interlocked.Read(ref statsVersion);
            if (statsCache is { } cached && cached.Version >= finished) return cached.Stats;
            lock (countGate)
            {
                return statsCache is { } waitedFor && waitedFor.Version >= finished ? waitedFor.Stats : Count().Stats;
            }
        }

        /// <summary>
        /// Counts on a connection of its own and keeps the result; call it holding countGate. The version is read before
        /// the count starts: writers bump it after their commit, so the counts hold at least every write up to it, and
        /// one that lands meanwhile leaves them behind the version, to be counted again by the next reader.
        /// </summary>
        private StatsSnapshot Count()
        {
            long version = Interlocked.Read(ref statsVersion);
            var took = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var fresh = new StatsSnapshot(version, Read(ComputeStats));
                statsCache = fresh;
                return fresh;
            }
            finally
            {
                // A count that failed counts too: a disk in trouble is not asked again at once.
                lock (countStart)
                {
                    lastCountTook = took.Elapsed;
                    sinceCount.Restart();
                }
            }
        }

        private static LibraryStats ComputeStats(SqliteConnection conn)
        {
            var stats = new LibraryStats();
            // One read transaction, so every figure is of the same moment. Deferred: this connection cannot write.
            using var tx = conn.BeginTransaction(deferred: true);
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT status, COUNT(*) FROM assets GROUP BY status";
                using var r = cmd.ExecuteReader();
                while (r.Read()) stats.ByStatus[r.GetString(0)] = r.GetInt64(1);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT COUNT(*), SUM(placeable) FROM assets";
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    stats.Total = r.GetInt64(0);
                    stats.Placeable = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                }
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT category, COUNT(*) FROM assets WHERE status = 'labeled' AND category <> '' GROUP BY category ORDER BY COUNT(*) DESC LIMIT 12";
                using var r = cmd.ExecuteReader();
                while (r.Read()) stats.TopCategories.Add(new CategoryCount(r.GetString(0), r.GetInt64(1)));
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"SELECT COUNT(*) FROM assets WHERE {DownloadableWhere}";
                stats.Downloadable = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"SELECT MAX({RecencyExpr}) FROM assets";
                stats.NewestUtc = ParseIso(cmd.ExecuteScalar() as string);
            }
            return stats;
        }

        /// <summary>Works the counts out ahead of the first reader (run in the background right after <see cref="Open"/>).</summary>
        public void WarmStats()
        {
            if (statsCache != null) return;
            lock (countGate)
            {
                if (statsCache == null) Count();
            }
        }

        /// <summary>
        /// Start-up: reads the file ahead (<paramref name="readAhead"/>), then counts, in the background. From the moment
        /// this returns until the count is done, pages wait for it instead of starting a count of their own beside the
        /// read-ahead; background work (<see cref="CurrentStats"/>) still counts for itself. A read-ahead that fails is
        /// reported to <see cref="CountFailed"/> and the count goes on without it. The result is what went wrong with the count, if anything.
        /// </summary>
        public Task<Exception?> WarmStatsAfter(Action readAhead)
        {
            lock (countStart)
            {
                return counting = Task.Run(() =>
                {
                    try { readAhead(); }
                    catch (Exception ex)
                    {
                        try { CountFailed?.Invoke(ex); } catch (Exception) { }
                    }
                    return CountIfBehind();
                });
            }
        }

        /// <summary>The query plan SQLite picks for a read (tests check the dashboard's reads use an index).</summary>
        internal string ExplainRecent(string? status)
        {
            lock (sync)
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = "EXPLAIN QUERY PLAN SELECT * FROM assets" + (status == null ? "" : " WHERE status = $s") + $" ORDER BY {RecencyExpr} DESC LIMIT 60 OFFSET 0";
                if (status != null) cmd.Parameters.AddWithValue("$s", status);
                return ReadPlan(cmd);
            }
        }

        internal string ExplainStats()
        {
            lock (sync)
            {
                var plans = new List<string>();
                foreach (string sql in new[]
                {
                    "SELECT status, COUNT(*) FROM assets GROUP BY status",
                    "SELECT COUNT(*), SUM(placeable) FROM assets",
                    "SELECT category, COUNT(*) FROM assets WHERE status = 'labeled' AND category <> '' GROUP BY category ORDER BY COUNT(*) DESC LIMIT 12",
                    $"SELECT COUNT(*) FROM assets WHERE {DownloadableWhere}",
                    $"SELECT MAX({RecencyExpr}) FROM assets",
                })
                {
                    using var cmd = Db.CreateCommand();
                    cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
                    plans.Add(ReadPlan(cmd));
                }
                return string.Join("\n", plans);
            }
        }

        private static string ReadPlan(SqliteCommand cmd)
        {
            var lines = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) lines.Add(r.GetString(r.FieldCount - 1));
            return string.Join("\n", lines);
        }

        /// <summary>Runs <paramref name="work"/> while holding the library lock (tests stand in for a long harvest or scan).</summary>
        internal void HoldLockFor(Action work)
        {
            lock (sync) work();
        }

        /// <summary>Runs <paramref name="work"/> as if it were a count in progress (tests stand in for a slow one).</summary>
        internal void HoldCountsFor(Action work)
        {
            lock (countGate) work();
        }

        // ─────────────── helpers ───────────────

        private void IndexText(long assetId, string name, string what, string body, SqliteTransaction? tx)
        {
            using (var del = Db.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM assets_fts WHERE asset_id = $id";
                del.Parameters.AddWithValue("$id", assetId);
                del.ExecuteNonQuery();
            }
            using var ins = Db.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO assets_fts (asset_id, name, what, body) VALUES ($id, $name, $what, $body)";
            ins.Parameters.AddWithValue("$id", assetId);
            ins.Parameters.AddWithValue("$name", name);
            ins.Parameters.AddWithValue("$what", what);
            ins.Parameters.AddWithValue("$body", Clip(body, 4000));
            ins.ExecuteNonQuery();
        }

        /// <summary>Free text → an FTS5 query: every word as a prefix term, any of them may match (bm25 ranks).</summary>
        internal static string FtsQuery(string text)
        {
            var words = new List<string>();
            var current = new StringBuilder();
            foreach (char ch in (text ?? "").ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) current.Append(ch);
                else if (current.Length > 0) { words.Add(current.ToString()); current.Clear(); }
            }
            if (current.Length > 0) words.Add(current.ToString());
            var stop = new HashSet<string> { "a", "an", "the", "of", "and", "or", "with", "for", "to", "in", "on", "about", "studs", "stud", "tall", "big", "small" };
            var terms = words.Where(w => w.Length > 1 && !stop.Contains(w)).Distinct().Take(12).Select(w => $"\"{w}\"*").ToList();
            return string.Join(" OR ", terms);
        }

        private static List<long> ReadIds(SqliteCommand cmd)
        {
            var ids = new List<long>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt64(0));
            return ids;
        }

        private static List<AssetRecord> ReadRecords(SqliteCommand cmd)
        {
            var list = new List<AssetRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string? S(string col) { int i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : r.GetString(i); }
                long L(string col) { int i = r.GetOrdinal(col); return r.IsDBNull(i) ? 0 : r.GetInt64(i); }
                var rec = new AssetRecord
                {
                    AssetId = L("asset_id"),
                    Name = S("name") ?? "",
                    Description = S("description") ?? "",
                    CreatorName = S("creator_name") ?? "",
                    CreatorVerified = L("creator_verified") == 1,
                    CategoryPath = S("category_path") ?? "",
                    UpVotes = L("up_votes"),
                    DownVotes = L("down_votes"),
                    UpVotePercent = (int)L("up_percent"),
                    HasScripts = L("has_scripts") == 1,
                    ScriptCount = (int)L("script_count"),
                    Triangles = L("triangles"),
                    MeshParts = (int)L("mesh_parts"),
                    Status = S("status") ?? AssetStatus.Discovered,
                    StatusReason = S("status_reason"),
                    Attempts = (int)L("attempts"),
                    Placeable = L("placeable") == 1,
                    ScriptsRemoved = (int)L("scripts_removed"),
                    HasThumbnail = L("has_thumbnail") == 1,
                    LabelVersion = (int)L("label_version"),
                    TimesUsed = (int)L("times_used"),
                    DiscoveredQuery = S("discovered_query") ?? "",
                    Priority = (int)L("priority"),
                    DiscoveredUtc = ParseIso(S("discovered_utc")) ?? DateTime.MinValue,
                    AnalyzedUtc = ParseIso(S("analyzed_utc")),
                    LabeledUtc = ParseIso(S("labeled_utc")),
                };
                if (S("measurements") is string m) rec.Measurements = JsonConvert.DeserializeObject<AssetMeasurements>(m);
                if (S("script_flags") is string f) rec.ScriptFlags = JsonConvert.DeserializeObject<List<string>>(f) ?? new();
                if (S("label") is string l) rec.Label = JsonConvert.DeserializeObject<AssetLabel>(l);
                if (S("renders") is string rs) rec.Renders = JsonConvert.DeserializeObject<List<string>>(rs) ?? new();
                if (S("usage_notes") is string u) rec.UsageNotes = JsonConvert.DeserializeObject<List<string>>(u) ?? new();
                list.Add(rec);
            }
            return list;
        }

        private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        // RoundtripKind cannot be combined with AdjustToUniversal; parse the round-trip form, then normalise.
        private static DateTime? ParseIso(string? s) =>
            s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d.ToUniversalTime() : null;

        private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
    }
}
