using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveRAG.Connectors;
using Omnipotent.Services.KliveRAG.Web;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG
{
    /// <summary>
    /// KliveRAG: a cross-system retrieval-augmented knowledge index shared by KliveAgent and the
    /// Demiurge task force. It embeds (local MiniLM) + lexically indexes (SQLite FTS5) documents
    /// drawn from Demiurge event logs, KliveAgent conversations/memories, Omniscience distilled
    /// knowledge, repo docs and cached web pages, and serves them back both by automatic prompt
    /// injection (budgeted, fail-soft) and by explicit agent tools.
    ///
    /// Design: single process, local + free (no external embeddings API, no managed vector DB,
    /// brute-force cosine — fine at personal scale). Every consumer-facing call fails soft: a query
    /// that can't run returns empty rather than throwing into a prompt build.
    /// </summary>
    public partial class KliveRAG : OmniService
    {
        public KliveRAGDb Db { get; private set; } = null!;
        public RagCounters Counters { get; private set; } = null!;
        public RagIndexWriter Writer { get; private set; } = null!;
        public RagEmbedQueue Embed { get; private set; } = null!;
        public HybridRetriever Retriever { get; private set; } = null!;
        public HttpClient Http { get; private set; } = null!;

        private RepoDocsConnector repoDocs = null!;
        private DemiurgeEventConnector demiurgeEvents = null!;
        private KliveAgentConnector agentFiles = null!;
        private OmniscienceV3Connector omniscienceV3 = null!;
        private OmniLogConnector omniLogs = null!;
        private OmniscienceV3Federation federationV3 = null!;

        /// <summary>Sources kept OUT of the auto-injected prompt block (KliveAgent's system prompt, Steward wake
        /// seeds), but still reachable via the explicit search_knowledge tool. Logs are too noisy. A web page any agent
        /// fetched once would otherwise reach models that can run host commands, for a week, whenever a later message
        /// touched its topic.</summary>
        private static readonly string[] InjectionExcludedSources = { RagSource.OmniLogs, RagSource.Web };

        // Web stack (SearXNG container + fetch/extract/cache pipeline).
        public SearxngContainerManager Searxng { get; private set; } = null!;
        private SearxngClient searxngClient = null!;
        private WebIngestPipeline webIngest = null!;

        private CancellationTokenSource cts = new();
        private readonly SemaphoreSlim reindexGate = new(1, 1);
        private KliveRAGScheduler? scheduler;
        private Omnipotent.Services.KliveAgent.KliveAgentSecretGuard? secretGuard;
        private volatile bool ready;
        /// <summary>A stop, and the steps of a start that a stop must undo, happen one at a time.</summary>
        private readonly object runLock = new();
        private RagEmbedGate? embedGate;

        /// <summary>True once the store is migrated and queryable (embeddings may still be warming).</summary>
        public bool IsReady => ready;

        public KliveRAG()
        {
            name = "KliveRAG";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        protected override async void ServiceMain()
        {
            // A restart runs this again on the same instance. Everything this run starts is bound to its own token,
            // which a stop cancels (StopEverything), so a restart never leaves the previous run's loops behind.
            cts = new CancellationTokenSource();
            var run = cts.Token;
            ServiceQuitRequest += StopEverything;

            await ServiceLog("[KliveRAG] Bringing up knowledge index...");

            var db = new KliveRAGDb();
            if (run.IsCancellationRequested) return;
            db.Migrate();
            // Secrets (sensitive OmniSettings, registry logins, anything shaped like a key) never enter the index.
            var guard = Omnipotent.Services.KliveAgent.KliveAgentSecretGuard.ForService(this);
            // Stopped meanwhile: the fields below may already belong to the run that followed.
            if (run.IsCancellationRequested) return;

            Http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            Db = db;
            Counters = new RagCounters(Db);
            secretGuard = guard;
            Writer = new RagIndexWriter(Db, MaskSecrets);
            Embed = new RagEmbedQueue(Db, Http, msg => _ = ServiceLog(msg));
            Writer.ChunksAdded += Embed.Wake;
            var embedding = embedGate = new RagEmbedGate();
            Retriever = new HybridRetriever(Db, Embed, embedding);

            // Connectors. Demiurge/Omniscience are resolved lazily (they may start after us).
            Func<Task<Demiurge.Demiurge?>> resolveDemiurge = async () =>
                (await GetServicesByType<Demiurge.Demiurge>()).FirstOrDefault() as Demiurge.Demiurge;
            Func<Task<Omnipotent.Services.OmniscienceV3.V3Runtime?>> resolveV3 = async () =>
            {
                var runtime = (await GetServicesByType<Omnipotent.Services.OmniscienceV3.OmniscienceV3>()).FirstOrDefault() is Omnipotent.Services.OmniscienceV3.OmniscienceV3 v3 ? v3.Host.Runtime : null;
                if (runtime != null) WatchForgetting(runtime);
                return runtime;
            };
            Func<Task<Omnipotent.Logging.OmniLogging?>> resolveLogs = async () =>
                (await GetServicesByType<Omnipotent.Logging.OmniLogging>()).FirstOrDefault() as Omnipotent.Logging.OmniLogging;

            repoDocs = new RepoDocsConnector(Writer, msg => _ = ServiceLog(msg));
            demiurgeEvents = new DemiurgeEventConnector(Writer, msg => _ = ServiceLog(msg), resolveDemiurge);
            agentFiles = new KliveAgentConnector(Writer, msg => _ = ServiceLog(msg));
            omniscienceV3 = new OmniscienceV3Connector(Writer, msg => _ = ServiceLog(msg), resolveV3, CatchUpOwnRecordsAsync);
            omniLogs = new OmniLogConnector(Writer, msg => _ = ServiceLog(msg), resolveLogs);
            federationV3 = new OmniscienceV3Federation(resolveV3, msg => _ = ServiceLog(msg));

            // Web stack: lazy container (started on first web_search), plus fetch/extract/cache.
            Searxng = new SearxngContainerManager(Http, msg => _ = ServiceLog(msg));
            searxngClient = new SearxngClient(Searxng, Http, msg => _ = ServiceLog(msg));
            webIngest = new WebIngestPipeline(Db, Writer, new WebFetcher(Http), msg => _ = ServiceLog(msg));

            lock (runLock)
            {
                if (run.IsCancellationRequested) return;
                ready = true;
            }
            await ServiceLog($"[KliveRAG] Store ready (FTS5={(db.FtsAvailable ? "on" : "off, BM25 fallback")}).");
            if (run.IsCancellationRequested) return;

            // Warm the embedder off the critical path (first ever call downloads ~25 MB), then start
            // the background embed loop so pending chunks get vectors.
            var embed = Embed;
            _ = Task.Run(async () =>
            {
                try
                {
                    await embedding.RunAsync(async () => { await embed.EnsureReadyAsync(run); return true; });
                    await ServiceLog("[KliveRAG] Embedder warm.");
                }
                catch (OperationCanceledException) when (run.IsCancellationRequested) { }
                catch (Exception ex) { _ = ServiceLogError(ex, "[KliveRAG] Embedder warm-up failed"); }
            });
            _ = Task.Run(() => EmbedLoopAsync(embed, embedding, run));

            // Routes up early so the UI/tools can query as soon as the store exists.
            await new KliveRAGRoutes(this).RegisterRoutes();
            if (run.IsCancellationRequested) return;

            // Once per store, after the upgrade that added the counters: count what was already indexed.
            // Never on the start path, and the stats route does not wait for it.
            _ = Task.Run(() => CountExistingRowsAsync(run));

            // Initial backfill: cheap/local sources first, Steward events last (largest volume).
            _ = Task.Run(async () =>
            {
                await RunConnectorSafe(repoDocs, run);
                await RunConnectorSafe(agentFiles, run);
                await RunConnectorSafe(omniscienceV3, run);
                await RunConnectorSafe(demiurgeEvents, run); // also wires the live EventAppended push
                await RunConnectorSafe(omniLogs, run);
            });

            // Periodic incremental scans (nightly full sweep is added in a later phase).
            _ = PeriodicLoop(repoDocs, TimeSpan.FromHours(6), run);
            _ = PeriodicLoop(agentFiles, TimeSpan.FromMinutes(15), run);
            _ = PeriodicLoop(omniscienceV3, TimeSpan.FromMinutes(15), run); // also removes what v3 no longer allows
            _ = PeriodicLoop(demiurgeEvents, TimeSpan.FromMinutes(10), run);
            _ = PeriodicLoop(omniLogs, TimeSpan.FromMinutes(5), run); // errors are ephemeral in-memory — capture often

            // Non-blocking: reattach to a surviving SearXNG container if Docker is already up.
            _ = Task.Run(() => Searxng.ReconcileAsync(run));

            // Nightly maintenance (connector reconcile + web TTL eviction) at 04:15.
            lock (runLock)
            {
                if (run.IsCancellationRequested) return; // a stop has already been: nobody would unhook it
                scheduler = new KliveRAGScheduler(this);
                scheduler.HookSchedule();
            }
        }

        /// <summary>Stops this run's loops, live subscriptions, embedder and HTTP client (service stop or restart).</summary>
        private void StopEverything()
        {
            lock (runLock)
            {
                ready = false;
                try { cts.Cancel(); } catch { }
                try { scheduler?.Unhook(); } catch { }
                scheduler = null;
            }
            try { demiurgeEvents?.Detach(); } catch { }
            lock (v3WatchGate)
            {
                try { v3Watch?.Dispose(); } catch { }
                v3Watch = null;
                v3Watched = null;
            }
            // The model session goes when the last embedding using it has returned, not under it.
            var embed = Embed;
            embedGate?.Close(() => { try { embed?.Dispose(); } catch { } });
            try { Http?.Dispose(); } catch { }
        }

        /// <summary>How many chunks <see cref="RagEmbedQueue.EmbedNextBatchAsync"/> embeds when more are waiting.</summary>
        private const int FullEmbedBatch = 128;

        /// <summary>The pause before every batch, and the longest an idle loop waits for a chunk to arrive.</summary>
        private static readonly TimeSpan EmbedPause = TimeSpan.FromSeconds(2), EmbedIdleWait = TimeSpan.FromMinutes(5);

        /// <summary>Embeds pending chunks until this run ends, and once caught up waits for the next to arrive. The queue's own
        /// loop ends only when the queue is disposed, which would release the model under a batch in progress.</summary>
        private async Task EmbedLoopAsync(RagEmbedQueue queue, RagEmbedGate gate, CancellationToken run)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), run);
                while (!run.IsCancellationRequested)
                {
                    int embedded = 0;
                    bool failed = false;
                    try { embedded = await gate.RunAsync(() => queue.EmbedNextBatchAsync(run)); }
                    catch (Exception ex) when (!run.IsCancellationRequested)
                    {
                        failed = true;
                        _ = ServiceLog($"[KliveRAG] embed batch failed: {ex.Message}");
                    }
                    // After a failure arrivals are not listened to, or a model that is down would be asked for every one.
                    if (failed) await Task.Delay(EmbedIdleWait, run);
                    else if (embedded < FullEmbedBatch) await queue.WaitForChunksAsync(EmbedIdleWait, run);
                    await Task.Delay(EmbedPause, run);
                }
            }
            catch (OperationCanceledException) { /* the service stopped */ }
        }

        /// <summary>Text with its secrets replaced (the same text when it held none).</summary>
        private string MaskSecrets(string text) => secretGuard?.MaskText(text) ?? text;

        /// <summary>What is served from the index passes through the masker again: documents stored before it was in
        /// the write path still hold what was typed.</summary>
        private List<RagHit> MaskHits(List<RagHit> hits)
        {
            foreach (var h in hits)
            {
                h.Text = MaskSecrets(h.Text);
                if (h.Title != null) h.Title = MaskSecrets(h.Title);
            }
            return hits;
        }

        private async Task PeriodicLoop(RagConnector connector, TimeSpan interval, CancellationToken run)
        {
            while (!run.IsCancellationRequested)
            {
                try { await Task.Delay(interval, run); } catch { break; }
                await RunConnectorSafe(connector, run);
            }
        }

        /// <summary>
        /// Runs one connector pass, one at a time per connector: the backfill, its periodic loop, a reindex and a
        /// forget can all ask for the same connector at once. A caller that finds a pass running does not start a
        /// second one; it asks the running one to go round once more when it ends, and returns.
        /// </summary>
        private async Task RunConnectorSafe(RagConnector connector, CancellationToken ct)
        {
            Interlocked.Exchange(ref connector.RunPending, 1);
            while (Volatile.Read(ref connector.RunPending) == 1 && !ct.IsCancellationRequested && connector.RunGate.Wait(0))
            {
                try
                {
                    while (!ct.IsCancellationRequested && Interlocked.Exchange(ref connector.RunPending, 0) == 1)
                    {
                        try { await connector.RunIncrementalAsync(ct); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { _ = ServiceLogError(ex, $"[KliveRAG] connector '{connector.Name}' failed"); }
                    }
                }
                finally { connector.RunGate.Release(); }
            }
        }

        /// <summary>
        /// Indexes what KliveAgent has written up to now, waiting for a pass already running rather than leaving it to
        /// that one (which may have gone past the newest file). False when a file could not be read yet.
        /// </summary>
        private async Task<bool> CatchUpOwnRecordsAsync(CancellationToken ct)
        {
            await agentFiles.RunGate.WaitAsync(ct);
            try
            {
                Interlocked.Exchange(ref agentFiles.RunPending, 0); // this pass is the one that was asked for
                await agentFiles.RunIncrementalAsync(ct);
                return !agentFiles.LeftUnread;
            }
            finally
            {
                agentFiles.RunGate.Release();
                if (Volatile.Read(ref agentFiles.RunPending) == 1) _ = RunConnectorSafe(agentFiles, ct);
            }
        }

        // ── retrieval façade ──

        /// <summary>Raw hybrid search (used by the tool path and routes). Optionally federates into
        /// Omniscience's message index when <c>opts.IncludeMessages</c> is set.</summary>
        public async Task<List<RagHit>> SearchAsync(string query, RagSearchOptions opts, CancellationToken ct = default)
        {
            if (!ready) return new List<RagHit>();
            opts.Deadline ??= ToolSearchDeadline;
            if (opts.VectorWindow <= 0) opts.VectorWindow = ToolVectorWindow;
            var hits = await ServableAsync(await Retriever.SearchAsync(query, opts, ct));
            if (opts.IncludeMessages && federationV3 != null)
            {
                int wanted = Math.Min(4, Math.Max(1, opts.MaxResults));
                var msgHits = await federationV3.SearchAsync(query, wanted, ct);
                // Internal knowledge first, then federated messages; dedupe and cap.
                var seen = new HashSet<string>(hits.Select(h => h.DocId), StringComparer.Ordinal);
                foreach (var m in msgHits)
                    if (seen.Add(m.DocId)) hits.Add(m);
                hits = hits.Take(Math.Max(1, opts.MaxResults) + msgHits.Count).ToList();
            }
            return MaskHits(hits);
        }

        /// <summary>Prompt injection only looks at the newest this-many chunks: a constant cost however
        /// large the Demiurge event log grows, and fresh material is what injection is for anyway.</summary>
        internal const int InjectionRecentWindow = 150_000;

        /// <summary>The tool/route path reads the whole corpus, but a search still has to end.</summary>
        internal static readonly TimeSpan ToolSearchDeadline = TimeSpan.FromSeconds(15);

        /// <summary>The tool/route path's semantic leg scores at most the newest this-many embeddings (a second or two);
        /// its keyword leg still reads the whole corpus. Unbounded, every search_knowledge call scanned millions of
        /// embeddings until the 15 s deadline and kept only the slice it reached.</summary>
        internal const int ToolVectorWindow = 1_000_000;

        /// <summary>Headroom past the retrieval deadline for hydration and scheduling before an injection
        /// caller stops waiting and goes on without knowledge.</summary>
        private static readonly TimeSpan InjectionOverrun = TimeSpan.FromMilliseconds(600);

        /// <summary>
        /// Budget-fitted knowledge block for automatic prompt injection. Returns "" when the deadline
        /// passes or on not-ready / any error, so a slow or cold index never holds up a prompt build.
        /// </summary>
        public async Task<string> SearchForPromptAsync(string query, int maxTokens, TimeSpan timeout, string? excludeStewardId = null)
        {
            if (!ready || string.IsNullOrWhiteSpace(query)) return "";
            var hits = await SearchForInjectionAsync(query, 6, timeout, excludeStewardId);
            // The heading is one bracketed line so talk mode, which re-sends a heading only above new lines, keeps it.
            return HybridRetriever.FormatForPrompt(hits, maxTokens,
                $"[Relevant Knowledge (Klives' cross-system knowledge base; {HybridRetriever.DataNotInstructions}) — search_knowledge / read_knowledge_doc for more]");
        }

        /// <summary>Injection hits for Demiurge wake seeds (rendered + budgeted by the caller).</summary>
        public async Task<List<KnowledgeHit>> SearchKnowledgeHitsAsync(string query, int maxResults, TimeSpan timeout, string? excludeStewardId = null)
        {
            if (!ready || string.IsNullOrWhiteSpace(query)) return new List<KnowledgeHit>();
            return HybridRetriever.ToKnowledgeHits(await SearchForInjectionAsync(query, maxResults, timeout, excludeStewardId));
        }

        private async Task<List<RagHit>> SearchForInjectionAsync(string query, int maxResults, TimeSpan timeout, string? excludeStewardId)
        {
            var token = cts.Token;
            // The whole of it inside the deadline, the withholding checks included: a busy
            // Omniscience store must not hold a prompt build up either.
            var search = Task.Run(async () =>
            {
                var opts = new RagSearchOptions
                {
                    MaxResults = maxResults,
                    ExcludeStewardId = excludeStewardId,
                    ExcludeSources = InjectionExcludedSources,
                    Deadline = timeout,
                    RecentWindow = InjectionRecentWindow,
                };
                return MaskHits(await ServableAsync(await Retriever.SearchAsync(query, opts, token).ConfigureAwait(false)).ConfigureAwait(false));
            });
            try { return await search.WaitAsync(timeout + InjectionOverrun); }
            catch
            {
                _ = search.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return new List<RagHit>();
            }
        }

        /// <summary>search_knowledge tool: formatted, citation-tagged result list.</summary>
        public async Task<string> FormatSearchForToolAsync(string query, int maxResults, IReadOnlyCollection<string>? sources, bool includeMessages, int maxTokens)
        {
            if (!ready) return "Knowledge index not ready yet.";
            var opts = new RagSearchOptions { MaxResults = maxResults, Sources = sources, IncludeMessages = includeMessages };
            var hits = await SearchAsync(query, opts, cts.Token);
            return HybridRetriever.FormatForTool(hits, maxTokens);
        }

        /// <summary>search_knowledge for a Demiurge Steward: everything in the index, but not Omniscience's raw messages
        /// (other people's private chats, with their names). Stewards read untrusted pages, and one could steer a Steward
        /// into searching for a person. KliveAgent's own search, which Klives drives, still covers them.</summary>
        public Task<string> FormatSearchForStewardToolAsync(string query, int maxResults, int maxTokens) =>
            FormatSearchForToolAsync(query, maxResults, null, includeMessages: false, maxTokens);

        /// <summary>read_knowledge_doc tool: full document text (token-capped).</summary>
        public string? GetDoc(string docId, int maxTokens)
        {
            if (!ready || string.IsNullOrEmpty(docId)) return null;
            if (WithheldNow(docId)) return null; // Omniscience no longer allows it (KliveRAG.OmniscienceGuard.cs)
            using var conn = Db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source, title, uri, content FROM rag_documents WHERE doc_id=$id";
            cmd.Parameters.AddWithValue("$id", docId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            string source = r.GetString(0);
            string? title = r.IsDBNull(1) ? null : r.GetString(1);
            string? uri = r.IsDBNull(2) ? null : r.GetString(2);
            string content = r.GetString(3);
            // Parts of Klives' own records that name someone Omniscience has since forgotten are left out.
            if (source == RagSource.AgentConversations || source == RagSource.AgentMemories)
            {
                string? kept = Writer.TextWithoutWithheld(docId);
                if (kept != null)
                {
                    if (kept.Length == 0) return null;
                    content = kept;
                }
            }
            content = MaskSecrets(content);
            if (title != null) title = MaskSecrets(title);
            int maxChars = maxTokens * 4;
            if (content.Length > maxChars) content = content.Substring(0, maxChars) + "\n…[truncated]";
            return $"[{source}] {title}\n{(string.IsNullOrEmpty(uri) ? "" : uri + "\n")}\n{content}";
        }

        // ── web ──

        /// <summary>web_search tool: SearXNG results, optionally fetching+indexing the top results so
        /// their full text becomes searchable knowledge. Returns a formatted, cited block.</summary>
        public async Task<string> WebSearchAsync(string query, int maxResults, int fetchTop, string? timeRange) =>
            (await SearchWebAsync(query, maxResults, fetchTop, timeRange)).Text;

        /// <summary>The same search, telling an answer (also "no results") from a search that did not work.</summary>
        public async Task<(bool Answered, string Text)> SearchWebAsync(string query, int maxResults, int fetchTop, string? timeRange)
        {
            if (string.IsNullOrWhiteSpace(query)) return (true, "Error: empty query.");
            var resp = await searxngClient.SearchAsync(query, Math.Clamp(maxResults, 1, 15), timeRange, cts.Token);
            if (resp.Failed)
                return (false, resp.Error ?? $"The search engines did not answer ({string.Join(", ", resp.UnresponsiveEngines)}). "
                    + "This says nothing about whether there are results.");
            if (resp.Results.Count == 0)
                return (true, $"No results for \"{query}\". The search engines answered and found nothing for these words: try fewer or different ones"
                    + (string.IsNullOrWhiteSpace(timeRange) ? "." : ", or no timeRange."));

            var sb = new StringBuilder();
            sb.AppendLine($"Web results for \"{query}\":");
            int n = 1;
            fetchTop = Math.Clamp(fetchTop, 0, 3);
            bool freshOnly = !string.IsNullOrWhiteSpace(timeRange);
            var pages = await webIngest.IngestManyAsync(resp.Results.Take(fetchTop).Select(r => r.Url).ToList(), freshOnly, cts.Token);
            foreach (var r in resp.Results)
            {
                sb.AppendLine($"{n}. {r.Title}\n   {r.Url}");
                if (!string.IsNullOrWhiteSpace(r.Content)) sb.AppendLine($"   {Clip(r.Content, 240)}");
                if (n <= fetchTop)
                {
                    var ing = pages[n - 1];
                    if (ing.Ok) sb.AppendLine($"   → indexed as doc:{ing.DocId} (read_knowledge_doc for full text)");
                }
                n++;
            }
            if (resp.UnresponsiveEngines.Count > 0)
                sb.AppendLine($"[note: unresponsive engines: {string.Join(", ", resp.UnresponsiveEngines)}]");
            return (true, sb.ToString().TrimEnd());
        }

        /// <summary>web_fetch tool: fetch+index one URL and return its extracted text (token-capped).</summary>
        public async Task<string> WebFetchAsync(string url, int maxTokens = 2000)
        {
            var ing = await webIngest.IngestAsync(url, freshOnly: false, cts.Token);
            if (!ing.Ok) return ing.Error ?? "Fetch failed.";
            string text = ing.Text ?? "";
            int maxChars = maxTokens * 4;
            if (text.Length > maxChars) text = text.Substring(0, maxChars) + "\n…[truncated]";
            return $"{ing.Title}\n{url}\n(doc:{ing.DocId})\n\n{text}";
        }

        /// <summary>Nightly web-cache TTL eviction (called by the scheduler).</summary>
        public Task EvictExpiredWebAsync() => webIngest.EvictExpiredAsync(cts.Token);

        private static string Clip(string s, int chars)
        {
            s = (s ?? "").Replace('\n', ' ').Trim();
            return s.Length <= chars ? s : s.Substring(0, chars) + "…";
        }

        // ── maintenance ──

        /// <summary>Single-flight reindex trigger (routes/scheduler). null source = all connectors.</summary>
        public async Task<bool> ReindexAsync(string? source)
        {
            if (!await reindexGate.WaitAsync(0)) return false; // already running
            try
            {
                if (source == null || source == RagSource.RepoDocs) await RunConnectorSafe(repoDocs, cts.Token);
                if (source == null || source == RagSource.AgentConversations || source == RagSource.AgentMemories)
                    await RunConnectorSafe(agentFiles, cts.Token);
                if (source == null || source == RagSource.Omniscience)
                    await RunConnectorSafe(omniscienceV3, cts.Token);
                if (source == null || source == RagSource.DemiurgeEvents || source == RagSource.DemiurgeDigests)
                    await RunConnectorSafe(demiurgeEvents, cts.Token);
                if (source == null || source == RagSource.OmniLogs) await RunConnectorSafe(omniLogs, cts.Token);
                return true;
            }
            finally { reindexGate.Release(); }
        }

        /// <summary>Connector watermarks for /kliverag/sources.</summary>
        public List<object> GetSourceCursors()
        {
            var list = new List<object>();
            try
            {
                using var conn = Db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT connector, watermark, updated_at FROM rag_cursors ORDER BY connector";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    list.Add(new
                    {
                        connector = r.GetString(0),
                        watermark = r.GetString(1),
                        updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)).ToString("o"),
                    });
            }
            catch { }
            return list;
        }

        /// <summary>How long a stats request waits for the store before it answers with the previous
        /// reading. The read is one page, so only a disk too busy to serve it gets this far.</summary>
        internal static readonly TimeSpan StatsDeadline = TimeSpan.FromSeconds(2);

        /// <summary>The count of existing rows is the least urgent thing the service does, and the minutes
        /// after a start are when every service is reading its store cold from the same disk.</summary>
        private static readonly TimeSpan CountExistingStartDelay = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan CountExistingRetryDelay = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Per-source counts + health for /kliverag/stats, from the counters the store keeps
        /// (<see cref="RagCounters"/>). It used to count the tables on every call, which read every
        /// chunk row; now it reads one page, and answers inside <see cref="StatsDeadline"/> regardless.
        /// </summary>
        public async Task<RagStats> GetStatsAsync()
        {
            var reading = await Counters.CurrentAsync(StatsDeadline).ConfigureAwait(false);
            return RagStats.Compose(reading, Counters.CountingStatus, ready, Db.FtsAvailable, Embed.IsWarm, Searxng.IsReady);
        }

        /// <summary>Synchronous form of <see cref="GetStatsAsync"/> for callers that cannot await; bounded
        /// by the same deadline.</summary>
        public object GetStats() => GetStatsAsync().GetAwaiter().GetResult();

        /// <summary>
        /// Counts the rows that were indexed before the store kept counts, once, in the background,
        /// retrying until it lands. On a store that has already been counted (or was created with the
        /// counters) this returns at once.
        /// </summary>
        private async Task CountExistingRowsAsync(CancellationToken run)
        {
            var startAfter = CountExistingStartDelay;
            while (!run.IsCancellationRequested)
            {
                try
                {
                    if (await Counters.CountExistingRowsAsync(startAfter, run) is { } took)
                        await ServiceLog($"[KliveRAG] Counted the rows already in the index in {took.TotalSeconds:0.0} s; /kliverag/stats is exact from here.");
                    return;
                }
                catch (Exception) when (run.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _ = ServiceLogError(ex, $"[KliveRAG] Counting the rows already in the index failed; trying again in {CountExistingRetryDelay.TotalMinutes:0} minutes");
                }
                startAfter = CountExistingRetryDelay;
            }
        }
    }
}
