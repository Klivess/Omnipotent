using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Knowledge.Policy;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.ReadModels;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Services.OmniscienceV3.Modules.Briefs
{
    /// <summary>
    /// Catch-up digests (N10), person briefs (N4) and the summarising tactics (X18, X30, X31, X52). Everything written here
    /// is a cited summary: each point names the messages it rests on, and only citations that were really shown to the model
    /// are kept. A period with nothing in it says so without asking the model. Text never contains "yesterday" or "last
    /// week": points carry message ids and instants, and the page words them relative to when it is read.
    /// </summary>
    public sealed partial class BriefsModule : IntelModuleBase, IReadModelServingFilter
    {
        private readonly Func<ITranslations?>? translations;

        /// <param name="translations">The translation layer of this build, when it has one: a message in another language is
        /// then summarised with its stored translation beside it. Nothing is translated on a digest's account.</param>
        public BriefsModule(Func<ITranslations?>? translations = null) => this.translations = translations;

        public const string ModuleId = "briefs";
        public const string DigestModel = "briefs.digest";
        public const string PersonModel = "briefs.person";
        public const string DigestKind = "digest";
        public const string PersonKind = "person";
        public const string TickKind = "tick";
        /// <summary>operator.db <c>watchlists.kind</c> of digest subscriptions (X52).</summary>
        public const string SubscriptionKind = "digest";
        public const string MinorRefusal = "A digest or a brief about one person is not available for someone who is, or may be, under 18. Their conversations stay readable.";

        public override ModuleManifest Manifest { get; } = new()
        {
            Id = ModuleId,
            Version = 1,
            Title = "Digests and briefs",
            Category = "briefs",
            Description = "Catch-up digests since Klives last looked (per server, chat or person, on demand and scheduled) and one-page person briefs. Every point cites its messages.",
            SubscribedChangeKinds = new[] { ChangeKinds.PersonErase },
            Schedules = new[] { new ScheduleTrigger("tick", Every: TimeSpan.FromMinutes(5)) },
            DefaultLane = Lane.LlmBackground,
            Settings = new[]
            {
                new SettingDescriptor("briefs.digest.daily_at", SettingTypes.String, "\"07:30\"", "When the daily catch-up digest is written, in Klives's zone (HH:mm). Empty: no daily digest."),
                new SettingDescriptor("briefs.digest.default_hours", SettingTypes.Int, "24", "How far back a digest reaches when Klives has never looked at its scope.", 1, 720),
                new SettingDescriptor("briefs.digest.max_days", SettingTypes.Int, "30", "The longest period one digest covers.", 1, 366),
                new SettingDescriptor("briefs.digest.max_messages", SettingTypes.Int, "20000", "The most messages one digest reads; above it the newest of each conversation are kept and the digest says so.", 100, 200000),
                new SettingDescriptor("briefs.person.days", SettingTypes.Int, "30", "How many days of a person's messages a brief reads.", 7, 366),
                new SettingDescriptor("briefs.person.stale_days", SettingTypes.Int, "30", "A brief whose newest evidence is older than this carries a staleness banner.", 1, 3650),
                new SettingDescriptor("briefs.person.max_messages", SettingTypes.Int, "1500", "The most messages one brief reads.", 50, 20000),
            },
            ReadModels = new[]
            {
                new ReadModelDescriptor(DigestModel, "Latest digest of a scope", "omniscience.messages.read", 1, 86_400_000, "The newest finished digest of a scope (key: all, guild:<id>, conversation:<id>, person:<id>). Without the new facts about people: digests/item has them for callers with persons.read."),
                new ReadModelDescriptor(PersonModel, "Person brief", "omniscience.persons.read", 1, 86_400_000, "The newest brief of a person."),
            },
        };

        public override IReadOnlyList<Migration> IntelMigrations { get; } = new[]
        {
            new Migration(ModuleId, 1, "digests, person briefs, subscription runs", """
CREATE TABLE brief_digests(
  digest_id TEXT PRIMARY KEY,
  scope_kind TEXT NOT NULL,
  scope_id TEXT,
  from_ms INTEGER NOT NULL,
  to_ms INTEGER NOT NULL,
  state TEXT NOT NULL,
  trigger TEXT NOT NULL,
  subscription_id TEXT,
  messages INTEGER NOT NULL DEFAULT 0,
  body_json TEXT,
  error TEXT,
  llm_calls INTEGER NOT NULL DEFAULT 0,
  actor TEXT NOT NULL,
  created_at_ms INTEGER NOT NULL,
  finished_at_ms INTEGER
);
CREATE INDEX ix_brief_digests_time ON brief_digests(created_at_ms DESC, digest_id DESC);
CREATE INDEX ix_brief_digests_scope ON brief_digests(scope_kind, scope_id, created_at_ms DESC);
CREATE TABLE brief_person(
  person_id TEXT PRIMARY KEY,
  state TEXT NOT NULL,
  body_json TEXT,
  as_of_ms INTEGER,
  newest_evidence_ms INTEGER,
  error TEXT,
  llm_calls INTEGER NOT NULL DEFAULT 0,
  actor TEXT NOT NULL,
  requested_at_ms INTEGER NOT NULL,
  finished_at_ms INTEGER
);
CREATE TABLE brief_runs(
  subscription_id TEXT PRIMARY KEY,
  last_run_ms INTEGER NOT NULL
);
"""),
            // Whose words and facts each digest holds, so that forgetting someone opens only the digests they are in. Digests
            // written before this are read once, by the next forget, and are listed from then on (sources_known).
            new Migration(ModuleId, 2, "digest sources", """
ALTER TABLE brief_digests ADD COLUMN sources_known INTEGER NOT NULL DEFAULT 0;
CREATE TABLE brief_digest_sources(
  digest_id TEXT NOT NULL,
  source_kind TEXT NOT NULL,
  source_ref TEXT NOT NULL,
  PRIMARY KEY(digest_id, source_kind, source_ref)
) WITHOUT ROWID;
CREATE INDEX ix_brief_digest_sources_ref ON brief_digest_sources(source_kind, source_ref);
"""),
        };

        internal ModuleContext Ctx => Context;

        private CitedSummarizer Summarizer => new(Context.Llm ?? throw new JobFailureException(ErrorClass.Permanent, "Digests and briefs need the model, which this runtime does not have."), ModuleId);

        public override IReadOnlyList<ITactic> Tactics => tactics ??= new ITactic[]
        {
            new SummariseSelectionTactic(this), new TopicSnapshotTactic(this), new ActionItemsTactic(this), new DigestSubscriptionTactic(this),
            new SlangDecoderTactic(this), new DisputeSidesTactic(this),
        };

        private IReadOnlyList<ITactic>? tactics;

        public const string ForgetKind = "forget";

        public override IEnumerable<DirtySubject> MapChanges(IReadOnlyList<ChangeRecord> changes) =>
            changes.Where(c => c.Kind == ChangeKinds.PersonErase).Select(c => new DirtySubject("person", c.EntityId)).Distinct();

        public override IEnumerable<JobRequest> Plan(PlanContext context)
        {
            if (context.DueSchedules.Any(s => s.Name == "tick")) yield return Job(TickKind, "schedule", "tick", priority: 120, lane: Lane.Cpu);
            foreach (var d in context.Dirty.Where(d => d.Kind == "person")) yield return Job(ForgetKind, "person", d.Id, priority: 200, lane: Lane.Cpu);
        }

        /// <summary>
        /// A person was forgotten, or analysis was switched off for them: their brief and the digests about them go, and from
        /// every other digest every point that cites a message which no longer exists or which they wrote (a point about what
        /// they said is their data too), and every fact about them or naming them ("sibling of …").
        /// </summary>
        private async Task<string?> ForgetAsync(JobContext job)
        {
            var ct = job.Cancellation;
            string person = job.Job.SubjectId ?? throw new JobFailureException(ErrorClass.Permanent, "Forget job without a person.");
            var off = AnalysisOff.Load(Context.Stores);
            var affected = AffectedDigests(person, off);
            int removed = await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                int n = c.Exec(tx, "DELETE FROM brief_person WHERE person_id=$p", ("$p", person));
                c.Exec(tx, "DELETE FROM brief_digest_sources WHERE digest_id IN (SELECT digest_id FROM brief_digests WHERE scope_kind='person' AND scope_id=$p)", ("$p", person));
                return n + c.Exec(tx, "DELETE FROM brief_digests WHERE scope_kind='person' AND scope_id=$p", ("$p", person));
            }, ct).ConfigureAwait(false);
            await Context.ReadModels.DeleteAsync(PersonModel, person, ct).ConfigureAwait(false);
            await Context.ReadModels.DeleteAsync(DigestModel, ScopeKey("person", person), ct).ConfigureAwait(false);
            int rewritten = 0;
            foreach (var page in affected.Chunk(50))
            {
                ct.ThrowIfCancellationRequested();
                rewritten += await ScrubDigestsAsync(page, person, off, ct).ConfigureAwait(false);
                await job.ReportProgressAsync(new { stage = "digests", rewritten, affected = affected.Count }).ConfigureAwait(false);
            }
            await Context.Stores.Operator.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM last_seen WHERE scope=$s", ("$s", ScopeKey("person", person))), ct).ConfigureAwait(false);
            return Json(new { removed = removed + rewritten, rewritten });
        }

        private const string AuthorSource = "author", ConversationSource = "conversation", PersonSource = "person";

        /// <summary>What a digest rests on: the authors and conversations of the messages it cites and the people its facts are
        /// about or name. <c>Complete</c> is false when a cited message is not there any more, so whose it was cannot be said.</summary>
        private sealed record DigestSources(bool Complete, IReadOnlyCollection<(string Kind, string Ref)> Items);

        /// <summary>The digests that hold something of someone who is gone or off now, and those whose sources are not listed yet.</summary>
        private List<string> AffectedDigests(string person, AnalysisOffSet off)
        {
            using var c = Context.Stores.Intel.OpenRead();
            var ids = c.Query(null, "SELECT digest_id FROM brief_digests WHERE body_json IS NOT NULL AND sources_known=0", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            var sources = c.Query(null, "SELECT DISTINCT source_kind, source_ref FROM brief_digest_sources", r => (Kind: r.GetString(0), Ref: r.GetString(1)));
            List<string> Of(string kind) => sources.Where(s => s.Kind == kind).Select(s => s.Ref).ToList();
            List<string> authors = Of(AuthorSource), conversations = Of(ConversationSource), people = Of(PersonSource);
            HashSet<string> knownAuthors, knownConversations;
            using (var corpus = Context.Stores.Corpus.OpenRead())
            {
                knownAuthors = corpus.QueryIn(null, "SELECT identity_id FROM identities WHERE identity_id IN ({keys})", authors, r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
                knownConversations = corpus.QueryIn(null, "SELECT conversation_id FROM conversations WHERE conversation_id IN ({keys})", conversations, r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            }
            var gonePeople = GonePeople(people, person, off);
            foreach (var (kind, gone) in new[]
                     {
                         (AuthorSource, authors.Where(a => !knownAuthors.Contains(a) || off.Author(a)).ToList()),
                         (ConversationSource, conversations.Where(x => !knownConversations.Contains(x)).ToList()),
                         (PersonSource, people.Where(gonePeople.Contains).ToList()),
                     })
                ids.UnionWith(c.QueryInWith("SELECT digest_id FROM brief_digest_sources WHERE source_kind=$s AND source_ref IN ({keys})", gone, r => r.GetString(0), ("$s", kind)));
            return ids.OrderBy(i => i, StringComparer.Ordinal).ToList();
        }

        /// <summary>Which of these people are the one being forgotten (or merged with them), are off, or are not in the archive any more.</summary>
        private HashSet<string> GonePeople(IReadOnlyCollection<string> people, string forgotten, AnalysisOffSet off)
        {
            if (people.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> known;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                known = corpus.QueryIn(null, "SELECT person_id FROM persons WHERE person_id IN ({keys})", people, r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            return people.Where(p => p == forgotten || off.Person(p) || !known.Contains(p) || Context.Policy.Canonical(p) == forgotten).ToHashSet(StringComparer.Ordinal);
        }

        private static IEnumerable<string> Cited(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is System.Text.Json.Nodes.JsonObject o)
                foreach (var (name, value) in o)
                {
                    if (name is "refs" or "notable" && value is System.Text.Json.Nodes.JsonArray ids)
                        foreach (var id in ids)
                            if (id is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s)) yield return s;
                    foreach (string s in Cited(value)) yield return s;
                }
            else if (node is System.Text.Json.Nodes.JsonArray a)
                foreach (var item in a)
                    foreach (string s in Cited(item)) yield return s;
        }

        /// <summary>The field of a stored fact that holds the other person it names; absent in digests written before it was kept.</summary>
        private const string FactObject = "objectPersonId";

        private static string? Text(System.Text.Json.Nodes.JsonObject o, string name) =>
            o[name] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static IEnumerable<System.Text.Json.Nodes.JsonObject> StoredFacts(System.Text.Json.Nodes.JsonNode? body) =>
            body?["newFacts"] is System.Text.Json.Nodes.JsonArray facts ? facts.OfType<System.Text.Json.Nodes.JsonObject>() : Array.Empty<System.Text.Json.Nodes.JsonObject>();

        /// <summary>Who a fact is about and the other person it names, when it names one.</summary>
        private static IEnumerable<string> PeopleOf(System.Text.Json.Nodes.JsonObject fact) => new[] { Text(fact, "personId"), Text(fact, FactObject) }.OfType<string>();

        private static List<string> FactPeople(System.Text.Json.Nodes.JsonNode? body) => StoredFacts(body).SelectMany(PeopleOf).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>The other person each of these assertions names (null: nobody). One that is gone is not in the result: it was
        /// deleted with someone it was about or named.</summary>
        private Dictionary<string, string?> FactObjects(IEnumerable<string> assertionIds)
        {
            using var c = Context.Stores.Intel.OpenRead();
            return c.QueryIn(null, "SELECT assertion_id, CASE WHEN object_kind='person' THEN object_id END FROM assertions WHERE assertion_id IN ({keys})", assertionIds.Distinct(StringComparer.Ordinal).ToList(),
                r => (r.GetString(0), r.GetStringOrNull(1))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        }

        /// <summary>The cited messages that are still in the archive, with their author and conversation.</summary>
        private Dictionary<string, (string Author, string Conversation)> CitedMessages(IReadOnlyCollection<string> ids)
        {
            using var corpus = Context.Stores.Corpus.OpenRead();
            return corpus.QueryIn(null, "SELECT message_id, author_identity_id, conversation_id FROM messages WHERE message_id IN ({keys})", ids, r => (r.GetString(0), r.GetString(1), r.GetString(2)))
                .ToDictionary(x => x.Item1, x => (x.Item2, x.Item3), StringComparer.Ordinal);
        }

        private DigestSources SourcesOf(System.Text.Json.Nodes.JsonNode? body, Dictionary<string, (string Author, string Conversation)>? messages = null)
        {
            var cited = Cited(body).Distinct(StringComparer.Ordinal).ToList();
            messages ??= CitedMessages(cited);
            var items = new HashSet<(string, string)>();
            bool complete = true;
            foreach (string id in cited)
            {
                if (!messages.TryGetValue(id, out var m)) { complete = false; continue; }
                items.Add((AuthorSource, m.Author));
                items.Add((ConversationSource, m.Conversation));
            }
            foreach (string p in FactPeople(body)) items.Add((PersonSource, p));
            return new DigestSources(complete, items);
        }

        private static void PutSources(SqliteConnection c, SqliteTransaction tx, string digestId, DigestSources sources)
        {
            c.Exec(tx, "DELETE FROM brief_digest_sources WHERE digest_id=$d", ("$d", digestId));
            using var put = new PreparedStatement(c, tx, "INSERT INTO brief_digest_sources(digest_id, source_kind, source_ref) VALUES($d,$k,$r)", "$d", "$k", "$r");
            foreach (var (kind, reference) in sources.Items) put.Run(digestId, kind, reference);
            c.Exec(tx, "UPDATE brief_digests SET sources_known=$k WHERE digest_id=$d", ("$k", sources.Complete ? 1 : 0), ("$d", digestId));
        }

        /// <summary>Takes out of these digests what cites a message that is gone or whose author is off, and the facts about or naming people who are; lists their sources again. Returns how many changed.</summary>
        private async Task<int> ScrubDigestsAsync(IReadOnlyCollection<string> ids, string person, AnalysisOffSet off, CancellationToken ct)
        {
            List<(string Id, string Kind, string? Scope, System.Text.Json.Nodes.JsonNode? Node)> digests;
            using (var c = Context.Stores.Intel.OpenRead())
                digests = c.QueryIn(null, "SELECT digest_id, scope_kind, scope_id, body_json FROM brief_digests WHERE body_json IS NOT NULL AND digest_id IN ({keys})", ids,
                    r => (r.GetString(0), r.GetString(1), r.GetStringOrNull(2), System.Text.Json.Nodes.JsonNode.Parse(r.GetString(3))));
            var messages = CitedMessages(digests.SelectMany(d => Cited(d.Node)).Distinct(StringComparer.Ordinal).ToList());
            var exists = messages.Where(m => !off.Author(m.Value.Author)).Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            // A fact stored without the other person it names gets them from its assertion, so that a later forget finds this digest by them.
            var incomplete = digests.SelectMany(d => StoredFacts(d.Node).Where(f => !f.ContainsKey(FactObject)).Select(f => (Digest: d.Id, Fact: f, Assertion: Text(f, "assertionId") ?? ""))).ToList();
            var objects = FactObjects(incomplete.Select(f => f.Assertion));
            var completed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in incomplete)
                if (objects.TryGetValue(f.Assertion, out var other)) { f.Fact[FactObject] = other; completed.Add(f.Digest); }
            var gone = GonePeople(digests.SelectMany(d => FactPeople(d.Node)).Distinct(StringComparer.Ordinal).ToList(), person, off);
            // Removes points (objects with "refs") that cite a message that is gone, and such ids from "notable" lists.
            bool Scrub(System.Text.Json.Nodes.JsonNode? node)
            {
                bool changed = false;
                if (node is System.Text.Json.Nodes.JsonObject o)
                {
                    foreach (var (name, value) in o.ToList())
                    {
                        if (name == "notable" && value is System.Text.Json.Nodes.JsonArray notable)
                            for (int i = notable.Count - 1; i >= 0; i--)
                                if (notable[i] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var id) && !exists.Contains(id)) { notable.RemoveAt(i); changed = true; }
                        changed |= Scrub(value);
                    }
                }
                else if (node is System.Text.Json.Nodes.JsonArray a)
                {
                    for (int i = a.Count - 1; i >= 0; i--)
                    {
                        if (a[i] is System.Text.Json.Nodes.JsonObject point && point["refs"] is System.Text.Json.Nodes.JsonArray refs
                            && refs.Any(r => r is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var id) && !exists.Contains(id)))
                        {
                            a.RemoveAt(i);
                            changed = true;
                        }
                        else changed |= Scrub(a[i]);
                    }
                }
                return changed;
            }
            // A fact cites no message: it goes with the person it is about and with the one it names. One that is still without
            // the field has lost its assertion, which only happens with one of the two.
            bool ScrubFacts(System.Text.Json.Nodes.JsonNode? body)
            {
                bool changed = false;
                if (body?["newFacts"] is System.Text.Json.Nodes.JsonArray facts)
                    for (int i = facts.Count - 1; i >= 0; i--)
                        if (facts[i] is System.Text.Json.Nodes.JsonObject fact && (!fact.ContainsKey(FactObject) || PeopleOf(fact).Any(gone.Contains))) { facts.RemoveAt(i); changed = true; }
                return changed;
            }
            var done = digests.Select(d => (d.Id, d.Kind, d.Scope, d.Node, Changed: Scrub(d.Node) | ScrubFacts(d.Node))).Select(d => (d.Id, d.Kind, d.Scope, d.Node, d.Changed, Sources: SourcesOf(d.Node, messages))).ToList();
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (var d in done)
                {
                    if (d.Changed || completed.Contains(d.Id)) c.Exec(tx, "UPDATE brief_digests SET body_json=$b WHERE digest_id=$d", ("$b", d.Node!.ToJsonString()), ("$d", d.Id));
                    PutSources(c, tx, d.Id, d.Sources);
                }
            }, ct).ConfigureAwait(false);
            // The served copy of a rewritten digest is dropped; the next digest of that scope puts a fresh one.
            foreach (var d in done.Where(d => d.Changed)) await Context.ReadModels.DeleteAsync(DigestModel, ScopeKey(d.Kind, d.Scope), ct).ConfigureAwait(false);
            return done.Count(d => d.Changed);
        }

        public override async Task<string?> ExecuteAsync(JobContext job) => job.Job.Kind switch
        {
            DigestKind => await BuildDigestAsync(job).ConfigureAwait(false),
            PersonKind => await BuildPersonBriefAsync(job).ConfigureAwait(false),
            TickKind => await TickAsync(job).ConfigureAwait(false),
            ForgetKind => await ForgetAsync(job).ConfigureAwait(false),
            _ => throw new JobFailureException(ErrorClass.Permanent, $"Unknown briefs job kind '{job.Job.Kind}'."),
        };

        // ── shared reads ─────────────────────────────────────────────────────────

        /// <summary>A message as the summaries read it.</summary>
        public sealed record SourceMessage(string Id, string Conversation, string? Guild, string AuthorIdentity, string? Person, long AtMs, string Text, string? ReplyTo);

        internal const string MessageColumns = """
            m.message_id, m.conversation_id, m.guild_id, m.author_identity_id, COALESCE(pc.canonical_id, i.person_id), m.sent_at_ms, m.content, m.reply_to_message_id
            FROM messages m LEFT JOIN identities i ON i.identity_id=m.author_identity_id LEFT JOIN person_canonical pc ON pc.person_id=i.person_id
            """;

        internal const string OffRefusal = "Analysis is switched off for this person, so nothing is summarised about them. It can be switched back on under Data controls.";

        /// <summary>Refuses anything about a person whose analysis is switched off (N20).</summary>
        internal void RefuseIfOff(string person)
        {
            if (AnalysisOff.IsOff(Context.Stores, person)) throw new TacticRefusedException(OffRefusal);
        }

        /// <summary>Human, undeleted messages with text.</summary>
        internal const string Readable = "m.deleted_at_ms IS NULL AND m.is_bot=0 AND m.is_system=0 AND m.is_webhook=0 AND COALESCE(i.kind,'')<>'bot' AND m.content IS NOT NULL AND length(trim(m.content)) > 0";

        internal static SourceMessage ReadMessage(SqliteDataReader r) =>
            new(r.GetString(0), r.GetString(1), r.GetStringOrNull(2), r.GetString(3), r.GetStringOrNull(4), r.GetInt64(5), r.GetString(6), r.GetStringOrNull(7));

        /// <summary>Names for a set of messages: the author as the model should call them, and where the message was said.</summary>
        internal sealed class Naming
        {
            private readonly Dictionary<string, string> people;
            private readonly Dictionary<string, (string Title, string? Kind, string? Guild)> conversations;
            private readonly Dictionary<string, string> guilds;
            private readonly HashSet<string> self;

            public Naming(SqliteConnection corpus, IReadOnlyCollection<SourceMessage> messages)
            {
                self = ClassificationModule.SelfIdentities(corpus);
                people = corpus.QueryIn(null, "SELECT person_id, display_name FROM persons WHERE person_id IN ({keys})", messages.Select(m => m.Person).OfType<string>().Distinct(StringComparer.Ordinal).ToList(),
                    r => (r.GetString(0), r.GetStringOrNull(1))).Where(x => !string.IsNullOrWhiteSpace(x.Item2)).ToDictionary(x => x.Item1, x => x.Item2!, StringComparer.Ordinal);
                conversations = corpus.QueryIn(null, "SELECT conversation_id, title, kind, guild_id FROM conversations WHERE conversation_id IN ({keys})",
                    messages.Select(m => m.Conversation).Distinct(StringComparer.Ordinal).ToList(), r => (r.GetString(0), r.GetStringOrNull(1), r.GetStringOrNull(2), r.GetStringOrNull(3)))
                    .ToDictionary(x => x.Item1, x => (x.Item2 ?? x.Item1, x.Item3, x.Item4), StringComparer.Ordinal);
                guilds = corpus.QueryIn(null, "SELECT guild_id, name FROM guilds WHERE guild_id IN ({keys})", conversations.Values.Select(c => c.Guild).OfType<string>().Distinct(StringComparer.Ordinal).ToList(),
                    r => (r.GetString(0), r.GetStringOrNull(1))).ToDictionary(x => x.Item1, x => x.Item2 ?? x.Item1, StringComparer.Ordinal);
            }

            public bool IsKlives(SourceMessage m) => self.Contains(m.AuthorIdentity);

            public string Author(SourceMessage m) => IsKlives(m) ? "Klives" : m.Person != null && people.TryGetValue(m.Person, out var n) ? n : "someone";

            public string? PersonName(string? person) => person != null && people.TryGetValue(person, out var n) ? n : null;

            public string ConversationTitle(string id) => conversations.TryGetValue(id, out var c) ? c.Title : id;

            public string? ConversationKind(string id) => conversations.TryGetValue(id, out var c) ? c.Kind : null;

            public string? GuildOf(string conversation) => conversations.TryGetValue(conversation, out var c) ? c.Guild : null;

            public string GuildName(string id) => guilds.TryGetValue(id, out var n) ? n : id;
        }

        private static string Json(object value) => JsonSerializer.Serialize(value, KernelJson.Options);

        private static T? Parse<T>(string? json) where T : class => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<T>(json, KernelJson.Options);

        /// <summary>The most recent moment a daily time (HH:mm in Klives's zone) occurred at or before now; DST-safe.</summary>
        internal long? LatestOccurrence(string hhmm, int? weekday, long nowMs)
        {
            if (!TimeOnly.TryParseExact(hhmm, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
            var zone = Context.Settings.KlivesZone;
            var today = Zones.LocalDate(nowMs, zone);
            for (int back = 0; back <= 8; back++)
            {
                var day = today.AddDays(-back);
                if (weekday != null && (int)day.DayOfWeek != weekday) continue;
                long ms = Zones.ResolveLocal(day.ToDateTime(at), zone).UtcMs;
                if (ms <= nowMs) return ms;
            }
            return null;
        }

        private AIRouterWorkClass WorkClassOf(JobContext job) => job.Job.Lane == Lane.LlmInteractive ? AIRouterWorkClass.Interactive : AIRouterWorkClass.Background;
    }
}
