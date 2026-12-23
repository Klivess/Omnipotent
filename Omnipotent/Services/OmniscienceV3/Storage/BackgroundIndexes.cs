using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Services.OmniscienceV3.Storage
{
    /// <summary>An index built behind the start. <paramref name="Replaces"/> is the older index it makes needless;
    /// <paramref name="Key"/> is what the table's rows are stored in order of.</summary>
    public sealed record BackgroundIndex(string Store, string Table, string Name, string Definition, string? Replaces = null, string Key = "rowid");

    /// <summary>
    /// Indexes that change how fast an answer is found and never what it is, on tables that are already large. A migration
    /// would build them while the engine still says "Starting"; these are built once the kernel is online.
    /// <para>While one is being built, reads go on and the other writes of that file wait, so a build is held to
    /// <see cref="LongestHold"/>: the table is first read without any lock, which leaves it in the system's file cache, and a
    /// build that still takes longer is stopped and undone. A shutdown stops one the same way. Two steps cannot be stopped
    /// part-way, the sort of the rows and the commit; both grow with the table, which <see cref="MaxRows"/> bounds. The
    /// replaced index is dropped in a write of its own once the new one is committed, so there is always one of the two.</para>
    /// <para>What exists is read from the file, not from a ledger: a restored older file gets its indexes too. A build that
    /// fails or takes too long is tried at <see cref="MaxTries"/> starts and then left; everything works without it.</para>
    /// </summary>
    public static class BackgroundIndexes
    {
        public static IReadOnlyList<BackgroundIndex> All { get; } = new[]
        {
            // Who Klives is was found by walking the persons in id order until one was him.
            new BackgroundIndex("corpus", "persons", "ix_persons_self", "persons(person_id) WHERE is_self=1"),
            // What others did towards one person: the old index only named the rows, each in another person's part of the table.
            new BackgroundIndex("intel", "rollup_pair_day", "ix_rollup_pair_partner_sums",
                "rollup_pair_day(partner_id, day, person_id, replies, mentions, dm_msgs, reactions)", Replaces: "ix_rollup_pair_partner", Key: "person_id, partner_id, day"),
            // The review pages order ties by id downwards; the old indexes had the id upwards, so a page read and sorted all of
            // a priority (or probability) that many items share.
            new BackgroundIndex("intel", "kn_review_items", "ix_kn_review_page", "kn_review_items(state, priority DESC, item_id DESC)", Replaces: "ix_kn_review_open"),
            new BackgroundIndex("intel", "kn_identity_links", "ix_kn_links_page", "kn_identity_links(verdict, probability DESC, link_id DESC)", Replaces: "ix_kn_links_verdict"),
        };

        /// <summary>The longest one build may keep the other writes of its file waiting before it is stopped.</summary>
        internal static TimeSpan LongestHold { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>A table with more rows than this is left as it is: the stores sort in memory (temp_store=MEMORY), which for
        /// the widest of these indexes is in the order of 150 bytes a row, so about 150 MB at the limit while it is built.</summary>
        internal static int MaxRows { get; set; } = 1_000_000;

        /// <summary>At how many starts a build that fails or takes too long is tried.</summary>
        internal const int MaxTries = 3;

        /// <summary>The failed tries of each index, kept over restarts. Deleting the file has them all tried again.</summary>
        internal const string TriesFile = "index-builds.json";

        private const int WalkStep = 5_000;

        /// <summary>Builds what is missing. One that fails is logged and tried again at the next start; its reads stay as slow as they were.</summary>
        public static async Task EnsureAsync(OmniscienceStores stores, Action<string> log, Action<string, Exception?> logError, CancellationToken ct = default)
        {
            // The reads below stop with the token and stand back while a request is being answered, as a job's do.
            AmbientCancellation.Set(ct);
            string triesPath = Path.Combine(stores.Paths.Root, TriesFile);
            var tries = LoadTries(triesPath, logError);
            foreach (var index in All)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var store = stores.All.First(s => s.Name == index.Store);
                    bool built, old;
                    using (var c = store.OpenRead())
                    {
                        bool Has(string type, string name) => c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type=$t AND name=$n", ("$t", type), ("$n", name)) > 0;
                        // A build without the module that owns the table has nothing to index.
                        if (!Has("table", index.Table)) continue;
                        built = Has("index", index.Name);
                        old = index.Replaces != null && Has("index", index.Replaces);
                    }
                    if (built && !old) continue;
                    if (tries.GetValueOrDefault(index.Name) >= MaxTries)
                    {
                        log($"[OmniscienceV3] index {index.Name} of {index.Store}.db is left out: it could not be finished at {MaxTries} starts. Its pages give the same answers, only slower. Delete {triesPath} to have it tried again.");
                        continue;
                    }
                    if (!built)
                    {
                        using (var c = store.OpenRead())
                        {
                            if (c.Scalar<long>(null, $"SELECT COUNT(*) FROM (SELECT 1 FROM {index.Table} LIMIT {MaxRows + 1L})") > MaxRows)
                            {
                                log(FormattableString.Invariant($"[OmniscienceV3] index {index.Name} of {index.Store}.db is not built: {index.Table} has more than {MaxRows:N0} rows, which would be sorted in memory. Its pages give the same answers, only slower."));
                                continue;
                            }
                            ReadTable(c, index);
                        }
                        long began = 0;
                        await store.WriteAloneAsync((c, tx) =>
                        {
                            began = Stopwatch.GetTimestamp();
                            ExecWithin(c, tx, $"CREATE INDEX IF NOT EXISTS {index.Name} ON {index.Definition}", LongestHold, ct);
                            return true;
                        }, ct).ConfigureAwait(false);
                        // From the first step to the commit: how long the file's other writes waited.
                        log(FormattableString.Invariant($"[OmniscienceV3] index {index.Name} of {index.Store}.db built; it held the writer for {Stopwatch.GetElapsedTime(began).TotalSeconds:0.0} s."));
                    }
                    if (old)
                    {
                        // Dropping an index reads all of it, in one step that cannot be stopped: that is done without the lock first.
                        using (var c = store.OpenRead())
                        {
                            string first = c.Scalar<string>(null, "SELECT name FROM pragma_index_info($i) WHERE seqno=0", ("$i", index.Replaces))!;
                            c.Scalar<long?>(null, $"SELECT SUM(LENGTH({first})) FROM {index.Table} INDEXED BY {index.Replaces}");
                        }
                        await store.WriteAloneAsync((c, tx) => c.Exec(tx, $"DROP INDEX IF EXISTS {index.Replaces}"), ct).ConfigureAwait(false);
                    }
                    if (tries.Remove(index.Name)) SaveTries(triesPath, tries, logError);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    int failed = tries[index.Name] = tries.GetValueOrDefault(index.Name) + 1;
                    SaveTries(triesPath, tries, logError);
                    logError($"[OmniscienceV3] index {index.Name} of {index.Store}.db could not be finished (try {failed} of {MaxTries}); " +
                             (failed < MaxTries ? "it is tried again at the next start." : "it is left out from now on, and its pages stay as slow as they were."), ex);
                }
            }
        }

        /// <summary>Reads the table once, a few thousand rows at a time so that no snapshot is held for long.</summary>
        private static void ReadTable(SqliteConnection c, BackgroundIndex index)
        {
            int keys = index.Key.Split(',').Length;
            var last = Array.Empty<(string, object?)>();
            do
            {
                last = c.Query(null, ReadSql(index, first: last.Length == 0),
                    r => Enumerable.Range(0, keys).Select(i => ("$k" + i, (object?)r.GetValue(i))).ToArray(), last).FirstOrDefault() ?? Array.Empty<(string, object?)>();
            }
            while (last.Length > 0);
        }

        /// <summary>Steps over the next rows in the order they are stored in and returns the last of them, or none at the end of
        /// the table. All columns are asked for, so that SQLite walks the table itself and not an index of it.</summary>
        internal static string ReadSql(BackgroundIndex index, bool first)
        {
            string after = string.Join(", ", index.Key.Split(',').Select((_, i) => "$k" + i));
            return $"SELECT {index.Key}, * FROM {index.Table}{(first ? "" : $" WHERE ({index.Key}) > ({after})")} ORDER BY {index.Key} LIMIT 1 OFFSET {WalkStep - 1}";
        }

        /// <summary>
        /// Runs one writing statement that is stopped when <paramref name="limit"/> has passed or <paramref name="ct"/> is
        /// cancelled. A stopped statement takes its whole transaction with it: only for <see cref="SqliteStore.WriteAloneAsync"/>.
        /// </summary>
        internal static void ExecWithin(SqliteConnection c, SqliteTransaction tx, string sql, TimeSpan limit, CancellationToken ct)
        {
            const int everySteps = 1_000, interrupted = 9; // SQLITE_INTERRUPT
            long began = Stopwatch.GetTimestamp();
            SQLitePCL.raw.sqlite3_progress_handler(c.Handle!, everySteps, _ => ct.IsCancellationRequested || Stopwatch.GetElapsedTime(began) >= limit ? 1 : 0, null);
            try
            {
                c.Exec(tx, sql);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == interrupted)
            {
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException(FormattableString.Invariant($"Stopped after {Stopwatch.GetElapsedTime(began).TotalSeconds:0.0} s, so that the other writes could go on."), ex);
            }
            finally
            {
                // The connection is the writer's: no later write may meet this handler.
                SQLitePCL.raw.sqlite3_progress_handler(c.Handle!, 0, null, null);
            }
        }

        private static Dictionary<string, int> LoadTries(string path, Action<string, Exception?> logError)
        {
            try
            {
                if (File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) ?? new();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logError($"[OmniscienceV3] {path} could not be read; the index builds are counted from the start again.", ex);
            }
            return new();
        }

        private static void SaveTries(string path, Dictionary<string, int> tries, Action<string, Exception?> logError)
        {
            try
            {
                File.WriteAllText(path + ".new", JsonSerializer.Serialize(tries));
                File.Move(path + ".new", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logError($"[OmniscienceV3] {path} could not be written; a failed index build is not counted.", ex);
            }
        }
    }
}
