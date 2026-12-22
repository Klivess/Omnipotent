using Omnipotent.Services.OmniTrader.Analytics;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Journal;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Performance;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Portfolio;
using Omnipotent.Services.OmniTrader.Research;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader
{
    /// <summary>
    /// The firm layer: venues, instruments, accounts, risk, order flow, ledger, reconciliation,
    /// portfolio, journal, research, performance and operations, wired together.
    ///
    /// It sits *on top of* the existing strategy engine rather than replacing it — the engine keeps
    /// owning strategies, sessions, backtests and market data, and this layer owns everything about
    /// how the firm as a whole trades, accounts and stays safe.
    /// </summary>
    public sealed class FirmContext : IAsyncDisposable
    {
        private readonly OmniTrader parent;
        private RiskLimits limits = RiskLimits.Conservative;
        private CancellationTokenSource? backgroundCts;

        // ── stores ────────────────────────────────────────────────────────────────
        public InstrumentRepository InstrumentRepo { get; }
        public AccountRepository Accounts { get; }
        public RiskDecisionRepository RiskRepo { get; }
        public FirmOrderRepository OrderRepo { get; }
        public LedgerRepository LedgerRepo { get; }
        public ReconciliationRepository ReconRepo { get; }
        public JournalRepository JournalRepo { get; }
        public AlertRepository AlertRepo { get; }
        public AuditRepository Audit { get; }
        public ExperimentRepository ExperimentRepo { get; }
        public StrategyVersionRepository VersionRepo { get; }
        public WatchlistRepository WatchlistRepo { get; }
        public FirmSettingsRepository Settings { get; }
        public FirmValueRepository FirmValueRepo { get; }

        // ── services ──────────────────────────────────────────────────────────────
        public VenueRegistry Venues { get; }
        public InstrumentMaster Instruments { get; }
        public AlertService Alerts { get; }
        public EmergencyControls Emergency { get; }
        private readonly EmergencyStateStore emergencyStore;
        public RiskEngine Risk { get; }
        public FirmLedger Ledger { get; }
        public PortfolioService Portfolio { get; }
        public OrderService Orders { get; }
        public ReconciliationService Reconciliation { get; }
        public JournalService Journal { get; }
        public WatchlistService Watchlists { get; }
        public ExperimentRegistry Research { get; }
        public PerformanceService PerformanceService { get; }
        public HealthMonitor Health { get; }
        public SessionExposureGuard SessionLimits { get; }

        public RiskLimits Limits => limits;
        private bool venuesRegistered;

        public FirmContext(OmniTrader parent)
        {
            this.parent = parent;
            var db = parent.Db;

            InstrumentRepo = new InstrumentRepository(db);
            Accounts = new AccountRepository(db);
            RiskRepo = new RiskDecisionRepository(db);
            OrderRepo = new FirmOrderRepository(db);
            LedgerRepo = new LedgerRepository(db);
            ReconRepo = new ReconciliationRepository(db);
            JournalRepo = new JournalRepository(db);
            AlertRepo = new AlertRepository(db);
            Audit = new AuditRepository(db);
            ExperimentRepo = new ExperimentRepository(db);
            VersionRepo = new StrategyVersionRepository(db);
            WatchlistRepo = new WatchlistRepository(db);
            Settings = new FirmSettingsRepository(db);
            FirmValueRepo = new FirmValueRepository(db);

            Venues = new VenueRegistry();
            Instruments = new InstrumentMaster(InstrumentRepo, Venues);

            Alerts = new AlertService(AlertRepo,
                push: message => parent.PushToDiscordAsync(message),
                log: m => _ = parent.ServiceLog($"[alert] {m}"));

            // Emergency-control changes are themselves audited and alerted — losing the record of who
            // stopped trading, and when, would defeat the point of having the control.
            Emergency = new EmergencyControls((action, detail) =>
            {
                LogIfFaulted(Audit.AppendAsync("emergency-controls", action, "firm", detail),
                    $"emergency-control audit row for {action} was not written ({detail})");
                _ = parent.ServiceLog($"[emergency] {action}: {detail}");
                if (action == "safe_mode_entered")
                    LogIfFaulted(Alerts.CriticalAsync("risk", "Safe mode engaged", detail, dedupeKey: "safe-mode",
                        recoveryHint: "Set by an automatic check, it clears itself once the cause is gone. Set by hand or at start-up, clear it on the Risk page."), "safe-mode alert failed");
                else if (action == "safe_mode_cleared")
                    LogIfFaulted(Alerts.ResolveByDedupeAsync("safe-mode"), "safe-mode alert resolve failed");
                else if (action == "emergency_state_persist_failed")
                    LogIfFaulted(Alerts.HighAsync("risk", "Kill switch change not stored", $"It holds now but a restart would undo it: {detail}",
                        dedupeKey: "emergency-not-stored"), "emergency-state alert failed");
            });
            emergencyStore = new EmergencyStateStore(Emergency, Settings);

            Risk = new RiskEngine(() => limits);
            Ledger = new FirmLedger(LedgerRepo, ReconRepo, Instruments);
            Portfolio = new PortfolioService(Ledger, Instruments, Venues, parent.MarketData, LedgerRepo,
                Accounts, FirmValueRepo);

            SessionLimits = new SessionExposureGuard(() => limits, Instruments,
                (symbol, ct) => parent.MarketData.GetLatestPriceAsync(symbol, ct), ReadSessionLimitsAsync,
                what => Alerts.HighAsync("risk", "Live session order over a firm limit", what, dedupeKey: "session-over-limit",
                    recoveryHint: "Raise the limit on the Risk page if the session should go on adding, or set OmniTrader.FirmLimitsCoverLiveSessions to false."));

            Orders = new OrderService(Venues, Instruments, Risk, Emergency, OrderRepo, RiskRepo, Ledger,
                Alerts, Audit, () => Portfolio.BuildRiskStateAsync(), m => _ = parent.ServiceLog($"[orders] {m}"));

            Reconciliation = new ReconciliationService(Venues, Instruments, Ledger, OrderRepo, ReconRepo,
                Accounts, Orders, Alerts, Emergency, m => _ = parent.ServiceLog($"[reconcile] {m}"));

            Journal = new JournalService(JournalRepo, RiskRepo, Instruments, parent.MarketData);
            Watchlists = new WatchlistService(WatchlistRepo, Instruments, parent.MarketData);
            Research = new ExperimentRegistry(ExperimentRepo, VersionRepo, parent.BacktestJobRepo);
            PerformanceService = new PerformanceService(LedgerRepo, OrderRepo, JournalRepo, FirmValueRepo);
            Health = new HealthMonitor(Venues, Instruments, OrderRepo, ReconRepo, Emergency, Alerts,
                () => Reconciliation.LastRunUtc);
        }

        /// <summary>
        /// Bring the firm layer up. Order matters: venues before instruments (the master folds their
        /// directories), ledger before reconciliation (there must be something to compare), and
        /// reconciliation before anything is allowed to trade. When it throws nothing is left running, and it can
        /// be called again.
        /// </summary>
        public async Task StartAsync(CancellationToken ct = default)
        {
            // First, so that nothing else in the start can go wrong with trading left on. Armed live
            // sessions ask these controls before every order.
            LiveOrderGate.Attach(Emergency, Alerts);
            await emergencyStore.RestoreAsync(ct);
            await LoadSettingsAsync(ct);
            if (!venuesRegistered) await RegisterVenuesAsync(ct);
            venuesRegistered = true;
            await Instruments.LoadAsync(ct);
            await EnsureAccountsAsync(ct);
            await Watchlists.EnsureDefaultAsync(ct);
            await Ledger.RehydrateAsync(ct);

            // Collapse repeats left by earlier versions before reconciling, so an operator inheriting
            // a wall of identical rows gets one per real condition.
            try { await Reconciliation.CollapseDuplicateBreaksAsync(ct); }
            catch (Exception ex) { await parent.ServiceLogError(ex, "collapsing duplicate breaks failed"); }

            // Startup is one of the mandated reconciliation triggers.
            var runs = new List<ReconciliationRun>();
            try { runs = await Reconciliation.ReconcileAllAsync("startup", ct); }
            catch (Exception ex) { await parent.ServiceLogError(ex, "startup reconciliation failed"); }

            // Open the value history with a point as soon as the book is trustworthy, so the chart is
            // not blank until the first scheduled sweep.
            try
            {
                var view = await Portfolio.BuildAsync(ct);
                await Portfolio.RecordValuePointAsync(view, ct);
                await ObserveSessionLimitsAsync(view, await Portfolio.BuildRiskStateAsync(view, ct), runs, ct);
            }
            catch (Exception ex) { await parent.ServiceLogError(ex, "recording startup firm value failed"); }

            try
            {
                await Audit.AppendAsync("system", "firm.started", "firm",
                    $"{Venues.All.Count} venue(s), {Instruments.Count} instrument(s)", ct: ct);
            }
            catch (Exception ex) { await parent.ServiceLogError(ex, "the firm's start was not written to the audit log"); }

            ct.ThrowIfCancellationRequested();
            StartBackgroundLoops();
        }

        /// <summary>Hand the live sessions' limits a new reading: the valuation, the Kraken run its book comes
        /// from, then the margin positions and what the sessions hold, read last so that a fill in between is
        /// counted twice, not missed. Before the sessions are back after a restart there is nothing to take:
        /// what they hold would be missing from it.</summary>
        private async Task ObserveSessionLimitsAsync(FirmPortfolioView view, RiskPortfolioState state, IEnumerable<ReconciliationRun> runs, CancellationToken ct)
        {
            if (parent.SessionManager is not { Recovered: true } sessions) return;
            if (Venues.Resolve(VenueId.Kraken, TradingEnvironment.Live) is not KrakenVenueAdapter kraken) return;
            var margin = await kraken.GetMarginPositionsAsync(ct);
            SessionLimits.Observe(state, runs.FirstOrDefault(r => r.Venue == VenueId.Kraken && r.Environment == TradingEnvironment.Live), margin,
                PlatformExposure.From(view, Ledger, Instruments, sessions.SpotBooks()));
        }

        private async Task ReadSessionLimitsAsync(CancellationToken ct)
        {
            if (Venues.Resolve(VenueId.Kraken, TradingEnvironment.Live) is not { } kraken) return;
            var run = await Reconciliation.ReconcileVenueAsync(kraken, "session-limits", ct);
            var view = await Portfolio.BuildAsync(ct);
            await ObserveSessionLimitsAsync(view, await Portfolio.BuildRiskStateAsync(view, ct), new[] { run }, ct);
        }

        private async Task LoadSettingsAsync(CancellationToken ct)
        {
            var stored = await Settings.GetAsync<RiskLimits>("risk.limits", ct);
            if (stored != null) limits = stored;

            var reporting = await Settings.GetAsync<ReportingCurrencySetting>("reporting.currency", ct);
            Portfolio.ReportingCurrency = reporting?.Currency ?? "GBP";
        }

        public async Task UpdateLimitsAsync(RiskLimits updated, CancellationToken ct = default)
        {
            limits = updated;
            await Settings.SetAsync("risk.limits", updated, ct);
        }

        /// <summary>
        /// Register the venues this deployment is configured for. Kraken reuses the engine's existing
        /// order router; IG demo and IG live are registered as genuinely separate adapters with
        /// separate credentials, so nothing can cross between them.
        /// </summary>
        private async Task RegisterVenuesAsync(CancellationToken ct)
        {
            Venues.Register(new InternalPaperVenueAdapter(parent.MarketData));

            var kraken = parent.KrakenRouter;
            if (kraken != null)
            {
                var adapter = new KrakenVenueAdapter(kraken, parent.MarketData);
                Venues.Register(adapter);
                try { await adapter.ConnectAsync(ct); }
                catch (Exception ex) { await parent.ServiceLogError(ex, "Kraken venue connect failed"); }
            }

            await RegisterIgAsync(TradingEnvironment.Demo, "OmniTrader.IG.Demo", ct);
            await RegisterIgAsync(TradingEnvironment.Live, "OmniTrader.IG.Live", ct);

            await RegisterTrading212Async(TradingEnvironment.Demo, "OmniTrader.Trading212.Demo", ct);
            await RegisterTrading212Async(TradingEnvironment.Live, "OmniTrader.Trading212.Live", ct);
        }

        /// <summary>
        /// Where each registered venue's credentials actually came from, keyed by
        /// `{venue}:{environment}`. Surfaced on the Systems page: when a shared key is doing the work
        /// of two, the operator should be able to see that rather than infer it.
        /// </summary>
        public IReadOnlyDictionary<string, string> CredentialSources => credentialSources;
        private readonly Dictionary<string, string> credentialSources = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Resolve one credential. The environment-specific setting is authoritative; the shared one
        /// is only consulted for values that genuinely are shared.
        ///
        /// A previous version fell back across environments for API keys and it was wrong for both
        /// brokers: IG's demo platform rejects a live key outright with
        /// <c>error.security.api-key-invalid</c>, and a Trading 212 key only works in the environment
        /// it was minted in. The fallback turned one working configuration into two venues failing
        /// authentication several times a minute. A missing key now means the venue is simply not
        /// registered — no red channel, no alert, no retry storm.
        /// </summary>
        private async Task<(string Value, string Source)> ResolveCredentialAsync(string environmentKey, string? sharedKey = null)
        {
            string specific = await parent.GetStringOmniSetting(environmentKey, sensitive: true);
            if (!string.IsNullOrWhiteSpace(specific)) return (specific, environmentKey);

            if (string.IsNullOrWhiteSpace(sharedKey)) return ("", "");
            string shared = await parent.GetStringOmniSetting(sharedKey!, sensitive: true);
            return (shared ?? "", string.IsNullOrWhiteSpace(shared) ? "" : sharedKey!);
        }

        /// <summary>
        /// Trading 212 Invest/ISA — owned shares. A T212 key is bound to the environment it was
        /// generated in: you switch the app to Practice mode to mint a demo key, and that key is
        /// rejected by the live endpoint. There is deliberately no fallback between the two.
        /// </summary>
        private async Task RegisterTrading212Async(TradingEnvironment environment, string settingPrefix, CancellationToken ct)
        {
            try
            {
                var (apiKey, source) = await ResolveCredentialAsync($"{settingPrefix}.ApiKey");
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    await parent.ServiceLog($"Trading 212 {environment} key not configured — venue not registered.");
                    return;
                }

                // Current T212 keys are a key/secret pair sent as HTTP Basic. The secret is optional
                // here only so an older single-token key keeps working; without it the adapter falls
                // back to the legacy header rather than sending half a credential.
                var (apiSecret, _) = await ResolveCredentialAsync($"{settingPrefix}.ApiSecret");
                var adapter = new Trading212VenueAdapter(apiKey, apiSecret, environment, parent.MarketData);
                Venues.Register(adapter);
                credentialSources[VenueRegistry.Key(VenueId.Trading212, environment)] = source;
                bool connected = await adapter.ConnectAsync(ct);
                await parent.ServiceLog($"Trading 212 {environment} venue registered from {source} "
                    + $"({(connected ? "authenticated" : "key rejected — a Trading 212 key only works in the environment it was generated in")}).");
            }
            catch (Exception ex)
            {
                await parent.ServiceLogError(ex, $"Trading 212 {environment} venue registration failed");
            }
        }

        /// <summary>
        /// IG CFD. Demo and live are separate platforms with separate API keys *and* separate logins —
        /// IG's demo gateway answers a live key with <c>error.security.api-key-invalid</c>. Live may
        /// use the unprefixed settings as a convenience; demo must be configured explicitly.
        /// </summary>
        private async Task RegisterIgAsync(TradingEnvironment environment, string settingPrefix, CancellationToken ct)
        {
            try
            {
                // Live may use the unprefixed settings; demo must have its own of everything, because
                // IG issues demo API keys on the demo platform and rejects a live key there.
                string? sharedSuffix = environment == TradingEnvironment.Live ? "" : null;
                var (apiKey, keySource) = await ResolveCredentialAsync($"{settingPrefix}.ApiKey",
                    sharedSuffix == null ? null : "OmniTrader.IG.ApiKey");
                var (identifier, _) = await ResolveCredentialAsync($"{settingPrefix}.Username",
                    sharedSuffix == null ? null : "OmniTrader.IG.Username");
                var (password, _) = await ResolveCredentialAsync($"{settingPrefix}.Password",
                    sharedSuffix == null ? null : "OmniTrader.IG.Password");
                if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(identifier) || string.IsNullOrWhiteSpace(password))
                {
                    await parent.ServiceLog($"IG {environment} credentials not configured — venue not registered.");
                    return;
                }
                credentialSources[VenueRegistry.Key(VenueId.IG, environment)] = keySource;

                var client = new IGRestClient(apiKey, identifier, password, environment);
                var adapter = new IGVenueAdapter(client);
                Venues.Register(adapter);
                bool connected = await adapter.ConnectAsync(ct);
                await parent.ServiceLog($"IG {environment} venue registered ({(connected ? "authenticated" : "login failed")}).");
            }
            catch (Exception ex)
            {
                await parent.ServiceLogError(ex, $"IG {environment} venue registration failed");
            }
        }

        /// <summary>Create an account record per registered venue so the environment model is explicit
        /// from the first run. Live accounts start at <see cref="ExecutionAuthority.Observe"/>.</summary>
        private async Task EnsureAccountsAsync(CancellationToken ct)
        {
            var existing = await Accounts.ListAsync(ct);
            foreach (var adapter in Venues.All)
            {
                string id = $"{adapter.Venue}-{adapter.Environment}".ToLowerInvariant();
                if (existing.Any(a => a.Id == id)) continue;

                // Ask the broker what currency the account is actually denominated in. Guessing it
                // from the venue was wrong the moment a third venue existed, and a mis-set base
                // currency silently mis-converts every value the account reports.
                string baseCurrency = "USD";
                try
                {
                    var snapshot = await adapter.GetAccountAsync(ct);
                    if (!string.IsNullOrWhiteSpace(snapshot.BaseCurrency)) baseCurrency = snapshot.BaseCurrency;
                }
                catch { /* an unreachable venue keeps the default until it next connects */ }

                await Accounts.UpsertAsync(new TradingAccount
                {
                    Id = id,
                    Venue = adapter.Venue,
                    Environment = adapter.Environment,
                    DisplayName = adapter.Capabilities.DisplayName,
                    BaseCurrency = baseCurrency,
                    // Nothing gains real-money authority implicitly; it must be granted explicitly.
                    Authority = adapter.Environment switch
                    {
                        TradingEnvironment.Paper => ExecutionAuthority.Paper,
                        TradingEnvironment.Demo => ExecutionAuthority.Demo,
                        _ => ExecutionAuthority.Observe
                    }
                }, ct);
            }
        }

        // The emergency callback is synchronous, so its writes cannot be awaited; a failure must still be logged.
        private void LogIfFaulted(Task task, string what)
            => task.ContinueWith(t => _ = parent.ServiceLogError(t.Exception!.GetBaseException(), what),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        // A restart builds a new FirmContext without disposing this one; its loops must not keep
        // calling brokers and evaluating triggers beside the new one's.
        private bool Superseded()
        {
            if (ReferenceEquals(parent.Firm, this)) return false;
            try { backgroundCts?.Cancel(); } catch { }
            return true;
        }

        /// <summary>
        /// Scheduled reconciliation and health sweeps. These are what turn "the platform is correct
        /// when someone looks at it" into "the platform notices on its own".
        /// </summary>
        private void StartBackgroundLoops()
        {
            backgroundCts = new CancellationTokenSource();
            var ct = backgroundCts.Token;

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(5), ct);
                        if (Superseded()) return;
                        await Orders.ReconcileOutstandingAsync(ct);
                        var runs = await Reconciliation.ReconcileAllAsync("scheduled", ct);

                        // One valuation serves both jobs: it is what risk measures against, and it is
                        // the point that goes into firm value history.
                        var measuredFrom = DateTime.UtcNow;
                        var view = await Portfolio.BuildAsync(ct);
                        await Portfolio.RecordValuePointAsync(view, ct);
                        var state = await Portfolio.BuildRiskStateAsync(view, ct);
                        var operations = await Orders.BuildOperationalStateAsync(null, ct);
                        Emergency.EvaluateAutomaticTriggers(state, operations, limits, measuredFrom);
                        await ObserveSessionLimitsAsync(view, state, runs, ct);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { await parent.ServiceLogError(ex, "scheduled reconciliation loop"); }
                }
            }, ct);

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(1), ct);
                        if (Superseded()) return;
                        await Health.SweepAsync(ct);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { await parent.ServiceLogError(ex, "health sweep loop"); }
                }
            }, ct);

            // Journal completed orders so the decision record exists without anyone remembering to
            // write it, and close the records of trades that have finished.
            _ = Task.Run(async () =>
            {
                var journaled = new HashSet<string>(StringComparer.Ordinal);
                long settled = -1;
                bool pending = false;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(2), ct);
                        if (Superseded()) return;
                        var recent = await OrderRepo.ListFilledSinceAsync(DateTime.UtcNow.AddHours(-6), ct);
                        bool fresh = false;
                        foreach (var order in recent)
                        {
                            await Journal.RecordOrderAsync(order, ct);
                            fresh |= !journaled.Contains(order.Id);
                        }
                        // The whole entry log is read for this, so only when something may have finished.
                        long finished = Ledger.TradesFinished;
                        if (fresh || pending || finished != settled)
                        {
                            (_, pending) = await Journal.CloseFinishedAsync(await Ledger.FinishedTradesAsync(ct),
                                Portfolio.ReportingCurrency, async (currency, token) =>
                                {
                                    var fx = await Portfolio.ResolveRateAsync(currency, token);
                                    return fx.Resolved ? fx.Rate : null;
                                }, ct);
                            settled = finished;
                            foreach (var order in recent) journaled.Add(order.Id);
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { await parent.ServiceLogError(ex, "journal writer loop"); }
                }
            }, ct);
        }

        public async ValueTask DisposeAsync()
        {
            try { backgroundCts?.Cancel(); } catch { }
            backgroundCts?.Dispose();
            await Task.CompletedTask;
        }

        private sealed class ReportingCurrencySetting
        {
            public string Currency { get; set; } = "GBP";
        }
    }
}
