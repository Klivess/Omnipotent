using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.OmniTrader.Agent;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Backtesting.Studies;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Data;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Research.Alpha;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Screening;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Studio;
using Omnipotent.Services.ServiceTools;
using System.Reflection;

namespace Omnipotent.Services.OmniTrader
{
    [OmniServiceTools("omnitrader", "OmniTrader: Klives' trading terminal. Market data for crypto, equities, FX, indices and macro; a strategy studio (blueprints and C# scripts); backtests and studies; and the Alpha Lab, which mines research papers for strategies.")]
    [OmniToolGroup("research", "OmniTrader Alpha Lab: research papers on trading alpha and the candidate strategies built from them. Read a paper, implement its idea in the studio, test it, submit it with alpha_submit, record a verdict.")]
    [OmniToolGroup("studio", "OmniTrader strategy studio: write, validate and version strategies as blueprint JSON or C# scripts. op=reference explains both formats and every indicator.")]
    [OmniToolGroup("lab", "OmniTrader lab: backtest any strategy (inline quick tests or queued jobs) and run parameter sweeps and walk-forward studies.")]
    [OmniToolGroup("data", "OmniTrader market data: quotes, candles, screens, company fundamentals, crypto derivatives, macro and news. All free sources.")]
    public sealed class OmniTrader : OmniService
    {
        public OmniTraderDb Db { get; private set; } = null!;
        public DeploymentRepository DeploymentRepo { get; private set; } = null!;
        public OrderRepository OrderRepo { get; private set; } = null!;
        public FillRepository FillRepo { get; private set; } = null!;
        public EquityRepository EquityRepo { get; private set; } = null!;
        public BacktestJobRepository BacktestJobRepo { get; private set; } = null!;
        public CandleCacheRepository CandleCacheRepo { get; private set; } = null!;
        public UniverseRepository UniverseRepo { get; private set; } = null!;
        public KrakenNonceStore NonceStore { get; private set; } = null!;
        public MarketDataRouter MarketData { get; private set; } = null!;
        public StrategyRegistry StrategyRegistry { get; private set; } = null!;
        public SessionManager SessionManager { get; private set; } = null!;
        public BacktestJobQueue BacktestQueue { get; private set; } = null!;

        /// <summary>Terminal data: quotes, fundamentals, filings, options, derivatives, macro, news.</summary>
        public DataHub Data { get; private set; } = null!;
        public ScreenerEngine Screener { get; private set; } = null!;
        public MarketAlertService MarketAlerts { get; private set; } = null!;
        public StudioService? Studio { get; private set; }
        public StudyRunner? Studies { get; private set; }
        public CandidateEvaluator? Evaluator { get; private set; }
        public AlphaLab? AlphaLab { get; private set; }

        // Studies and the Alpha Lab load in the background once live sessions are back (LoadResearchAsync).
        private volatile bool researchStarting;
        internal bool ResearchStarting => researchStarting;
        internal StudyRunner StudiesOrThrow => Studies ?? throw ResearchMissing("The study runner");
        internal AlphaLab AlphaLabOrThrow => AlphaLab ?? throw ResearchMissing("The Alpha Lab");
        private InvalidOperationException ResearchMissing(string what)
            => new(researchStarting ? "The research lab is still starting. Try again in a few minutes." : what + " is not running.");

        /// <summary>KliveAgent's tool surface over the terminal (discovered by the service-tool registry).</summary>
        public OmniTraderAgentTools Agent { get; }
        private TerminalRoutes terminalRoutes = null!;

        private OmniTraderRoutes routes = null!;
        private FirmRoutes firmRoutes = null!;
        private KrakenOrderRouter? krakenRouter;

        // What live sessions trade through: the Kraken router behind the firm's safe mode and kill
        // switches. firmReady is false until the firm layer has started, and again once it stops.
        private FirmGatedOrderRouter? sessionRouter;
        private volatile bool firmReady;
        private readonly object firmLock = new();
        /// <summary>Cancelled as soon as what this start built is being stopped.</summary>
        private CancellationTokenSource? engineLifetime;

