using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Ml.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Services.OmniscienceV3.Modules.Rollups
{
    public sealed partial class RollupModule
    {
        private const int ChangeBatch = 1_000;
        private const int CellBatch = 250;

        /// <summary>
        /// How long one drain works before it ends and lets the lane's other work run (the next one carries on from the
        /// cursor and from the cells still marked). It was twenty minutes and only looked at between batches of 250 cells:
        /// on the server one batch took 23 to 46 minutes, so every drain ran one batch and one held its worker for six hours
        /// (21 Nov 2026). The time is now looked at after every cell.
        /// </summary>
        internal static TimeSpan Budget { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>While this many cells or more wait to be rebuilt, no further changes are turned into marks: building is
        /// what takes the time, and marks made faster than cells are built only make the list to sort longer.</summary>
        internal static int MarkWhileBelow { get; set; } = 2_000;

        /// <summary>Batches of changes marked before the cells are built, when the drain is far behind: a day's cell is then
        /// rebuilt once for everything in those batches, not once per batch that touched the day.</summary>
        internal static int MarkAhead { get; set; } = 10;

        /// <summary>
        /// A backlog longer than this many changes is not worked change by change: it becomes a sweep (see
        /// <see cref="SweepState"/>), and the drain carries on with new changes from the head of the log at once. On the
        /// server the v2 migration left 6.27 million changes, worked in the order v2 had stored them: on 1 Dec 2026 the
        /// drain was at change 918,961 of 6,434,306 after two weeks, ~60 days of work were left, and every message that had
        /// arrived since waited behind all of it, so every person's page said they had last written on 31 May.
        /// </summary>
        internal static long SweepAbove { get; set; } = 200_000;

        /// <summary>Messages a step of the sweep reads (newest first).</summary>
        internal static int SweepPage { get; set; } = 2_000;

        /// <summary>How often a drain that is building looks for new changes again, so a message that arrives while it works
        /// is counted within this long, not after the drain's whole budget.</summary>
        internal static TimeSpan LiveEvery { get; set; } = TimeSpan.FromSeconds(30);

        internal const string SweepKey = "sweep";

        /// <summary>How often rollup changes older than a week are removed, and when that was last done (null since the start).</summary>
        private const long PruneChangesEveryMs = 3_600_000;
        private long? changesPrunedMs;

        /// <summary>
        /// Working a long backlog newest first. Every cell is rebuilt from the corpus as it is now, so the order changes are
        /// worked in does not change what a cell holds: only which cells are right first. The sweep therefore:
        /// <list type="number">
        /// <item>sets the drain's cursor to the head of the log, so new changes are counted as they come;</item>
        /// <item>walks the messages by time, newest first, and marks the cells of every message whose insert is in the
        /// backlog (<see cref="From"/>, <see cref="Until"/>], with the days of whoever reacted to it: the days since
        /// <see cref="AtMs"/> are then complete (phase <c>messages</c>);</item>
        /// <item>then works the backlog's other changes kind by kind: people merged, split, forgotten or let back in,
        /// identities moved, and the edits, deletions, reactions and attachments of messages older than the backlog
        /// (phase <c>changes</c>).</item>
        /// </list>
        /// Cells are built newest day first, and a month's activity slots are held while the sweep is still inside that
        /// month (they would otherwise be rebuilt once for each of its days).
        /// </summary>
        internal sealed record SweepState(long From, long Until, long AtMs, long AtRow, string Phase, int KindIndex, long ChangesAt, long StartedAtMs, long Messages)
        {
            /// <summary>The UTC month whose slots are held: the one the sweep is in.</summary>
            public string? HeldMonth => Phase == SweepPhases.Messages && AtMs != long.MaxValue ? Month(DateOnly.FromDateTime(Instant.ToUtcDateTime(AtMs))) : null;
        }

        internal static class SweepPhases
        {
            public const string Messages = "messages";
            public const string Changes = "changes";
        }

        /// <summary>The backlog's changes the message pass does not cover, worked in this order after it.</summary>
        private static readonly string[] SweepKinds =
        {
            ChangeKinds.PersonMerge, ChangeKinds.PersonUnmerge, ChangeKinds.PersonErase, ChangeKinds.PersonReanalyse, ChangeKinds.IdentityUpsert,
            ChangeKinds.MessageVersion, ChangeKinds.MessageDelete, ChangeKinds.ReactionChange, ChangeKinds.AttachmentAdd,
        };

        /// <summary>
        /// How far the counts are complete while a sweep works a backlog, for the pages: in phase <c>messages</c>, every
        /// message sent at or after <see cref="CountedSinceMs"/> is counted (null: the sweep has only just begun) and older
        /// days may be short; in phase <c>changes</c> every message is counted and only older edits and merges are left.
        /// Null when there is no backlog.
        /// </summary>
        public sealed record RollupCoverageDto(string Phase, long? CountedSinceMs, long BacklogChanges, long StartedAtMs);

        public static RollupCoverageDto? Coverage(SqliteConnection intel)
        {
            bool has = intel.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='rollup_state'") > 0;
            string? json = has ? intel.Scalar<string>(null, "SELECT value_json FROM rollup_state WHERE key=$k", ("$k", SweepKey)) : null;
            if (json == null) return null;
            var s = JsonSerializer.Deserialize<SweepState>(json, KernelJson.Options);
            return s == null ? null : new RollupCoverageDto(s.Phase, s.Phase == SweepPhases.Messages && s.AtMs != long.MaxValue ? s.AtMs : null, s.Until - s.From, s.StartedAtMs);
        }

        /// <summary>
        /// Turns corpus changes (and label changes from classification) into dirty cells, then rebuilds dirty cells, until
        /// both are drained or the time budget is used. When classification has an active label set, rollups trail its drain
        /// cursor so a cell is not built twice (once without labels, once with). New changes always come first: they are
        /// marked however many cells wait (when they are few), cells are built newest day first, and a long backlog is
        /// worked as a sweep in the time that is left (<see cref="SweepState"/>).
        /// </summary>
        /// <summary>People whose analysis is switched off (N20), as of the start of the running job: no cell is built for them,
        /// and no cell of anybody else counts or names them.</summary>
        private AnalysisOffSet off = AnalysisOffSet.None;

        /// <summary>Klives's own accounts, as of the start of the running job (what he writes is not "about Klives").</summary>
        private HashSet<string> selfIdentities = new(StringComparer.Ordinal);

        private void LoadPolicy()
        {
            off = AnalysisOff.Load(Context.Stores);
            using var corpus = Context.Stores.Corpus.OpenRead();
            selfIdentities = ClassificationModule.SelfIdentities(corpus);
        }

        private async Task<string?> DrainAsync(JobContext job)
        {
            var ct = job.Cancellation;
            LoadPolicy();
            daysNaming.Clear();
            var sw = Stopwatch.StartNew();
            long cursor = Cursor("changes");
            long upper = Upper();
            var sweep = State<SweepState>(SweepKey);
            if (sweep == null && upper - cursor > SweepAbove)
            {
                sweep = new SweepState(cursor, upper, long.MaxValue, long.MaxValue, SweepPhases.Messages, 0, cursor, Context.Clock.NowMs, 0);
                await SetStateAsync(SweepKey, sweep, ct).ConfigureAwait(false);
                await SetCursorAsync("changes", upper, ct).ConfigureAwait(false);
                cursor = upper;
            }
            int marked = 0, built = 0, messagePages = 0, changePages = 0;
            bool finished = false;
            var lookedAt = TimeSpan.Zero;
            // A drain takes one step at least (a batch of changes marked, a cell built) however little time it has: one
            // that found its time already gone would otherwise end without having moved, and so would the next.
            for (int step = 0; step == 0 || sw.Elapsed < Budget; step++)
            {
                ct.ThrowIfCancellationRequested();
                if (step > 0 && sw.Elapsed - lookedAt >= LiveEvery)
                {
                    upper = Upper();
                    lookedAt = sw.Elapsed;
                }
                bool moved = false;
                string? held = sweep?.HeldMonth;
                if (cursor < upper)
                {
                    // Far behind, several batches of changes are marked before anything is built: the same day of a busy
                    // conversation, of a server and of the whole archive is touched by batch after batch, and building it
                    // after each one rebuilt it from all of that day's messages every time. With cells already waiting (a
                    // job before this one ran out of time) nothing more is marked until they are built, unless what is new
                    // fits in one batch: new messages are never kept waiting behind the backlog's cells.
                    bool few = upper - cursor <= ChangeBatch;
                    int batches = few ? 1 : Waiting(held) >= MarkWhileBelow ? 0 : upper - cursor > (long)ChangeBatch * MarkAhead ? MarkAhead : 1;
                    for (int b = 0; b < batches && cursor < upper && (b == 0 || sw.Elapsed < Budget); b++)
                    {
                        if (b > 0 && Waiting(held) >= MarkWhileBelow) break;
                        List<ChangeRecord> changes;
                        using (var cr = Context.Stores.Corpus.OpenRead())
                            changes = cr.Query(null, """
                                SELECT seq, at_ms, kind, entity_id, person_id, conversation_id, source_kind FROM change_log
                                WHERE seq > $s AND seq <= $u AND kind IN ('message.insert','message.version','message.delete','reaction.change','attachment.add',
                                                                           'person.merge','person.unmerge','person.erase','person.reanalyse','identity.upsert')
                                ORDER BY seq LIMIT $l
                                """, r => new ChangeRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetString(6)),
                                ("$s", cursor), ("$u", upper), ("$l", ChangeBatch));
                        long to = changes.Count < ChangeBatch ? upper : changes[^1].Seq;
                        marked += await MarkFromChangesAsync(changes, to, ct).ConfigureAwait(false);
                        await SetCursorAsync("changes", to, ct).ConfigureAwait(false);
                        cursor = to;
                        moved = true;
                        await job.ReportProgressAsync(new { cursor, upper, marked, built, sweep = Progress(sweep) }).ConfigureAwait(false);
                    }
                }
                // Built a slice at a time, so new changes are looked for again while a long backlog is worked.
                var slice = Budget - sw.Elapsed;
                if (slice > LiveEvery) slice = LiveEvery;
                int n = await BuildDirtyAsync(job, ct, slice, held).ConfigureAwait(false);
                built += n;
                moved |= n > 0;
                if (sweep != null && (step == 0 || sw.Elapsed < Budget) && Waiting(held) < MarkWhileBelow)
                {
                    if (sweep.Phase == SweepPhases.Messages) messagePages++; else changePages++;
                    (sweep, int m) = await SweepStepAsync(sweep, ct).ConfigureAwait(false);
                    finished |= sweep == null;
                    marked += m;
                    moved = true;
                    await job.ReportProgressAsync(new { cursor, upper, marked, built, sweep = Progress(sweep) }).ConfigureAwait(false);
                }
                if (!moved) break;
            }
            // Label changes after the fact (teacher signals, gold corrections, relabelled successors).
            marked += await MarkFromLabelOutboxAsync(ct).ConfigureAwait(false);
            built += await BuildDirtyAsync(job, ct, Budget - sw.Elapsed, sweep?.HeldMonth).ConfigureAwait(false);
            await job.ReportProgressAsync(new { cursor, upper, marked, built, sweep = Progress(sweep) }).ConfigureAwait(false);
            if (built > 0) await KickProjectionsAsync(ct).ConfigureAwait(false);
            // The outbox is a queue with several consumers (projections, the Explore mirror): rows live a week; a consumer
            // that falls further behind rebuilds from the cells. Finding the old ones reads the whole week, with every other
            // writer of the store waiting, so it is done once an hour and not by every drain (one starts every 30 seconds).
            long now = Context.Clock.NowMs;
            if (changesPrunedMs is not { } at || now - at is < 0 or >= PruneChangesEveryMs)
            {
                await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM rollup_changes WHERE at_ms < $cut",
                    ("$cut", now - 7 * 86_400_000L)), ct).ConfigureAwait(false);
                changesPrunedMs = now;
            }
            // What this drain did of a sweep (pages of messages, pages of other changes, whether it ended here), and where the
            // sweep stands now.
            var swept = messagePages + changePages > 0 ? new { messagePages, changePages, finished } : null;
            return JsonSerializer.Serialize(new { cursor, upper, marked, built, sweep = Progress(sweep), swept });
        }

        /// <summary>The newest change the drain may work: the head of the log, or classification's drain cursor while it has
        /// an active label set.</summary>
        private long Upper()
        {
            long maxSeq;
            using (var cr = Context.Stores.Corpus.OpenRead()) maxSeq = ChangeLog.MaxSeq(cr);
            if (ActiveLabelset() == null) return maxSeq;
            using var c = Context.Stores.Intel.OpenRead();
            long classify = c.Scalar<long?>(null, "SELECT seq FROM classify_cursors WHERE name='drain'") ?? 0;
            return Math.Min(maxSeq, classify);
        }

        private static object? Progress(SweepState? s) => s == null ? null : new
        {
            phase = s.Phase,
            countedSinceMs = s.Phase == SweepPhases.Messages && s.AtMs != long.MaxValue ? s.AtMs : (long?)null,
            from = s.From,
            until = s.Until,
            messages = s.Messages,
            kind = s.Phase == SweepPhases.Changes ? SweepKinds[Math.Min(s.KindIndex, SweepKinds.Length - 1)] : null,
            changesAt = s.Phase == SweepPhases.Changes ? s.ChangesAt : (long?)null,
        };

        /// <summary>
        /// One step of a sweep: a page of messages, newest first, or a page of one kind of the backlog's other changes.
        /// Returns the new state (null once the sweep is done) and the cells it marked.
        /// </summary>
        private async Task<(SweepState? Sweep, int Marked)> SweepStepAsync(SweepState s, CancellationToken ct)
        {
            var tz = Context.Settings.KlivesZone;
            if (s.Phase == SweepPhases.Messages)
            {
                List<(long Row, MessageFacts Facts, long Seq)> page;
                var cells = new HashSet<(string Kind, string Key, string Day)>();
                using (var corpus = Context.Stores.Corpus.OpenRead())
                {
                    // Keyset on (sent_at_ms, rowid): the time index ends in the rowid, so this is a walk down the index.
                    page = corpus.Query(null, """
                        SELECT m.rowid, m.message_id, m.author_identity_id, COALESCE(pc.canonical_id, i.person_id), m.conversation_id, m.guild_id, m.sent_at_ms,
                               m.time_quality, m.ingest_seq
                        FROM messages m INDEXED BY ix_messages_time LEFT JOIN identities i ON i.identity_id=m.author_identity_id
                        LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
                        WHERE (m.sent_at_ms, m.rowid) < ($t, $r)
                        ORDER BY m.sent_at_ms DESC, m.rowid DESC LIMIT $n
                        """, r => (r.GetInt64(0), new MessageFacts(r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetString(4), r.GetStringOrNull(5), r.GetInt64(6), r.GetInt32(7)),
                            r.GetInt64(8)), ("$t", s.AtMs), ("$r", s.AtRow), ("$n", SweepPage));
                    var mine = page.Where(p => p.Seq > s.From && p.Seq <= s.Until).Select(p => p.Facts).ToList();
                    foreach (var m in mine) AddMessageCells(cells, m, tz);
                    MarkReactors(corpus, cells, mine.Select(m => m.MessageId).ToList());
                    s = page.Count < SweepPage
                        ? s with { Phase = SweepPhases.Changes, KindIndex = 0, ChangesAt = s.From, Messages = s.Messages + mine.Count }
                        : s with { AtMs = page[^1].Facts.SentAtMs, AtRow = page[^1].Row, Messages = s.Messages + mine.Count };
                }
                int marked = await AddDirtyAsync(cells, s.Until, ct).ConfigureAwait(false);
                await SetStateAsync(SweepKey, s, ct).ConfigureAwait(false);
                return (s, marked);
            }

            string kind = SweepKinds[s.KindIndex];
            List<ChangeRecord> changes;
            using (var cr = Context.Stores.Corpus.OpenRead())
            {
                changes = cr.Query(null, """
                    SELECT seq, at_ms, kind, entity_id, person_id, conversation_id, source_kind FROM change_log INDEXED BY ix_change_log_kind_seq
                    WHERE kind=$k AND seq > $s AND seq <= $u ORDER BY seq LIMIT $l
                    """, r => new ChangeRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetString(6)),
                    ("$k", kind), ("$s", s.ChangesAt), ("$u", s.Until), ("$l", ChangeBatch));
            }
            long to = changes.Count < ChangeBatch ? s.Until : changes[^1].Seq;
            var work = changes;
            if (changes.Count > 0 && kind is ChangeKinds.MessageVersion or ChangeKinds.MessageDelete or ChangeKinds.ReactionChange or ChangeKinds.AttachmentAdd)
            {
                // A message whose insert is in the backlog was counted by the message pass, as it is now: only the changes
                // to messages older than the backlog are left to mark.
                static string MessageOf(ChangeRecord c) => c.Kind == ChangeKinds.AttachmentAdd ? c.EntityId.Split('#')[0] : c.EntityId;
                Dictionary<string, long> seqs;
                using (var cr = Context.Stores.Corpus.OpenRead())
                    seqs = cr.QueryIn(null, "SELECT message_id, ingest_seq FROM messages WHERE message_id IN ({keys})", changes.Select(MessageOf).Distinct().ToList(),
                        r => (r.GetString(0), r.GetInt64(1))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
                work = changes.Where(c => seqs.TryGetValue(MessageOf(c), out long q) && (q <= s.From || q > s.Until)).ToList();
            }
            int n = await MarkFromChangesAsync(work, to, ct).ConfigureAwait(false);
            SweepState? next = changes.Count == ChangeBatch ? s with { ChangesAt = to }
                : s.KindIndex + 1 < SweepKinds.Length ? s with { KindIndex = s.KindIndex + 1, ChangesAt = s.From }
                : null;
            if (next == null) await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM rollup_state WHERE key=$k", ("$k", SweepKey)), ct).ConfigureAwait(false);
            else await SetStateAsync(SweepKey, next, ct).ConfigureAwait(false);
            return (next, n);
        }

        /// <summary>
        /// Rebuilt cells should reach the pages at once, not at the projections' next 30-second poll: when the projections module
        /// is installed (it has a module_state row), its outbox job is queued (single-flight).
        /// </summary>
        private async Task KickProjectionsAsync(CancellationToken ct)
        {
            bool installed;
            using (var c = Context.Stores.Intel.OpenRead())
                installed = c.Scalar<long>(null, "SELECT COUNT(*) FROM module_state WHERE module_id='projections' AND enabled=1") > 0;
            if (!installed) return;
            await Context.Jobs.EnqueueAsync(new JobRequest
            {
                ModuleId = "projections", Kind = "outbox", SubjectKind = "stream", SubjectId = "rollups",
                DedupeKey = JobRequest.KeyFor("projections", "outbox", "stream", "rollups"), Priority = 125, Lane = Lane.Cpu,
            }, ct).ConfigureAwait(false);
        }

        // ── marking ──────────────────────────────────────────────────────────────

        private sealed record MessageFacts(string MessageId, string Author, string? Person, string ConversationId, string? GuildId, long SentAtMs, int TimeQuality);

        private static List<MessageFacts> LoadFacts(SqliteConnection corpus, IReadOnlyCollection<string> messageIds) =>
            corpus.QueryIn(null, """
                SELECT m.message_id, m.author_identity_id, COALESCE(pc.canonical_id, i.person_id), m.conversation_id, m.guild_id, m.sent_at_ms, m.time_quality
                FROM messages m LEFT JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
                WHERE m.message_id IN ({keys})
                """, messageIds, r => new MessageFacts(r.GetString(0), r.GetString(1), r.GetStringOrNull(2), r.GetString(3), r.GetStringOrNull(4), r.GetInt64(5), r.GetInt32(6)));

        private async Task<int> MarkFromChangesAsync(IReadOnlyList<ChangeRecord> changes, long seq, CancellationToken ct)
        {
            if (changes.Count == 0) return 0;
            var cells = new HashSet<(string Kind, string Key, string Day)>();
            // Whose each identity is now, saved together with the cells its move marks: saved on its own first, a drain that
            // stopped before the marks were written found no move when it tried again, and the cells stayed wrong.
            var belongs = new Dictionary<string, string>(StringComparer.Ordinal);
            var tz = Context.Settings.KlivesZone;
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                var messageIds = changes.Where(c => c.Kind is ChangeKinds.MessageInsert or ChangeKinds.MessageVersion or ChangeKinds.MessageDelete or ChangeKinds.AttachmentAdd)
                    .Select(c => c.Kind == ChangeKinds.AttachmentAdd ? c.EntityId.Split('#')[0] : c.EntityId).Distinct().ToList();
                foreach (var m in LoadFacts(corpus, messageIds)) AddMessageCells(cells, m, tz);

                // A reaction change names the message: every reactor's day of that message is rebuilt (who changed is not recorded).
                // Reactions that arrive with their message (backfill, imports) are covered by the message's own change.
                MarkReactors(corpus, cells, changes.Where(c => c.Kind == ChangeKinds.ReactionChange).Select(c => c.EntityId)
                    .Concat(changes.Where(c => c.Kind is ChangeKinds.MessageInsert or ChangeKinds.MessageVersion).Select(c => c.EntityId)).Distinct().ToList());

                foreach (var c in changes.Where(c => c.Kind is ChangeKinds.PersonMerge or ChangeKinds.PersonUnmerge or ChangeKinds.PersonErase))
                {
                    cells.Add((Cells.PersonAll, c.EntityId, "*"));
                    if (c.PersonId != null && c.PersonId != c.EntityId) cells.Add((Cells.PersonAll, c.PersonId, "*"));
                }
                // Analysis switched back on: the person's cells, and every cell that left them out, are built again.
                foreach (var c in changes.Where(c => c.Kind == ChangeKinds.PersonReanalyse)) cells.Add((Cells.PersonAll, Context.Policy.Canonical(c.EntityId), Readmit));
                foreach (var c in changes.Where(c => c.Kind == ChangeKinds.IdentityUpsert))
                {
                    // An identity can move between persons: rebuild the person it belongs to now and the one it belonged to before.
                    string? now = corpus.Scalar<string>(null, "SELECT COALESCE(pc.canonical_id, i.person_id) FROM identities i LEFT JOIN person_canonical pc ON pc.person_id=i.person_id WHERE i.identity_id=$i",
                        ("$i", c.EntityId));
                    string? before = belongs.GetValueOrDefault(c.EntityId) ?? State<string>("identity:" + c.EntityId);
                    if (now != null && now != before)
                    {
                        // A first sighting needs nothing rebuilt (its messages mark their own cells); a real move rebuilds both people.
                        if (before != null)
                        {
                            cells.Add((Cells.PersonAll, now, "*"));
                            cells.Add((Cells.PersonAll, before, "*"));
                        }
                        belongs[c.EntityId] = now;
                    }
                }
            }
            return await AddDirtyAsync(cells, seq, ct, belongs).ConfigureAwait(false);
        }

        /// <summary>Marks the day of everyone who reacted to (or took a reaction back from) these messages.</summary>
        private void MarkReactors(SqliteConnection corpus, HashSet<(string, string, string)> cells, IReadOnlyCollection<string> messageIds)
        {
            if (messageIds.Count == 0) return;
            foreach (var (_, person, at) in corpus.QueryIn(null, """
                         SELECT r.identity_id, COALESCE(pc.canonical_id, i.person_id), COALESCE(r.removed_at_ms, r.added_at_ms) FROM reactions r
                         LEFT JOIN identities i ON i.identity_id=r.identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
                         WHERE r.message_id IN ({keys})
                         """, messageIds, r => (r.GetString(0), r.GetStringOrNull(1), r.GetInt64OrNull(2))))
            {
                if (person == null || at == null) continue;
                cells.Add((Cells.PersonDay, person, Day(LocalDayOf(person, at.Value))));
            }
        }

        private void AddMessageCells(HashSet<(string, string, string)> cells, MessageFacts m, TimeZoneInfo klivesZone)
        {
            string klivesDay = Day(Zones.LocalDate(m.SentAtMs, klivesZone));
            cells.Add((Cells.Conversation, m.ConversationId, klivesDay));
            if (m.GuildId != null) cells.Add((Cells.Guild, m.GuildId, klivesDay));
            cells.Add((Cells.Global, "all", klivesDay));
            if (m.Person == null) return;
            cells.Add((Cells.PersonDay, m.Person, Day(LocalDayOf(m.Person, m.SentAtMs))));
            cells.Add((Cells.Slots, m.Person, Month(DateOnly.FromDateTime(Instant.ToUtcDateTime(m.SentAtMs)))));
        }

        /// <param name="belongs">Whose identities are now (identity id to person), when that changed: written in the same transaction.</param>
        private Task<int> AddDirtyAsync(IReadOnlyCollection<(string Kind, string Key, string Day)> cells, long seq, CancellationToken ct, IReadOnlyDictionary<string, string>? belongs = null)
        {
            if (cells.Count == 0 && belongs is not { Count: > 0 }) return Task.FromResult(0);
            return Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                using var put = new PreparedStatement(c, tx, """
                    INSERT INTO rollup_dirty(kind, key, day, since_seq) VALUES($k,$key,$d,$s)
                    ON CONFLICT(kind, key, day) DO UPDATE SET since_seq=MAX(since_seq, excluded.since_seq)
                    """, "$k", "$key", "$d", "$s");
                foreach (var (kind, key, day) in cells) put.Run(kind, key, day, seq);
                if (belongs != null)
                    foreach (var (identity, person) in belongs) PutState(c, tx, "identity:" + identity, person);
                return cells.Count;
            }, ct);
        }

        /// <summary>Label changes from classification's outbox mark the labelled messages' cells.</summary>
        private async Task<int> MarkFromLabelOutboxAsync(CancellationToken ct)
        {
            int? active = ActiveLabelset();
            if (active == null) return 0;
            long cursor = Cursor("labels");
            List<(long Seq, string Message)> rows;
            using (var c = Context.Stores.Intel.OpenRead())
            {
                bool hasOutbox = c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='classify_outbox'") > 0;
                if (!hasOutbox) return 0;
                rows = c.Query(null, "SELECT seq, message_id FROM classify_outbox WHERE seq > $s AND labelset=$l ORDER BY seq LIMIT 5000",
                    r => (r.GetInt64(0), r.GetString(1)), ("$s", cursor), ("$l", active.Value));
            }
            if (rows.Count == 0) return 0;
            var cells = new HashSet<(string, string, string)>();
            var tz = Context.Settings.KlivesZone;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                foreach (var m in LoadFacts(corpus, rows.Select(r => r.Message).Distinct().ToList())) AddMessageCells(cells, m, tz);
            int n = await AddDirtyAsync(cells, rows[^1].Seq, ct).ConfigureAwait(false);
            await SetCursorAsync("labels", rows[^1].Seq, ct).ConfigureAwait(false);
            return n;
        }

        // ── zones ────────────────────────────────────────────────────────────────

        private readonly Dictionary<(string Person, string Month), TimeZoneInfo?> zoneCache = new();

        /// <summary>The person's zone for a UTC instant's month (inferred and confident), or null when unknown (R4: then UTC).</summary>
        internal TimeZoneInfo? ZoneOf(string person, long utcMs)
        {
            string month = Month(DateOnly.FromDateTime(Instant.ToUtcDateTime(utcMs)));
            lock (zoneCache)
                if (zoneCache.TryGetValue((person, month), out var z)) return z;
            TimeZoneInfo? zone = null;
            using (var c = Context.Stores.Intel.OpenRead())
            {
                string? id = c.Scalar<string>(null, "SELECT zone FROM rollup_zones WHERE person_id=$p AND month=$m AND zone IS NOT NULL", ("$p", person), ("$m", month));
                if (id != null && Zones.TryGet(id, out var found)) zone = found;
            }
            lock (zoneCache)
            {
                if (zoneCache.Count > 50_000) zoneCache.Clear();
                zoneCache[(person, month)] = zone;
            }
            return zone;
        }

        internal void ForgetZones(string person)
        {
            lock (zoneCache)
                foreach (var k in zoneCache.Keys.Where(k => k.Person == person).ToList()) zoneCache.Remove(k);
        }

        internal DateOnly LocalDayOf(string person, long utcMs) => Zones.LocalDate(utcMs, ZoneOf(person, utcMs) ?? TimeZoneInfo.Utc);

        // ── building ─────────────────────────────────────────────────────────────

        /// <summary>How many cells wait to be rebuilt (not counting the slots a sweep holds back: <paramref name="heldMonth"/>).</summary>
        private long Waiting(string? heldMonth = null)
        {
            using var c = Context.Stores.Intel.OpenRead();
            return c.Scalar<long>(null, "SELECT COUNT(*) FROM rollup_dirty WHERE $h IS NULL OR NOT (kind='slots' AND day=$h)", ("$h", heldMonth));
        }

        /// <summary>
        /// Builds waiting cells, newest day first (a person's whole history first of all), until none is left or the budget
        /// is used; at least one. Slots of <paramref name="heldMonth"/> wait: a sweep is still inside that month.
        /// </summary>
        private async Task<int> BuildDirtyAsync(JobContext job, CancellationToken ct, TimeSpan budget, string? heldMonth = null)
        {
            var sw = Stopwatch.StartNew();
            int built = 0;
            for (int round = 0; round == 0 || sw.Elapsed < budget; round++)
            {
                ct.ThrowIfCancellationRequested();
                List<(string Kind, string Key, string Day, long Seq)> batch;
                // Newest day first: what a page shows first (the last 30 and 90 days) is right first, and the cells of one day
                // are built together while its messages are still in the file cache. A month's slots ("yyyy-MM") sort after
                // that month's days.
                using (var c = Context.Stores.Intel.OpenRead())
                    batch = c.Query(null, """
                        SELECT kind, key, day, since_seq FROM rollup_dirty WHERE $h IS NULL OR NOT (kind='slots' AND day=$h)
                        ORDER BY CASE kind WHEN 'person-all' THEN 0 ELSE 1 END, day DESC, kind, key LIMIT $l
                        """, r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)), ("$h", heldMonth), ("$l", CellBatch));
                if (batch.Count == 0) break;
                var people = batch.Where(b => b.Kind == Cells.PersonAll).Select(b => b.Key).Distinct(StringComparer.Ordinal).ToList();
                foreach (var cell in batch)
                {
                    // The time is looked at after every cell, and the job says where it is as it goes: a cell is a day of a
                    // person, a conversation or the whole archive read from the corpus, and a batch of them can take the
                    // better part of an hour.
                    if (built > 0 && sw.Elapsed >= budget) return built;
                    ct.ThrowIfCancellationRequested();
                    if (built > 0 && built % 25 == 0) await job.ReportProgressAsync(new { built }).ConfigureAwait(false);
                    switch (cell.Kind)
                    {
                        case Cells.PersonAll: await ExpandPersonAsync(cell.Key, cell.Day, cell.Seq, people, ct).ConfigureAwait(false); break;
                        case Cells.PersonDay: await BuildPersonDayAsync(cell.Key, ParseDay(cell.Day), cell.Seq, ct).ConfigureAwait(false); break;
                        case Cells.Slots: await BuildSlotsAsync(cell.Key, cell.Day, cell.Seq, ct).ConfigureAwait(false); break;
                        default: await BuildScopeDayAsync(cell.Kind, cell.Key, ParseDay(cell.Day), cell.Seq, ct).ConfigureAwait(false); break;
                    }
                    await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM rollup_dirty WHERE kind=$k AND key=$key AND day=$d AND since_seq <= $s",
                        ("$k", cell.Kind), ("$key", cell.Key), ("$d", cell.Day), ("$s", cell.Seq)), ct).ConfigureAwait(false);
                    built++;
                }
                await job.ReportProgressAsync(new { built }).ConfigureAwait(false);
            }
            return built;
        }

        /// <summary>Whether a person has cells of their own: they exist, were not merged into someone else, and their analysis is
        /// on (someone whose analysis is switched off is treated exactly like someone who is gone).</summary>
        private bool HasCells(SqliteConnection corpus, string person) =>
            corpus.Scalar<long>(null, "SELECT COUNT(*) FROM persons WHERE person_id=$p", ("$p", person)) > 0
            && (corpus.Scalar<string>(null, "SELECT canonical_id FROM person_canonical WHERE person_id=$p", ("$p", person)) ?? person) == person
            && !off.Person(person);

        /// <summary>The scope days that name people who are gone, read ahead for those whose turn has not come yet in this drain.</summary>
        private readonly Dictionary<string, List<(string Scope, string Key, string Day)>> daysNaming = new(StringComparer.Ordinal);

        /// <summary>
        /// Every conversation, server and global day that names someone who is gone. Nothing indexes the names inside a day,
        /// so finding them reads every day ever counted: it is read once for all of the <paramref name="waiting"/> people who
        /// are gone, not once for each. An answer is used once; the same person marked again later is looked up again.
        /// </summary>
        private List<(string Scope, string Key, string Day)> ScopeDaysNaming(string person, IReadOnlyList<string> waiting)
        {
            if (!daysNaming.ContainsKey(person))
            {
                List<string> gone;
                using (var corpus = Context.Stores.Corpus.OpenRead())
                    gone = waiting.Where(p => p != person && !daysNaming.ContainsKey(p) && !HasCells(corpus, p)).Append(person).ToList();
                foreach (string p in gone) daysNaming[p] = new();
                using var c = Context.Stores.Intel.OpenRead();
                foreach (var (named, scope, key, day) in c.QueryIn(null, "SELECT j.key, s.scope, s.key, s.day FROM rollup_scope_day s, json_each(s.persons) j WHERE j.key IN ({keys})",
                             gone, r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3))))
                    daysNaming[named].Add((scope, key, day));
            }
            daysNaming.Remove(person, out var days);
            return days!;
        }

        /// <summary>
        /// A person's every cell must be rebuilt (merge, unmerge, erase, identity move, zone change). Days come from the cells
        /// the person (or anyone whose pair cells name them) has now plus the days of their current messages; a month
        /// ("yyyy-MM") limits it to one month. Cells of a person who no longer exists are deleted.
        /// </summary>
        /// <summary>The scope of a person rebuild that also rebuilds the cells of the conversations, servers and people around them.</summary>
        private const string Readmit = "+";

        private async Task ExpandPersonAsync(string person, string scope, long seq, IReadOnlyList<string> waiting, CancellationToken ct)
        {
            bool readmit = scope == Readmit;
            bool monthOnly = scope != "*" && !readmit;
            // A month scope is a UTC month (zones are per UTC month); its messages can fall on the neighbouring months' edge days locally.
            string? edgeFrom = null, edgeTo = null;
            if (monthOnly)
            {
                var first = DateOnly.ParseExact(scope + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
                edgeFrom = Day(first.AddDays(-1));
                edgeTo = Day(first.AddMonths(1));
            }
            bool InScope(string d) => !monthOnly || (string.CompareOrdinal(d, edgeFrom) >= 0 && string.CompareOrdinal(d, edgeTo) <= 0);
            var days = new HashSet<string>(StringComparer.Ordinal);
            var actorDays = new HashSet<(string, string)>();
            using (var c = Context.Stores.Intel.OpenRead())
            {
                foreach (var d in c.Query(null, "SELECT day FROM rollup_person_day WHERE person_id=$p", r => r.GetString(0), ("$p", person)))
                    if (InScope(d)) days.Add(d);
                foreach (var (actor, d) in c.Query(null, "SELECT person_id, day FROM rollup_pair_day WHERE partner_id=$p", r => (r.GetString(0), r.GetString(1)), ("$p", person)))
                    actorDays.Add((actor, d));
            }
            bool exists;
            List<string> identities;
            var scopeCells = new HashSet<(string, string, string)>();
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                exists = HasCells(corpus, person);
                if (exists && readmit)
                {
                    var tz = Context.Settings.KlivesZone;
                    foreach (var identity in IdentitiesOf(corpus, person))
                        foreach (var (conversation, guild, at) in corpus.Query(null, "SELECT conversation_id, guild_id, sent_at_ms FROM messages WHERE author_identity_id=$i",
                                     r => (r.GetString(0), r.GetStringOrNull(1), r.GetInt64(2)), ("$i", identity)))
                        {
                            var local = Zones.LocalDate(at, tz);
                            foreach (int shift in new[] { -1, 0, 1 })
                            {
                                string day = Day(local.AddDays(shift));
                                scopeCells.Add((Cells.Conversation, conversation, day));
                                if (guild != null) scopeCells.Add((Cells.Guild, guild, day));
                                scopeCells.Add((Cells.Global, "all", day));
                            }
                        }
                }
                identities = exists ? IdentitiesOf(corpus, person) : new List<string>();
                foreach (var identity in identities)
                {
                    foreach (long at in corpus.Query(null, "SELECT sent_at_ms FROM messages WHERE author_identity_id=$i", r => r.GetInt64(0), ("$i", identity)))
                    {
                        if (monthOnly && Month(DateOnly.FromDateTime(Instant.ToUtcDateTime(at))) != scope) continue;
                        days.Add(Day(LocalDayOf(person, at)));
                    }
                }
            }
            if (!exists)
            {
                // Merged away, erased or switched off: the days of every conversation and server they wrote in name them too (who wrote how
                // much), so those are rebuilt as well. A person's day is in their own zone and a scope's day in Klives's, so
                // the day before and after are included.
                // Every scope day that names them is rebuilt, whoever removed their own rows first (a forget sweeps them
                // before this runs, so their own cells cannot be relied on to say where they wrote).
                foreach (var cell in ScopeDaysNaming(person, waiting)) scopeCells.Add(cell);
                using (var c = Context.Stores.Intel.OpenRead())
                {
                    foreach (var (d, conversations, guilds) in c.Query(null, "SELECT day, conversations, guilds FROM rollup_person_day WHERE person_id=$p",
                                 r => (r.GetString(0), r.GetString(1), r.GetString(2)), ("$p", person)))
                    {
                        var date = ParseDay(d);
                        foreach (int shift in new[] { -1, 0, 1 })
                        {
                            string day = Day(date.AddDays(shift));
                            foreach (string conversation in (JsonSerializer.Deserialize<Dictionary<string, int>>(conversations) ?? new()).Keys) scopeCells.Add((Cells.Conversation, conversation, day));
                            foreach (string guild in (JsonSerializer.Deserialize<Dictionary<string, int>>(guilds) ?? new()).Keys) scopeCells.Add((Cells.Guild, guild, day));
                            scopeCells.Add((Cells.Global, "all", day));
                        }
                    }
                }
                // Its own cells go; the partners' cells that named it are rebuilt below.
                await Context.Stores.Intel.WriteAsync((c, tx) =>
                {
                    c.Exec(tx, "DELETE FROM rollup_person_day WHERE person_id=$p", ("$p", person));
                    c.Exec(tx, "DELETE FROM rollup_pair_day WHERE person_id=$p", ("$p", person));
                    c.Exec(tx, "DELETE FROM rollup_slots WHERE person_id=$p", ("$p", person));
                    c.Exec(tx, "DELETE FROM rollup_zones WHERE person_id=$p", ("$p", person));
                    c.Exec(tx, "INSERT INTO rollup_changes(subject_kind, subject_id, day, at_ms) VALUES('person',$p,'*',$t)", ("$p", person), ("$t", Context.Clock.NowMs));
                }, ct).ConfigureAwait(false);
                days.Clear();
            }
            var cells = new HashSet<(string, string, string)>(scopeCells);
            if (exists && readmit)
            {
                // The people who wrote in the same conversations on those days: their cells left this person out.
                using var c = Context.Stores.Intel.OpenRead();
                foreach (var (kind, key, day) in scopeCells.Where(x => x.Item1 == Cells.Conversation).ToList())
                    foreach (string json in c.Query(null, "SELECT persons FROM rollup_scope_day WHERE scope=$s AND key=$k AND day=$d", r => r.GetString(0), ("$s", kind), ("$k", key), ("$d", day)))
                        foreach (string other in (JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? new()).Keys)
                            foreach (int shift in new[] { -1, 0, 1 })
                                cells.Add((Cells.PersonDay, other, Day(ParseDay(day).AddDays(shift))));
            }
            foreach (var d in days) cells.Add((Cells.PersonDay, person, d));
            foreach (var (actor, d) in actorDays) cells.Add((Cells.PersonDay, actor, d));
            if (exists)
            {
                using var corpus = Context.Stores.Corpus.OpenRead();
                foreach (var month in identities.SelectMany(i => corpus.Query(null,
                             "SELECT DISTINCT strftime('%Y-%m', sent_at_ms / 1000, 'unixepoch') FROM messages WHERE author_identity_id=$i", r => r.GetString(0), ("$i", i))).Distinct())
                    if (!monthOnly || month == scope) cells.Add((Cells.Slots, person, month));
            }
            ForgetZones(person);
            await AddDirtyAsync(cells, seq, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The person ids that are one person now, as the inside of <c>person_id IN (...)</c> with their canonical id bound to
        /// <c>$p</c>: the ids mapped to it, and itself when it was never mapped. Both are read from an index; comparing
        /// <c>COALESCE(canonical_id, person_id)</c> with it says the same and reads the whole table for every person.
        /// </summary>
        internal const string PersonIdsSql =
            "SELECT person_id FROM person_canonical WHERE canonical_id=$p UNION ALL SELECT $p WHERE NOT EXISTS (SELECT 1 FROM person_canonical WHERE person_id=$p)";

        internal static List<string> IdentitiesOf(SqliteConnection corpus, string person) =>
            corpus.Query(null, $"SELECT identity_id FROM identities WHERE person_id IN ({PersonIdsSql})", r => r.GetString(0), ("$p", person));

        /// <summary>A message as the rollups read it (with everything needed for person, pair and scope cells).</summary>
        private sealed record RollupMessage(string MessageId, string Author, string ConversationId, string? GuildId, string? ConversationKind, string Platform,
            long SentAtMs, long OrderKey, int TimeQuality, int Version, string? Content, bool Bot, bool System, bool Webhook, bool Forwarded, string? ReplyTo,
            long? DeletedAtMs, long? EditedAtMs, int Attachments);

        private const string RollupColumns = """
            m.message_id, m.author_identity_id, m.conversation_id, m.guild_id, cv.kind, m.platform, m.sent_at_ms, m.order_key, m.time_quality, m.current_version,
            m.content, (m.is_bot=1 OR COALESCE(i.kind,'')='bot'), m.is_system, m.is_webhook, m.forwarded_from_json IS NOT NULL, m.reply_to_message_id,
            m.deleted_at_ms, m.edited_at_ms, (SELECT COUNT(*) FROM attachments a WHERE a.message_id=m.message_id)
            """;

        private const string RollupFrom = """
            FROM messages m LEFT JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN conversations cv ON cv.conversation_id=m.conversation_id
            """;

        private static RollupMessage MapRollup(SqliteDataReader r) => new(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetStringOrNull(4), r.GetString(5), r.GetInt64(6), r.GetInt64(7), r.GetInt32(8),
            r.GetInt32(9), r.GetStringOrNull(10), r.GetInt64(11) == 1, r.GetInt64(12) == 1, r.GetInt64(13) == 1, r.GetInt64(14) == 1, r.GetStringOrNull(15),
            r.GetInt64OrNull(16), r.GetInt64OrNull(17), r.GetInt32(18));

        private static readonly IReadOnlyList<string> CountedTasks = ClassificationTasks.All.Where(t => t.Id != ClassificationTasks.Distress.Id).Select(t => t.Id).ToList();

        private (Dictionary<string, MessageLabels> Labels, int? Labelset) LabelsFor(IReadOnlyCollection<string> ids)
        {
            int? ls = ActiveLabelset();
            return (ls == null ? new Dictionary<string, MessageLabels>() : ClassificationReader.ForMessages(Context.Stores, ids, ls), ls);
        }

        /// <summary>Adds a message's answered labels to per-task counts (only authored, live messages: A5, analytics edge cases).</summary>
        private static void CountLabels(Dictionary<string, Dictionary<string, int>> counts, MessageLabels? labels)
        {
            if (labels == null) return;
            foreach (var task in CountedTasks)
            {
                string? answer = labels.Answer(task);
                if (answer == null) continue;
                if (!counts.TryGetValue(task, out var byLabel)) counts[task] = byLabel = new Dictionary<string, int>(StringComparer.Ordinal);
                byLabel[answer] = byLabel.GetValueOrDefault(answer) + 1;
            }
        }

        /// <summary>Log2 latency bucket: 0 = under 2 s … 15 = 9 h and more (gaps over 24 h are not replies).</summary>
        internal static int LatencyBucket(long ms) => Math.Clamp((int)Math.Floor(Math.Log2(Math.Max(1, ms / 1000.0) + 1)), 0, 15);

        private static string Json(object v) => JsonSerializer.Serialize(v);

        /// <summary>Rebuilds one person-day cell and all of that person's outgoing pair cells for the day.</summary>
        private async Task BuildPersonDayAsync(string person, DateOnly day, long seq, CancellationToken ct)
        {
            if (off.Person(person))
            {
                // Analysis is switched off for them: the day is not built, and what was there goes.
                string gone = Day(day);
                await Context.Stores.Intel.WriteAsync((c, tx) =>
                {
                    c.Exec(tx, "DELETE FROM rollup_pair_day WHERE person_id=$p AND day=$d", ("$p", person), ("$d", gone));
                    c.Exec(tx, "DELETE FROM rollup_person_day WHERE person_id=$p AND day=$d", ("$p", person), ("$d", gone));
                }, ct).ConfigureAwait(false);
                return;
            }
            // Each message belongs to exactly one person-day: its local date in the zone of its own (UTC) month. A zone change
            // between months can make consecutive local days overlap or leave a gap, so the cell reads a widened UTC window
            // (offsets never exceed ±14 h) and keeps only the messages whose own local day is this day.
            var zone = ZoneOf(person, Zones.DayStartUtcMs(day, TimeZoneInfo.Utc) + 12 * 3_600_000L);
            var tz = zone ?? TimeZoneInfo.Utc;
            long start = Zones.DayStartUtcMs(day, TimeZoneInfo.Utc) - 14 * 3_600_000L, end = Zones.DayStartUtcMs(day.AddDays(1), TimeZoneInfo.Utc) + 14 * 3_600_000L;
            bool Mine(long at) => LocalDayOf(person, at) == day;
            List<RollupMessage> msgs;
            var replyAuthors = new Dictionary<string, (string Person, long SentAt)>(StringComparer.Ordinal);
            var mentionPersons = new List<(string Message, string Person)>();
            var dmCounterparts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var implicitLatency = new Dictionary<string, (string Person, long Ms)>(StringComparer.Ordinal);
            var reactionsGiven = new List<(string Partner, long At)>();
            var self = new HashSet<string>(StringComparer.Ordinal);
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                var identities = IdentitiesOf(corpus, person);
                foreach (var i in identities) self.Add(i);
                msgs = identities.SelectMany(i => corpus.Query(null, $"SELECT {RollupColumns} {RollupFrom} WHERE m.author_identity_id=$i AND m.sent_at_ms >= $a AND m.sent_at_ms < $b",
                    MapRollup, ("$i", i), ("$a", start), ("$b", end))).Where(m => !m.Bot && !m.System && Mine(m.SentAtMs)).OrderBy(m => m.SentAtMs).ThenBy(m => m.OrderKey).ToList();
                var targets = msgs.Where(m => m.ReplyTo != null).Select(m => m.ReplyTo!).Distinct().ToList();
                foreach (var (id, p, at) in corpus.QueryIn(null, """
                             SELECT m.message_id, COALESCE(pc.canonical_id, i.person_id), m.sent_at_ms FROM messages m
                             LEFT JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id WHERE m.message_id IN ({keys})
                             """, targets, r => (r.GetString(0), r.GetStringOrNull(1), r.GetInt64(2))))
                    if (p != null) replyAuthors[id] = (p, at);
                mentionPersons = corpus.QueryIn(null, """
                    SELECT mm.message_id, COALESCE(pc.canonical_id, i.person_id) FROM message_mentions mm
                    JOIN identities i ON i.identity_id=mm.target_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
                    WHERE mm.target_kind='user' AND mm.message_id IN ({keys})
                    """, msgs.Select(m => m.MessageId).ToList(), r => (r.GetString(0), r.GetString(1)));
                foreach (var conv in msgs.Where(m => m.ConversationKind == "dm").Select(m => m.ConversationId).Distinct())
                {
                    dmCounterparts[conv] = corpus.Query(null, """
                        SELECT DISTINCT COALESCE(pc.canonical_id, i.person_id) FROM conversation_members cm JOIN identities i ON i.identity_id=cm.identity_id
                        LEFT JOIN person_canonical pc ON pc.person_id=i.person_id WHERE cm.conversation_id=$c
                        """, r => r.GetString(0), ("$c", conv)).Where(p => p != person).ToList();
                }
                // Implicit DM reply latency: the first message of a burst answering the other side's last message.
                foreach (var m in msgs.Where(m => m.ConversationKind == "dm" && m.ReplyTo == null))
                {
                    var prev = corpus.Query(null, """
                        SELECT m2.author_identity_id, m2.sent_at_ms, COALESCE(pc.canonical_id, i.person_id) FROM messages m2
                        LEFT JOIN identities i ON i.identity_id=m2.author_identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
                        WHERE m2.conversation_id=$c AND (m2.sent_at_ms, m2.order_key) < ($t, $o) ORDER BY m2.sent_at_ms DESC, m2.order_key DESC LIMIT 1
                        """, r => (r.GetString(0), r.GetInt64(1), r.GetStringOrNull(2)), ("$c", m.ConversationId), ("$t", m.SentAtMs), ("$o", m.OrderKey)).FirstOrDefault();
                    if (prev != default && !self.Contains(prev.Item1) && prev.Item3 != null && m.SentAtMs - prev.Item2 is >= 0 and <= 86_400_000)
                        implicitLatency[m.MessageId] = (prev.Item3, m.SentAtMs - prev.Item2);
                }
                foreach (var identity in identities)
                {
                    reactionsGiven.AddRange(corpus.Query(null, """
                        SELECT COALESCE(pc.canonical_id, i.person_id), r.added_at_ms FROM reactions r JOIN messages m ON m.message_id=r.message_id
                        JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
                        WHERE r.identity_id=$i AND r.added_at_ms >= $a AND r.added_at_ms < $b AND r.removed_at_ms IS NULL
                        """, r => (r.GetString(0), r.GetInt64(1)), ("$i", identity), ("$a", start), ("$b", end)).Where(x => Mine(x.Item2)));
                }
            }
            var (labels, labelset) = LabelsFor(msgs.Select(m => m.MessageId).ToList());
            var mentioned = mentionPersons.Where(x => x.Person != person).ToLookup(x => x.Message, x => x.Person, StringComparer.Ordinal);

            // Person cell.
            var hours = new int[24];
            var labelCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            var conversations = new Dictionary<string, int>(StringComparer.Ordinal);
            var guilds = new Dictionary<string, int>(StringComparer.Ordinal);
            int authored = 0, deleted = 0, edited = 0, replies = 0, forwarded = 0, nonAuthored = 0, withAttachments = 0, withLinks = 0, dm = 0, group = 0, server = 0,
                dayOnly = 0, mentionsMade = 0;
            long chars = 0, words = 0;
            foreach (var m in msgs)
            {
                labels.TryGetValue(m.MessageId, out var l);
                var shape = ContentGate.Measure(m.Content ?? "");
                bool nonAuth = m.Forwarded || l?.NonAuthored == true || shape.CodeShare >= 0.5 || shape.UrlOnly || shape.QuotedOnly;
                bool isDeleted = m.DeletedAtMs != null;
                if (isDeleted) deleted++;
                if (m.EditedAtMs != null || m.Version > 1) edited++;
                if (m.ReplyTo != null) replies++;
                if (m.Forwarded) forwarded++;
                if (nonAuth) nonAuthored++;
                if (m.Attachments > 0) withAttachments++;
                if (shape.Urls > 0) withLinks++;
                switch (m.ConversationKind) { case "dm": dm++; break; case "group_dm": group++; break; default: server++; break; }
                // R4: day-precision times have no hour; legacy times of unknown zone have no trustworthy hour. Zone-inferred
                // imports (WhatsApp) keep their recorded wall-clock hour.
                if (m.TimeQuality is (int)TimeQuality.Day or (int)TimeQuality.LegacyUnknownZone) dayOnly++;
                else hours[Zones.ToLocal(m.SentAtMs, ZoneOf(person, m.SentAtMs) ?? TimeZoneInfo.Utc).Hour]++;
                conversations[m.ConversationId] = conversations.GetValueOrDefault(m.ConversationId) + 1;
                if (m.GuildId != null) guilds[m.GuildId] = guilds.GetValueOrDefault(m.GuildId) + 1;
                mentionsMade += mentioned[m.MessageId].Count();
                if (!isDeleted && !nonAuth)
                {
                    authored++;
                    chars += (m.Content ?? "").Length;
                    words += TextStats.Words(m.Content);
                    CountLabels(labelCounts, l);
                }
            }

            // Pair cells: replies, mentions, DM messages, reactions and latencies towards each partner.
            var pairs = new Dictionary<string, PairAcc>(StringComparer.Ordinal);
            PairAcc Pair(string partner) => pairs.TryGetValue(partner, out var p) ? p : pairs[partner] = new PairAcc();
            foreach (var m in msgs)
            {
                labels.TryGetValue(m.MessageId, out var l);
                bool countable = m.DeletedAtMs == null && l?.NonAuthored != true && !m.Forwarded;
                var targetsOf = new HashSet<string>(StringComparer.Ordinal);
                if (m.ReplyTo != null && replyAuthors.TryGetValue(m.ReplyTo, out var ra) && ra.Person != person)
                {
                    var p = Pair(ra.Person);
                    p.Replies++;
                    long lat = m.SentAtMs - ra.SentAt;
                    if (lat is >= 0 and <= 86_400_000) p.Explicit[LatencyBucket(lat)]++;
                    targetsOf.Add(ra.Person);
                }
                foreach (string target in mentioned[m.MessageId])
                {
                    Pair(target).Mentions++;
                    targetsOf.Add(target);
                }
                if (m.ConversationKind == "dm" && dmCounterparts.TryGetValue(m.ConversationId, out var counterparts))
                {
                    foreach (var cp in counterparts)
                    {
                        Pair(cp).DmMsgs++;
                        targetsOf.Add(cp);
                    }
                }
                if (implicitLatency.TryGetValue(m.MessageId, out var il) && il.Person != person) Pair(il.Person).Implicit[LatencyBucket(il.Ms)]++;
                if (countable)
                    foreach (var t in targetsOf) CountLabels(Pair(t).Labels, l);
            }
            foreach (var (partner, _) in reactionsGiven.Where(r => r.Partner != person)) Pair(partner).Reactions++;

            long now = Context.Clock.NowMs;
            string dayText = Day(day);
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "DELETE FROM rollup_pair_day WHERE person_id=$p AND day=$d", ("$p", person), ("$d", dayText));
                if (msgs.Count == 0 && reactionsGiven.Count == 0)
                {
                    c.Exec(tx, "DELETE FROM rollup_person_day WHERE person_id=$p AND day=$d", ("$p", person), ("$d", dayText));
                }
                else
                {
                    c.Exec(tx, """
                        INSERT INTO rollup_person_day(person_id, day, zone, zone_known, msgs, authored, deleted, edited, replies, forwarded, non_authored, with_attachments,
                            with_links, chars, words, dm_msgs, group_msgs, server_msgs, day_only, reactions_given, mentions_made, first_ms, last_ms, hours, labels,
                            conversations, guilds, labelset, source_seq, computed_at_ms)
                        VALUES($p,$d,$z,$zk,$msgs,$au,$del,$ed,$rep,$fw,$na,$att,$lnk,$ch,$w,$dm,$gr,$sv,$do,$rg,$mm,$f,$l,$h,$lab,$conv,$g,$ls,$s,$t)
                        ON CONFLICT(person_id, day) DO UPDATE SET zone=excluded.zone, zone_known=excluded.zone_known, msgs=excluded.msgs, authored=excluded.authored,
                            deleted=excluded.deleted, edited=excluded.edited, replies=excluded.replies, forwarded=excluded.forwarded, non_authored=excluded.non_authored,
                            with_attachments=excluded.with_attachments, with_links=excluded.with_links, chars=excluded.chars, words=excluded.words, dm_msgs=excluded.dm_msgs,
                            group_msgs=excluded.group_msgs, server_msgs=excluded.server_msgs, day_only=excluded.day_only, reactions_given=excluded.reactions_given,
                            mentions_made=excluded.mentions_made, first_ms=excluded.first_ms, last_ms=excluded.last_ms, hours=excluded.hours, labels=excluded.labels,
                            conversations=excluded.conversations, guilds=excluded.guilds, labelset=excluded.labelset, source_seq=excluded.source_seq, computed_at_ms=excluded.computed_at_ms
                        """, ("$p", person), ("$d", dayText), ("$z", tz.Id == TimeZoneInfo.Utc.Id ? Zones.Utc : tz.Id), ("$zk", zone == null ? 0 : 1), ("$msgs", msgs.Count),
                        ("$au", authored), ("$del", deleted), ("$ed", edited), ("$rep", replies), ("$fw", forwarded), ("$na", nonAuthored), ("$att", withAttachments),
                        ("$lnk", withLinks), ("$ch", chars), ("$w", words), ("$dm", dm), ("$gr", group), ("$sv", server), ("$do", dayOnly), ("$rg", reactionsGiven.Count),
                        ("$mm", mentionsMade), ("$f", msgs.Count == 0 ? null : msgs[0].SentAtMs), ("$l", msgs.Count == 0 ? null : msgs[^1].SentAtMs), ("$h", Json(hours)),
                        ("$lab", Json(labelCounts)), ("$conv", Json(conversations)), ("$g", Json(guilds)), ("$ls", labelset), ("$s", seq), ("$t", now));
                    using var put = new PreparedStatement(c, tx, """
                        INSERT INTO rollup_pair_day(person_id, partner_id, day, replies, mentions, dm_msgs, reactions, latency_explicit, latency_implicit, labels, labelset, source_seq)
                        VALUES($p,$q,$d,$r,$m,$dm,$re,$le,$li,$lab,$ls,$s)
                        """, "$p", "$q", "$d", "$r", "$m", "$dm", "$re", "$le", "$li", "$lab", "$ls", "$s");
                    foreach (var (partner, a) in pairs)
                        if (!off.Person(partner)) put.Run(person, partner, dayText, a.Replies, a.Mentions, a.DmMsgs, a.Reactions, Json(a.Explicit), Json(a.Implicit), Json(a.Labels), labelset, seq);
                }
                c.Exec(tx, "INSERT INTO rollup_changes(subject_kind, subject_id, day, at_ms) VALUES('person',$p,$d,$t)", ("$p", person), ("$d", dayText), ("$t", now));
            }, ct).ConfigureAwait(false);
        }

        private sealed class PairAcc
        {
            public int Replies, Mentions, DmMsgs, Reactions;
            public int[] Explicit = new int[16];
            public int[] Implicit = new int[16];
            public Dictionary<string, Dictionary<string, int>> Labels = new(StringComparer.Ordinal);
        }

        /// <summary>What a scope's day counts of a message. Not its text: the whole archive's current day is read again every
        /// half minute while messages arrive.</summary>
        private sealed record ScopeMessage(string MessageId, string Author, string Platform, long SentAtMs, bool Forwarded, long? DeletedAtMs, string? Person);

        /// <summary>Rebuilds a conversation, guild or global day (Klives's zone, plan T4: his zone defines the UI's days).</summary>
        private async Task BuildScopeDayAsync(string scope, string key, DateOnly day, long seq, CancellationToken ct)
        {
            var (start, end) = Zones.LocalDayRange(day, Context.Settings.KlivesZone);
            string where = scope switch
            {
                Cells.Conversation => "m.conversation_id=$k AND m.sent_at_ms >= $a AND m.sent_at_ms < $b",
                Cells.Guild => "m.guild_id=$k AND m.sent_at_ms >= $a AND m.sent_at_ms < $b",
                Cells.Global => "m.sent_at_ms >= $a AND m.sent_at_ms < $b AND $k = 'all'",
                _ => throw new JobFailureException(ErrorClass.Permanent, $"Unknown rollup scope '{scope}'."),
            };
            List<ScopeMessage> msgs;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                msgs = corpus.Query(null, $"""
                    SELECT m.message_id, m.author_identity_id, m.platform, m.sent_at_ms, m.forwarded_from_json IS NOT NULL, m.deleted_at_ms, COALESCE(pc.canonical_id, i.person_id)
                    FROM messages m LEFT JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
                    WHERE {where} AND NOT (m.is_bot=1 OR COALESCE(i.kind,'')='bot') AND m.is_system<>1
                    """, r => new ScopeMessage(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4) == 1, r.GetInt64OrNull(5), r.GetStringOrNull(6)),
                    ("$k", key), ("$a", start), ("$b", end)).Where(m => !off.Person(m.Person)).ToList();
            var (labels, labelset) = LabelsFor(msgs.Select(m => m.MessageId).ToList());
            var persons = new Dictionary<string, int>(StringComparer.Ordinal);
            var platforms = new Dictionary<string, int>(StringComparer.Ordinal);
            var labelCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            var klives = new ScopeKlives();
            int authored = 0, deleted = 0;
            foreach (var m in msgs)
            {
                string? p = m.Person;
                if (p != null) persons[p] = persons.GetValueOrDefault(p) + 1;
                platforms[m.Platform] = platforms.GetValueOrDefault(m.Platform) + 1;
                labels.TryGetValue(m.MessageId, out var l);
                if (m.DeletedAtMs != null) { deleted++; continue; }
                if (m.Forwarded || l?.NonAuthored == true) continue;
                authored++;
                CountLabels(labelCounts, l);
                // What others wrote to or about Klives, with the tone of exactly those messages.
                if (l?.Answer(ClassificationTasks.AboutKlives.Id) is { } about && about != "none" && !selfIdentities.Contains(m.Author))
                {
                    klives.N++;
                    klives.Kinds[about] = klives.Kinds.GetValueOrDefault(about) + 1;
                    if (l.Answer(ClassificationTasks.Sentiment.Id) is { } tone) klives.Sentiment[tone] = klives.Sentiment.GetValueOrDefault(tone) + 1;
                    if (p != null) klives.Persons[p] = klives.Persons.GetValueOrDefault(p) + 1;
                }
            }
            long now = Context.Clock.NowMs;
            string dayText = Day(day);
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                if (msgs.Count == 0)
                    c.Exec(tx, "DELETE FROM rollup_scope_day WHERE scope=$sc AND key=$k AND day=$d", ("$sc", scope), ("$k", key), ("$d", dayText));
                else
                    c.Exec(tx, """
                        INSERT INTO rollup_scope_day(scope, key, day, msgs, authored, deleted, people, persons, labels, platforms, first_ms, last_ms, labelset, source_seq, computed_at_ms, klives)
                        VALUES($sc,$k,$d,$n,$au,$del,$pp,$ps,$lab,$pl,$f,$l,$ls,$s,$t,$kl)
                        ON CONFLICT(scope, key, day) DO UPDATE SET msgs=excluded.msgs, authored=excluded.authored, deleted=excluded.deleted, people=excluded.people,
                            persons=excluded.persons, labels=excluded.labels, platforms=excluded.platforms, first_ms=excluded.first_ms, last_ms=excluded.last_ms,
                            labelset=excluded.labelset, source_seq=excluded.source_seq, computed_at_ms=excluded.computed_at_ms, klives=excluded.klives
                        """, ("$kl", klives.N == 0 ? null : Json(klives)), ("$sc", scope), ("$k", key), ("$d", dayText), ("$n", msgs.Count), ("$au", authored), ("$del", deleted), ("$pp", persons.Count),
                        ("$ps", Json(persons)), ("$lab", Json(labelCounts)), ("$pl", Json(platforms)), ("$f", msgs.Min(m => m.SentAtMs)), ("$l", msgs.Max(m => m.SentAtMs)),
                        ("$ls", labelset), ("$s", seq), ("$t", now));
                c.Exec(tx, "INSERT INTO rollup_changes(subject_kind, subject_id, day, at_ms) VALUES($sc,$k,$d,$t)", ("$sc", scope), ("$k", key), ("$d", dayText), ("$t", now));
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Rebuilds a person's UTC activity profile for one month: 96 quarter-hour slots and 168 weekday-hours. Only instants
        /// whose clock is trustworthy count: day-precision times have no time of day, and zone-inferred times (imports
        /// without a zone) would make zone inference circular.
        /// </summary>
        private async Task BuildSlotsAsync(string person, string month, long seq, CancellationToken ct)
        {
            if (off.Person(person))
            {
                await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM rollup_slots WHERE person_id=$p AND month=$m", ("$p", person), ("$m", month)), ct).ConfigureAwait(false);
                return;
            }
            var first = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
            long start = Zones.DayStartUtcMs(first, TimeZoneInfo.Utc), end = Zones.DayStartUtcMs(first.AddMonths(1), TimeZoneInfo.Utc);
            var slots = new int[96];
            var weekHours = new int[168];
            var days = new HashSet<DateOnly>();
            int n = 0;
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                foreach (var identity in IdentitiesOf(corpus, person))
                {
                    foreach (var (at, quality) in corpus.Query(null, """
                                 SELECT m.sent_at_ms, m.time_quality FROM messages m LEFT JOIN identities i ON i.identity_id=m.author_identity_id
                                 WHERE m.author_identity_id=$i AND m.sent_at_ms >= $a AND m.sent_at_ms < $b AND m.is_bot=0 AND m.is_system=0 AND COALESCE(i.kind,'') <> 'bot'
                                 """, r => (r.GetInt64(0), r.GetInt32(1)), ("$i", identity), ("$a", start), ("$b", end)))
                    {
                        if (quality is (int)TimeQuality.Day or (int)TimeQuality.InferredZone or (int)TimeQuality.LegacyUnknownZone) continue;
                        var utc = Instant.ToUtcDateTime(at);
                        slots[(utc.Hour * 60 + utc.Minute) / 15]++;
                        weekHours[(int)utc.DayOfWeek * 24 + utc.Hour]++;
                        days.Add(DateOnly.FromDateTime(utc));
                        n++;
                    }
                }
            }
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                if (n == 0) c.Exec(tx, "DELETE FROM rollup_slots WHERE person_id=$p AND month=$m", ("$p", person), ("$m", month));
                else c.Exec(tx, """
                    INSERT INTO rollup_slots(person_id, month, msgs, days, slots, week_hours, source_seq) VALUES($p,$m,$n,$d,$s,$w,$q)
                    ON CONFLICT(person_id, month) DO UPDATE SET msgs=excluded.msgs, days=excluded.days, slots=excluded.slots, week_hours=excluded.week_hours, source_seq=excluded.source_seq
                    """, ("$p", person), ("$m", month), ("$n", n), ("$d", days.Count), ("$s", Json(slots)), ("$w", Json(weekHours)), ("$q", seq));
            }, ct).ConfigureAwait(false);
        }

        /// <summary>A new label set became active: every cell's label columns are rebuilt in the background.</summary>
        private async Task<string?> RelabelAsync(JobContext job)
        {
            var ct = job.Cancellation;
            LoadPolicy();
            int? active = ActiveLabelset();
            if (active == null) return null;
            int marked = await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                int a = c.Exec(tx, "INSERT OR IGNORE INTO rollup_dirty(kind, key, day, since_seq) SELECT 'person', person_id, day, 0 FROM rollup_person_day WHERE COALESCE(labelset,-1) <> $l", ("$l", active.Value));
                int b = c.Exec(tx, "INSERT OR IGNORE INTO rollup_dirty(kind, key, day, since_seq) SELECT scope, key, day, 0 FROM rollup_scope_day WHERE COALESCE(labelset,-1) <> $l", ("$l", active.Value));
                return a + b;
            }, ct).ConfigureAwait(false);
            await SetStateAsync<int?>("labelset", active, ct).ConfigureAwait(false);
            await Context.Jobs.EnqueueAsync(Job("drain", "stream", "changes", priority: 115), ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new { labelset = active, marked });
        }
    }

    /// <summary>Exact text measurements (plan A1: counts stay arithmetic). Words are Unicode letter/digit runs (F038/F045).</summary>
    public static class TextStats
    {
        public static int Words(string? text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int words = 0;
            bool inWord = false;
            var e = StringInfo.GetTextElementEnumerator(text);
            while (e.MoveNext())
            {
                string el = e.GetTextElement();
                bool letter = char.IsLetterOrDigit(el, 0) || (inWord && (el == "'" || el == "’" || el == "-"));
                if (letter && !inWord) words++;
                inWord = letter;
            }
            return words;
        }
    }
}
