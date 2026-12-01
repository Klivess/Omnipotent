using System.Globalization;
using System.Text;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Services.OmniscienceV3.Knowledge.Evidence
{
    /// <summary>Why a message is evidence about the subject.</summary>
    public enum EvidenceRelation { Authored, ReplyToSubject, RepliedBySubject, Mention }

    /// <summary>A message in the subject's evidence stream (lightweight: what coverage and planning need).</summary>
    public sealed record EvidenceAnchor(string MessageId, int Version, long SentAtMs, long OrderKey, string ConversationId, long IngestSeq, EvidenceRelation Relation);

    /// <summary>A contiguous stretch of one conversation: the anchors plus the surrounding messages that give them meaning.</summary>
    public sealed record Segment(string ConversationId, ConversationInfo? Conversation, IReadOnlyList<CorpusMessage> Messages, IReadOnlyList<string> AnchorIds)
    {
        public long FromMs => Messages.Count == 0 ? 0 : Messages[0].SentAtMs;
        public long ToMs => Messages.Count == 0 ? 0 : Messages[^1].SentAtMs;
    }

    /// <summary>One context-filling unit of evidence: rendered text, the roster, and the reference map for verification.</summary>
    public sealed record EvidenceSlice(
        int Index,
        string EvidenceText,
        string RosterText,
        IReadOnlyList<SliceMessage> Messages,
        IReadOnlyList<string> AnchorIds,
        long FromMs,
        long ToMs,
        int EstimatedTokens,
        Roster Roster)
    {
        private Dictionary<string, SliceMessage>? byRef;
        private Dictionary<string, SliceMessage>? byId;

        /// <summary>The segments the slice was rendered from (re-packed smaller when the model overflows or truncates).</summary>
        public IReadOnlyList<Segment> Segments { get; init; } = Array.Empty<Segment>();

        /// <summary>
        /// The references a claim read from this slice may cite; null for every message in it. A part of a job's shared
        /// context (<see cref="EvidenceContext.View"/>) holds the whole context, so that a correction, a plan or the time of a
        /// statement can point anywhere in it, but a claim stands on the messages of its own part only.
        /// </summary>
        public IReadOnlySet<string>? Citable { get; init; }

        public bool CanCite(SliceMessage message) => Citable == null || Citable.Contains(message.Ref);

        /// <summary>The number of a reference as rendered ("m:12" is 12).</summary>
        public static int RefNumber(string reference) =>
            int.TryParse(NormalizeRef(reference).AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;

        public SliceMessage? ByRef(string reference)
        {
            byRef ??= Messages.ToDictionary(m => m.Ref, StringComparer.OrdinalIgnoreCase);
            return byRef.GetValueOrDefault(NormalizeRef(reference));
        }

        public SliceMessage? ById(string messageId)
        {
            byId ??= Messages.ToDictionary(m => m.MessageId, StringComparer.Ordinal);
            return byId.GetValueOrDefault(messageId);
        }

        /// <summary>"m:12", "M12", "[m:12]", 12 or "12" all name the same reference (F196: string refs were dropped).</summary>
        public static string NormalizeRef(string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return "";
            string r = reference.Trim().Trim('[', ']', ' ').ToLowerInvariant();
            if (r.StartsWith("m:", StringComparison.Ordinal)) r = r[2..];
            else if (r.StartsWith('m')) r = r[1..];
            return int.TryParse(r.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? "m:" + n.ToString(CultureInfo.InvariantCulture) : "";
        }
    }

    /// <summary>Segments that are read together (a slice, or a part of a shared context), and their estimated size.</summary>
    public sealed record SegmentGroup(IReadOnlyList<Segment> Segments, int EstimatedTokens);

    /// <summary>One part of a shared context: what one reading writes claims for. It holds the references m:<paramref name="FirstRef"/>
    /// to m:<paramref name="LastRef"/>, and its anchors are the anchors among them. <paramref name="Group"/> is the index of the
    /// group it was rendered from.</summary>
    public sealed record ContextPart(int Number, int Group, int FirstRef, int LastRef, IReadOnlyList<string> AnchorIds, int EstimatedTokens);

    /// <summary>
    /// A job's evidence as one context: the segments of all its parts rendered once, in order, with one roster and one run
    /// of references, each part under a header of its own. Every question of the job is asked over this one text, so the
    /// provider prefills it once and serves it from its prefix cache to every question after the first, and every reading
    /// sees everything the job holds, not only the part it writes claims for.
    /// </summary>
    public sealed record EvidenceContext(EvidenceSlice Whole, IReadOnlyList<ContextPart> Parts)
    {
        /// <summary>The slice the messages m:<paramref name="firstRef"/> to m:<paramref name="lastRef"/> are read as: the whole
        /// context to read them by, those messages to cite, and the anchors among them to cover.</summary>
        public EvidenceSlice View(int index, int firstRef, int lastRef)
        {
            var citable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int n = firstRef; n <= lastRef; n++) citable.Add("m:" + n.ToString(CultureInfo.InvariantCulture));
            var anchors = Whole.AnchorIds.Where(id => Whole.ById(id) is { } m && citable.Contains(m.Ref)).ToList();
            return Whole with { Index = index, AnchorIds = anchors, Citable = citable };
        }
    }

    public sealed record AssemblyOptions
    {
        public int ContextBefore { get; init; } = 8;
        public int ContextAfter { get; init; } = 8;
        /// <summary>Two anchors further apart than this start separate segments even in a DM.</summary>
        public long SegmentGapMs { get; init; } = (long)TimeSpan.FromHours(6).TotalMilliseconds;
        public int MaxMessageChars { get; init; } = 4_000;
        public int MaxSegmentMessages { get; init; } = 600;
        /// <summary>At most this many anchors are planned per job, oldest first (the rest stay pending for the next job).</summary>
        public int MaxAnchorsPerJob { get; init; } = 4_000;
    }

    /// <summary>
    /// The evidence assembler (plan "Knowledge &amp; deduction"): per tracked person, a chronological stream of everything they
    /// wrote, the messages they reply to, the replies to them and every message @-mentioning them, assembled into whole
    /// conversation segments (DMs whole, busy channels as windows around the evidence) and packed into slices that fill the
    /// model's real window (fixes F020/F183/F186). Coverage is per message version on the ingest sequence, so backfilled
    /// history and edits are picked up whenever they land (F178/F182/F205), and messages without text (attachments,
    /// stickers, forwards) are included as typed evidence (F180).
    /// </summary>
    public sealed class EvidenceAssembler
    {
        private readonly KnowledgeKit kit;
        private readonly AssemblyOptions options;

        public EvidenceAssembler(KnowledgeKit kit, AssemblyOptions? options = null)
        {
            this.kit = kit;
            this.options = options ?? new AssemblyOptions();
        }

        public AssemblyOptions Options => options;

        private OmniscienceStores Stores => kit.Context.Stores;

        /// <summary>Every anchor of the subject's evidence stream up to <paramref name="asOfMs"/> (lightweight rows, oldest first).</summary>
        public IReadOnlyList<EvidenceAnchor> Anchors(IReadOnlyCollection<string> identityIds, long asOfMs)
        {
            var anchors = new Dictionary<string, EvidenceAnchor>(StringComparer.Ordinal);
            using var c = Stores.Corpus.OpenRead();
            var authored = new List<EvidenceAnchor>();
            // What each message replies to is read with the message: asked for separately, it was a second lookup of every
            // one of the person's rows (140,000 for the busiest people, on every job).
            var parents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var identity in identityIds)
                authored.AddRange(c.Query(null, """
                    SELECT message_id, current_version, sent_at_ms, order_key, conversation_id, ingest_seq, reply_to_message_id FROM messages
                    WHERE author_identity_id=$a AND sent_at_ms <= $t
                    """, r =>
                    {
                        if (!r.IsDBNull(6)) parents.Add(r.GetString(6));
                        return new EvidenceAnchor(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), EvidenceRelation.Authored);
                    },
                    ("$a", identity), ("$t", asOfMs)));
            foreach (var a in authored) anchors[a.MessageId] = a;
            var authoredIds = authored.Select(a => a.MessageId).ToList();

            // Replies to the subject.
            foreach (var a in c.QueryIn(null, """
                         SELECT message_id, current_version, sent_at_ms, order_key, conversation_id, ingest_seq FROM messages WHERE reply_to_message_id IN ({keys})
                         """, authoredIds, r => new EvidenceAnchor(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), EvidenceRelation.ReplyToSubject)))
                if (a.SentAtMs <= asOfMs) anchors.TryAdd(a.MessageId, a);

            // Messages the subject replied to.
            foreach (var a in c.QueryIn(null, "SELECT message_id, current_version, sent_at_ms, order_key, conversation_id, ingest_seq FROM messages WHERE message_id IN ({keys})", parents.ToList(),
                         r => new EvidenceAnchor(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), EvidenceRelation.RepliedBySubject)))
                if (a.SentAtMs <= asOfMs) anchors.TryAdd(a.MessageId, a);

            // @-mentions of the subject.
            var mentionIds = c.QueryIn(null, "SELECT message_id FROM message_mentions WHERE target_kind='user' AND target_id IN ({keys})", identityIds.ToList(), r => r.GetString(0))
                .Distinct(StringComparer.Ordinal).ToList();
            foreach (var a in c.QueryIn(null, "SELECT message_id, current_version, sent_at_ms, order_key, conversation_id, ingest_seq FROM messages WHERE message_id IN ({keys})", mentionIds,
                         r => new EvidenceAnchor(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), EvidenceRelation.Mention)))
                if (a.SentAtMs <= asOfMs) anchors.TryAdd(a.MessageId, a);

            return anchors.Values.OrderBy(a => a.SentAtMs).ThenBy(a => a.OrderKey).ThenBy(a => a.IngestSeq).ThenBy(a => a.MessageId, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// X17: the subject's anchors among chosen messages only — what they wrote, what replies to them, what they replied to
        /// and what @-mentions them — so a targeted run reads the selection, not their whole history. A chosen message that is
        /// none of these is not evidence about this subject (another subject of the same run may read it).
        /// </summary>
        public IReadOnlyList<EvidenceAnchor> AnchorsAmong(IReadOnlyCollection<string> messageIds, IReadOnlyCollection<string> identityIds, long asOfMs)
        {
            if (messageIds.Count == 0 || identityIds.Count == 0) return Array.Empty<EvidenceAnchor>();
            var own = identityIds.ToHashSet(StringComparer.Ordinal);
            var chosen = messageIds.Distinct(StringComparer.Ordinal).ToList();
            using var c = Stores.Corpus.OpenRead();
            var rows = c.QueryIn(null, """
                SELECT m.message_id, m.current_version, m.sent_at_ms, m.order_key, m.conversation_id, m.ingest_seq, m.author_identity_id, p.author_identity_id
                FROM messages m LEFT JOIN messages p ON p.message_id = m.reply_to_message_id
                WHERE m.message_id IN ({keys})
                """, chosen, r => (Anchor: new EvidenceAnchor(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), EvidenceRelation.Authored),
                    Author: r.GetStringOrNull(6), ParentAuthor: r.GetStringOrNull(7)));
            var mentioning = c.QueryIn(null, "SELECT message_id, target_id FROM message_mentions WHERE target_kind='user' AND message_id IN ({keys})", chosen,
                    r => (Message: r.GetString(0), Target: r.GetString(1)))
                .Where(x => own.Contains(x.Target)).Select(x => x.Message).ToHashSet(StringComparer.Ordinal);
            var answeredBySubject = c.QueryIn(null, "SELECT reply_to_message_id, author_identity_id FROM messages WHERE reply_to_message_id IN ({keys})", chosen,
                    r => (Parent: r.GetString(0), Author: r.GetStringOrNull(1)))
                .Where(x => x.Author != null && own.Contains(x.Author)).Select(x => x.Parent).ToHashSet(StringComparer.Ordinal);
            var anchors = new List<EvidenceAnchor>();
            foreach (var (anchor, author, parentAuthor) in rows)
            {
                if (anchor.SentAtMs > asOfMs) continue;
                EvidenceRelation? relation = author != null && own.Contains(author) ? EvidenceRelation.Authored
                    : parentAuthor != null && own.Contains(parentAuthor) ? EvidenceRelation.ReplyToSubject
                    : answeredBySubject.Contains(anchor.MessageId) ? EvidenceRelation.RepliedBySubject
                    : mentioning.Contains(anchor.MessageId) ? EvidenceRelation.Mention
                    : null;
                if (relation is { } rel) anchors.Add(anchor with { Relation = rel });
            }
            return anchors.OrderBy(a => a.SentAtMs).ThenBy(a => a.OrderKey).ThenBy(a => a.IngestSeq).ThenBy(a => a.MessageId, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Messages that mention the subject by name or alias without an @ (plan "every message mentioning them by @, name or alias"),
        /// scoped to the conversations the subject belongs to (names are community-scoped: another "Sam" elsewhere is not them),
        /// excluding the subject's own messages. The model decides relevance; this only widens what it reads.
        /// </summary>
        /// <param name="scanPerName">How many of a name's most recent matches are looked at (each is one row read).</param>
        public IReadOnlyList<EvidenceAnchor> NameMentions(IReadOnlyCollection<string> names, IReadOnlyCollection<string> conversations, IReadOnlyCollection<string> ownIdentities,
            long asOfMs, int limitPerName = 400, int scanPerName = 4_000)
        {
            var result = new Dictionary<string, EvidenceAnchor>(StringComparer.Ordinal);
            if (names.Count == 0 || conversations.Count == 0) return Array.Empty<EvidenceAnchor>();
            var own = ownIdentities.ToHashSet(StringComparer.Ordinal);
            var theirs = conversations.ToHashSet(StringComparer.Ordinal);
            using var c = Stores.Corpus.OpenRead();
            foreach (var name in names.Select(n => n.Trim()).Where(n => n.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).Take(12))
            {
                string phrase = "\"" + new string(name.Where(ch => char.IsLetterOrDigit(ch) || ch == ' ' || ch == '-' || ch == '\'').ToArray()).Trim() + "\"";
                if (phrase.Length <= 2) continue;
                // One pass per name: its most recent matches, from the full-text index alone, and then only those rows.
                // Whether a match is in one of the subject's conversations is settled in memory. This ran once for every 200
                // of the subject's conversations before, each run matching the name again over the whole archive and reading
                // the row of every match to test the conversation: for someone in thousands of conversations with a name that
                // is also a word, millions of row reads before a single slice was read.
                var rows = new List<long>();
                try
                {
                    c.Scan(null, "SELECT rowid FROM messages_fts WHERE messages_fts MATCH $q ORDER BY rowid DESC LIMIT $n", r => { rows.Add(r.GetInt64(0)); return true; },
                        ("$q", phrase), ("$n", scanPerName));
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.Message.Contains("fts5", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("syntax", StringComparison.OrdinalIgnoreCase))
                {
                    // A name the full-text grammar cannot express finds nothing by name; @-mentions still work.
                    continue;
                }
                int found = 0;
                foreach (var chunk in rows.Chunk(500))
                {
                    foreach (var a in c.Query(null, $"""
                                 SELECT message_id, current_version, sent_at_ms, order_key, conversation_id, ingest_seq, author_identity_id
                                 FROM messages WHERE rowid IN ({string.Join(",", chunk)})
                                 """, r => (Anchor: new EvidenceAnchor(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), EvidenceRelation.Mention),
                                     Author: r.GetString(6))).OrderByDescending(x => x.Anchor.SentAtMs))
                    {
                        if (found >= limitPerName) break;
                        if (a.Anchor.SentAtMs <= asOfMs && theirs.Contains(a.Anchor.ConversationId) && !own.Contains(a.Author) && result.TryAdd(a.Anchor.MessageId, a.Anchor)) found++;
                    }
                    if (found >= limitPerName) break;
                }
            }
            return result.Values.ToList();
        }

        /// <summary>Anchors not yet covered at their current version by <paramref name="promptVersion"/>.</summary>
        public IReadOnlyList<EvidenceAnchor> Uncovered(string personId, IReadOnlyList<EvidenceAnchor> anchors, string promptVersion)
        {
            if (anchors.Count == 0) return Array.Empty<EvidenceAnchor>();
            // Asked about these anchors only: everything the person has ever had read (a row per message) used to be
            // loaded to answer for a handful of them.
            Dictionary<string, (int Version, string Prompt)> covered;
            using (var c = Stores.Intel.OpenRead())
                covered = c.QueryIn(null, "SELECT message_id, message_version, prompt_version FROM kn_coverage WHERE message_id IN ({keys}) AND person_id=$p",
                        anchors.Select(a => a.MessageId).Distinct(StringComparer.Ordinal).ToList(), r => (Id: r.GetString(0), V: r.GetInt32(1), P: r.GetString(2)), 500, ("$p", personId))
                    .ToDictionary(x => x.Id, x => (x.V, x.P), StringComparer.Ordinal);
            return anchors.Where(a => !covered.TryGetValue(a.MessageId, out var cv) || cv.Version < a.Version || cv.Prompt != promptVersion).ToList();
        }

        /// <summary>Whole-conversation segments around the anchors: DMs and small groups keep everything between nearby anchors;
        /// busy channels keep a window either side of each anchor. Overlapping windows merge.</summary>
        public IReadOnlyList<Segment> Segments(IReadOnlyList<EvidenceAnchor> anchors)
        {
            var conversations = kit.Corpus.Conversations(anchors.Select(a => a.ConversationId).Distinct(StringComparer.Ordinal).ToList());
            var segments = new List<Segment>();
            foreach (var group in anchors.GroupBy(a => a.ConversationId, StringComparer.Ordinal))
            {
                conversations.TryGetValue(group.Key, out var info);
                bool intimate = info?.Kind is "dm" or "group_dm" or "imported_chat";
                var ordered = group.OrderBy(a => a.SentAtMs).ThenBy(a => a.OrderKey).ToList();
                // Cluster anchors by time gap.
                var clusters = new List<List<EvidenceAnchor>>();
                foreach (var a in ordered)
                {
                    if (clusters.Count == 0 || a.SentAtMs - clusters[^1][^1].SentAtMs > options.SegmentGapMs) clusters.Add(new List<EvidenceAnchor>());
                    clusters[^1].Add(a);
                }
                foreach (var cluster in clusters)
                {
                    var messages = new Dictionary<string, CorpusMessage>(StringComparer.Ordinal);
                    if (intimate)
                    {
                        long from = cluster[0].SentAtMs, to = cluster[^1].SentAtMs;
                        foreach (var m in kit.Corpus.Window(group.Key, from, options.ContextBefore, 0)) messages[m.MessageId] = m;
                        foreach (var m in kit.Corpus.ConversationRange(group.Key, from, to, options.MaxSegmentMessages * 2)) messages[m.MessageId] = m;
                        foreach (var m in kit.Corpus.Window(group.Key, to + 1, 0, options.ContextAfter)) messages[m.MessageId] = m;
                    }
                    else
                    {
                        foreach (var a in cluster)
                            foreach (var m in kit.Corpus.Window(group.Key, a.SentAtMs, options.ContextBefore, options.ContextAfter)) messages[m.MessageId] = m;
                    }
                    // Anchors missing from the windows (rare: identical timestamps beyond the window) are added explicitly.
                    var missing = cluster.Where(a => !messages.ContainsKey(a.MessageId)).Select(a => a.MessageId).ToList();
                    foreach (var m in kit.Corpus.Messages(missing)) messages[m.MessageId] = m;
                    var orderedMessages = CorpusReader.Ordered(messages.Values).ToList();
                    var anchorIds = cluster.Select(a => a.MessageId).ToHashSet(StringComparer.Ordinal);
                    // Split very long stretches so one segment never exceeds a slice on its own.
                    foreach (var chunk in orderedMessages.Chunk(options.MaxSegmentMessages))
                    {
                        var ids = chunk.Where(m => anchorIds.Contains(m.MessageId)).Select(m => m.MessageId).ToList();
                        if (ids.Count > 0) segments.Add(new Segment(group.Key, info, chunk, ids));
                    }
                }
            }
            return segments.OrderBy(s => s.FromMs).ThenBy(s => s.ConversationId, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Packs segments, oldest first, into slices of at most <paramref name="tokenBudget"/> estimated tokens (the caller
        /// passes the model's real window minus output, margin, system prompt and profile). A segment bigger than the budget
        /// is split by messages.
        /// </summary>
        public IReadOnlyList<EvidenceSlice> Pack(string subjectPersonId, IReadOnlyList<Segment> segments, int tokenBudget, TokenEstimator estimator) =>
            Group(subjectPersonId, segments, tokenBudget, estimator).Select((g, i) => Render(subjectPersonId, i, g.Segments, estimator)).ToList();

        /// <summary>
        /// Groups segments, oldest first, into groups of at most <paramref name="tokenBudget"/> estimated tokens (a segment
        /// bigger than the budget is split by messages), without rendering them: one group is a slice of its own
        /// (<see cref="Pack"/>) or a part of a shared context (<see cref="RenderContext"/>).
        /// </summary>
        public IReadOnlyList<SegmentGroup> Group(string subjectPersonId, IReadOnlyList<Segment> segments, int tokenBudget, TokenEstimator estimator)
        {
            var groups = new List<SegmentGroup>();
            var pending = new List<Segment>();
            int pendingTokens = 0;
            foreach (var segment in segments)
            {
                foreach (var (part, cost) in SplitToFit(subjectPersonId, segment, tokenBudget, estimator))
                {
                    if (pending.Count > 0 && pendingTokens + cost > tokenBudget)
                    {
                        groups.Add(new SegmentGroup(pending, pendingTokens));
                        pending = new List<Segment>();
                        pendingTokens = 0;
                    }
                    pending.Add(part);
                    pendingTokens += cost;
                }
            }
            if (pending.Count > 0) groups.Add(new SegmentGroup(pending, pendingTokens));
            return groups;
        }

        /// <summary>A segment, or the pieces of it that fit the budget, each with its estimated size (estimated once: an
        /// estimate is a render of its own).</summary>
        private IEnumerable<(Segment Segment, int Tokens)> SplitToFit(string subject, Segment segment, int tokenBudget, TokenEstimator estimator)
        {
            int cost = EstimateSegment(subject, segment, estimator);
            if (cost <= tokenBudget || segment.Messages.Count <= 1)
            {
                yield return (segment, cost);
                yield break;
            }
            int half = segment.Messages.Count / 2;
            var left = segment.Messages.Take(half).ToList();
            var right = segment.Messages.Skip(half).ToList();
            var anchorSet = segment.AnchorIds.ToHashSet(StringComparer.Ordinal);
            foreach (var piece in new[] { left, right })
            {
                var ids = piece.Where(m => anchorSet.Contains(m.MessageId)).Select(m => m.MessageId).ToList();
                if (ids.Count == 0) continue;
                foreach (var s in SplitToFit(subject, new Segment(segment.ConversationId, segment.Conversation, piece, ids), tokenBudget, estimator)) yield return s;
            }
        }

        private int EstimateSegment(string subject, Segment segment, TokenEstimator estimator) =>
            estimator.Estimate(Render(subject, 0, new[] { segment }, estimator).EvidenceText);

        /// <summary>Renders segments as one slice with references m:1..N, the roster and the verification map.</summary>
        public EvidenceSlice Render(string subjectPersonId, int index, IReadOnlyList<Segment> segments, TokenEstimator estimator) =>
            RenderCore(subjectPersonId, index, segments, estimator, null).Slice;

        /// <summary>
        /// Renders a job's groups as one context (<see cref="EvidenceContext"/>): one roster, references m:1..N over all of
        /// them, and before each group's first segment a header naming it as a part and the references it holds. A group
        /// whose every message was already shown in an earlier one (two groups can share a stretch of a conversation) is no
        /// part of its own: its anchors are read with the part that shows them.
        /// </summary>
        public EvidenceContext RenderContext(string subjectPersonId, IReadOnlyList<SegmentGroup> groups, TokenEstimator estimator)
        {
            var segments = new List<Segment>();
            var groupOf = new List<int>();
            for (int g = 0; g < groups.Count; g++)
                foreach (var segment in groups[g].Segments)
                {
                    segments.Add(segment);
                    groupOf.Add(g);
                }
            var (whole, ranges) = RenderCore(subjectPersonId, 0, segments, estimator, groupOf);
            var parts = new List<ContextPart>();
            foreach (var (group, first, last) in ranges)
            {
                var anchors = whole.AnchorIds.Where(id => whole.ById(id) is { } m && EvidenceSlice.RefNumber(m.Ref) is int n && n >= first && n <= last).ToList();
                parts.Add(new ContextPart(parts.Count + 1, group, first, last, anchors, groups[group].EstimatedTokens));
            }
            return new EvidenceContext(whole, parts);
        }

        /// <summary>The line that opens a part of a shared context.</summary>
        internal static string PartHeader(int number, int parts, int firstRef, int lastRef) =>
            "═══ PART " + number.ToString(CultureInfo.InvariantCulture) + " of " + parts.ToString(CultureInfo.InvariantCulture)
            + " · m:" + firstRef.ToString(CultureInfo.InvariantCulture) + " to m:" + lastRef.ToString(CultureInfo.InvariantCulture) + " ═══";

        /// <param name="groupOf">For a shared context: the group (part) of each segment, in order. Null for a slice of its own.</param>
        /// <returns>The slice, and for a shared context each part that holds a message of its own: its group and the numbers
        /// of its first and last reference.</returns>
        private (EvidenceSlice Slice, IReadOnlyList<(int Group, int First, int Last)> Parts) RenderCore(string subjectPersonId, int index, IReadOnlyList<Segment> segments,
            TokenEstimator estimator, IReadOnlyList<int>? groupOf)
        {
            var roster = new Roster();
            var allMessages = segments.SelectMany(s => s.Messages).ToList();
            var messageIds = allMessages.Select(m => m.MessageId).Distinct(StringComparer.Ordinal).ToList();
            var mentions = kit.Corpus.MentionsOf(messageIds);
            var attachments = kit.Media.For(messageIds).GroupBy(a => a.MessageId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            long from = allMessages.Count == 0 ? 0 : allMessages.Min(m => m.SentAtMs);
            long to = allMessages.Count == 0 ? 0 : allMessages.Max(m => m.SentAtMs);

            // People: the subject first, then every author and every mentioned identity, with the names they used in this period.
            var identityPerson = new Dictionary<string, string?>(StringComparer.Ordinal);
            string? PersonOf(string identityId)
            {
                if (identityPerson.TryGetValue(identityId, out var p)) return p;
                return identityPerson[identityId] = kit.Corpus.PersonOfIdentity(identityId);
            }
            void AddPerson(string personId, RosterRole role)
            {
                if (roster.Contains(personId) && roster.Entry(personId)!.Role <= role) return;
                var ids = kit.Corpus.PersonIdsOf(personId);
                var identities = kit.Corpus.IdentitiesOf(ids).Select(i => i.IdentityId).ToList();
                var names = kit.Corpus.NamesOf(identities, from, to).Select(n => n.Value).ToList();
                if (names.Count == 0) names.AddRange(kit.Corpus.NamesOf(identities).OrderByDescending(n => n.ValidFromMs).Select(n => n.Value).Take(3));
                if (names.Count == 0 && kit.Corpus.DisplayName(personId) is { } dn) names.Add(dn);
                string tier = kit.Corpus.TierOf(personId);
                roster.Add(personId, role, names, tier == "tracked", kit.Corpus.IsSelf(personId));
            }
            AddPerson(subjectPersonId, RosterRole.Subject);
            foreach (var m in allMessages)
                if (m.AuthorPersonId != null) AddPerson(m.AuthorPersonId, m.AuthorPersonId == subjectPersonId ? RosterRole.Subject : RosterRole.Participant);
            foreach (var targets in mentions.Values)
                foreach (var identity in targets)
                    if (PersonOf(identity) is { } p) AddPerson(p, p == subjectPersonId ? RosterRole.Subject : RosterRole.Mentioned);

            string? HandleForPlatformUser(string platform, string platformUserId)
            {
                string identity = CorpusIds.Identity(platform, platformUserId);
                return PersonOf(identity) is { } p && roster.Contains(p) ? roster.HandleFor(p) : null;
            }

            // References first, in the order the messages are shown (a message shared by two segments is shown once, where it
            // first comes): a reply then names its parent wherever in the text the parent is, and a part knows its first and
            // last reference before its header is written.
            var refOf = new Dictionary<string, int>(StringComparer.Ordinal);
            var bounds = new SortedDictionary<int, (int First, int Last)>();
            int n = 0;
            for (int s = 0; s < segments.Count; s++)
                foreach (var m in segments[s].Messages)
                {
                    if (refOf.ContainsKey(m.MessageId)) continue;
                    refOf[m.MessageId] = ++n;
                    if (groupOf == null) continue;
                    int g = groupOf[s];
                    bounds[g] = bounds.TryGetValue(g, out var b) ? (b.First, n) : (n, n);
                }
            var partNumber = new Dictionary<int, int>();
            foreach (int g in bounds.Keys) partNumber[g] = partNumber.Count + 1;

            // Parents quoted inline when they fall outside the excerpt (F194).
            var inSlice = messageIds.ToHashSet(StringComparer.Ordinal);
            var outsideParents = kit.Corpus.Messages(allMessages.Where(m => m.ReplyToMessageId != null && !inSlice.Contains(m.ReplyToMessageId)).Select(m => m.ReplyToMessageId!).Distinct(StringComparer.Ordinal).ToList())
                .ToDictionary(m => m.MessageId, StringComparer.Ordinal);
            foreach (var p in outsideParents.Values)
                if (p.AuthorPersonId != null) AddPerson(p.AuthorPersonId, p.AuthorPersonId == subjectPersonId ? RosterRole.Subject : RosterRole.Mentioned);

            var sb = new StringBuilder();
            var sliceMessages = new List<SliceMessage>();
            var shown = new HashSet<string>(StringComparer.Ordinal);
            var translated = kit.Translations?.Cached(segments.SelectMany(s => s.Messages).Select(m => m.MessageId).Distinct(StringComparer.Ordinal).ToList())
                             ?? new Dictionary<string, Kernel.Modules.Translation>();
            for (int s = 0; s < segments.Count; s++)
            {
                var segment = segments[s];
                if (groupOf != null && (s == 0 || groupOf[s - 1] != groupOf[s]) && bounds.TryGetValue(groupOf[s], out var range))
                    sb.Append(PartHeader(partNumber[groupOf[s]], partNumber.Count, range.First, range.Last)).Append("\n\n");
                sb.Append(SegmentHeader(segment, roster)).Append('\n');
                foreach (var m in segment.Messages)
                {
                    if (!shown.Add(m.MessageId)) continue; // a message shared by two segments is shown once
                    string reference = "m:" + refOf[m.MessageId].ToString(CultureInfo.InvariantCulture);
                    string handle = m.AuthorPersonId != null ? roster.HandleFor(m.AuthorPersonId) : "unknown";
                    var zone = m.AuthorPersonId != null ? kit.Zones.ZoneAt(m.AuthorPersonId, m.SentAtMs) : null;
                    string content = EvidenceRenderer.Content(m.Content, uid => HandleForPlatformUser(m.Platform, uid), options.MaxMessageChars);
                    bool nonAuthored = m.ForwardedJson != null || m.IsBot || m.IsWebhook || m.IsSystem;
                    var line = new StringBuilder();
                    line.Append(EvidenceRenderer.Stamp(reference, m.SentAtMs, m.Quality, zone)).Append(' ').Append(handle);
                    var flags = new List<string>();
                    if (m.IsBot) flags.Add("bot");
                    if (m.IsWebhook) flags.Add("webhook or proxy, not a person's own account");
                    if (m.IsSystem) flags.Add("system message");
                    if (m.EditedAtMs != null) flags.Add("edited");
                    if (m.DeletedAtMs != null) flags.Add("later deleted by its author");
                    if (flags.Count > 0) line.Append(" (").Append(string.Join("; ", flags)).Append(')');
                    line.Append(": ");
                    if (m.ForwardedJson != null) line.Append("[forwarded message, not written by ").Append(handle).Append("] ");
                    line.Append(EvidenceRenderer.Indent(content.Length == 0 ? "(no text)" : content));
                    // A stored translation of a foreign-language message (N19), only of this version of it: a reading aid, never quoted.
                    if (translated.TryGetValue(m.MessageId, out var tr) && tr.Version == m.Version && !string.IsNullOrWhiteSpace(tr.Text))
                        line.Append("\n    [machine translation from ").Append(tr.SourceLanguage).Append(", for reading only; quote the original]: ")
                            .Append(EvidenceRenderer.Truncate(EvidenceRenderer.Sanitize(tr.Text).Replace('\n', ' '), 400));
                    if (m.ReplyToMessageId != null)
                    {
                        if (refOf.TryGetValue(m.ReplyToMessageId, out int parentRef)) line.Append("\n    ↪ in reply to m:").Append(parentRef.ToString(CultureInfo.InvariantCulture));
                        else if (outsideParents.TryGetValue(m.ReplyToMessageId, out var parent))
                        {
                            string ph = parent.AuthorPersonId != null && roster.Contains(parent.AuthorPersonId) ? roster.HandleFor(parent.AuthorPersonId) : "someone";
                            string excerpt = EvidenceRenderer.Content(parent.Content, uid => HandleForPlatformUser(parent.Platform, uid), 280).Replace('\n', ' ');
                            line.Append("\n    ↪ in reply to an earlier message (outside this excerpt, not citable) by ").Append(ph)
                                .Append(" at ").Append(Instant.Iso(parent.SentAtMs)).Append(": \"").Append(excerpt).Append('"');
                        }
                        else line.Append("\n    ↪ in reply to a message that is not in the corpus");
                    }
                    if (attachments.TryGetValue(m.MessageId, out var files))
                    {
                        foreach (var f in files)
                        {
                            string label = f.TextKind switch
                            {
                                "ocr" => $"[text inside the {f.MediaKind} (OCR; not typed by the author): \"{EvidenceRenderer.Content(f.Text, _ => null, 1500).Replace('\n', ' ')}\"]",
                                "transcript" => $"[transcript of the {f.MediaKind} (spoken by {handle}): \"{EvidenceRenderer.Content(f.Text, _ => null, 3000).Replace('\n', ' ')}\"]",
                                "caption" => $"[AI-generated caption of the {f.MediaKind}: \"{EvidenceRenderer.Content(f.Text, _ => null, 600).Replace('\n', ' ')}\"]",
                                _ => $"[attachment: {f.MediaKind}{(string.IsNullOrWhiteSpace(f.Filename) ? "" : " \"" + EvidenceRenderer.Sanitize(f.Filename) + "\"")}"
                                     + (string.IsNullOrWhiteSpace(f.Text) ? "]" : $", alt text: \"{EvidenceRenderer.Sanitize(f.Text)}\"]"),
                            };
                            line.Append("\n    ").Append(label);
                        }
                    }
                    sb.Append(line).Append('\n');
                    var conv = segment.Conversation;
                    string? fileText = files == null ? null : string.Join("\n", files.Where(f => !string.IsNullOrWhiteSpace(f.Text)).Select(f => f.Text));
                    sliceMessages.Add(new SliceMessage(reference, m.MessageId, m.Version, m.AuthorPersonId, handle, m.SentAtMs, m.Quality, m.ConversationId, m.GuildId,
                        m.Platform, conv?.Kind, m.FirstSourceKind, m.BestSourceId, m.Content ?? "", m.DeletedAtMs != null, nonAuthored, zone?.Id, m.IngestSeq,
                        string.IsNullOrWhiteSpace(fileText) ? null : fileText));
                }
                sb.Append('\n');
            }
            string evidence = EvidenceRenderer.FenceOpen + "\n" + sb.ToString().TrimEnd() + "\n" + EvidenceRenderer.FenceClose;
            string rosterText = roster.Render();
            var anchors = segments.SelectMany(s => s.AnchorIds).Distinct(StringComparer.Ordinal).ToList();
            var slice = new EvidenceSlice(index, evidence, rosterText, sliceMessages, anchors, from, to, estimator.Estimate(evidence) + estimator.Estimate(rosterText), roster)
            {
                Segments = segments,
            };
            return (slice, bounds.Select(kv => (kv.Key, kv.Value.First, kv.Value.Last)).ToList());
        }

        private string SegmentHeader(Segment segment, Roster roster)
        {
            var info = segment.Conversation;
            string kind = info?.Kind switch
            {
                "dm" => "direct messages",
                "group_dm" => "group chat",
                "guild_channel" => "server channel",
                "thread" => "thread",
                "imported_chat" => "imported chat",
                null => "conversation",
                var k => k,
            };
            var parts = new List<string> { kind, info?.Platform ?? "" };
            if (!string.IsNullOrWhiteSpace(info?.GuildName)) parts.Add("server \"" + EvidenceRenderer.Sanitize(info.GuildName) + "\"");
            if (!string.IsNullOrWhiteSpace(info?.Title)) parts.Add("\"" + EvidenceRenderer.Sanitize(info.Title) + "\"");
            double fiction = kit.Fiction.FictionProbability(segment.ConversationId);
            if (fiction >= 0.7) parts.Add("classified as a fiction/roleplay channel: statements here are in character unless clearly out of character");
            return "── " + string.Join(" · ", parts.Where(p => p.Length > 0)) + " · " + Instant.Iso(segment.FromMs)[..10] + " to " + Instant.Iso(segment.ToMs)[..10] + " ──";
        }
    }
}