        /// <summary>The trading operating system layered over the strategy engine: venues, instruments,
        /// risk, order flow, ledger, reconciliation, journal, research and operations.</summary>
        public FirmContext Firm { get; private set; } = null!;

        public bool IsKrakenConfigured => krakenRouter != null;
        public KrakenOrderRouter? KrakenRouter => krakenRouter;
        public string GetDbPath() => Db?.DbPath ?? "(uninitialised)";

        /// <summary>Route a message to Klives on Discord. Used by the alert service for High and
        /// Critical severities; failures are swallowed because the alert is already durable.</summary>
        public async Task PushToDiscordAsync(string message)
        {
            try
            {
                await ExecuteServiceMethod<KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", message);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to push OmniTrader alert to Discord");
            }
        }

        public OmniTrader()
        {
            name = "OmniTrader";
            threadAnteriority = ThreadAnteriority.Standard;
            Agent = new OmniTraderAgentTools(this);
        }

        private Action<string> Log => m => _ = ServiceLog(m);
        private Action<string, Exception?> Err => (m, e) => _ = (e == null ? ServiceLogError(m) : ServiceLogError(e, m));

        private async Task<string?> FredKeyAsync()
        {
            try { return await GetStringOmniSetting("OmniTrader.FRED.ApiKey", sensitive: true); }
            catch { return null; }
        }

