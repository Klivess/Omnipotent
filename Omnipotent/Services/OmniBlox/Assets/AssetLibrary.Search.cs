using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Omnipotent.Services.OmniBlox.Assets
{
    /// <summary>
    /// What a text search needs of every model, in memory. The search used to join each model that matched any of its
    /// words to its whole row (2-4 KB, the JSON columns included) just to rank it and keep sixteen: thousands of single
    /// reads, 3 to 94 s on the server's busy disk once Windows had dropped the file from its cache (26 Dec 2026). And the
    /// text index cannot find a row by its model's id, so every new or labelled model read all of it, with the library locked.
    ///
    /// Source of truth: library.db. The only writer is this class's own connection, and SQLite itself reports each row
    /// that connection changes (<see cref="WatchWrites"/>), so no writer has to remember to. A reported row is read
    /// again by the next search, or a second later in the background; there is no other age limit. Until
    /// <see cref="LoadSearch"/> has run, searches use the database alone.
    /// </summary>
    public sealed partial class AssetLibrary
    {
        private sealed record RankRow(string Status, bool Placeable, double Quality, long TimesUsed, string Category, string Style, double? X, double? Y, double? Z);

        private const string RankColumns = "status, placeable, quality, times_used, category, style, size_x, size_y, size_z";
        private readonly ConcurrentDictionary<long, RankRow> ranks = new();
        // Changed since ranks was read: the model, and which change it was.
        private readonly ConcurrentDictionary<long, long> changed = new();
        // The last change of every model changed since the start: what a search must read again if it came while it ran.
        private readonly ConcurrentDictionary<long, long> lastChange = new();
        // Where a model's text is in assets_fts, and whose text a row is. Written inside the writer's transaction, so an
        // entry can be ahead of the database, or wrong after a rollback: IndexText checks the first before using it, and a
        // row that is committed always had its owner noted by the insert that made it.
        private readonly ConcurrentDictionary<long, long> textRowOf = new(), textOwner = new();
        private readonly ConcurrentDictionary<string, string> sameText = new(StringComparer.Ordinal);
        private SQLitePCL.strdelegate_update? writeWatcher; // SQLite holds only a pointer to it
        private long changeCount;
        private int refreshing;
        private volatile bool searchLoaded;

        /// <summary>Whether searches are ranked from memory (tests compare both ways).</summary>
        internal bool SearchLoaded { get => searchLoaded; set => searchLoaded = value; }
        /// <summary>Changed models the memory has not taken in yet.</summary>
        internal int SearchChangesWaiting => changed.Count;
        /// <summary>Called where a write could come between a search's steps: "marks", then "matching" (tests write there).</summary>
        internal Action<string>? DuringSearch { get; set; }

        private void WatchWrites(SqliteConnection conn)
        {
            writeWatcher = (_, _, _, table, rowid) =>
            {
                if (table != "assets") return;
                long change = Volatile.Read(ref changeCount) + 1; // one connection, one writer at a time
                lastChange[rowid] = change;
                changed[rowid] = change;
                Volatile.Write(ref changeCount, change); // last: who reads this number finds the marks up to it
                if (searchLoaded) RefreshSoon();
            };
            SQLitePCL.raw.sqlite3_update_hook(conn.Handle, writeWatcher, null);
        }

        /// <summary>Reads what searches need into memory (run in the background after <see cref="ReadAhead"/>). Returns what to log.</summary>
        public string? LoadSearch()
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            bool oneRowEach = Read(conn =>
            {
                using var tx = conn.BeginTransaction(deferred: true);
                var rowOf = new Dictionary<long, long>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT rowid, asset_id FROM assets_fts";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        if (IsClosing) return false;
                        long row = r.GetInt64(0), asset = r.GetInt64(1);
                        if (!rowOf.TryAdd(asset, row)) return false; // nothing noted: a new label then deletes both by model id
                    }
                }
                foreach (var (asset, row) in rowOf)
                {
                    // What a writer noted meanwhile is newer.
                    textOwner.TryAdd(row, asset);
                    textRowOf.TryAdd(asset, row);
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = $"SELECT {RankColumns}, asset_id FROM assets NOT INDEXED";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        if (IsClosing) return false;
                        ranks[r.GetInt64(9)] = ReadRank(r); // rows changed since are in `changed`, which nobody empties before searchLoaded
                    }
                }
                return true;
            });
            if (IsClosing) return null;
            if (!oneRowEach) return "a model has two rows in the text index; searches keep reading the database";
            searchLoaded = true;
            if (!changed.IsEmpty) RefreshSoon();
            return $"{ranks.Count:N0} models ready to search in {timer.ElapsedMilliseconds} ms";
        }

        private RankRow ReadRank(SqliteDataReader r)
        {
            string Same(string s) => sameText.GetOrAdd(s, s);
            double? Size(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
            return new(Same(r.GetString(0)), r.GetInt64(1) == 1, r.GetDouble(2), r.GetInt64(3), Same(r.GetString(4)), Same(r.GetString(5)), Size(6), Size(7), Size(8));
        }

        private Dictionary<long, RankRow?> ReadRanks(SqliteConnection conn, SqliteTransaction tx, IEnumerable<long> ids)
        {
            var read = new Dictionary<long, RankRow?>();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT {RankColumns} FROM assets WHERE asset_id = $id";
            var id = cmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (long asset in ids)
            {
                id.Value = asset;
                using var r = cmd.ExecuteReader();
                read[asset] = r.Read() ? ReadRank(r) : null;
            }
            return read;
        }

        /// <summary>
        /// The changed models as they are in <paramref name="tx"/>, which must not have read anything yet. They are kept only
        /// when nobody was writing: a change is reported before it is committed, and a reader then still sees the old row.
        /// </summary>
        private Dictionary<long, RankRow?> TakeInChanges(SqliteConnection conn, SqliteTransaction tx, bool forSearch = false)
        {
            if (changed.IsEmpty) { if (forSearch) DuringSearch?.Invoke("marks"); return new(); }
            bool committed = Monitor.TryEnter(sync);
            KeyValuePair<long, long>[] marks;
            try { marks = changed.ToArray(); }
            finally { if (committed) Monitor.Exit(sync); }
            if (forSearch) DuringSearch?.Invoke("marks");
            var rows = ReadRanks(conn, tx, marks.Select(m => m.Key));
            if (committed)
                lock (ranks)
                    foreach (var mark in marks)
                    {
                        // Changed again, or already taken in by another reader: theirs is newer.
                        if (!changed.TryGetValue(mark.Key, out long now) || now != mark.Value) continue;
                        if (rows[mark.Key] is { } row) ranks[mark.Key] = row;
                        else ranks.TryRemove(mark.Key, out _);
                        changed.TryRemove(mark);
                    }
            return rows;
        }

        // Takes the changes in while their rows are still in the file cache, so that a search finds few.
        private void RefreshSoon()
        {
            if (Interlocked.CompareExchange(ref refreshing, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!changed.IsEmpty)
                    {
                        await Task.Delay(1000, closing.Token);
                        Read(conn =>
                        {
                            using var tx = conn.BeginTransaction(deferred: true);
                            return TakeInChanges(conn, tx).Count;
                        });
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or SqliteException) { } // the next search reads them
                finally { Volatile.Write(ref refreshing, 0); }
            });
        }

        /// <summary>The models whose text matches, with their rank and what decides whether they count.</summary>
        private List<(long Asset, double Rank, RankRow Row)> Matches(SqliteConnection conn, SqliteTransaction tx, string match)
        {
            long before = Volatile.Read(ref changeCount);
            var fresh = TakeInChanges(conn, tx, forSearch: true);
            var found = new List<(long Asset, double Rank, RankRow? Row)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                // The text index's own rank, as in Search: inside its ORDER BY sum, "rank" is this column, not the weighted value of that name.
                cmd.CommandText = "SELECT rowid, rank FROM assets_fts WHERE assets_fts MATCH $match";
                cmd.Parameters.AddWithValue("$match", match);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (found.Count == 0) DuringSearch?.Invoke("matching");
                    if (!textOwner.TryGetValue(r.GetInt64(0), out long asset)) throw new InvalidOperationException("A text row of the asset library has no model.");
                    if (!fresh.TryGetValue(asset, out var row)) ranks.TryGetValue(asset, out row);
                    found.Add((asset, r.GetDouble(1), row));
                }
            }
            // Written to while this ran: `ranks` may be ahead of this transaction for those models, or behind it. It decides.
            if (Volatile.Read(ref changeCount) != before)
            {
                var matched = found.Select(m => m.Asset).ToHashSet();
                var asHere = ReadRanks(conn, tx, lastChange.Where(c => c.Value > before && matched.Contains(c.Key)).Select(c => c.Key).ToList());
                for (int i = 0; i < found.Count; i++)
                    if (asHere.TryGetValue(found[i].Asset, out var row)) found[i] = (found[i].Asset, found[i].Rank, row);
            }
            return found.Where(m => m.Row != null).Select(m => (m.Asset, m.Rank, m.Row!)).ToList();
        }

        // SQLite's LIKE has wildcards and folds only ASCII letters: such a style is left to it.
        private static bool PlainStyle(string? style) => string.IsNullOrWhiteSpace(style) || style.All(c => c < 128 && c is not ('%' or '_'));

        private List<AssetRecord> SearchFromMemory(AssetSearchQuery q, string match) => Read(conn =>
        {
            using var tx = conn.BeginTransaction(deferred: true); // one state of the library for the ranking and the rows
            string? category = string.IsNullOrWhiteSpace(q.Category) ? null : q.Category.Trim().ToLowerInvariant();
            string? style = string.IsNullOrWhiteSpace(q.Style) ? null : q.Style.Trim();
            // The same filters and the same sum, in the same order, as the query in Search.
            var best = Matches(conn, tx, match)
                .Where(m => (!q.PlaceableOnly || m.Row.Placeable && (m.Row.Status is AssetStatus.Analyzed or AssetStatus.Labeled))
                    && (category == null || m.Row.Category == category)
                    && (style == null || m.Row.Style.Contains(style, StringComparison.OrdinalIgnoreCase))
                    && (q.MinHeight is not float minH || m.Row.Y >= minH)
                    && (q.MaxHeight is not float maxH || m.Row.Y <= maxH)
                    && (q.MaxFootprint is not float maxF || m.Row.X is double x && m.Row.Z is double z && Math.Max(x, z) <= maxF))
                .OrderBy(m => m.Rank - m.Row.Quality * 0.35 - (m.Row.Status == AssetStatus.Labeled ? 1.5 : 0) - Math.Min(m.Row.TimesUsed, 5) * 0.2)
                .Take(Math.Clamp(q.Limit, 1, 50)).Select(m => m.Asset).ToList();
            if (best.Count == 0) return new List<AssetRecord>();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT * FROM assets WHERE asset_id IN ({string.Join(",", best.Select(id => id.ToString(CultureInfo.InvariantCulture)))})";
            var rows = ReadRecords(cmd).ToDictionary(r => r.AssetId);
            return best.Select(id => rows[id]).ToList();
        });

        private (long Labeled, long Analyzed, long Discovered) CoverageFromMemory(string match) => Read(conn =>
        {
            using var tx = conn.BeginTransaction(deferred: true);
            var found = Matches(conn, tx, match);
            return ((long)found.Count(m => m.Row.Status == AssetStatus.Labeled),
                (long)found.Count(m => m.Row.Status == AssetStatus.Analyzed && m.Row.Placeable), (long)found.Count);
        });

        /// <param name="isNew">The model was not in the library, so it has no text yet.</param>
        private void IndexText(long assetId, string name, string what, string body, SqliteTransaction? tx, bool isNew = false)
        {
            bool known = textRowOf.TryGetValue(assetId, out long row);
            if (known)
            {
                using var check = Db.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT asset_id FROM assets_fts WHERE rowid = $row";
                check.Parameters.AddWithValue("$row", row);
                known = check.ExecuteScalar() is long owner && owner == assetId;
            }
            if (known || !isNew && !(searchLoaded && !textRowOf.ContainsKey(assetId)))
            {
                using var del = Db.CreateCommand();
                del.Transaction = tx;
                // By model id it reads the whole text index: only for a row nobody has noted.
                del.CommandText = known ? "DELETE FROM assets_fts WHERE rowid = $id" : "DELETE FROM assets_fts WHERE asset_id = $id";
                del.Parameters.AddWithValue("$id", known ? row : assetId);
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
            long added = SQLitePCL.raw.sqlite3_last_insert_rowid(Db.Handle);
            textOwner[added] = assetId;
            textRowOf[assetId] = added;
        }
    }
}
