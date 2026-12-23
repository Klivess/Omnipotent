using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Analytics
{
    /// <summary>
    /// Maintains small, incrementally updated activity summaries. Directory routes must
    /// never GROUP BY the multi-million-row messages table just to render one page.
    /// </summary>
    public sealed class ActivitySummaryStore
    {
        /// <summary>Set once both tables were built from the messages. conversation_message_counts is exact from then on.</summary>
        internal const string BackfillMetaKey = "activity_counts_v1_backfilled_at";
        /// <summary>
        /// Set once every person's total was compared with their messages. Through 22 Dec 2026 an accepted link
        /// suggestion moved a person's accounts without moving their total, so <see cref="BackfillMetaKey"/>
        /// alone does not say person_message_counts is right.
        /// </summary>
        internal const string PersonCountsMetaKey = "person_counts_v2_checked_at";
        private readonly OmniscienceDb db;
        private readonly Action<string>? log;
        private readonly SemaphoreSlim backfillGate = new(1, 1);
        private volatile bool backfillRunning;
        private string? lastBackfillError;

        public ActivitySummaryStore(OmniscienceDb db, Action<string>? log = null)
        {
            this.db = db;
            this.log = log;
        }

        public ActivitySummaryStatus GetStatus()
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM omniscience_meta WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", BackfillMetaKey);
            string? value = cmd.ExecuteScalar() as string;
            long.TryParse(value, out long completedAt);
            return new ActivitySummaryStatus(completedAt > 0, backfillRunning, lastBackfillError, completedAt);
        }

        /// <summary>
        /// One-time exact rebuild for existing corpora. New messages are counted by
        /// <see cref="RecordMessage"/> in the same transaction as the message insert.
        /// The service awaits this before enabling ingesters, so a rebuild cannot race
        /// a live increment and overwrite it with a stale count.
        /// </summary>
        public async Task EnsureBackfilledAsync(CancellationToken ct = default)
        {
            await backfillGate.WaitAsync(ct);
            try
            {
                if (GetStatus().Ready) return;
                backfillRunning = true;
                lastBackfillError = null;
                log?.Invoke("[Omniscience] Building incremental person/conversation activity summaries...");
                await db.WriteLock.WaitAsync(ct);
                try
                {
                    using var conn = db.Open();
                    using var tx = conn.BeginTransaction();
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandTimeout = 600;
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.Parameters.AddWithValue("$key", BackfillMetaKey);
                    cmd.Parameters.AddWithValue("$personKey", PersonCountsMetaKey);
                    cmd.CommandText = @"
DELETE FROM person_message_counts;
INSERT INTO person_message_counts(person_id, message_count, first_message_at, last_message_at, updated_at)
SELECT pi.person_id, COUNT(*), MIN(m.sent_at), MAX(m.sent_at), $now
FROM messages m
JOIN platform_identities pi ON pi.identity_id=m.author_identity_id
GROUP BY pi.person_id;

DELETE FROM conversation_message_counts;
INSERT INTO conversation_message_counts(conversation_id, message_count, first_message_at, last_message_at, updated_at)
SELECT conversation_id, COUNT(*), MIN(sent_at), MAX(sent_at), $now
FROM messages
GROUP BY conversation_id;

INSERT INTO omniscience_meta(key, value) VALUES($key, $now), ($personKey, $now)
ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
                    using (ct.Register(() => { try { cmd.Cancel(); } catch { } }))
                    {
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    tx.Commit();
                    log?.Invoke("[Omniscience] Activity summaries are ready.");
                }
                finally
                {
                    db.WriteLock.Release();
                }
            }
            catch (Exception ex)
            {
                lastBackfillError = ex.Message;
                log?.Invoke("[Omniscience] Activity summary backfill failed: " + ex.Message);
                throw;
            }
            finally
            {
                backfillRunning = false;
                backfillGate.Release();
            }
        }

        /// <summary>Whether person_message_counts can stand in for counting a person's messages.</summary>
        internal static bool PersonCountsReady(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM omniscience_meta WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", PersonCountsMetaKey);
            return cmd.ExecuteScalar() != null;
        }

        /// <summary>
        /// Once per database: compares everyone's total with their messages, recounts those that differ, and
        /// only then marks the totals ready. Runs beside live ingest, which it neither delays nor misses: see
        /// <see cref="RecountDifferingAsync"/>. Interrupted, it starts again next time. Returns how many were
        /// wrong, or null when there was nothing to do. Throws, with the totals not marked ready, when anyone
        /// could not be checked; everybody else has been by then.
        /// </summary>
        public async Task<int?> EnsurePersonCountsCheckedAsync(CancellationToken ct = default)
        {
            await backfillGate.WaitAsync(ct);
            try
            {
                var people = new List<string>();
                using (var conn = db.Open())
                {
                    // Without the first backfill there is nothing to compare; that one sets both keys.
                    if (PersonCountsReady(conn) || !GetStatus().Ready) return null;
                    using var cmd = conn.CreateCommand();
                    // Totals left behind for people who no longer exist or have no messages are in the second half.
                    cmd.CommandText = "SELECT person_id FROM persons UNION SELECT person_id FROM person_message_counts";
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) people.Add(r.GetString(0));
                }
                var (wrong, failed, firstError) = await RecountDifferingAsync(db, people, ct);
                if (failed > 0)
                    throw new InvalidOperationException($"The message totals of {failed} of {people.Count} people could not be checked ({wrong} others were wrong and have been recounted). The first: {firstError!.Message}", firstError);

                await db.WriteLock.WaitAsync(ct);
                try
                {
                    using var conn = db.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "INSERT INTO omniscience_meta(key, value) VALUES($k, $now) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
                    cmd.Parameters.AddWithValue("$k", PersonCountsMetaKey);
                    cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    cmd.ExecuteNonQuery();
                }
                finally { db.WriteLock.Release(); }
                log?.Invoke($"[Omniscience] Checked the message totals of {people.Count} people; {wrong} were wrong and have been recounted.");
                return wrong;
            }
            finally { backfillGate.Release(); }
        }

        /// <summary>
        /// Recounts whichever of these people have a total that is not what their messages give; returns how many,
        /// and how many could not be checked, which stops nobody else's check.
        /// Each comparison is one statement, so it sees one moment of the database, and holds no lock. Only a
        /// person who differs takes the write lock, for their own recount: a message being stored is wholly
        /// before that recount, which counts it, or wholly after, and adds to it.
        /// </summary>
        internal static async Task<(int Wrong, int Failed, Exception? FirstError)> RecountDifferingAsync(OmniscienceDb db, IReadOnlyList<string> people, CancellationToken ct)
        {
            int wrong = 0, failed = 0;
            Exception? firstError = null;
            using var conn = db.Open();
            using var differs = conn.CreateCommand();
            differs.CommandText = @"
SELECT c.message_count IS NOT NULLIF(r.n,0) OR c.first_message_at IS NOT r.lo OR c.last_message_at IS NOT r.hi
FROM (SELECT COUNT(*) AS n, MIN(m.sent_at) AS lo, MAX(m.sent_at) AS hi
      FROM messages m JOIN platform_identities pi ON pi.identity_id=m.author_identity_id
      WHERE pi.person_id=$person) r
LEFT JOIN person_message_counts c ON c.person_id=$person";
            var person = differs.Parameters.Add("$person", SqliteType.Text);
            foreach (string id in people)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    person.Value = id;
                    if (Convert.ToInt64(differs.ExecuteScalar()) == 0) continue;

                    await db.WriteLock.WaitAsync(ct);
                    try
                    {
                        using var write = db.Open();
                        using var tx = write.BeginTransaction();
                        RebuildPerson(write, tx, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        tx.Commit();
                    }
                    finally { db.WriteLock.Release(); }
                    wrong++;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failed++;
                    firstError ??= new InvalidOperationException($"person {id}: {ex.Message}", ex);
                }
            }
            return (wrong, failed, firstError);
        }

        /// <summary>Called inside IngestPipeline's existing write transaction.</summary>
        internal static void RecordMessage(
            SqliteConnection conn,
            SqliteTransaction tx,
            string authorIdentityId,
            string conversationId,
            long sentAt,
            long capturedAt)
        {
            using (var person = conn.CreateCommand())
            {
                person.Transaction = tx;
                person.CommandText = @"
INSERT INTO person_message_counts(person_id, message_count, first_message_at, last_message_at, updated_at)
SELECT person_id, 1, $sent, $sent, $captured FROM platform_identities WHERE identity_id=$identity
ON CONFLICT(person_id) DO UPDATE SET
    message_count=person_message_counts.message_count+1,
    first_message_at=MIN(person_message_counts.first_message_at, excluded.first_message_at),
    last_message_at=MAX(person_message_counts.last_message_at, excluded.last_message_at),
    updated_at=excluded.updated_at;";
                person.Parameters.AddWithValue("$identity", authorIdentityId);
                person.Parameters.AddWithValue("$sent", sentAt);
                person.Parameters.AddWithValue("$captured", capturedAt);
                person.ExecuteNonQuery();
            }

            using var conversation = conn.CreateCommand();
            conversation.Transaction = tx;
            conversation.CommandText = @"
INSERT INTO conversation_message_counts(conversation_id, message_count, first_message_at, last_message_at, updated_at)
VALUES($conversation, 1, $sent, $sent, $captured)
ON CONFLICT(conversation_id) DO UPDATE SET
    message_count=conversation_message_counts.message_count+1,
    first_message_at=MIN(conversation_message_counts.first_message_at, excluded.first_message_at),
    last_message_at=MAX(conversation_message_counts.last_message_at, excluded.last_message_at),
    updated_at=excluded.updated_at;";
            conversation.Parameters.AddWithValue("$conversation", conversationId);
            conversation.Parameters.AddWithValue("$sent", sentAt);
            conversation.Parameters.AddWithValue("$captured", capturedAt);
            conversation.ExecuteNonQuery();
        }

        /// <summary>Repairs a person's count after identities are merged or reassigned.</summary>
        internal static void RebuildPerson(SqliteConnection conn, SqliteTransaction tx, string personId, long now)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
DELETE FROM person_message_counts WHERE person_id=$person;
INSERT INTO person_message_counts(person_id, message_count, first_message_at, last_message_at, updated_at)
SELECT $person, COUNT(*), MIN(m.sent_at), MAX(m.sent_at), $now
FROM messages m
JOIN platform_identities pi ON pi.identity_id=m.author_identity_id
WHERE pi.person_id=$person
HAVING COUNT(*) > 0;";
            cmd.Parameters.AddWithValue("$person", personId);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
    }

    public sealed record ActivitySummaryStatus(bool Ready, bool Running, string? LastError, long CompletedAt);
}