        /// <summary>Watchlist id or name to engine symbols, for screens and studies over "watchlist:{id}".</summary>
        private async Task<List<string>> ResolveWatchlistAsync(string idOrName, CancellationToken ct)
        {
            if (Firm == null) return new();
            var lists = await Firm.Watchlists.ListAsync(ct);
            var list = lists.FirstOrDefault(l => l.Id == idOrName)
                ?? lists.FirstOrDefault(l => string.Equals(l.Name, idOrName, StringComparison.OrdinalIgnoreCase));
            if (list == null) return new();
            return list.InstrumentIds
                .Select(i => Firm.Instruments.Resolve(i) is { } inst ? Firm.Instruments.EngineSymbolFor(inst.Id) : i)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal async Task<List<string>> ResolveUniverseSymbolsAsync(string universe, CancellationToken ct)
            => (await Screener.ResolveUniverseAsync(new ScreenDefinition { Universe = universe }, ct))
                .Select(m => m.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>Hands the Alpha Lab's brief to KliveAgent as its own conversation. Null when the
        /// agent is not running, so the papers go back in the queue instead of being marked failed.</summary>
        private async Task<string?> AskAgentAsync(string message, string conversationId, CancellationToken ct)
        {
            var agent = GetActiveServices().OfType<Omnipotent.Services.KliveAgent.KliveAgent>().FirstOrDefault(s => s.IsServiceActive());
            if (agent == null) return null;
            // A real run: watched for stalls, visible on the KliveAgent page while it works, and its
            // conversation is closed properly if the server restarts under it. It queues for a model
            // slot as background work, behind anything Klives is waiting on. Its brief quotes papers anyone
            // can publish, so it has the research tools only.
            var reply = await agent.RunDurableAsync(message, conversationId, "OmniTrader Alpha Lab",
                background: true, cancellationToken: ct, toolProfile: Omnipotent.Services.KliveAgent.KliveAgentToolProfile.Research);
            if (!reply.Success) throw new InvalidOperationException(reply.ErrorMessage ?? reply.Response ?? "KliveAgent failed");
            return reply.Response ?? "";
        }

        // ── typed route registration ─────────────────────────────────────────────
        // The inherited CreateAPIRoute dispatches through ExecuteServiceMethod's reflection, which
        // fails silently and partially when KliveAPI is not active yet (an arbitrary subset of routes
        // 404s with nothing logged). Routes register against the typed KliveAPI instead, resolved once
        // with a bounded wait, and a failure names the route.

        private Omnipotent.Services.KliveAPI.KliveAPI? routeApi;
        private int routesRegistered;

        public int RoutesRegistered => routesRegistered;

        private async Task<Omnipotent.Services.KliveAPI.KliveAPI> ResolveRouteApiAsync()
        {
            if (routeApi != null) return routeApi;
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (true)
            {
                var api = GetActiveServices().OfType<Omnipotent.Services.KliveAPI.KliveAPI>().FirstOrDefault();
                if (api != null) return routeApi = api;
                if (DateTime.UtcNow >= deadline)
                    throw new InvalidOperationException("KliveAPI did not become active within 90s; OmniTrader routes cannot register.");
                await Task.Delay(250);
            }
        }

        internal async Task RegisterRouteAsync(string path,
            Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, Omnipotent.Profiles.Permissions.PermissionDef permission)
        {
            var api = await ResolveRouteApiAsync();
            try
            {
                await api.CreateRoute(path, handler, method, permission);
                Interlocked.Increment(ref routesRegistered);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"OmniTrader: failed to register route {path}");
                throw;
            }
        }

        protected override async void ServiceMain()
        {
            try
            {
                // A restart reuses this instance. Whatever the last start left running (armed live
                // sessions above all) is stopped before a new engine recovers the same deployments,
                // and the quit hook stops it on the way down.
                await ShutdownEngineAsync();
                var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken.Token);
                lock (firmLock) engineLifetime = lifetime;
                ServiceQuitRequest += OnQuit;
                // The previous start's, whose workers are cancelled: nothing may be queued on them while the new ones load.
                AlphaLab = null;
                Studies = null;
                Evaluator = null;
                researchStarting = true;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                void Took(string step) { Log($"OmniTrader start: {step} took {clock.Elapsed.TotalSeconds:0.0} s."); clock.Restart(); }

                Db = new OmniTraderDb();
                await Db.InitialiseAsync();
                Took("opening the database and migrations");

                DeploymentRepo = new DeploymentRepository(Db);
                OrderRepo = new OrderRepository(Db);
                FillRepo = new FillRepository(Db);
                EquityRepo = new EquityRepository(Db);
                BacktestJobRepo = new BacktestJobRepository(Db);
                CandleCacheRepo = new CandleCacheRepository(Db);
                UniverseRepo = new UniverseRepository(Db);
                NonceStore = new KrakenNonceStore(Db);
                await NonceStore.InitialiseAsync();

                MarketData = new MarketDataRouter(CandleCacheRepo);
                Data = new DataHub(MarketData, FredKeyAsync);
                Screener = new ScreenerEngine(MarketData, Data, ResolveWatchlistAsync);
                MarketAlerts = new MarketAlertService(Db, MarketData, PushToDiscordAsync, Err);

                StrategyRegistry = new StrategyRegistry();
                StrategyRegistry.DiscoverFrom(Assembly.GetExecutingAssembly());

                Took("stores and strategy discovery");
                await BacktestJobRepo.MarkOrphansFailedAsync("interrupted by restart");
                Took("closing interrupted backtests");

                await TryInitKrakenAsync();
                Took("Kraken");

                sessionRouter = krakenRouter == null ? null
                    : new FirmGatedOrderRouter(krakenRouter, () => firmReady ? Firm?.Emergency : null,
                        LivePositionsOf, Log, SessionLimitsAsync);
                SessionManager = new SessionManager(
                    MarketData, StrategyRegistry,
                    DeploymentRepo, OrderRepo, FillRepo, EquityRepo,
                    () => sessionRouter,
                    Log, Err,
                    new PaperBookStore(Db), new LiveBookStore(Db));

                BacktestQueue = new BacktestJobQueue(BacktestJobRepo, MarketData, StrategyRegistry,
                    UniverseRepo, Log, Err);

                // Studio strategies register their classes before anything that resolves a strategy by
                // name runs: queued backtests, studies and recovered deployments may reference them.
                Studio = new StudioService(Db, StrategyRegistry, BacktestQueue, MarketData, Log);
                try { await Studio.LoadAsync(cancellationToken.Token); }
                catch (Exception ex) { await ServiceLogError(ex, "Studio failed to load strategies"); }
                Took("Studio");

                // A finished job of a studio strategy becomes that strategy's latest run.
                BacktestQueue.Completed += async job =>
                {
                    if (Studio == null || job.Status != BacktestJobStatus.Succeeded
                        || !job.StrategyClass.StartsWith("studio:", StringComparison.Ordinal)) return;
                    string studioId = job.StrategyClass["studio:".Length..].Split('@')[0];
                    try { await Studio.RecordRunAsync(studioId, job.Id, job.Result); }
                    catch (Exception ex) { await ServiceLogError(ex, $"Studio could not record run {job.Id}"); }
                };
                BacktestQueue.Start(cancellationToken.Token);

                routes = new OmniTraderRoutes(this);
                await routes.RegisterAsync();
                Took("engine routes");

                // The firm layer comes up after the engine's stores and market data exist, and before
                // sessions are recovered: a recovered deployment must find risk and reconciliation
                // already in place rather than trading into an unguarded platform.
                Firm = new FirmContext(this);
                // Live sessions trade the same Kraken account from their own order book; reconciliation
                // reads it so their orders and fills are not taken for someone else's.
                Firm.Reconciliation.Engine = new EngineActivity(OrderRepo, Firm.Instruments);
                firmRoutes = new FirmRoutes(this);
                await firmRoutes.RegisterAsync();
                var firm = Firm;
                bool firmStarted = false;
                try { firmStarted = await StartFirmAsync(firm, lifetime.Token); }
                catch (Exception ex)
                {
                    await ServiceLogError(ex, "Firm layer failed to start: live sessions cannot open positions until it has. Trying again in the background");
                    _ = RetryAsync(async ct => { if (await StartFirmAsync(firm, ct)) { StartFirmSnapshots(); await ServiceLog("Firm layer started."); } },
                        e => _ = ServiceLogError(e, "Firm layer failed to start again"), Task.Delay, lifetime.Token);
                }

                Took("firm layer and its routes");

                terminalRoutes = new TerminalRoutes(this);
                await terminalRoutes.RegisterAsync();
                Took("terminal routes");

                // The command-centre view is built independently of HTTP requests. Keep
                // the last completed snapshot available while the next refresh runs.
                if (firmStarted) StartFirmSnapshots();

                await SessionManager.RecoverAsync(cancellationToken.Token);
                Took("recovering sessions");
                _ = PrepareSessionLimitsAsync(firm, lifetime.Token);
                routes.StartListSnapshotLoops(cancellationToken.Token);
                // Last, and not waited for: it reads thousands of documents, and nothing that trades needs any of it.
                _ = Task.Run(() => LoadResearchAsync(lifetime));
                MarketAlerts.Start(cancellationToken.Token);

                await ServiceLog($"OmniTrader started. DB={Db.DbPath}. Strategies={StrategyRegistry.All.Count}. "
                    + $"Kraken={(IsKrakenConfigured ? "configured" : "not configured")}. "
                    + $"Venues={Firm?.Venues.All.Count ?? 0}. Instruments={Firm?.Instruments.Count ?? 0}. "
                    + $"Studio={(Studio == null ? 0 : await Studio.CountAsync())}. Routes={RoutesRegistered}. "
                    + "Queued backtests, studies and the Alpha Lab load in the background.");
            }
            catch (Exception ex)
            {
                researchStarting = false;
                await ServiceLogError(ex, "OmniTrader startup failed");
            }
        }

