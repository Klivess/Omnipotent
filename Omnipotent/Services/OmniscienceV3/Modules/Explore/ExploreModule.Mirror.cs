using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Ml.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Services.OmniscienceV3.Modules.Explore
{
    public sealed partial class ExploreModule
    {
        private const int Batch = 5_000;

        /// <summary>
        /// Rows of the change log taken per step of the copy. A step ends with the cursor saved and a progress report, and
        /// the time budget is looked at between steps: at 5,000 a step, one step took 22 minutes on the server and then
        /// more than 55 (each message is several lookups on a slow drive), so the fifteen-minute budget was never seen, the
        /// job said nothing for two hours, was stopped for "no progress" and began the same step again (21 Nov 2026).
        /// </summary>
        internal static int ChangeBatch { get; set; } = 500;

        /// <summary>How long one mirror job works before it ends and lets the lane's other work run; the next one carries on
        /// from the saved cursor.</summary>
        internal static TimeSpan Budget { get; set; } = TimeSpan.FromMinutes(4);

        /// <summary>Above this many jobs, the jobs dataset is copied whole only every <see cref="LargeJobsEvery"/>: the copy
        /// reads every row of the table, and with a million jobs queued that was a gigabyte read every five minutes.</summary>
        internal static long LargeJobs { get; set; } = 100_000;

        internal static TimeSpan LargeJobsEvery { get; set; } = TimeSpan.FromHours(6);
        private static readonly string[] LabelColumns =
        {
            "language", "sentiment", "emotion", "toxicity", "humour", "dialogue_act", "modality", "politeness", "formality", "self_disclosure", "info_density",
            "conflict", "support", "about_klives",
        };

        /// <summary>Mirrors corpus changes, label changes, zone changes and the rollup outbox (relations) into DuckDB.</summary>
        private async Task<string?> MirrorAsync(JobContext job)
        {
            var ct = job.Cancellation;
            var sw = Stopwatch.StartNew();
            int messages = 0, events = 0, relations = 0;
            long reached = 0, head = 0;
            await writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                long cursor = ReadState("changes") ?? 0, maxSeq;
                using (var cr = Context.Stores.Corpus.OpenRead()) maxSeq = ChangeLog.MaxSeq(cr);
                bool mapDirty = ReadState("person_map_seq") == null, erased = false;
                // The copy takes the larger part of the job's time and leaves the rest to the label changes, whose outbox is
                // only kept for a while: a copy that is weeks behind must not be what loses them.
                var copyBudget = Budget * 0.6;
                // Changes up to here were already written by an earlier job whose step stopped inside a person's rewrite.
                long applied = ReadState("changes.applied") ?? 0;
                // Every pass of a job takes one step at least, whatever the time: a job that found its time already gone
                // (a slow first read) would otherwise end without having moved, and so would the one after it.
                for (int step = 0; cursor < maxSeq && (step == 0 || sw.Elapsed < copyBudget); step++)
                {
                    ct.ThrowIfCancellationRequested();
                    List<(long Seq, string Kind, string Entity)> changes;
                    using (var cr = Context.Stores.Corpus.OpenRead())
                        changes = cr.Query(null, "SELECT seq, kind, entity_id FROM change_log WHERE seq > $s AND seq <= $m ORDER BY seq LIMIT $l",
                            r => (r.GetInt64(0), r.GetString(1), r.GetString(2)), ("$s", cursor), ("$m", maxSeq), ("$l", ChangeBatch));
                    if (changes.Count == 0) { cursor = maxSeq; break; }
                    var fresh = changes.Where(c => c.Seq > applied).ToList();
                    var messageIds = fresh.Where(c => c.Kind is ChangeKinds.MessageInsert or ChangeKinds.MessageVersion or ChangeKinds.MessageDelete or ChangeKinds.AttachmentAdd)
                        .Select(c => c.Kind == ChangeKinds.AttachmentAdd ? c.Entity.Split('#')[0] : c.Entity).Distinct().ToList();
                    messages += MirrorMessages(messageIds);
                    var reacted = fresh.Where(c => c.Kind is ChangeKinds.ReactionChange or ChangeKinds.MessageInsert).Select(c => c.Entity).Distinct().ToList();
                    events += MirrorReactions(reacted);
                    if (changes.Any(c => c.Kind is ChangeKinds.PersonMerge or ChangeKinds.PersonUnmerge or ChangeKinds.PersonErase or ChangeKinds.PersonCreate or ChangeKinds.IdentityUpsert))
                        mapDirty = true;
                    if (fresh.Any(c => c.Kind == ChangeKinds.PersonErase))
                    {
                        EraseMissingPeople();
                        erased = true;
                    }
                    // Analysis switched off or back on for someone who is still there: their rows are written again, so the
                    // labels and zone the mirror holds for them are the ones kept now (none while it is off). A prolific
                    // person takes many chunks: the rewrite keeps its own place and stops when the budget is used, and the
                    // step is then finished by the next job, which carries on with that person where this one stopped.
                    // Each person goes by their latest change: the step may have grown since that job, and a newer change
                    // starts an unfinished person again and brings back one who was already finished.
                    bool rewritten = true;
                    foreach (var (seq, person) in changes.Where(c => c.Kind is ChangeKinds.PersonErase or ChangeKinds.PersonReanalyse)
                                 .GroupBy(c => c.Entity, StringComparer.Ordinal).Select(g => (Seq: g.Max(c => c.Seq), Person: g.Key)).OrderBy(x => x.Seq))
                    {
                        var (n, finished) = await RemirrorPersonAsync(job, seq, person, sw, copyBudget, cursor, maxSeq).ConfigureAwait(false);
                        messages += n;
                        if (!finished) { rewritten = false; break; }
                    }
                    if (!rewritten)
                    {
                        applied = Math.Max(applied, changes[^1].Seq);
                        WriteState("changes.applied", applied);
                        break;
                    }
                    cursor = changes[^1].Seq;
                    WriteState("changes", cursor);
                    await job.ReportProgressAsync(new { cursor, maxSeq, messages }).ConfigureAwait(false);
                }
                WriteState("changes", cursor);
                (reached, head) = (cursor, maxSeq);
                bool caughtUp = cursor >= maxSeq;
                if (mapDirty) { RefreshPersonMap(); WriteState("person_map_seq", cursor); }
                events += MirrorEventTables();
                // Label changes and zone changes write rows of the copy again, and neither pass has an end of its own: each
                // works inside what is left of the job's time and carries on from its saved cursor in the next job. A
                // person's zone change rewrites everything they wrote, so it waits until the copy itself has caught up (a
                // row copied later carries the zone of that moment anyway). Once caught up it takes one chunk at least even
                // when the labels used the time, so a long label backlog does not hold every zone change back.
                messages += MirrorLabelOutbox(sw);
                if (caughtUp) messages += await MirrorZoneChangesAsync(job, sw).ConfigureAwait(false);
                relations += MirrorRelations(sw);
                if (erased)
                {
                    // The datasets copied from other modules are re-copied whole now, so what their modules purged leaves the
                    // mirror with this pass instead of at the next reconciliation.
                    foreach (var b in bound.Values.Where(b => b.Source != null)) ClearState(SourceState(b.Dataset.Id) + ".whole_at");
                    MirrorSources(ct);
                }
                bool policyChanged = RefreshOff();
                WriteState("as_of", Context.Clock.NowMs);
                if (messages + events + relations > 0 || mapDirty || policyChanged || erased) Bump();
            }
            finally
            {
                writeGate.Release();
            }
            return JsonSerializer.Serialize(new { messages, events, relations, version = Version, cursor = reached, maxSeq = head });
        }

        // ── messages ─────────────────────────────────────────────────────────────

        private sealed record MirrorRow(string Id, long Occurred, long Ingested, long? Edited, long? Deleted, int TimeQuality, string? Author, string? Partner,
            string Conversation, string? Guild, string? Kind, string Platform, string Source, int Length, string? LinkDomain, string? Media, bool IsReply,
            bool IsEdited, bool IsDeleted, bool IsForwarded, bool MentionsKlives, string?[] Labels, bool NonAuthored, int? Labelset, string Zone, int ZoneOffsetMs);

        /// <summary>(Re)mirrors the given messages; ids that no longer exist in the corpus (erased) are removed.</summary>
        private int MirrorMessages(IReadOnlyCollection<string> ids)
        {
            if (ids.Count == 0) return 0;
            var rows = new List<MirrorRow>(ids.Count);
            // Analysis switched off for someone (N20): a message somebody else wrote to them stays, it just does not name them.
            var off = AnalysisOff.Load(Context.Stores);
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                var self = ClassificationModule.SelfIdentities(corpus);
                var raw = corpus.QueryIn(null, """
                    SELECT m.message_id, m.sent_at_ms, m.ingested_at_ms, m.edited_at_ms, m.deleted_at_ms, m.time_quality, i.person_id, m.conversation_id, m.guild_id,
                           cv.kind, m.platform, m.best_source_id, length(COALESCE(m.content,'')), m.content, m.reply_to_message_id, m.current_version,
                           m.forwarded_from_json IS NOT NULL, (m.is_bot=1 OR COALESCE(i.kind,'')='bot' OR m.is_system=1)
                    FROM messages m LEFT JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN conversations cv ON cv.conversation_id=m.conversation_id
                    WHERE m.message_id IN ({keys})
                    """, ids, r => (Id: r.GetString(0), At: r.GetInt64(1), Ing: r.GetInt64(2), Ed: r.GetInt64OrNull(3), Del: r.GetInt64OrNull(4), Q: r.GetInt32(5),
                        Person: r.GetStringOrNull(6), Conv: r.GetString(7), Guild: r.GetStringOrNull(8), Kind: r.GetStringOrNull(9), Platform: r.GetString(10),
                        Source: r.GetString(11), Len: r.GetInt32(12), Content: r.GetStringOrNull(13), Reply: r.GetStringOrNull(14), Version: r.GetInt32(15),
                        Fwd: r.GetInt64(16) == 1, Bot: r.GetInt64(17) == 1)).Where(x => !x.Bot).ToList();
                var replyPeople = corpus.QueryIn(null, "SELECT m.message_id, i.person_id FROM messages m JOIN identities i ON i.identity_id=m.author_identity_id WHERE m.message_id IN ({keys})",
                    raw.Where(x => x.Reply != null).Select(x => x.Reply!).Distinct().ToList(), r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2);
                var dmPartner = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var conv in raw.Where(x => x.Kind == "dm").Select(x => x.Conv).Distinct())
                    dmPartner[conv] = null;
                foreach (var conv in dmPartner.Keys.ToList())
                {
                    var members = corpus.Query(null, "SELECT DISTINCT i.person_id FROM conversation_members cm JOIN identities i ON i.identity_id=cm.identity_id WHERE cm.conversation_id=$c",
                        r => r.GetString(0), ("$c", conv));
                    dmPartner[conv] = members.Count == 2 ? string.Join("|", members) : null;
                }
                var mentionsSelf = self.Count == 0 ? new HashSet<string>() : corpus.QueryIn(null,
                        "SELECT message_id, target_id FROM message_mentions WHERE target_kind='user' AND message_id IN ({keys})", raw.Select(x => x.Id).ToList(), r => (r.GetString(0), r.GetString(1)))
                    .Where(x => self.Contains(x.Item2)).Select(x => x.Item1).ToHashSet(StringComparer.Ordinal);
                var media = corpus.QueryIn(null, "SELECT message_id, media_kind FROM attachments WHERE message_id IN ({keys}) ORDER BY idx", raw.Select(x => x.Id).ToList(),
                    r => (r.GetString(0), r.GetString(1))).GroupBy(x => x.Item1).ToDictionary(g => g.Key, g => g.First().Item2);
                var labels = ClassificationReader.ForMessages(Context.Stores, raw.Select(x => x.Id).ToList());
                var zones = new ZoneLookup(Context);
                foreach (var x in raw)
                {
                    labels.TryGetValue(x.Id, out var l);
                    string? partner = x.Reply != null && replyPeople.TryGetValue(x.Reply, out var rp) && rp != x.Person ? rp
                        : x.Kind == "dm" && dmPartner.GetValueOrDefault(x.Conv) is { } pair ? pair.Split('|').FirstOrDefault(p => p != x.Person) : null;
                    if (off.Person(partner)) partner = null;
                    var labelValues = LabelColumns.Select(c => l?.Answer(c)).ToArray();
                    bool aboutKlives = labelValues[^1] is { } k && k != "none";
                    var (zone, offsetMs) = x.Person == null ? (Zones.Utc, 0) : zones.At(x.Person, x.At);
                    rows.Add(new MirrorRow(x.Id, x.At, x.Ing, x.Ed, x.Del, x.Q, x.Person, partner, x.Conv, x.Guild, x.Kind, x.Platform, x.Source, x.Len,
                        LinkDomain(x.Content), media.GetValueOrDefault(x.Id), x.Reply != null, x.Ed != null || x.Version > 1, x.Del != null, x.Fwd,
                        mentionsSelf.Contains(x.Id) || aboutKlives, labelValues, l?.NonAuthored ?? false, l?.Labelset, zone, offsetMs));
                }
            }
            using var tx = Db.BeginTransaction();
            DeleteIn("messages", "message_id", ids);
            using (var appender = Db.CreateAppender("messages"))
            {
                foreach (var r in rows)
                {
                    var row = appender.CreateRow()
                        .AppendValue(r.Id).AppendValue(r.Occurred).AppendValue(r.Ingested).AppendValue(r.Edited).AppendValue(r.Deleted).AppendValue((sbyte)r.TimeQuality)
                        .AppendValue(r.Author).AppendValue(r.Partner).AppendValue(r.Conversation).AppendValue(r.Guild).AppendValue(r.Kind).AppendValue(r.Platform)
                        .AppendValue(r.Source).AppendValue(r.Length).AppendValue(r.LinkDomain).AppendValue(r.Media).AppendValue(r.IsReply).AppendValue(r.IsEdited)
                        .AppendValue(r.IsDeleted).AppendValue(r.IsForwarded).AppendValue(r.MentionsKlives);
                    foreach (var v in r.Labels) row = row.AppendValue(v);
                    row.AppendValue(r.NonAuthored).AppendValue(r.Labelset).AppendValue(r.Zone).AppendValue(r.ZoneOffsetMs).EndRow();
                }
            }
            tx.Commit();
            return rows.Count;
        }

        /// <summary>
        /// A person's zone for the month of an instant, and that zone's UTC offset at the instant (so the subject lens is plain
        /// arithmetic at query time). One lookup per person and month for a whole batch; UTC when their zone is unknown (R4:
        /// the UI falls back to the UTC lens rather than guessing).
        /// </summary>
        private sealed class ZoneLookup
        {
            private readonly ModuleContext context;
            private readonly Dictionary<string, string> canonical = new(StringComparer.Ordinal);
            private readonly Dictionary<(string Person, string Month), TimeZoneInfo?> zones = new();
            private readonly bool hasZones;

            public ZoneLookup(ModuleContext context)
            {
                this.context = context;
                using var c = context.Stores.Intel.OpenRead();
                hasZones = c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='rollup_zones'") > 0;
            }

            public (string Zone, int OffsetMs) At(string person, long at)
            {
                if (!hasZones) return (Zones.Utc, 0);
                if (!canonical.TryGetValue(person, out var id)) canonical[person] = id = context.Policy.Canonical(person);
                string month = RollupModule.Month(DateOnly.FromDateTime(Instant.ToUtcDateTime(at)));
                if (!zones.TryGetValue((id, month), out var tz))
                {
                    using var c = context.Stores.Intel.OpenRead();
                    string? name = c.Scalar<string>(null, "SELECT zone FROM rollup_zones WHERE person_id=$p AND month=$m AND zone IS NOT NULL", ("$p", id), ("$m", month));
                    zones[(id, month)] = tz = name != null && Zones.TryGet(name, out var found) ? found : null;
                }
                return tz == null ? (Zones.Utc, 0) : (tz.Id, (int)Zones.OffsetAt(at, tz).TotalMilliseconds);
            }
        }

        /// <summary>The registrable domain-ish host of the first link (structural URL parsing; tracking parameters are irrelevant to a host).</summary>
        internal static string? LinkDomain(string? content)
        {
            if (string.IsNullOrEmpty(content)) return null;
            int i = content.IndexOf("http", StringComparison.OrdinalIgnoreCase);
            while (i >= 0)
            {
                int end = i;
                while (end < content.Length && !char.IsWhiteSpace(content[end]) && content[end] is not ('>' or ')' or ']' or '"')) end++;
                if (Uri.TryCreate(content[i..end], UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    string host = uri.Host.ToLowerInvariant();
                    return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
                }
                i = content.IndexOf("http", end, StringComparison.OrdinalIgnoreCase);
            }
            return null;
        }

        private void DeleteIn(string table, string column, IReadOnlyCollection<string> ids)
        {
            foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Chunk(500))
            {
                using var cmd = Db.CreateCommand();
                var names = chunk.Select((_, i) => "$p" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
                cmd.CommandText = $"DELETE FROM {table} WHERE {column} IN ({string.Join(",", names)})";
                for (int i = 0; i < chunk.Length; i++) cmd.Parameters.Add(new DuckDBParameter("p" + i.ToString(CultureInfo.InvariantCulture), chunk[i]));
                cmd.ExecuteNonQuery();
            }
        }

        private int MirrorLabelOutbox(Stopwatch sw)
        {
            long cursor = ReadState("labels") ?? 0;
            int done = RepairLabels(sw);
            for (int step = 0; step == 0 || sw.Elapsed < Budget; step++)
            {
                List<(long Seq, string Id, long At)> rows;
                using (var c = Context.Stores.Intel.OpenRead())
                {
                    if (c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='classify_outbox'") == 0) return done;
                    // Fell behind the outbox's retention (the job was stopped or failing for a week): the label changes it
                    // dropped are found again by when they were written, and those messages are written again from step one.
                    // A mirror that has never read the outbox needs none of that: every message it copies carries its labels.
                    if (cursor > 0 && FirstRetained(c, "classify_outbox") is var first && first > cursor + 1)
                    {
                        long from = ReadState("labels.at") ?? 0;
                        long to = c.Scalar<long?>(null, "SELECT at_ms FROM classify_outbox WHERE seq=$s", ("$s", first)) ?? Context.Clock.NowMs;
                        WriteState("labels.repair_from", from);
                        WriteState("labels.repair_to", to);
                        WriteText("labels.repair_after", null);
                        Context.Log($"[OmniscienceV3] the Explore mirror fell behind the label outbox (read up to {cursor}, the outbox keeps {first} on): the messages labelled in between are being written again.");
                        cursor = first - 1;
                        WriteState("labels", cursor);
                        done += RepairLabels(sw);
                    }
                    rows = c.Query(null, "SELECT seq, message_id, at_ms FROM classify_outbox WHERE seq > $s ORDER BY seq LIMIT $l", r => (r.GetInt64(0), r.GetString(1), r.GetInt64(2)),
                        ("$s", cursor), ("$l", ChangeBatch));
                }
                if (rows.Count == 0) return done;
                done += MirrorMessages(rows.Select(r => r.Id).Distinct().ToList());
                cursor = rows[^1].Seq;
                WriteState("labels", cursor);
                WriteState("labels.at", rows[^1].At);
            }
            return done; // the budget is used: the next job carries on from the saved cursor
        }

        /// <summary>The first sequence number an outbox still holds (the next one it will issue when it is empty). Above the
        /// consumer's cursor + 1, rows it never read were pruned.</summary>
        private static long FirstRetained(SqliteConnection c, string table) =>
            c.Scalar<long?>(null, $"SELECT MIN(seq) FROM {table}")
            ?? (c.Scalar<long?>(null, "SELECT seq FROM sqlite_sequence WHERE name=$t", ("$t", table)) ?? 0) + 1;

        /// <summary>Writes again the messages labelled while the label outbox's rows were pruned unread (see
        /// <see cref="MirrorLabelOutbox"/>), in message order from its own saved place, for as long as the budget lasts.</summary>
        private int RepairLabels(Stopwatch sw)
        {
            if (ReadState("labels.repair_to") is not long to) return 0;
            long from = ReadState("labels.repair_from") ?? 0;
            string after = ReadText("labels.repair_after") ?? "";
            int done = 0;
            for (int step = 0; step == 0 || sw.Elapsed < Budget; step++)
            {
                List<string> ids;
                using (var c = Context.Stores.Intel.OpenRead())
                    ids = c.Query(null, "SELECT DISTINCT message_id FROM classify_message WHERE message_id > $a AND as_of_ms >= $f AND as_of_ms <= $t ORDER BY message_id LIMIT $l",
                        r => r.GetString(0), ("$a", after), ("$f", from), ("$t", to), ("$l", ChangeBatch));
                if (ids.Count == 0)
                {
                    ClearState("labels.repair_to");
                    ClearState("labels.repair_from");
                    WriteText("labels.repair_after", null);
                    return done;
                }
                done += MirrorMessages(ids);
                after = ids[^1];
                WriteText("labels.repair_after", after);
            }
            return done;
        }

        /// <summary>People whose zone changed get their messages' subject-lens zone rewritten (re-mirrored). One person at a
        /// time, oldest change first, a chunk at a time for as long as the job's budget lasts. The cursor is the change's
        /// instant and the person (many people change in one zones run, at one instant), and the person being rewritten
        /// keeps their own place, so the next job carries on where this one stopped instead of starting them again.</summary>
        private async Task<int> MirrorZoneChangesAsync(JobContext job, Stopwatch sw)
        {
            long since = ReadState("zones") ?? 0;
            // Null: everyone changed at `since` is done (a cursor saved before the person was kept means that too).
            string? sincePerson = ReadText("zones.person");
            List<(string Person, long At)> changed;
            using (var c = Context.Stores.Intel.OpenRead())
            {
                if (c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='rollup_zones'") == 0) return 0;
                changed = c.Query(null, "SELECT person_id, MAX(computed_at_ms) FROM rollup_zones WHERE computed_at_ms >= $s GROUP BY person_id", r => (r.GetString(0), r.GetInt64(1)), ("$s", since));
            }
            changed = changed.Where(c => c.At > since || (sincePerson != null && c.At == since && string.CompareOrdinal(c.Person, sincePerson) > 0))
                .OrderBy(c => c.At).ThenBy(c => c.Person, StringComparer.Ordinal).ToList();
            string? partial = ReadText("zones.partial"), partialAfter = ReadText("zones.after");
            long partialAt = ReadState("zones.partial_at") ?? -1;
            int done = 0;
            bool worked = false;
            foreach (var (person, at) in changed)
            {
                if (worked && sw.Elapsed >= Budget) return done;
                List<string> ids;
                using (var corpus = Context.Stores.Corpus.OpenRead())
                    ids = RollupModule.IdentitiesOf(corpus, person).SelectMany(id => corpus.Query(null, "SELECT message_id FROM messages WHERE author_identity_id=$i", r => r.GetString(0), ("$i", id)))
                        .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
                string? after = person == partial && at == partialAt ? partialAfter : null;
                foreach (var chunk in ids.Where(id => after == null || string.CompareOrdinal(id, after) > 0).Chunk(ChangeBatch))
                {
                    // At least one chunk a job, whatever the time: a job that never moved would leave the next one where it was.
                    if (worked && sw.Elapsed >= Budget) return done;
                    done += MirrorMessages(chunk);
                    worked = true;
                    WriteText("zones.partial", person);
                    WriteState("zones.partial_at", at);
                    WriteText("zones.after", chunk[^1]);
                    await job.ReportProgressAsync(new { zones = changed.Count, rewritten = done }).ConfigureAwait(false);
                }
                WriteState("zones", at);
                WriteText("zones.person", person);
                WriteText("zones.partial", null);
                WriteText("zones.after", null);
            }
            return done;
        }

        /// <summary>
        /// An erased person's rows are gone from the corpus: their mirror rows go too (the purge reaches the mirror, N20).
        /// "Gone" is read from the mirror's own tables, whose person columns only ever hold person ids. The datasets copied
        /// from other modules are not touched here (their person columns may hold other entities): the caller re-copies them
        /// whole, which removes whatever their module purged.
        /// </summary>
        private void EraseMissingPeople()
        {
            var columns = new[] { ("messages", "author"), ("events", "person"), ("relations", "person"), ("relations", "partner"), ("concepts", "author"), ("assertions", "subject") };
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (table, column) in columns.Append(("messages", "partner")))
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = $"SELECT DISTINCT {column} FROM {table} WHERE {column} IS NOT NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read()) ids.Add(r.GetString(0));
            }
            HashSet<string> alive;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                alive = corpus.QueryIn(null, "SELECT person_id FROM persons WHERE person_id IN ({keys})", ids, r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            var gone = ids.Where(i => !alive.Contains(i)).ToList();
            if (gone.Count == 0) return;
            foreach (var (table, column) in columns) DeleteIn(table, column, gone);
            // A message someone else wrote to the erased person stays; it just no longer names them.
            foreach (var chunk in gone.Chunk(500))
            {
                using var cmd = Db.CreateCommand();
                var names = chunk.Select((_, i) => "$p" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
                cmd.CommandText = $"UPDATE messages SET partner = NULL WHERE partner IN ({string.Join(",", names)})";
                for (int i = 0; i < chunk.Length; i++) cmd.Parameters.Add(new DuckDBParameter("p" + i.ToString(CultureInfo.InvariantCulture), chunk[i]));
                cmd.ExecuteNonQuery();
            }
        }

        private void RefreshPersonMap()
        {
            List<(string Person, string Canonical)> map;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                map = corpus.Query(null, "SELECT p.person_id, COALESCE(pc.canonical_id, p.person_id) FROM persons p LEFT JOIN person_canonical pc ON pc.person_id=p.person_id",
                    r => (r.GetString(0), r.GetString(1)));
            using var tx = Db.BeginTransaction();
            Exec("DELETE FROM person_map");
            using (var appender = Db.CreateAppender("person_map"))
                foreach (var (p, c) in map) appender.CreateRow().AppendValue(p).AppendValue(c).EndRow();
            tx.Commit();
        }

        /// <summary>
        /// Writes again every row that is theirs or names them: what they wrote, the replies to it, and their direct chats.
        /// A chunk at a time with a progress report, keeping its place (the change's sequence number and the last message
        /// written), and stopping once <paramref name="budget"/> is used after one chunk at least: someone with a hundred
        /// thousand messages took hours, said nothing, and was stopped and started again from the beginning.
        /// </summary>
        /// <param name="seq">Their latest change in the step; the step's people are rewritten in this order.</param>
        /// <returns>The rows written, and whether the person is finished.</returns>
        private async Task<(int Done, bool Finished)> RemirrorPersonAsync(JobContext job, long seq, string person, Stopwatch sw, TimeSpan budget, long cursor, long maxSeq)
        {
            long? pending = ReadState("remirror.seq");
            // Earlier people of the same step were finished by the job that stopped inside this step.
            if (pending is long p && seq < p) return (0, true);
            string? after = pending == seq ? ReadText("remirror.after") : null;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            using (var corpus = Context.Stores.Corpus.OpenRead())
                foreach (string i in RollupModule.IdentitiesOf(corpus, Context.Policy.Canonical(person)))
                {
                    ids.UnionWith(corpus.Query(null, "SELECT message_id FROM messages WHERE author_identity_id=$i", r => r.GetString(0), ("$i", i)));
                    ids.UnionWith(corpus.Query(null, "SELECT m.message_id FROM messages t JOIN messages m ON m.reply_to_message_id=t.message_id WHERE t.author_identity_id=$i", r => r.GetString(0), ("$i", i)));
                    ids.UnionWith(corpus.Query(null, """
                        SELECT m.message_id FROM messages m WHERE m.conversation_id IN (
                            SELECT cm.conversation_id FROM conversation_members cm JOIN conversations cv ON cv.conversation_id=cm.conversation_id WHERE cv.kind='dm' AND cm.identity_id=$i)
                        """, r => r.GetString(0), ("$i", i)));
                }
            int done = 0;
            bool worked = false;
            foreach (var chunk in ids.Where(id => after == null || string.CompareOrdinal(id, after) > 0).OrderBy(id => id, StringComparer.Ordinal).Chunk(ChangeBatch))
            {
                if (worked && sw.Elapsed >= budget) return (done, false);
                done += MirrorMessages(chunk);
                worked = true;
                WriteState("remirror.seq", seq);
                WriteText("remirror.after", chunk[^1]);
                await job.ReportProgressAsync(new { cursor, maxSeq, rewritten = done }).ConfigureAwait(false);
            }
            ClearState("remirror.seq");
            WriteText("remirror.after", null);
            return (done, true);
        }

        /// <summary>
        /// The people whose analysis is switched off (N20). The mirror keeps a plain copy of their raw rows, as the archive
        /// does, but no query ever returns a row that names them (see the engine's policy step).
        /// </summary>
        private bool RefreshOff()
        {
            var off = AnalysisOff.Load(Context.Stores).Persons.ToHashSet(StringComparer.Ordinal);
            var current = new HashSet<string>(StringComparer.Ordinal);
            using (var cmd = Db.CreateCommand())
            {
                cmd.CommandText = "SELECT person_id FROM off_persons";
                using var r = cmd.ExecuteReader();
                while (r.Read()) current.Add(r.GetString(0));
            }
            if (current.SetEquals(off)) return false;
            using var tx = Db.BeginTransaction();
            Exec("DELETE FROM off_persons");
            using (var appender = Db.CreateAppender("off_persons"))
                foreach (var p in off) appender.CreateRow().AppendValue(p).EndRow();
            tx.Commit();
            return true;
        }

        // ── events ───────────────────────────────────────────────────────────────

        private int MirrorReactions(IReadOnlyCollection<string> messageIds)
        {
            if (messageIds.Count == 0) return 0;
            List<(string Message, string Emoji, string Person, long At, string? Guild, string Channel, string Platform)> rows;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                rows = corpus.QueryIn(null, """
                    SELECT r.message_id, r.emoji_key, i.person_id, r.added_at_ms, m.guild_id, m.conversation_id, m.platform FROM reactions r
                    JOIN identities i ON i.identity_id=r.identity_id JOIN messages m ON m.message_id=r.message_id
                    WHERE r.message_id IN ({keys}) AND r.removed_at_ms IS NULL AND r.added_at_ms IS NOT NULL
                    """, messageIds, r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetStringOrNull(4), r.GetString(5), r.GetString(6)));
            using var tx = Db.BeginTransaction();
            foreach (var chunk in messageIds.Chunk(500))
            {
                using var cmd = Db.CreateCommand();
                var names = chunk.Select((_, i) => "$p" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
                cmd.CommandText = $"DELETE FROM events WHERE kind='reaction' AND split_part(event_id, '|', 1) IN ({string.Join(",", names)})";
                for (int i = 0; i < chunk.Length; i++) cmd.Parameters.Add(new DuckDBParameter("p" + i.ToString(CultureInfo.InvariantCulture), chunk[i]));
                cmd.ExecuteNonQuery();
            }
            using (var appender = Db.CreateAppender("events"))
                foreach (var r in rows)
                    appender.CreateRow().AppendValue(r.Message + "|" + r.Emoji + "|" + r.Person).AppendValue("reaction").AppendValue(r.At).AppendValue(r.Person)
                        .AppendValue(r.Guild).AppendValue(r.Channel).AppendValue(r.Platform).AppendValue((string?)null).AppendValue(r.Emoji)
                        .AppendValue((string?)null).AppendValue((string?)null).AppendValue((long?)null).EndRow();
            tx.Commit();
            return rows.Count;
        }

        private sealed record EventRow(long Id, long At, string Person, string? Guild, string? Channel, string Platform, string Source, string? Activity, string? Status, long? Duration);

        private static EventRow ReadEvent(SqliteDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetStringOrNull(3), r.GetStringOrNull(4), r.GetString(5), r.GetString(6),
            r.GetStringOrNull(8) is { } act ? ActivityName(act) : null, r.GetStringOrNull(9), r.IsDBNull(10) ? null : r.GetInt64(10));

        private const string VoiceSelect = "SELECT v.rowid, v.joined_at_ms, i.person_id, v.guild_id, v.channel_id, i.platform, v.source_id, NULL, NULL, v.left_reason, v.left_at_ms - v.joined_at_ms FROM voice_sessions v JOIN identities i ON i.identity_id=v.identity_id";

        /// <summary>Presence, voice, member and typing events, by each table's own cursor (open voice sessions are refreshed).</summary>
        private int MirrorEventTables()
        {
            int n = 0;
            n += MirrorEventTable("presence", "SELECT p.event_id, p.at_ms, i.person_id, p.guild_id, NULL, i.platform, p.source_id, NULL, p.activities_json, p.status, NULL FROM presence_events p JOIN identities i ON i.identity_id=p.identity_id WHERE p.event_id > $c ORDER BY p.event_id LIMIT 5000");
            n += MirrorEventTable("member", "SELECT e.event_id, e.at_ms, i.person_id, e.guild_id, NULL, i.platform, e.source_id, NULL, NULL, e.kind, NULL FROM member_events e JOIN identities i ON i.identity_id=e.identity_id WHERE e.event_id > $c ORDER BY e.event_id LIMIT 5000");
            n += MirrorEventTable("typing", "SELECT t.rowid, t.at_ms, i.person_id, c.guild_id, t.conversation_id, i.platform, t.source_id, NULL, NULL, NULL, NULL FROM typing_events t JOIN identities i ON i.identity_id=t.identity_id LEFT JOIN conversations c ON c.conversation_id=t.conversation_id WHERE t.rowid > $c ORDER BY t.rowid LIMIT 5000");
            n += MirrorEventTable("voice", VoiceSelect + " WHERE v.rowid > $c ORDER BY v.rowid LIMIT 5000");
            n += RefreshOpenVoice();
            return n;
        }

        private int MirrorEventTable(string kind, string sql)
        {
            long cursor = ReadState("events." + kind) ?? 0;
            List<EventRow> rows;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                rows = corpus.Query(null, sql, ReadEvent, ("$c", cursor));
            if (rows.Count == 0) return 0;
            WriteEvents(kind, rows);
            WriteState("events." + kind, Math.Max(cursor, rows.Max(r => r.Id)));
            return rows.Count;
        }

        private void WriteEvents(string kind, IReadOnlyList<EventRow> rows)
        {
            var ids = rows.Select(r => kind + ":" + r.Id.ToString(CultureInfo.InvariantCulture)).ToList();
            using var tx = Db.BeginTransaction();
            DeleteIn("events", "event_id", ids);
            using (var appender = Db.CreateAppender("events"))
                foreach (var r in rows)
                    appender.CreateRow().AppendValue(kind + ":" + r.Id.ToString(CultureInfo.InvariantCulture)).AppendValue(kind).AppendValue(r.At).AppendValue(r.Person)
                        .AppendValue(r.Guild).AppendValue(r.Channel).AppendValue(r.Platform).AppendValue(r.Source).AppendValue((string?)null).AppendValue(r.Activity)
                        .AppendValue(r.Status).AppendValue(r.Duration).EndRow();
            tx.Commit();
        }

        /// <summary>
        /// A voice session is one row, updated in place when it ends (same rowid): the sessions the mirror holds as still
        /// open are read again, and the ones that have ended or moved channel since are written again. Only those: a
        /// session left open for good (a missed leave) is not rewritten on every pass, and the new-rows cursor never moves back.
        /// </summary>
        private int RefreshOpenVoice()
        {
            var open = new Dictionary<long, string?>();
            using (var cmd = Db.CreateCommand())
            {
                cmd.CommandText = "SELECT event_id, channel FROM events WHERE kind='voice' AND duration_ms IS NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    if (long.TryParse(r.GetString(0).AsSpan("voice:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out long id))
                        open[id] = r.IsDBNull(1) ? null : r.GetString(1);
            }
            if (open.Count == 0) return 0;
            var changed = new List<EventRow>();
            using (var corpus = Context.Stores.Corpus.OpenRead())
                foreach (var chunk in open.Keys.Chunk(500))
                {
                    var args = chunk.Select((id, i) => ("$r" + i.ToString(CultureInfo.InvariantCulture), (object?)id)).ToArray();
                    changed.AddRange(corpus.Query(null, VoiceSelect + $" WHERE v.rowid IN ({string.Join(",", args.Select(a => a.Item1))})", ReadEvent, args)
                        .Where(row => row.Duration != null || row.Channel != open[row.Id]));
                }
            if (changed.Count == 0) return 0;
            WriteEvents("voice", changed);
            return changed.Count;
        }

        /// <summary>The first activity's name (game or track) from a presence payload; structural JSON reading.</summary>
        private static string? ActivityName(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0
                    && doc.RootElement[0].TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                    return name.GetString();
                return null;
            }
            catch (JsonException)
            {
                // An unreadable payload carries no activity name; the event itself is still mirrored.
                return null;
            }
        }

        // ── relations (rollup pair-days) ─────────────────────────────────────────

        private int MirrorRelations(Stopwatch sw)
        {
            long cursor = ReadState("rollup_changes") ?? 0;
            int done = 0;
            // At least one step each job (it follows the copy, whose own steps may have used the budget), then for as long
            // as the budget lasts; the cursor is saved after every step.
            for (int step = 0; step == 0 || sw.Elapsed < Budget; step++)
            {
                List<(long Seq, string Person, string Day)> changes;
                using (var c = Context.Stores.Intel.OpenRead())
                {
                    if (c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='rollup_changes'") == 0) return done;
                    // Fell behind the outbox's retention (rows it never read were pruned): which pair-days those rows named is
                    // lost, so every pair-day is copied again from the cells, and the outbox is read on from where that copy began.
                    if (FirstRetained(c, "rollup_changes") is var first && first > cursor + 1)
                    {
                        if (cursor > 0) Context.Log($"[OmniscienceV3] the Explore mirror fell behind the relations outbox (read up to {cursor}, the outbox keeps {first} on): every relation is being copied again.");
                        done += RebuildRelations(out cursor);
                        WriteState("rollup_changes", cursor);
                        continue;
                    }
                    changes = c.Query(null, "SELECT seq, subject_id, day FROM rollup_changes WHERE seq > $s AND subject_kind='person' ORDER BY seq LIMIT $l",
                        r => (r.GetInt64(0), r.GetString(1), r.GetString(2)), ("$s", cursor), ("$l", Batch));
                }
                if (changes.Count == 0) return done;
                var keys = changes.Select(c => (c.Person, c.Day)).Distinct().ToList();
                var rows = new List<(string Person, string Partner, string Day, int Replies, int Mentions, int Dm, int Reactions)>();
                using (var c = Context.Stores.Intel.OpenRead())
                    foreach (var (p, d) in keys)
                        rows.AddRange(d == "*"
                            ? c.Query(null, "SELECT person_id, partner_id, day, replies, mentions, dm_msgs, reactions FROM rollup_pair_day WHERE person_id=$p",
                                r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6)), ("$p", p))
                            : c.Query(null, "SELECT person_id, partner_id, day, replies, mentions, dm_msgs, reactions FROM rollup_pair_day WHERE person_id=$p AND day=$d",
                                r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6)), ("$p", p), ("$d", d)));
                using (var tx = Db.BeginTransaction())
                {
                    // The step's keys go into a scratch table and leave the relations in two joins: the table has no index, and
                    // one DELETE per key read all of it once per key (up to 5,000 times a step).
                    Exec("CREATE TEMP TABLE IF NOT EXISTS relation_keys(person VARCHAR, day_text VARCHAR)");
                    Exec("DELETE FROM relation_keys");
                    foreach (var chunk in keys.Chunk(500))
                    {
                        using var cmd = Db.CreateCommand();
                        var values = new List<string>(chunk.Length);
                        for (int i = 0; i < chunk.Length; i++)
                        {
                            string n = i.ToString(CultureInfo.InvariantCulture);
                            values.Add($"($p{n}, $d{n})");
                            cmd.Parameters.Add(new DuckDBParameter("p" + n, chunk[i].Person));
                            cmd.Parameters.Add(new DuckDBParameter("d" + n, chunk[i].Day));
                        }
                        cmd.CommandText = "INSERT INTO relation_keys VALUES " + string.Join(",", values);
                        cmd.ExecuteNonQuery();
                    }
                    Exec("DELETE FROM relations WHERE person IN (SELECT person FROM relation_keys WHERE day_text = '*')");
                    Exec("DELETE FROM relations WHERE EXISTS (SELECT 1 FROM relation_keys k WHERE k.person = relations.person AND k.day_text = relations.day_text)");
                    using (var appender = Db.CreateAppender("relations"))
                        foreach (var r in rows) AppendRelation(appender, r.Person, r.Partner, r.Day, r.Replies, r.Mentions, r.Dm, r.Reactions);
                    tx.Commit();
                }
                done += rows.Count;
                cursor = changes[^1].Seq;
                WriteState("rollup_changes", cursor);
            }
            return done;
        }

        private static void AppendRelation(DuckDBAppender appender, string person, string partner, string day, int replies, int mentions, int dm, int reactions) =>
            appender.CreateRow().AppendValue(person + "|" + partner + "|" + day).AppendValue(Zones.DayStartUtcMs(RollupModule.ParseDay(day), TimeZoneInfo.Utc))
                .AppendValue(day).AppendValue(person).AppendValue(partner).AppendValue(replies).AppendValue(mentions).AppendValue(dm)
                .AppendValue(reactions).AppendValue(replies + mentions + dm + reactions).EndRow();

        /// <summary>Copies every pair-day again, streamed in one transaction. <paramref name="head"/> is the outbox's last
        /// sequence number, read before the cells: a cell rebuilt while they are read is named after it, and read again.</summary>
        private int RebuildRelations(out long head)
        {
            int n = 0;
            using var c = Context.Stores.Intel.OpenRead();
            head = Math.Max(c.Scalar<long?>(null, "SELECT MAX(seq) FROM rollup_changes") ?? 0,
                c.Scalar<long?>(null, "SELECT seq FROM sqlite_sequence WHERE name='rollup_changes'") ?? 0);
            using var tx = Db.BeginTransaction();
            Exec("DELETE FROM relations");
            using (var appender = Db.CreateAppender("relations"))
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT person_id, partner_id, day, replies, mentions, dm_msgs, reactions FROM rollup_pair_day";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    AppendRelation(appender, r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6));
                    n++;
                }
            }
            tx.Commit();
            return n;
        }

        // ── engine datasets (every few minutes) ──────────────────────────────────

        /// <summary>Concept hits, facts, tactic runs and jobs are bounded tables, rebuilt whole; LLM calls are appended by id;
        /// every dataset another module offers is copied from its table (<see cref="MirrorSources"/>).</summary>
        private async Task<string?> MirrorEngineAsync(JobContext job)
        {
            var ct = job.Cancellation;
            await writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                int concepts = RebuildConcepts(), assertions = RebuildAssertions(), runs = RebuildTacticRuns(), jobs = RebuildJobs(), calls = AppendLlmCalls();
                var modules = MirrorSources(ct);
                WriteState("as_of", Context.Clock.NowMs);
                Bump();
                return JsonSerializer.Serialize(new { concepts, assertions, runs, jobs, calls, modules });
            }
            finally
            {
                writeGate.Release();
            }
        }

        private int Rebuild<T>(string table, IReadOnlyList<T> rows, Action<DuckDBAppender, T> append)
        {
            using var tx = Db.BeginTransaction();
            Exec($"DELETE FROM {table}");
            using (var appender = Db.CreateAppender(table))
                foreach (var r in rows) append(appender, r);
            tx.Commit();
            return rows.Count;
        }

        private bool IntelHas(SqliteConnection c, string table) => c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$t", ("$t", table)) > 0;

        private int RebuildConcepts()
        {
            List<(string Item, string Task, double P)> hits;
            Dictionary<string, string> names;
            using (var c = Context.Stores.Intel.OpenRead())
            {
                if (!IntelHas(c, "classify_concepts")) return 0;
                // The concept labels alone, through the index on the task: LIKE 'concept:%' could not use it (LIKE ignores
                // case, the index does not), so every label of every message was read to find them, every five minutes.
                hits = c.Query(null, "SELECT item_id, task, probability FROM labels INDEXED BY ix_labels_task_label WHERE task >= 'concept:' AND task < 'concept;' AND item_kind='message'",
                    r => (r.GetString(0), r.GetString(1), r.GetDouble(2)));
                names = c.Query(null, "SELECT concept_id, name FROM classify_concepts WHERE state IN ('active','applying')", r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2);
            }
            Dictionary<string, (long At, string? Person, string Conv, string? Guild)> meta;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                meta = corpus.QueryIn(null, "SELECT m.message_id, m.sent_at_ms, i.person_id, m.conversation_id, m.guild_id FROM messages m LEFT JOIN identities i ON i.identity_id=m.author_identity_id WHERE m.message_id IN ({keys})",
                    hits.Select(h => h.Item).Distinct().ToList(), r => (r.GetString(0), (r.GetInt64(1), r.GetStringOrNull(2), r.GetString(3), r.GetStringOrNull(4)))).ToDictionary(x => x.Item1, x => x.Item2);
            var rows = hits.Where(h => meta.ContainsKey(h.Item) && names.ContainsKey(h.Task["concept:".Length..])).ToList();
            return Rebuild("concepts", rows, (a, h) =>
            {
                var m = meta[h.Item];
                string id = h.Task["concept:".Length..];
                a.CreateRow().AppendValue(h.Item + "|" + id).AppendValue(h.Item).AppendValue(m.At).AppendValue(m.Person).AppendValue(m.Conv).AppendValue(m.Guild)
                    .AppendValue(names[id]).AppendValue(id).AppendValue(h.P).EndRow();
            });
        }

        private int RebuildAssertions()
        {
            // Where the knowledge layer offers its own facts dataset (as in production) this one is not served, so no query can
            // read the copy: none is kept, and one that an earlier version left in the file is emptied.
            if (!bound.ContainsKey(ExploreDatasets.Assertions))
            {
                if (CountRows("assertions") > 0) Exec("DELETE FROM assertions");
                return 0;
            }
            List<(string Id, long Rec, long? From, long? To, long? Asserted, string Subject, string Attr, string? Value, string Status, string Module, string? Model, string? Pv, double? P, string? Modality, long? Sup, long? Ret)> rows;
            using (var c = Context.Stores.Intel.OpenRead())
                rows = c.Query(null, """
                    SELECT assertion_id, recorded_at_ms, COALESCE(valid_from_earliest_ms, valid_from_latest_ms), COALESCE(valid_to_latest_ms, valid_to_earliest_ms), asserted_at_ms,
                           subject_id, attribute, value_text, status, module_id, model, prompt_version, probability, modality, superseded_at_ms, retracted_at_ms
                    FROM assertions WHERE subject_kind='person'
                    """, r => (r.GetString(0), r.GetInt64(1), r.GetInt64OrNull(2), r.GetInt64OrNull(3), r.GetInt64OrNull(4), r.GetString(5), r.GetString(6), r.GetStringOrNull(7),
                        r.GetString(8), r.GetString(9), r.GetStringOrNull(10), r.GetStringOrNull(11), r.GetDoubleOrNull(12), r.GetStringOrNull(13), r.GetInt64OrNull(14), r.GetInt64OrNull(15)));
            return Rebuild("assertions", rows, (a, x) => a.CreateRow().AppendValue(x.Id).AppendValue(x.Rec).AppendValue(x.From).AppendValue(x.To).AppendValue(x.Asserted)
                .AppendValue(x.Subject).AppendValue(x.Attr).AppendValue(x.Value).AppendValue(x.Status).AppendValue(x.Module).AppendValue(x.Model).AppendValue(x.Pv)
                .AppendValue(x.P).AppendValue(x.Modality).AppendValue(x.Sup).AppendValue(x.Ret).EndRow());
        }

        private int RebuildTacticRuns()
        {
            List<(string Id, long Created, string Tactic, string State, string Actor, long? Duration, string? Error)> rows;
            using (var c = Context.Stores.Intel.OpenRead())
            {
                if (!IntelHas(c, "tactic_runs")) return 0;
                rows = c.Query(null, "SELECT run_id, created_at_ms, tactic_key, state, actor, finished_at_ms - started_at_ms, error FROM tactic_runs",
                    r => (r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64OrNull(5), r.GetStringOrNull(6)));
            }
            return Rebuild("tactic_runs", rows, (a, x) => a.CreateRow().AppendValue(x.Id).AppendValue(x.Created).AppendValue(x.Tactic).AppendValue(x.State).AppendValue(x.Actor)
                .AppendValue(x.Duration).AppendValue(x.Error).EndRow());
        }

        /// <summary>
        /// The jobs dataset is a whole copy of the jobs table. With an ordinary queue that is a few thousand rows every five
        /// minutes; with a backlog it was every row of a million-row, gigabyte table, read from a drive that the same jobs
        /// were waiting on (and one such copy was stopped after two hours without a sign of progress, 20 Nov 2026). Above
        /// <see cref="LargeJobs"/> rows it is copied every <see cref="LargeJobsEvery"/> instead; what the pages count comes
        /// from the queue's own counters, not from this copy. Returns the rows copied (0 when it was not due).
        /// </summary>
        private int RebuildJobs()
        {
            long now = Context.Clock.NowMs;
            int copied;
            using (var c = Context.Stores.Intel.OpenRead())
            {
                long total = c.Scalar<long?>(null, "SELECT SUM(n) FROM job_counts") ?? 0;
                if (total > LargeJobs && ReadState("jobs.copied_at") is long last && now >= last && now - last < (long)LargeJobsEvery.TotalMilliseconds) return 0;
                // Row by row from one table to the other: a backlog's million rows are never held in memory at once.
                using var tx = Db.BeginTransaction();
                Exec("DELETE FROM jobs");
                using (var appender = Db.CreateAppender("jobs"))
                    copied = c.Scan(null, "SELECT job_id, created_at_ms, module_id, kind, state, attempts, finished_at_ms - started_at_ms, error_class FROM jobs", r =>
                    {
                        appender.CreateRow().AppendValue(r.GetInt64(0).ToString(CultureInfo.InvariantCulture)).AppendValue(r.GetInt64(1)).AppendValue(r.GetString(2))
                            .AppendValue(r.GetString(3)).AppendValue(r.GetString(4)).AppendValue(r.GetInt32(5)).AppendValue(r.GetInt64OrNull(6)).AppendValue(r.GetStringOrNull(7)).EndRow();
                        return true;
                    });
                tx.Commit();
            }
            WriteState("jobs.copied_at", now);
            return copied;
        }

        private int AppendLlmCalls()
        {
            long cursor = ReadState("llm_calls") ?? 0;
            List<(long Id, long At, string Module, string Purpose, string? Model, string? Wc, string Outcome, string? Pv, long? Pt, long? Ct, long? Cpt, long? Lat)> rows;
            using (var c = Context.Stores.Intel.OpenRead())
                rows = c.Query(null, """
                    SELECT call_id, at_ms, module_id, purpose, model, work_class, outcome, prompt_version, prompt_tokens, cached_tokens, completion_tokens, latency_ms
                    FROM llm_calls WHERE call_id > $c ORDER BY call_id LIMIT 50000
                    """, r => (r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetString(6), r.GetStringOrNull(7),
                        r.GetInt64OrNull(8), r.GetInt64OrNull(9), r.GetInt64OrNull(10), r.GetInt64OrNull(11)), ("$c", cursor));
            if (rows.Count == 0) return 0;
            using (var appender = Db.CreateAppender("llm_calls"))
                foreach (var x in rows)
                    appender.CreateRow().AppendValue(x.Id.ToString(CultureInfo.InvariantCulture)).AppendValue(x.At).AppendValue(x.Module).AppendValue(x.Purpose)
                        .AppendValue(x.Model).AppendValue(x.Wc).AppendValue(x.Outcome).AppendValue(x.Pv).AppendValue(x.Pt).AppendValue(x.Ct).AppendValue(x.Cpt).AppendValue(x.Lat).EndRow();
            WriteState("llm_calls", rows[^1].Id);
            return rows.Count;
        }
    }
}
