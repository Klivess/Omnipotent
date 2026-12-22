using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Integration;
using Omnipotent.Services.OmniscienceV3.Knowledge;
using Omnipotent.Services.OmniscienceV3.Knowledge.Evidence;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Services.KliveRAG.Connectors
{
    /// <summary>
    /// Feeds KliveRAG from Omniscience v3: the documents <see cref="KnowledgeFeed"/> allows (distilled, current, stated facts;
    /// never message text, inferences or sensitive attributes; nobody forgotten, merged away or with analysis off).
    /// One switch, <see cref="OmniscienceV3.OmniscienceV3.FeedsKliveRagSetting"/>, says which engine feeds the
    /// "omniscience" source. Whichever does not feed it has its documents removed, so nothing stale is left that the other
    /// engine's forgetting cannot reach:
    /// <list type="bullet">
    /// <item>Switched on (at cutover): v2's documents are removed (and v2's cursors reset, so it re-reads everything if the
    /// switch goes back); every pass first deletes whatever v3 no longer allows, rebuilds the documents that named someone it
    /// no longer allows, then indexes the profiles rebuilt since its watermark.</item>
    /// <item>Switched off (shadow mode): this connector removes what it had indexed and resets its watermark; v2 feeds as before.</item>
    /// </list>
    /// A pass runs every few minutes, and at once when v3 says someone was forgotten or had their analysis switched off.
    /// Between passes nothing stale is shown either: every read asks <see cref="Withheld"/> first, and v3 answers from the
    /// moment the forget is confirmed. While v3 is not running its documents are not shown at all: nobody is there to say
    /// they may still be held.
    /// </summary>
    public sealed class OmniscienceV3Connector : RagConnector
    {
        /// <summary>The number goes up when documents are worded differently, so everything held is read and written again once.</summary>
        public const string Cursor = "omniscience-v3:profiles:2";

        /// <summary>v2's document id prefixes and cursors (<see cref="OmniscienceConnector"/>).</summary>
        internal static readonly string[] V2Prefixes = { "omnifact:", "omniqa:", "omnihyp:", "omniprofile:" };
        internal static readonly string[] V2Cursors = { "omniscience:facts", "omniscience:qa", "omniscience:hypotheses", "omniscience:profiles" };

        private readonly Func<Task<V3Runtime?>> resolveRuntime;
        private readonly Func<Task<bool>> feeds;
        private readonly SemaphoreSlim gate = new(1, 1); // one pass at a time: a pass asked for by a forget waits for the one running

        private readonly Func<CancellationToken, Task<bool>>? catchUpOwnRecords;

        /// <summary>What people being erased were called, by person id, until Klives' own records that name them are
        /// withheld. In memory only: what an erased person was called may not be stored.</summary>
        private readonly ConcurrentDictionary<string, NamedPerson> erasing = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, bool> erasedDone = new(StringComparer.Ordinal);

        /// <param name="catchUpOwnRecords">Indexes what KliveAgent has written up to now, so that a conversation written just
        /// before a forget is there to be withheld; false when some of it could not be read yet.</param>
        public OmniscienceV3Connector(RagIndexWriter writer, Action<string> log, Func<Task<V3Runtime?>> resolveRuntime, Func<Task<bool>> feeds,
            Func<CancellationToken, Task<bool>>? catchUpOwnRecords = null)
            : base(writer, log)
        {
            this.resolveRuntime = resolveRuntime;
            this.feeds = feeds;
            this.catchUpOwnRecords = catchUpOwnRecords;
        }

        public override string Name => RagSource.Omniscience;

        public static bool IsV3Document(string docId) => docId.StartsWith(KnowledgeFeed.DocPrefix, StringComparison.Ordinal);

        public static bool IsV2Document(string docId) => V2Prefixes.Any(p => docId.StartsWith(p, StringComparison.Ordinal));

        /// <summary>What a stored document says about itself: whom else it names (<see cref="KnowledgeFeed.FeedDocument.Names"/>).</summary>
        private sealed record DocMeta(string Person, List<string> Names);

        private static string Meta(KnowledgeFeed.FeedDocument d) => JsonSerializer.Serialize(new DocMeta(d.PersonId, d.Names.ToList()));

        /// <summary>The people a stored document names; null when it does not say (indexed before documents said so).</summary>
        private static List<string>? NamesOf(string? metaJson)
        {
            if (string.IsNullOrEmpty(metaJson)) return null;
            try
            {
                return JsonSerializer.Deserialize<DocMeta>(metaJson)?.Names;
            }
            catch (JsonException)
            {
                return null; // unreadable: treated like a document that does not say
            }
        }

        public override async Task RunIncrementalAsync(CancellationToken ct)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await PassAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task PassAsync(CancellationToken ct)
        {
            var held = Writer.GetDocMetaForSource(Name);
            if (!await feeds().ConfigureAwait(false))
            {
                foreach (var id in held.Keys.Where(IsV3Document)) await Writer.DeleteAsync(id, ct).ConfigureAwait(false);
                if (GetCursor(Cursor) is { } c && c != "0") await SetCursorAsync(Cursor, "0", ct).ConfigureAwait(false);
                return;
            }
            var runtime = await resolveRuntime().ConfigureAwait(false);
            if (runtime == null) return;
            var feed = new KnowledgeFeed(runtime);
            long now = runtime.Host.Context.Clock.NowMs;

            // v3 feeds the source: v2's documents go (v2 re-reads from scratch if the switch goes back).
            int removedV2 = 0;
            foreach (var id in held.Keys.Where(IsV2Document))
            {
                await Writer.DeleteAsync(id, ct).ConfigureAwait(false);
                removedV2++;
            }
            if (removedV2 > 0)
            {
                foreach (var cursor in V2Cursors) await SetCursorAsync(cursor, "0", ct).ConfigureAwait(false);
                Log($"[KliveRAG] Omniscience v3 feeds the index now: removed {removedV2} document(s) from v2.");
            }

            // What is held, by the person it is about.
            var byPerson = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var refresh = new HashSet<string>(StringComparer.Ordinal);
            int letGo = 0;
            var forgottenDocs = new List<string>();
            foreach (var (id, meta) in held.Where(kv => IsV3Document(kv.Key)))
            {
                // What v3 no longer allows goes first: forgotten, merged away, analysis off.
                if (KnowledgeFeed.PersonOf(id) is not { } person || !feed.MayHold(person, now))
                {
                    if (KnowledgeFeed.PersonOf(id) is { } gone && Forgotten.IsPerson(runtime.Host.Context.Stores.Operator, gone)) forgottenDocs.Add(id);
                    else
                    {
                        await Writer.DeleteAsync(id, ct).ConfigureAwait(false);
                        letGo++;
                    }
                    continue;
                }
                (byPerson.TryGetValue(person, out var ids) ? ids : byPerson[person] = new(StringComparer.Ordinal)).Add(id);
                // A document that names someone v3 no longer allows (or does not say whom it names) is rebuilt from the
                // person's profile as it stands, which leaves such facts out.
                if (NamesOf(meta) is not { } names || !names.All(n => feed.MayHold(n, now))) refresh.Add(person);
            }
            // Klives' own records that name someone forgotten are withheld before the last documents that say what they
            // were called go. If that fails the documents still go; what they were called is kept in memory for the next pass.
            try { await WithholdOwnRecordsAsync(runtime, forgottenDocs, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log($"[KliveRAG] Omniscience v3: withholding KliveAgent's records that name someone forgotten failed, and is tried again next pass: {ex.Message}");
            }
            foreach (var id in forgottenDocs) await Writer.DeleteAsync(id, ct).ConfigureAwait(false);
            letGo += forgottenDocs.Count;
            foreach (var person in refresh)
                await ReplaceAsync(byPerson, person, feed.DocumentsFor(person), ct).ConfigureAwait(false);
            if (letGo + refresh.Count > 0)
                Log($"[KliveRAG] Omniscience v3: let go of {letGo} document(s), rebuilt what {refresh.Count} person/people's documents named.");

            // Then the profiles rebuilt since the watermark.
            long watermark = long.TryParse(GetCursor(Cursor), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ? w : 0;
            for (int page = 0; page < 50; page++)
            {
                ct.ThrowIfCancellationRequested();
                var changed = feed.ChangedSince(watermark);
                if (changed.People.Count == 0) break;
                foreach (var person in changed.People)
                    await ReplaceAsync(byPerson, person, changed.Documents.Where(d => d.PersonId == person).ToList(), ct).ConfigureAwait(false);
                watermark = changed.Watermark;
                await SetCursorAsync(Cursor, watermark.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                if (!changed.More) break;
            }
        }

        /// <summary>Makes what is held about one person exactly <paramref name="documents"/>.</summary>
        private async Task ReplaceAsync(Dictionary<string, HashSet<string>> byPerson, string person, IReadOnlyList<KnowledgeFeed.FeedDocument> documents, CancellationToken ct)
        {
            var keep = documents.Select(d => d.DocId).ToHashSet(StringComparer.Ordinal);
            if (byPerson.TryGetValue(person, out var had))
                foreach (var id in had.Where(d => !keep.Contains(d)).ToList())
                    await Writer.DeleteAsync(id, ct).ConfigureAwait(false);
            foreach (var d in documents)
                await Writer.UpsertAsync(new RagDocument
                {
                    DocId = d.DocId,
                    Source = RagSource.Omniscience,
                    Title = d.Title,
                    Content = d.Text,
                    // Whom it names is part of what makes the stored document current: the same words naming fewer people is a change.
                    ContentHash = RagChunker.Hash(d.Text + "\n" + string.Join(",", d.Names)),
                    CreatedAtUnixMs = d.ChangedAtMs,
                    MetaJson = Meta(d),
                    SingleChunk = true,
                }, ct).ConfigureAwait(false);
            byPerson[person] = keep;
        }

        // ── Klives' own records that name someone forgotten ──

        /// <summary>
        /// Remembers what everyone being erased is called, while v3 still holds it. Run as v3 confirms a forget (it waits for
        /// this before it removes anything) and at every pass.
        /// </summary>
        public void NoteForgotten(V3Runtime runtime)
        {
            var context = runtime.Host.Context;
            var people = Forgotten.Persons(context.Stores.Operator).Where(p => !erasedDone.ContainsKey(p) && !erasing.ContainsKey(p)).ToList();
            foreach (var (id, person) in WhatTheyAreCalled(KnowledgeKit.For(context).Corpus, people)) erasing.TryAdd(id, person with { PersonId = null });
        }

        /// <summary>
        /// Withholds the parts of KliveAgent's conversations and memories that name someone since forgotten: for good when
        /// they were erased, and until it is switched back on when only their analysis was switched off. Those switched back
        /// on since the last pass have theirs released.
        /// </summary>
        private async Task WithholdOwnRecordsAsync(V3Runtime runtime, List<string> forgottenDocs, CancellationToken ct)
        {
            var context = runtime.Host.Context;
            var corpus = KnowledgeKit.For(context).Corpus;
            // Noted first, before anything that can fail.
            NoteForgotten(runtime);
            foreach (var (docId, title) in Writer.GetDocTitles(forgottenDocs))
            {
                // Someone whose removal had finished before this service heard of it: their documents still say who they were.
                if (KnowledgeFeed.PersonOf(docId) is not { } person || erasedDone.ContainsKey(person)) continue;
                string name = title.IndexOf(": ", StringComparison.Ordinal) is var colon and > 0 ? title[..colon] : title;
                if (name != "Someone") erasing.TryAdd(person, new NamedPerson(null, new[] { name }, Array.Empty<string>()));
            }

            var erased = Forgotten.Persons(context.Stores.Operator);
            var off = corpus.AnalysisOff;
            var held = Writer.WithheldPeople();
            var forGood = held.Where(erased.Contains).ToList();
            if (forGood.Count > 0) await Writer.WithholdForGoodAsync(forGood, ct).ConfigureAwait(false);
            var backOn = held.Where(p => !erased.Contains(p) && !off.Person(p)).ToList();
            if (backOn.Count > 0) await Writer.ReleaseWithheldAsync(backOn, ct).ConfigureAwait(false);

            var noted = erasing.ToList();
            var switchedOff = off.Persons.Where(p => !erased.Contains(p) && !Writer.WithheldFor(p)).ToList();
            var people = noted.Select(n => n.Value).Concat(WhatTheyAreCalled(corpus, switchedOff).Values).ToList();
            if (people.Count == 0) return;
            bool readAll = catchUpOwnRecords == null || await catchUpOwnRecords(ct).ConfigureAwait(false);
            int withheld = await Writer.WithholdChunksNamingAsync(people, new[] { RagSource.AgentConversations, RagSource.AgentMemories }, settled: readAll, ct).ConfigureAwait(false);
            if (readAll)
                foreach (var (id, _) in noted)
                {
                    erasedDone[id] = true;
                    erasing.TryRemove(id, out _);
                }
            if (withheld > 0) Log($"[KliveRAG] Omniscience v3: withheld {withheld} part(s) of KliveAgent's conversations and memories that named someone forgotten.");
        }

        /// <summary>What these people are called, for those v3's archive still holds: the name each is shown under, and the
        /// other names and accounts of everyone merged with them.</summary>
        private static Dictionary<string, NamedPerson> WhatTheyAreCalled(CorpusReader corpus, IReadOnlyCollection<string> people)
        {
            var result = new Dictionary<string, NamedPerson>(StringComparer.Ordinal);
            if (people.Count == 0) return result;
            List<(string Id, string? Name)> shown;
            using (var c = corpus.Stores.Corpus.OpenRead())
                shown = c.QueryIn(null, "SELECT person_id, display_name FROM persons WHERE person_id IN ({keys})", people, r => (r.GetString(0), r.GetStringOrNull(1)));
            foreach (var (id, name) in shown)
            {
                var merged = corpus.PersonIdsOf(id);
                var accounts = corpus.IdentitiesOf(merged);
                var others = corpus.NamesOf(accounts.Select(a => a.IdentityId).ToList()).Select(n => n.Value)
                    .Concat(accounts.Select(a => a.PlatformUserId)).Append(corpus.DisplayName(id) ?? "")
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
                result[id] = new NamedPerson(id, string.IsNullOrWhiteSpace(name) ? Array.Empty<string>() : new[] { name }, others);
            }
            return result;
        }

        /// <summary>
        /// The "omniscience" documents among <paramref name="docIds"/> that may not be shown now, for every read path (search,
        /// prompt injection, reading a document) to drop before answering:
        /// <list type="bullet">
        /// <item>documents of the engine that does not feed the source (they are on their way out of the index);</item>
        /// <item>a v3 document about, or naming, someone v3 no longer allows, from the moment the forget is confirmed;</item>
        /// <item>every v3 document while v3 is not running, or cannot answer: nobody can say they may still be held.</item>
        /// </list>
        /// </summary>
        public HashSet<string> Withheld(IReadOnlyCollection<string> docIds, bool v3Feeds, V3Runtime? runtime)
        {
            var withheld = new HashSet<string>(StringComparer.Ordinal);
            var v3 = docIds.Where(IsV3Document).Distinct(StringComparer.Ordinal).ToList();
            if (!v3Feeds)
            {
                withheld.UnionWith(v3);
                return withheld;
            }
            withheld.UnionWith(docIds.Where(IsV2Document));
            if (v3.Count == 0) return withheld;
            if (runtime == null)
            {
                withheld.UnionWith(v3);
                return withheld;
            }
            try
            {
                var feed = new KnowledgeFeed(runtime);
                long now = runtime.Host.Context.Clock.NowMs;
                var meta = Writer.GetDocMeta(v3);
                foreach (var id in v3)
                    if (!meta.TryGetValue(id, out var m) || NamesOf(m) is not { } names || !feed.MayServe(id, names, now))
                        withheld.Add(id);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // v3 is stopping or restarting under us: it cannot vouch for anything right now.
                withheld.UnionWith(v3);
            }
            return withheld;
        }
    }

    /// <summary>
    /// The message leg of KliveRAG's search when v3 feeds the index (<see cref="OmniscienceFederation"/> is v2's): v3's own
    /// hybrid search over its corpus, through <see cref="KnowledgeFeed.SearchMessagesAsync"/>, so the same people are left out.
    /// </summary>
    public sealed class OmniscienceV3Federation
    {
        private readonly Func<Task<V3Runtime?>> resolveRuntime;
        private readonly Action<string> log;

        public OmniscienceV3Federation(Func<Task<V3Runtime?>> resolveRuntime, Action<string> log)
        {
            this.resolveRuntime = resolveRuntime;
            this.log = log;
        }

        public async Task<List<RagHit>> SearchAsync(string query, int limit, CancellationToken ct)
        {
            var hits = new List<RagHit>();
            var runtime = await resolveRuntime().ConfigureAwait(false);
            if (runtime == null) return hits;
            try
            {
                foreach (var m in await new KnowledgeFeed(runtime).SearchMessagesAsync(query, limit, ct).ConfigureAwait(false))
                    hits.Add(new RagHit
                    {
                        ChunkId = "omni3msg:" + m.MessageId,
                        DocId = "omni3msg:" + m.MessageId,
                        Source = RagSource.Omniscience,
                        Title = "Message · " + m.Author,
                        Text = m.Text,
                        CreatedAtUnixMs = m.SentAtMs,
                        Score = m.Score,
                    });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log($"[KliveRAG] Omniscience v3 message search failed: {ex.Message}");
            }
            return hits;
        }
    }
}
