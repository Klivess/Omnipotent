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

        /// <summary>Prunes five minutes after the start and then daily, until cancelled.</summary>
        public async Task RunAsync(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
            while (true)
            {
                try { await PruneEventsAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] Pruning old events failed"); }
                await Task.Delay(TimeSpan.FromHours(24), ct);
            }
        }

        // ── Retention: presence/typing are high-volume; aggregates persist in modules ──
        private async Task PruneEventsAsync(CancellationToken ct)
        {
            int retentionDays = Math.Clamp(await service.IntSettingAsync("OmniscienceEventRetentionDays", 365), 30, 3650);
            // message_deletes is the deleted-message archive: 0 keeps it for good.
            int deletedDays = await service.IntSettingAsync("OmniscienceDeletedMessageRetentionDays", 0);
            foreach (var (table, days, n) in await PruneEventsAsync(db, retentionDays, deletedDays, ct))
                if (n > 0) _ = service.ServiceLog($"[OmniscienceCapture] Pruned {n} rows from {table} (retention {days}d).");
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