        // ── loading the research side ─────────────────────────────────────────────

        /// <summary>
        /// Restores queued backtests and studies and loads the Alpha Lab. Everything it uses is taken up front and
        /// everything it publishes goes through <c>Publish</c>, because a restart runs ServiceMain again on this object:
        /// a load that outlives its own start must neither be seen nor keep a second lab running.
        /// </summary>
        internal async Task LoadResearchAsync(CancellationTokenSource lifetime)
        {
            var ct = lifetime.Token;
            bool Publish(Action set)
            {
                lock (firmLock)
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(engineLifetime, lifetime)) return false;
                    set();
                    return true;
                }
            }

            OmniTraderDb db = null!;
            BacktestJobQueue queue = null!;
            BacktestJobRepository jobs = null!;
            StudioService studio = null!;
            StrategyRegistry registry = null!;
            TerminalRoutes? terminal = null;
            if (!Publish(() =>
            {
                db = Db;
                queue = BacktestQueue;
                jobs = BacktestJobRepo;
                studio = Studio!;
                registry = StrategyRegistry;
                terminal = terminalRoutes;
            })) return;

            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Took(string step) { Log($"OmniTrader start, in the background: {step} took {clock.Elapsed.TotalSeconds:0.0} s."); clock.Restart(); }
            try
            {
                // A job asked for since the start may be queued twice by this; only one worker can claim it.
                try { await queue.RestoreQueuedAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Err("Queued backtests could not be restored; they wait for the next start", ex); }
                Took("queued backtests");

                // Published after its restore, which marks every study still "running" as interrupted.
                var studies = new StudyRunner(db, queue, jobs, ResolveUniverseSymbolsAsync, Err);
                try { await studies.RestoreAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Err("Queued studies could not be restored; they wait for the next start", ex); }
                var evaluator = new CandidateEvaluator(studio, queue, jobs, studies, registry);
                if (!Publish(() => { Studies = studies; Evaluator = evaluator; })) return;
                studies.Start(ct);
                Took("studies");

                var lab = new AlphaLab(db, studio, evaluator, AskAgentAsync, PushToDiscordAsync, Log, Err);
                try { await lab.LoadAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Err("Alpha Lab failed to load", ex); return; }
                if (!Publish(() => AlphaLab = lab)) return;
                lab.Start(ct);
                Took("Alpha Lab");

                if (terminal != null) await terminal.WarmIdeasAsync(lab);
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Err("Research failed to load", ex); }
            finally { Publish(() => researchStarting = false); }
        }

        // ── starting the firm layer ───────────────────────────────────────────────

        /// <summary>Starts the firm layer and lets sessions trade under it. False when it was stopped meanwhile.</summary>
        private async Task<bool> StartFirmAsync(FirmContext firm, CancellationToken ct)
        {
            await firm.StartAsync(ct);
            lock (firmLock)
                if (!ct.IsCancellationRequested && ReferenceEquals(Firm, firm)) return firmReady = true;
            await firm.DisposeAsync();
            return false;
        }

        private void StartFirmSnapshots()
        {
            firmRoutes.StartOverviewSnapshotLoop(cancellationToken.Token);
            firmRoutes.StartRiskSnapshotLoop(cancellationToken.Token);
        }

        private static readonly TimeSpan[] FirmRetryDelays = { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5) };

        /// <summary>Tries again after 30 seconds, a minute, and then every five minutes until it succeeds or is cancelled.</summary>
        internal static async Task RetryAsync(Func<CancellationToken, Task> attempt, Action<Exception> failed,
            Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
        {
            for (int i = 0; !ct.IsCancellationRequested; i++)
            {
                try
                {
                    await delay(FirmRetryDelays[Math.Min(i, FirmRetryDelays.Length - 1)], ct);
                    await attempt(ct);
                    return;
                }
                catch (Exception) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { failed(ex); }
            }
        }

        /// <summary>The recovered sessions' holdings are known from here on, so the limits they trade under can be read.</summary>
        private async Task PrepareSessionLimitsAsync(FirmContext firm, CancellationToken ct)
        {
            if (!firmReady) return; // its start takes the reading
            try { await firm.SessionLimits.PrepareAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { await ServiceLogError(ex, "the live sessions' exposure limits could not be read yet"); }
            catch (Exception) { }
        }

        /// <summary>The firm's exposure limits for live sessions, or null when Klives has taken sessions out of them.</summary>
        private async Task<SessionExposureGuard?> SessionLimitsAsync(CancellationToken ct)
        {
            bool covered = true;
            try { covered = await GetBoolOmniSetting("OmniTrader.FirmLimitsCoverLiveSessions", true); }
            catch (Exception ex) { await ServiceLogError(ex, "OmniTrader.FirmLimitsCoverLiveSessions could not be read; the firm limits apply"); }
            return covered ? Firm?.SessionLimits : null;
        }

        /// <summary>How to read what a running live deployment holds, by symbol; null when it has no session.</summary>
        private Func<string, decimal>? LivePositionsOf(string deploymentId)
        {
            if (SessionManager.TryGetLive(deploymentId, out var live) && live != null)
                return symbol => live.GetPosition() is { } p && string.Equals(p.Symbol, symbol, StringComparison.OrdinalIgnoreCase) ? p.Qty : 0m;
            if (SessionManager.TryGetMulti(deploymentId, out var multi) && multi != null)
                return symbol => multi.PortfolioPositions().TryGetValue(symbol, out var qty) ? qty : 0m;
            return null;
        }

        private void OnQuit()
        {
            // The quit request is synchronous; the wait is bounded so a stuck session cannot hold it.
            try { Task.Run(ShutdownEngineAsync).Wait(TimeSpan.FromSeconds(30)); }
            catch (Exception ex) { _ = ServiceLogError(ex, "OmniTrader shutdown failed"); }
        }

        /// <summary>
        /// Stop what a start built: live sessions disarmed first (that is immediate and stops new real
        /// orders even if a loop is slow to end), then every session stopped, the firm's background
        /// loops ended and the backtest workers cancelled. Safe to call again.
        /// </summary>
        private async Task ShutdownEngineAsync()
        {
            lock (firmLock)
            {
                firmReady = false;
                engineLifetime?.Cancel();
            }
            var sessions = SessionManager;
            if (sessions != null)
            {
                foreach (var id in sessions.ActiveDeploymentIds)
                {
                    if (sessions.TryGetLive(id, out var live)) live?.Disarm();
                    if (sessions.TryGetMulti(id, out var multi)) multi?.Disarm();
                }
                try { await sessions.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (Exception ex) { await ServiceLogError(ex, "OmniTrader sessions did not all stop"); }
            }
            if (Firm != null)
            {
                try { await Firm.DisposeAsync(); }
                catch (Exception ex) { await ServiceLogError(ex, "OmniTrader firm layer did not stop cleanly"); }
            }
            if (BacktestQueue != null)
            {
                try { await BacktestQueue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (ObjectDisposedException) { }
                catch (TimeoutException) { }
                catch (Exception ex) { await ServiceLogError(ex, "OmniTrader backtest queue did not stop cleanly"); }
            }
        }

        private async Task TryInitKrakenAsync()
        {
            try
            {
                string apiKey = await GetStringOmniSetting("OmniTrader.Kraken.ApiKey", sensitive: true);
                string apiSecret = await GetStringOmniSetting("OmniTrader.Kraken.ApiSecret", sensitive: true);
                if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
                {
                    await ServiceLog("Kraken credentials missing — live trading disabled.");
                    return;
                }
                krakenRouter = new KrakenOrderRouter(apiKey, apiSecret, NonceStore);
                await ServiceLog("Kraken order router initialised.");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to initialise Kraken order router");
                krakenRouter = null;
            }
        }
    }
}
