using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience.Ingest;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Scheduling
{
    /// <summary>
    /// Background maintenance: one-time reaction backfill out of stored raw_json (free
    /// historical data — message JSON carries reaction emoji+counts), nightly OCR
    /// backfill over historical image attachments, and retention pruning of high-volume
    /// event streams, and a daily check of the kept message totals. Runs shortly after startup and then daily.
    /// </summary>
    public class MaintenanceJobs
    {
        private readonly Omniscience service;
        private readonly OmniscienceDb db;
        private readonly OcrService ocr;
        private readonly CancellationTokenSource cts = new();
        private readonly SemaphoreSlim runLock = new(1, 1);

        private const string ReactionCursorKey = "reaction_backfill_cursor";
        private const string ReactionDoneKey = "reaction_backfill_done";
        private const int PruneBatchSize = 2000;
        private const int CountCheckSample = 200;

        public MaintenanceJobs(Omniscience service, OmniscienceDb db, OcrService ocr)
        {
            this.service = service;
            this.db = db;
            this.ocr = ocr;
        }

        public void Start()
        {
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromMinutes(5), cts.Token); } catch { return; }
                while (!cts.IsCancellationRequested)
                {
                    try { await RunOnceAsync(cts.Token); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { _ = service.ServiceLogError(ex, "[Omniscience] Maintenance pass failed"); }
                    try { await Task.Delay(TimeSpan.FromHours(24), cts.Token); } catch { break; }
                }
            });
        }

        public void Stop() => cts.Cancel();

        public async Task RunOnceAsync(CancellationToken ct)
        {
            if (!await runLock.WaitAsync(0, ct)) return;
            try
            {
                try { await CheckMessageCountsAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { _ = service.ServiceLogError(ex, "[Omniscience] The daily check of message totals failed."); }
                await BackfillReactionsFromRawJsonAsync(ct);
                int ocrDone = await ocr.BackfillBatchAsync(300, ct);
                if (ocrDone > 0) await service.ServiceLog($"[Omniscience] OCR backfill: processed {ocrDone} images.");
                await PruneEventsAsync(ct);
            }
            finally { runLock.Release(); }
        }

        // ── Message totals: kept by every insert and merge, compared here with the messages themselves ──
        internal async Task CheckMessageCountsAsync(CancellationToken ct)
        {
            // If the check at start-up did not finish. Its failure is no reason to skip the daily one.
            try { await service.ActivitySummaries.EnsurePersonCountsCheckedAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _ = service.ServiceLogError(ex, "[Omniscience] The check of the people's message totals failed."); }

            bool checkedOnce;
            using (var conn = db.Open()) checkedOnce = Analytics.ActivitySummaryStore.PersonCountsReady(conn);
            var (compared, wrong, failed, firstError) = await CheckMessageCountsAsync(db, CountCheckSample, ct);
            if (failed > 0) _ = service.ServiceLogError(firstError!, $"[Omniscience] The message totals of {failed} of {compared} people could not be checked. The first:");
            if (wrong == 0) return;
            OmniscienceRoutes.InvalidateCachePrefix("persons|");
            OmniscienceRoutes.InvalidateCachePrefix("profile-targets");
            // Until everybody has been checked once, a wrong total can be one an older build left.
            _ = service.ServiceLogError($"[Omniscience] The message totals of {wrong} of {compared} people checked were wrong and have been recounted"
                + (checkedOnce ? ": something moved or stored messages without updating them." : "."));
        }

        /// <summary>
        /// Compares, and where wrong recounts, the totals of every profile target and of <paramref name="sample"/>
        /// people at random. Nobody while the first backfill has not finished: the totals are then expected to be short.
        /// </summary>
        internal static async Task<(int Compared, int Wrong, int Failed, Exception? FirstError)> CheckMessageCountsAsync(OmniscienceDb db, int sample, CancellationToken ct)
        {
            if (!new Analytics.ActivitySummaryStore(db).GetStatus().Ready) return (0, 0, 0, null);
            var people = new List<string>();
            using (var conn = db.Open())
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT person_id FROM person_profile_targets WHERE enabled=1
                    UNION SELECT person_id FROM (SELECT person_id FROM persons ORDER BY random() LIMIT $n)";
                cmd.Parameters.AddWithValue("$n", sample);
                using var r = cmd.ExecuteReader();
                while (r.Read()) people.Add(r.GetString(0));
            }
            var (wrong, failed, firstError) = await Analytics.ActivitySummaryStore.RecountDifferingAsync(db, people, ct);
            return (people.Count, wrong, failed, firstError);
        }

        // ── Reaction backfill: mine reactions already sitting in messages.raw_json ──
        private async Task BackfillReactionsFromRawJsonAsync(CancellationToken ct)
        {
            if (GetMeta(ReactionDoneKey) == "1") return;
            string cursor = GetMeta(ReactionCursorKey) ?? "";
            int scanned = 0, inserted = 0;

            while (!ct.IsCancellationRequested)
            {
                var rows = new List<(string MessageId, string PlatformMessageId, string ConversationId, long SentAt, string RawJson)>();
                using (var conn = db.Open())
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT message_id, platform_message_id, conversation_id, sent_at, raw_json
                        FROM messages
                        WHERE message_id > $cursor AND raw_json LIKE '%""reactions""%'
                        ORDER BY message_id ASC LIMIT 500";
                    cmd.Parameters.AddWithValue("$cursor", cursor);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                        rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4)));
                }
                if (rows.Count == 0)
                {
                    SetMeta(ReactionDoneKey, "1");
                    if (scanned > 0)
                        await service.ServiceLog($"[Omniscience] Reaction backfill complete: {inserted} snapshot rows from {scanned} messages.");
                    return;
                }

                await db.WriteLock.WaitAsync(ct);
                try
                {
                    using var conn = db.Open();
                    using var tx = conn.BeginTransaction();
                    foreach (var row in rows)
                    {
                        scanned++;
                        cursor = row.MessageId;
                        try
                        {
                            var json = JObject.Parse(row.RawJson);
                            if (json["reactions"] is not JArray reactions) continue;
                            foreach (var reaction in reactions)
                            {
                                var emojiObj = reaction["emoji"] as JObject;
                                string emoji = emojiObj?.Value<string>("name") ?? "?";
                                if (!string.IsNullOrEmpty(emojiObj?.Value<string>("id"))) emoji = ":" + emoji + ":";
                                int count = reaction.Value<int?>("count") ?? 1;

                                // Idempotence: snapshot rows are unique per (message, emoji).
                                using var check = conn.CreateCommand();
                                check.Transaction = tx;
                                check.CommandText = @"SELECT 1 FROM reaction_events
                                    WHERE platform_message_id=$m AND emoji=$e AND action='snapshot' LIMIT 1";
                                check.Parameters.AddWithValue("$m", row.PlatformMessageId);
                                check.Parameters.AddWithValue("$e", emoji);
                                if (check.ExecuteScalar() != null) continue;

                                using var ins = conn.CreateCommand();
                                ins.Transaction = tx;
                                ins.CommandText = @"INSERT INTO reaction_events
                                    (platform_message_id, channel_id, reactor_platform_user_id, emoji, action, count, occurred_at)
                                    VALUES($m,$c,'',$e,'snapshot',$n,$t)";
                                ins.Parameters.AddWithValue("$m", row.PlatformMessageId);
                                ins.Parameters.AddWithValue("$c", row.ConversationId);
                                ins.Parameters.AddWithValue("$e", emoji);
                                ins.Parameters.AddWithValue("$n", count);
                                ins.Parameters.AddWithValue("$t", row.SentAt);
                                ins.ExecuteNonQuery();
                                inserted++;
                            }
                        }
                        catch { /* malformed raw_json: skip */ }
                    }
                    tx.Commit();
                }
                finally { db.WriteLock.Release(); }

                SetMeta(ReactionCursorKey, cursor);
                await Task.Delay(100, ct); // yield between batches
            }
        }

        // ── Retention: presence/typing are high-volume; aggregates persist in modules ──
        private async Task PruneEventsAsync(CancellationToken ct)
        {
            int retentionDays = Math.Clamp(await service.GetIntOmniSetting("OmniscienceEventRetentionDays", 365), 30, 3650);
            // message_deletes is the deleted-message archive: 0 keeps it for good.
            int deletedDays = await service.GetIntOmniSetting("OmniscienceDeletedMessageRetentionDays", 0);
            foreach (var (table, days, n) in await PruneEventsAsync(db, retentionDays, deletedDays, ct))
                if (n > 0) _ = service.ServiceLog($"[Omniscience] Pruned {n} rows from {table} (retention {days}d).");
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

        // ── omniscience_meta helpers ──
        private string? GetMeta(string key)
        {
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM omniscience_meta WHERE key=$k";
                cmd.Parameters.AddWithValue("$k", key);
                return cmd.ExecuteScalar() as string;
            }
            catch { return null; }
        }

        private void SetMeta(string key, string value)
        {
            db.WriteLock.Wait();
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO omniscience_meta(key, value) VALUES($k,$v)
                    ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$v", value);
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }
    }
}
