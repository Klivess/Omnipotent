using Omnipotent.Service_Manager;
using Omnipotent.Services.Omniscience.Analytics;
using Omnipotent.Services.Omniscience.Deduction;
using Omnipotent.Services.Omniscience.Ingest;
using Omnipotent.Services.Omniscience.Ingest.Discord;
using Omnipotent.Services.Omniscience.Ingest.Imports;
using Omnipotent.Services.Omniscience.Ingest.KliveBot;
using Omnipotent.Services.Omniscience.Profiling;
using Omnipotent.Services.Omniscience.Radar;
using Omnipotent.Services.Omniscience.Replica;
using Omnipotent.Services.Omniscience.Scheduling;
using Omnipotent.Services.Omniscience.Search;
using Omnipotent.Services.Omniscience.Workspace;
using Omnipotent.Services.KliveAPI.Caching;
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.Omniscience
{
    /// <summary>
    /// Omniscience: a personal-intelligence platform that ingests every reachable message
    /// across every connected platform, aggregates per-person datasets, runs an extensible
    /// suite of behavioural analytics, and synthesises natural-language personality
    /// dossiers via the local KliveLLM. Multi-platform from day one (Discord first).
    /// </summary>
    public class Omniscience : OmniService
    {
        public OmniscienceDb Db { get; private set; } = null!;
        public IngestPipeline Pipeline { get; private set; } = null!;
        public DiscordIngester Discord { get; private set; } = null!;
        public DiscordEventRecorder EventRecorder { get; private set; } = null!;
        public KliveBotIngester KliveBotFeed { get; private set; } = null!;
        public KlivesRadar Radar { get; private set; } = null!;
        public AnalyticsEngine Analytics { get; private set; } = null!;
        public ActivitySummaryStore ActivitySummaries { get; private set; } = null!;
        /// <summary>Per-person embedding counts behind Replica readiness and data health, recounted in the background.</summary>
        internal Replica.ReplicaReadinessCounts ReplicaReadiness { get; private set; } = null!;
        public PersonalityProfiler Profiler { get; private set; } = null!;
        public OmniscienceScheduler Scheduler { get; private set; } = null!;
        public MaintenanceJobs Maintenance { get; private set; } = null!;
        public OcrService Ocr { get; private set; } = null!;
        public MessageEmbeddingIndex SearchIndex { get; private set; } = null!;
        public ExtractionJob Extraction { get; private set; } = null!;
        public GraphAssembler Graph { get; private set; } = null!;
        public AliasResolver Aliases { get; private set; } = null!;
        public DetectivePass Detective { get; private set; } = null!;
        public TargetSuggestionEngine TargetSuggestions { get; private set; } = null!;
        public HypothesisWatcher Hypotheses { get; private set; } = null!;
        public IdentityLinkEngine IdentityLinks { get; private set; } = null!;
        public ReplicaTemporalAnalyzer ReplicaTemporal { get; private set; } = null!;
        public ReplicaTrainer ReplicaTrainer { get; private set; } = null!;
        public ReplicaChatOrchestrator ReplicaChat { get; private set; } = null!;
        public ReplicaFidelity ReplicaFidelity { get; private set; } = null!;
        public ImportWatcher Imports { get; private set; } = null!;
        public DailyBriefing Briefing { get; private set; } = null!;
        internal OmniscienceBackgroundSnapshots RouteSnapshots { get; private set; } = null!;

        public HttpClient Http { get; private set; } = null!;

        // One per start: cancelled when the service quits, replaced when it starts again.
        private CancellationTokenSource cts = new();
        internal CancellationToken LifetimeToken => cts.Token;
        private bool scheduleHooked;

        public Omniscience()
        {
            name = "Omniscience";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        protected override async void ServiceMain()
        {
            var lifetime = new CancellationTokenSource();
            cts = lifetime;
            var ct = lifetime.Token;
            ServiceQuitRequest += () => StopRuntime(lifetime);

            await ServiceLog("[Omniscience] Bringing up SQLite store and ingest pipeline...");

            // Kept across restarts: a second instance would have its own WriteLock over the same file, so work
            // still finishing from before the restart would write past the new one's lock.
            Db ??= new OmniscienceDb();
            Db.Migrate();
            RouteSnapshots = new OmniscienceBackgroundSnapshots(
                Path.Combine(Path.GetDirectoryName(Db.DbPath)!, "route-snapshots"),
                (key, ex) => { _ = ServiceLogError(ex, $"[Omniscience] Snapshot {key} refresh failed.", false); });

            // Recency weighting for analytics/profiling: floored exponential decay so 6+
            // year old corpora stay audible while recent behaviour dominates.
            try
            {
                int halfLife = Math.Clamp(await GetIntOmniSetting("OmniscienceRecencyHalfLifeDays", 180), 7, 3650);
                int floorPct = Math.Clamp(await GetIntOmniSetting("OmniscienceRecencyFloorPercent", 5), 0, 100);
                TemporalWeighting.Configure(halfLife, floorPct / 100.0);
            }
            catch (Exception ex)
            {
                _ = ServiceLogError(ex, "[Omniscience] Failed to read recency settings; using defaults.");
            }
            if (ct.IsCancellationRequested) return;

            Http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };

            Pipeline = new IngestPipeline(this, Db, Http);
            EventRecorder = new DiscordEventRecorder(this, Db);
            Discord = new DiscordIngester(this, Db, Pipeline, Http, EventRecorder);
            KliveBotFeed = new KliveBotIngester(this, Db, Pipeline, EventRecorder);

            // Klives radar: immediate DM when anyone mentions Klives in live traffic.
            Radar = new KlivesRadar(this, Db);
            await Radar.StartAsync();
            Pipeline.OnMessagePersisted += msg => Radar.InspectMessage(msg);

            // OCR: text inside screenshots/memes joins the corpus.
            Ocr = new OcrService(this, Db, Http);
            await Ocr.ConfigureAsync();
            Pipeline.OnImageAttachmentSaved += (attachmentId, path) => Ocr.Enqueue(attachmentId, path);

            // Quitting during the awaits above stops what existed then; this stops what was built since.
            if (ct.IsCancellationRequested) { StopRuntime(lifetime); return; }

            // The scheduler never lets go of its TimeManager hook, so it and what it runs are kept across
            // restarts: a second one would run every nightly pass twice.
            Analytics ??= new AnalyticsEngine(this, Db);
            ActivitySummaries = new ActivitySummaryStore(Db, msg => _ = ServiceLog(msg));
            ReplicaReadiness = Replica.ReplicaReadinessCounts.ForDatabase(Db,
                (personId, ex) => _ = ServiceLogError(ex, $"[Replica] Readiness count failed for person {personId}.", false));
            Profiler ??= new PersonalityProfiler(this, Db);
            Scheduler ??= new OmniscienceScheduler(this, Analytics, Profiler);
            Maintenance = new MaintenanceJobs(this, Db, Ocr);
            Maintenance.Start();

            // Corpus-wide semantic index: embeds Tracked persons' messages incrementally.
            // One for the life of the process: disposing it frees the ONNX session under any embed still running.
            if (SearchIndex == null)
            {
                SearchIndex = new MessageEmbeddingIndex(this, Db, Http);
                SearchIndex.StartBackgroundIndexing();
            }

            // Deduction engine: extraction (stage 1) → knowledge graph (stage 2) →
            // detective synthesis (stage 3), plus alias resolution, target suggestions
            // and ingest-time hypothesis watchers.
            Extraction = new ExtractionJob(this, Db);
            Graph = new GraphAssembler(this, Db);
            Aliases = new AliasResolver(this, Db);
            Detective = new DetectivePass(this, Db);
            TargetSuggestions = new TargetSuggestionEngine(this, Db);
            IdentityLinks = new IdentityLinkEngine(this, Db);
            Hypotheses = new HypothesisWatcher(this, Db);
            Pipeline.OnMessagePersisted += msg => Hypotheses.InspectMessage(msg);

            // Self-disclosure fast-track: an info-dense live message jumps its
            // conversation to the front of the next extraction pass.
            Pipeline.OnMessagePersisted += msg =>
            {
                if (!ExtractionJob.IsSelfDisclosure(msg.Content)) return;
                if (DateTime.UtcNow - msg.SentAt > TimeSpan.FromMinutes(30)) return; // backfill noise
                _ = Task.Run(() => Extraction.MarkConversationPriorityAsync(msg.Platform, msg.ChannelId ?? ""));
            };
            ReplicaTemporal = new ReplicaTemporalAnalyzer(Db);
            ReplicaTrainer = new ReplicaTrainer(this, Db, Http);
            ReplicaChat = new ReplicaChatOrchestrator(this, Db, Http);
            ReplicaFidelity = new ReplicaFidelity(this, Db);

            // Drop-folder imports (Discord data packages, WhatsApp exports) + daily briefing.
            Imports = new ImportWatcher(this, Db, Pipeline);
            Briefing = new DailyBriefing(this, Db);

            // Routes first so the UI is responsive even before sources load.
            var routes = new OmniscienceRoutes(this);
            await routes.RegisterRoutes();
            var replicaRoutes = new ReplicaRoutes(this);
            await replicaRoutes.RegisterRoutes();
            var searchRoutes = new SearchRoutes(this);
            await searchRoutes.RegisterRoutes();
            var deductionRoutes = new DeductionRoutes(this);
            await deductionRoutes.RegisterRoutes();
            var workspaceRoutes = new WorkspaceRoutes(this);
            await workspaceRoutes.RegisterRoutes();
            await ReplicaFidelity.RegisterRoutes();
            // The preview is built on its own background loop; requests only read
            // the last completed, age-bounded snapshot.
            RouteSnapshots.Register("briefing/preview", "briefing-preview.json",
                TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(15), ComposeBriefingPayload);
            await CreateAPIRoute("/omniscience/briefing/preview", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("briefing preview has an age-bounded background snapshot");
                    string? payload = RouteSnapshots.TryGet("briefing/preview");
                    if (payload == null) await OmniscienceRoutes.RespondBusy(req);
                    else await req.ReturnResponse(payload);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse("{\"error\":\"" + ex.Message.Replace("\"", "'") + "\"}", code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, OmnisciencePerms.AnalysisRun);

            await CreateAPIRoute("/omniscience/briefing/run", async req =>
            {
                try
                {
                    string md = await Briefing.ComposeAndSendAsync(ct);
                    await req.ReturnResponse(new Newtonsoft.Json.Linq.JObject(
                        new Newtonsoft.Json.Linq.JProperty("ok", true),
                        new Newtonsoft.Json.Linq.JProperty("markdown", md)).ToString(Newtonsoft.Json.Formatting.None));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse("{\"error\":\"" + ex.Message.Replace("\"", "'") + "\"}", code: System.Net.HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, OmnisciencePerms.AnalysisRun);
            await ServiceLog("[Omniscience] API routes registered.");

            // Routes stay responsive while the one-time legacy-count rebuild runs. No
            // ingester starts until it finishes, preserving exact incremental counts.
            try
            {
                await ActivitySummaries.EnsureBackfilledAsync(ct);
                OmniscienceRoutes.InvalidateCachePrefix("persons|");
                OmniscienceRoutes.InvalidateCachePrefix("conversations|");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch { /* already logged; ingesters can still populate summaries incrementally */ }
            if (ct.IsCancellationRequested) { StopRuntime(lifetime); return; }
            // Not awaited: the check of everyone's total runs beside ingest. If it fails, the daily maintenance tries again.
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await ActivitySummaries.EnsurePersonCountsCheckedAsync(ct) is not > 0) return;
                    OmniscienceRoutes.InvalidateCachePrefix("persons|");
                    OmniscienceRoutes.InvalidateCachePrefix("profile-targets");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { _ = ServiceLogError(ex, "[Omniscience] The check of the people's message totals failed.", false); }
            });
            Imports.Start();

            // Start Discord ingest (will start gateways for every saved source).
            try
            {
                await Discord.StartAsync(ct);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "[Omniscience] Discord ingester failed to start");
            }

            // KliveBot sensor: live events + REST backfill through the bot token.
            _ = Task.Run(async () =>
            {
                try { await KliveBotFeed.StartAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { _ = ServiceLogError(ex, "[Omniscience] KliveBot feed failed to start"); }
            });

            // Hook nightly schedule.
            if (!scheduleHooked)
            {
                scheduleHooked = true;
                Scheduler.HookSchedule();
            }

            await ServiceLog("[Omniscience] Online.");
        }

        /// <summary>
        /// Stops everything this start brought up: gateways, backfills, KliveBot handlers, the recorder, and the
        /// import, OCR, radar and maintenance loops. Without it a restart ran a second copy of each beside the first.
        /// Safe to call more than once.
        /// </summary>
        private void StopRuntime(CancellationTokenSource lifetime)
        {
            void Try(Action stop)
            {
                try { stop(); }
                catch (Exception ex) { _ = ServiceLogError(ex, "[Omniscience] A component did not stop cleanly.", false); }
            }

            Try(lifetime.Cancel);
            // A stopped start that wakes up late must not stop the components of the one after it.
            if (!ReferenceEquals(cts, lifetime)) return;
            Try(() => KliveBotFeed?.Stop());
            Try(() => Imports?.Stop());
            Try(() => Maintenance?.Stop());
            Try(() => Radar?.Stop());
            Try(() => Ocr?.Dispose());
            Try(() => RouteSnapshots?.Dispose());

            // Gateways first, so the recorder's last flush holds everything they delivered. Bounded: the
            // caller is a service restart, and a gateway close waits on the network.
            var discord = Discord;
            var recorder = EventRecorder;
            var drain = Task.Run(async () =>
            {
                try
                {
                    if (discord != null) await discord.StopAsync();
                    if (recorder != null) await recorder.DisposeAsync();
                }
                catch (Exception ex) { _ = ServiceLogError(ex, "[Omniscience] Discord ingest did not stop cleanly.", false); }
            });
            drain.Wait(TimeSpan.FromSeconds(10));
        }

        // Runs only in the briefing snapshot's background worker.
        private string ComposeBriefingPayload()
        {
            return new Newtonsoft.Json.Linq.JObject(
                new Newtonsoft.Json.Linq.JProperty("markdown", Briefing.Compose()))
                .ToString(Newtonsoft.Json.Formatting.None);
        }
    }
}
