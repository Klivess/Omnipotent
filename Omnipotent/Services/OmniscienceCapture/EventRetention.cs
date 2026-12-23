using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.OmniscienceCapture
{
    /// <summary>
    /// Prunes the capture database's high-volume event streams once a day. Omniscience v3 has copied an event long
    /// before it is old enough to go.
    /// </summary>
    public class EventRetention
    {
        private readonly OmniscienceCapture service;
        private readonly OmniscienceDb db;
        private const int PruneBatchSize = 2000;

        public EventRetention(OmniscienceCapture service, OmniscienceDb db)
        {
            this.service = service;
            this.db = db;
        }

        /// <summary>Prunes daily until cancelled, first five minutes after the start unless the last run was within the day.</summary>
        public async Task RunAsync(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
            while (true)
            {
                var wait = Every;
                try { wait = await PruneEventsAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] Pruning old events failed"); }
                await Task.Delay(wait, ct);
            }
        }

        // ── Retention: presence/typing are high-volume; aggregates persist in modules ──
        /// <summary>Prunes if it is time to, and returns how long to wait until the next run.</summary>
        private async Task<TimeSpan> PruneEventsAsync(CancellationToken ct)
        {
            int retentionDays = Math.Clamp(await service.IntSettingAsync("OmniscienceEventRetentionDays", 365), 30, 3650);
            // message_deletes is the deleted-message archive: 0 keeps it for good.
            int deletedDays = await service.IntSettingAsync("OmniscienceDeletedMessageRetentionDays", 0);
            var left = UntilDue(db, retentionDays, deletedDays);
            if (left > TimeSpan.Zero) return left;
            foreach (var (table, days, n) in await PruneEventsAsync(db, retentionDays, deletedDays, ct))
                if (n > 0) _ = service.ServiceLog($"[OmniscienceCapture] Pruned {n} rows from {table} (retention {days}d).");
            await NoteFinishedAsync(db, retentionDays, deletedDays, ct);
            return Every;
        }

        private static readonly TimeSpan Every = TimeSpan.FromHours(24);

        /// <summary>The row of omniscience_meta that says when a run last finished and with which settings. Only
        /// <see cref="NoteFinishedAsync"/> writes it, after a run that went through every table.</summary>
        private const string FinishedKey = "event_retention.finished";

        private static string Settings(int retentionDays, int deletedMessageDays) => $"{retentionDays}/{deletedMessageDays}";

        /// <summary>How long until the events are due to be pruned: zero when no run with these settings finished within the
        /// day (or it says it finished in the future: the clock was set back).</summary>
        internal static TimeSpan UntilDue(OmniscienceDb db, int retentionDays, int deletedMessageDays)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM omniscience_meta WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", FinishedKey);
            var parts = (cmd.ExecuteScalar() as string)?.Split(' ');
            if (parts is not { Length: 2 } || parts[1] != Settings(retentionDays, deletedMessageDays) || !long.TryParse(parts[0], out long finishedMs)) return TimeSpan.Zero;
            long ago = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - finishedMs;
            return ago >= 0 && ago < (long)Every.TotalMilliseconds ? Every - TimeSpan.FromMilliseconds(ago) : TimeSpan.Zero;
        }

        internal static async Task NoteFinishedAsync(OmniscienceDb db, int retentionDays, int deletedMessageDays, CancellationToken ct)
        {
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO omniscience_meta(key, value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                cmd.Parameters.AddWithValue("$k", FinishedKey);
                cmd.Parameters.AddWithValue("$v", $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {Settings(retentionDays, deletedMessageDays)}");
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        internal static async Task<List<(string Table, int Days, int Removed)>> PruneEventsAsync(OmniscienceDb db, int retentionDays, int deletedMessageDays, CancellationToken ct)
        {
            static long Cutoff(int days) => DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
            var done = new List<(string, int, int)>();
            foreach (var (table, column, only) in new[]
            {
                ("presence_events", "captured_at", (string?)null),
                ("typing_events", "started_at", null),
                // Snapshots are what old messages carried when they were read: they are the only record of those reactions.
                ("reaction_events", "occurred_at", "action <> 'snapshot'"),
            })
                done.Add((table, retentionDays, await PruneTableAsync(db, table, column, Cutoff(retentionDays), PruneBatchSize, ct, only: only)));
            if (deletedMessageDays > 0)
            {
                deletedMessageDays = Math.Clamp(deletedMessageDays, 30, 36500);
                done.Add(("message_deletes", deletedMessageDays,
                    await PruneTableAsync(db, "message_deletes", "deleted_at", Cutoff(deletedMessageDays), PruneBatchSize, ct, idColumn: "delete_id")));
            }
            return done;
        }

        /// <summary>
        /// Deletes rows older than the cutoff. No index leads with the time column, so the old rows are found
        /// by one walk of the table without the write lock (WAL readers block nobody), and the lock is held
        /// only for each batch's delete by id.
        /// </summary>
        internal static async Task<int> PruneTableAsync(OmniscienceDb db, string table, string column, long cutoff, int batchSize, CancellationToken ct,
            string idColumn = "event_id", string? only = null)
        {
            int removed = 0;
            long after = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var ids = new List<long>();
                using (var conn = db.Open())
                {
                    using var find = conn.CreateCommand();
                    find.CommandText = $"SELECT {idColumn} FROM {table} WHERE {idColumn} > $after AND {column} < $cut{(only == null ? "" : " AND " + only)} ORDER BY {idColumn} LIMIT $n";
                    find.Parameters.AddWithValue("$after", after);
                    find.Parameters.AddWithValue("$cut", cutoff);
                    find.Parameters.AddWithValue("$n", batchSize);
                    using var r = find.ExecuteReader();
                    while (r.Read()) ids.Add(r.GetInt64(0));
                }
                if (ids.Count == 0) return removed;
                after = ids[^1];

                await db.WriteLock.WaitAsync(ct);
                try
                {
                    using var conn = db.Open();
                    using var delete = conn.CreateCommand();
                    delete.CommandText = $"DELETE FROM {table} WHERE {idColumn} IN (SELECT value FROM json_each($ids))";
                    delete.Parameters.AddWithValue("$ids", "[" + string.Join(",", ids) + "]");
                    removed += delete.ExecuteNonQuery();
                }
                finally { db.WriteLock.Release(); }

                if (ids.Count < batchSize) return removed;
                await Task.Delay(50, ct); // let waiting writers in between batches
            }
        }
    }
}
