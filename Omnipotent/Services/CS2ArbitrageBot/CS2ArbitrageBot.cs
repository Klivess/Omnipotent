using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using Omnipotent.Services.KliveAPI.Caching;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using static Omnipotent.Profiles.KMProfileManager;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.CS2ArbitrageBot
{
    /// <summary>
    /// Buys CS2 items on CSFloat below what they can be sold for — on the Steam Community Market (then
    /// converting the Steam wallet back to CSFloat cash) or by relisting on CSFloat — and drives each
    /// purchase through trade, Valve's 7-day trade protection, and resale.
    ///
    /// Rebuilt Oct 2026 after a year without a single opportunity: Steam's May 2026 market redesign broke
    /// the only price endpoint it used, its profit model needed a Steam/CSFloat price ratio the market never
    /// offers, its conversion coefficient was silently a hard-coded 0.75, and its startup loaded every
    /// listing it had ever evaluated before registering routes. See Engine/ for the replacement pipeline.
    /// </summary>
    public class CS2ArbitrageBot : OmniService, ISnipeHost, IExitHost
    {
        // ── Public state other code reads ──
        public double? ExchangeRate;
        public IReadOnlyDictionary<string, double>? UsdExchangeRates { get; private set; }
        public SteamAPIWrapper steamAPIWrapper = null!;
        public CSFloatWrapper csFloatWrapper = null!;
        public Scanalytics scanalytics = null!;
        public CSFloatWrapper.CSFloatAccountInformation? csfloatAccountInformation;
        public SteamAPIProfileWrapper.SteamBalance? steamBalance;
        public SnipeEngine? Engine { get; private set; }
        public ExitManager? Exits { get; private set; }
        private SaleSender? saleSender;
        private DateTime nextSaleSendingCheckUtc;
        /// <summary>Whether the bot sends what it sold. The secret it needs for that is no setting (<see cref="SteamIdentityVault"/>).</summary>
        internal const string AutoSendSalesSettingName = "CS2ArbitrageAutoSendSales";
        public LiquidityPlan? CurrentLiquidityPlan { get; private set; }
        public ConversionModelSnapshot? CurrentConversionModel { get; private set; }

        public CancellationToken ServiceCancellation => cancellationToken.Token;
        public double CurrentConversionCoefficient =>
            CurrentConversionModel is { } model && DateTime.UtcNow - model.ComputedAtUtc < TimeSpan.FromHours(48)
                ? model.Coefficient
                : engineSettings.DefaultConversionCoefficient;

        // ── Internals ──
        private readonly Omnipotent.Services.KliveAPI.KliveAPI? injectedApi;
        private readonly SteamReferencePrices referencePrices = new();
        private volatile EngineSettings engineSettings = new();
        private readonly TaskCompletionSource initialised = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch startupClock = new();
        private volatile string startupState = "starting";
        /// <summary>Why the last start-up attempt failed, while the bot is trying again.</summary>
        private volatile string? startupFailure;
        private DateTime balanceFetchedUtc = DateTime.MinValue;
        private readonly SemaphoreSlim balanceLock = new(1, 1);
        /// <summary>Until when each in-memory cooldown runs; expired ones are dropped by the housekeeping loop.</summary>
        private readonly ConcurrentDictionary<string, DateTime> alertCooldowns = new();
        private readonly ConcurrentDictionary<string, byte> salesInFlight = new();
        private readonly ConcurrentQueue<DateTime> unboughtAlertTimes = new();
        private DateTime lastSteamIssueLogUtc = DateTime.MinValue;
        private long legacyFilesOnDisk = -1;
        private DateTime? lastTradePollUtc;
        private string? lastTradePollError;
        // The poll in progress, so one that never returns is reported (and not stacked on) instead of silently
        // ending trade tracking: on the live server the monitor's last poll was 2026-10-26 21:46, with no error,
        // two days before anyone looked — while a relist it should have been following sat unsettled.
        private Task? tradePollInFlight;
        private DateTime tradePollStartedUtc;
        internal static readonly TimeSpan TradePollTimeout = TimeSpan.FromMinutes(3);
        internal static readonly TimeSpan TradePollStuckAlertAfter = TimeSpan.FromMinutes(30);
        private bool automationEnabled;
        private ExitSignalsProvider exitSignals = null!;
        private MarketDriftModel marketModel = new();
        private volatile TradeTimeline tradeTimeline = new();
        private (DateTime At, ExitCalibrationSnapshot Value) exitCalibration = (DateTime.MinValue, ExitCalibrationSnapshot.Neutral);
        private readonly ConcurrentDictionary<string, byte> reviewsInFlight = new();
        // Discord alert cooldowns, kept on disk so a restart doesn't send every standing alert again (see AlertLedger).
        private AlertLedger alertLedger = new(null);
        private readonly PendingPurchaseStore pendingPurchases = new(PendingPurchasesDirectory);
        // How long each start-up step took: the live start took 237 s to "running" with nothing saying where.
        private readonly List<(string Step, long Ms)> startupSteps = new();
        private string? startupStepName;
        private long startupStepStartedMs;
        // When the trade monitor last read the seller side of /me/trades, and what it last said.
        private DateTime lastSellerTradesUtc;
        private string? lastSellerTradesError;

        private sealed class JsonSnapshot
        {
            public DateTime GeneratedAtUtc { get; set; }
            public string? Json { get; set; }
            [JsonIgnore] public string? CompactJson { get; set; }
        }
        private JsonSnapshot? analyticsSnapshot;
        private JsonSnapshot? balanceHistorySnapshot;
        private JsonSnapshot? liquidityPlanSnapshot;
        private readonly SemaphoreSlim analyticsRefreshRequested = new(0, 1);

        internal static bool IsAnalyticsSnapshotFresh(DateTime generatedAtUtc, DateTime nowUtc)
        {
            TimeSpan age = nowUtc - generatedAtUtc;
            return age >= TimeSpan.FromMinutes(-1) && age <= TimeSpan.FromMinutes(3);
        }

        public CS2ArbitrageBot() : this(null) { }

        /// <summary>Program.cs hands over KliveAPI so routes register without the reflection lookup (see MemeScraper).</summary>
        public CS2ArbitrageBot(Omnipotent.Services.KliveAPI.KliveAPI? kliveApi)
        {
            name = "CS2ArbitrageBot";
            threadAnteriority = ThreadAnteriority.High;
            injectedApi = kliveApi;
        }

        private static string LabsDirectory => OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotLabsDirectory);
        private static string LiquidityPlanSnapshotPath => Path.Combine(LabsDirectory, "liquidity-plan.snapshot.json");
        private static string ConversionModelPath => Path.Combine(LabsDirectory, "conversion-model.json");
        private static string BookCachePath => Path.Combine(LabsDirectory, "steam-book-cache.json");
        private static string MarketModelPath => Path.Combine(LabsDirectory, "market-drift-model.json");
        private static string PendingPurchasesDirectory => Path.Combine(LabsDirectory, "PendingPurchases");
        private static string TradeTimelinePath => Path.Combine(LabsDirectory, "trade-timeline.json");

        // ───────────────────────────── Startup ─────────────────────────────

        protected override async void ServiceMain()
        {
            startupClock.Start();
            var stopping = cancellationToken.Token;
            // Before the routes: the secret can be removed however long the rest takes to start, or fails to.
            identityVault ??= new SteamIdentityVault(LabsDirectory);
            outbox ??= new MessageOutbox(Path.Combine(LabsDirectory, "messages-to-send.json"),
                m => SendEmbedAsync(m.Title, m.Text, DiscordColor.Orange, m.ImageUrl), m => _ = ServiceLogError(m, false));
            _ = Task.Run(() => OutboxLoopAsync(stopping));
            // Routes first: they used to wait behind a synchronous load of every listing ever evaluated.
            _ = CreateRoutesAsync();
            try
            {
                int failures = await StartupRetry.RunAsync(InitialiseAsync, StartupFailedAsync, Task.Delay, stopping);
                startupFailure = null;
                initialised.TrySetResult();
                if (failures >= StartupRetry.AlertFromFailures)
                    await SendEmbedAsync("CS2 Arbitrage — running again", $"The bot started after {failures} failed attempts. Nothing is needed from you.", DiscordColor.Green, null);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Only the retry itself can fail here (this method is async void, so nothing may escape it).
                startupState = "failed to start: " + ex.Message;
                await ServiceLogError(ex, "CS2ArbitrageBot stopped trying to start.");
                return;
            }

            // A restart runs ServiceMain again on this same object: never hold two subscriptions (each would record
            // the daily balances again), and let go of it when the service stops.
            var timeManager = GetTimeManagerService();
            timeManager.TaskDue -= TimeManager_TaskDue;
            timeManager.TaskDue += TimeManager_TaskDue;
            ServiceQuitRequest += () =>
            {
                try { timeManager.TaskDue -= TimeManager_TaskDue; } catch { }
                try { scanalytics.FlushAsync().Wait(TimeSpan.FromSeconds(5)); } catch { }
            };
            var ct = cancellationToken.Token;
            _ = Task.Run(() => HousekeepingLoopAsync(ct));

            automationEnabled = OmniPaths.CheckIfOnServer() || Environment.GetEnvironmentVariable("CS2_ENGINE_LOCAL") == "1";
            if (!automationEnabled)
            {
                startupState = "ready (automation disabled: not the server; set CS2_ENGINE_LOCAL=1 to override)";
                await ServiceLog($"CS2ArbitrageBot ready in {startupClock.ElapsedMilliseconds} ms; scanning/buying/selling only run on the server.");
                return;
            }

            _ = Task.Run(async () =>
            {
                try { await steamAPIWrapper.SteamAPIWrapperInitialisation(); }
                catch (Exception ex) { await ServiceLogError(ex, "Steam login initialisation failed; selling and Steam balance are unavailable until it works."); }
            });
            Engine!.Start(ct);
            _ = Task.Run(() => TradeMonitorLoopAsync(ct));
            _ = Task.Run(() => SaleSchedulerLoopAsync(ct));
            _ = Task.Run(() => ListingReviewLoopAsync(ct));
            _ = Task.Run(() => HealthLoopAsync(ct));
            if (await GetTimeManagerService().GetTask("RecordCSFloatAndSteamBalance") == null) _ = RecordDailyBalancesAsync();
            startupState = "running";
            StartupStep(null);
            await ServiceLog($"CS2ArbitrageBot running {startupClock.ElapsedMilliseconds} ms after start (k = {CurrentConversionCoefficient:F3}); " +
                             $"steps: {string.Join(", ", StartupStepsSnapshot().Select(s => $"{s.Step} {s.Ms / 1000.0:0.0} s"))}.");
        }

        private async Task StartupFailedAsync(int failures, Exception ex, TimeSpan retryIn)
        {
            lock (startupSteps)
            {
                // The next attempt times its own steps.
                startupSteps.Clear();
                startupStepName = null;
            }
            startupFailure = ex.Message;
            startupState = $"failed to start ({ex.Message}); trying again in {retryIn.TotalMinutes:0} min";
            await ServiceLogError(ex, $"CS2ArbitrageBot failed to start (attempt {failures}); trying again in {retryIn.TotalMinutes:0} min.", false);
            if (failures >= StartupRetry.AlertFromFailures)
                await AlertKlivesAsync("init-failed", "CS2 Arbitrage — can't start",
                    $"{failures} attempts have failed: {ex.Message}\nThe bot keeps trying every {retryIn.TotalMinutes:0} minutes. Until it starts, no trade is followed and nothing is bought or sold.", TimeSpan.FromHours(12));
        }

        /// <summary>Closes the step in progress (timing it) and opens the next; null just closes.</summary>
        private void StartupStep(string? name)
        {
            long now = startupClock.ElapsedMilliseconds;
            lock (startupSteps)
            {
                if (startupStepName != null) startupSteps.Add((startupStepName, now - startupStepStartedMs));
                startupStepName = name;
                startupStepStartedMs = now;
            }
            if (name != null) startupState = name;
        }

        private List<(string Step, long Ms)> StartupStepsSnapshot()
        {
            lock (startupSteps) return new List<(string, long)>(startupSteps);
        }

        private async Task InitialiseAsync()
        {
            StartupStep("loading settings");
            engineSettings = await LoadEngineSettingsAsync();
            string apiKey = await GetStringOmniSetting("CSFloatAPIKey", null!, sensitive: true, askKlivesForFulfillment: true);
            if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("CSFloatAPIKey setting is empty.");
            csFloatWrapper = new CSFloatWrapper(this, apiKey);
            alertLedger = new AlertLedger(Path.Combine(LabsDirectory, "alert-cooldowns.json"));
            alertLedger.Load();

            StartupStep("loading exchange rates");
            await RefreshExchangeRatesAsync(throwOnFailure: false);

            StartupStep("loading positions and scan history");
            steamAPIWrapper = new SteamAPIWrapper(this, TimeSpan.FromMilliseconds(engineSettings.SteamRequestSpacingMs));
            scanalytics = new Scanalytics(this);
            await scanalytics.LoadAsync();
            if (scanalytics.UnreadablePurchases.Count > 0)
            {
                var (key, message) = Scanalytics.UnreadablePurchasesAlert(scanalytics.UnreadablePurchases);
                _ = AlertKlivesAsync(key, "CS2 Arbitrage — purchase records can't be read", message, TimeSpan.FromDays(7));
            }
            StartupStep("loading saved models");
            await LoadSnapshotsAsync();
            exitSignals = new ExitSignalsProvider(csFloatWrapper, steamAPIWrapper.Market);
            var engine = new SnipeEngine(this);
            engine.ResumePendingPurchases(pendingPurchases.Load((path, ex) => _ = AlertKlivesAsync("pending-purchase:" + Path.GetFileName(path),
                "CS2 Arbitrage — a purchase record can't be read",
                $"{path} holds a purchase that was not settled when the bot stopped, but it can't be read ({ex.Message}). Check the CSFloat trades for it by hand.",
                TimeSpan.FromDays(7))), cancellationToken.Token);
            Engine = engine;
            Exits = new ExitManager(this);
            saleSender = new SaleSender(new SteamTradeDesk(SteamAPIProfileWrapper.CommunityHttp, SteamTradeSessionAsync), csFloatWrapper,
                identityVault!,
                async () => (await SteamTradeSessionAsync())?.SteamId64,
                p => scanalytics.UpdatePurchasedListing(p),
                async message => await ServiceLog(message, false));
            StartupStep("reading the CSFloat balance");
            try { await RefreshBalanceAsync(true, cancellationToken.Token); }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't read the CSFloat balance at startup.", false); }
            StartupStep("starting loops");
            QueueAnalyticsRefresh();
            // The first /balanceHistory after a start used to read all the daily files itself (up to 92 s), with everyone
            // else waiting behind it.
            _ = Task.Run(async () =>
            {
                try { await scanalytics.GetAllLogsOfCSFloatAndSteamBalance(); }
                catch (Exception ex) { await ServiceLogError(ex, "Couldn't read the balance history ahead of the first request.", false); }
            });
        }

        private async Task LoadSnapshotsAsync()
        {
            try
            {
                if (File.Exists(ConversionModelPath))
                    CurrentConversionModel = JsonConvert.DeserializeObject<ConversionModelSnapshot>(await File.ReadAllTextAsync(ConversionModelPath));
            }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't read the saved conversion model.", false); }
            try
            {
                if (File.Exists(LiquidityPlanSnapshotPath))
                {
                    var saved = JsonConvert.DeserializeObject<JsonSnapshot>(await File.ReadAllTextAsync(LiquidityPlanSnapshotPath));
                    if (!string.IsNullOrWhiteSpace(saved?.Json))
                    {
                        liquidityPlanSnapshot = saved;
                        try { CurrentLiquidityPlan = JsonConvert.DeserializeObject<LiquidityPlan>(saved.Json); } catch { }
                    }
                }
            }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't read the saved liquidity plan.", false); }
            try
            {
                if (File.Exists(BookCachePath))
                {
                    var books = JsonConvert.DeserializeObject<List<SteamOrderBook>>(await File.ReadAllTextAsync(BookCachePath));
                    if (books != null) steamAPIWrapper.Market.Seed(books);
                }
            }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't read the saved Steam order-book cache.", false); }
            try
            {
                if (File.Exists(MarketModelPath))
                    marketModel = JsonConvert.DeserializeObject<MarketDriftModel>(await File.ReadAllTextAsync(MarketModelPath)) ?? new MarketDriftModel();
            }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't read the saved market drift model; starting from the backtested defaults.", false); }
            try
            {
                if (File.Exists(TradeTimelinePath))
                    tradeTimeline = JsonConvert.DeserializeObject<TradeTimeline>(await File.ReadAllTextAsync(TradeTimelinePath)) ?? new TradeTimeline();
            }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't read the saved trade timeline; using the measured defaults.", false); }
        }

        // OmniSettings names of the seller failure-rate veto (the console's settings drawer keys its labels on them).
        public const string SellerFailureGateSettingName = "CS2ArbitrageRejectHighFailureSellers";
        public const string SellerFailureLimitSettingName = "CS2ArbitrageMaxSellerFailurePercent";
        public const string SellerFailureSampleSettingName = "CS2ArbitrageSellerFailureMinimumTrades";

        private async Task<EngineSettings> LoadEngineSettingsAsync()
        {
            var s = new EngineSettings();
            s.ScanningEnabled = await GetBoolOmniSetting("PerformCS2Scans", true);
            s.PurchasingEnabled = await GetBoolOmniSetting("PurchaseCSFloatArbitrageOpportunities", true);
            s.Evaluation.MinimumSteamRoiPercent = await GetIntOmniSetting("CS2ArbitrageMinimumSteamROIPercent", 10);
            s.Evaluation.MinimumRelistRoiPercent = await GetIntOmniSetting("CS2ArbitrageMinimumRelistROIPercent", 10);
            s.Evaluation.AllowSteamExit = await GetBoolOmniSetting("CS2ArbitrageAllowSteamExit", true);
            s.Evaluation.AllowRelistExit = await GetBoolOmniSetting("CS2ArbitrageAllowCSFloatRelistExit", true);
            s.Evaluation.MinimumProfitPence = await GetIntOmniSetting("CS2ArbitrageMinimumProfitPence", 40);
            // Below ~$1.80 no realistic deal clears the minimum profit, and the live feed carries ~190 new listings
            // a minute — more than one 50-listing page per poll. Skipping the noise keeps coverage complete.
            s.Evaluation.MinimumPriceCents = Math.Max(3, await GetIntOmniSetting("CS2ArbitrageMinimumListingPriceCents", 200));
            int maxDollars = await GetIntOmniSetting("CS2ArbitrageMaximumListingPriceDollars", 0);
            s.Evaluation.MaximumPriceCents = maxDollars > 0 ? maxDollars * 100 : int.MaxValue;
            s.Evaluation.SteamPriceHaircutPercent = Math.Clamp(await GetIntOmniSetting("CS2ArbitrageSteamPriceHaircutPercent", 3), 0, 50);
            s.Evaluation.MinimumSteamBuyOrders = Math.Max(0, await GetIntOmniSetting("CS2ArbitrageMinimumSteamBuyOrders", 15));
            // The seller failure-rate veto. Off, the exit model still prices the chance the trade falls through.
            s.Evaluation.RejectHighFailureSellers = await GetBoolOmniSetting(SellerFailureGateSettingName, true);
            s.Evaluation.MaximumSellerFailureRate = Math.Clamp(await GetIntOmniSetting(SellerFailureLimitSettingName, 5), 0, 100) / 100.0;
            s.Evaluation.MinimumSellerTradesForFailureRate = Math.Max(1, await GetIntOmniSetting(SellerFailureSampleSettingName, 20));
            s.MaxSpendPerItemFraction = Math.Clamp(await GetIntOmniSetting("CS2ArbitrageMaxSpendPerItemPercent", 40), 1, 100) / 100.0;
            s.MaxUnitsPerItem = Math.Max(1, await GetIntOmniSetting("CS2ArbitrageMaxUnitsPerItem", 3));
            s.DailySpendLimitPence = Math.Max(0, await GetIntOmniSetting("CS2ArbitrageDailySpendLimitPounds", 0)) * 100;
            s.DefaultConversionCoefficient = Math.Clamp(await GetIntOmniSetting("CS2ArbitrageDefaultConversionPercent", 68), 40, 100) / 100.0;
            s.FeedMinInterval = TimeSpan.FromSeconds(Math.Max(5, await GetIntOmniSetting("CS2ArbitrageFeedMinIntervalSeconds", 15)));
            s.SteamRequestSpacingMs = Math.Max(250, await GetIntOmniSetting("CS2ArbitrageSteamRequestSpacingMs", 1000));
            s.AlertOnUnboughtOpportunities = await GetBoolOmniSetting("CS2ArbitrageAlertOnUnboughtOpportunities", true);
            // The relist exit pays this account's actual CSFloat seller fee (2% today, read from /me).
            if (csfloatAccountInformation?.Fee is double fee and > 0 and < 0.5)
            {
                s.Evaluation.CSFloatSellerFee = fee;
                s.Exit.SellerFee = fee;
            }
            // Exit model economics (see Docs/cs2-arbitrage-bot.md, "Exit model").
            s.Exit.CapitalCostPerDay = Math.Clamp(await GetIntOmniSetting("CS2ArbitrageCapitalCostBasisPointsPerDay", 20), 0, 500) / 10_000.0;
            s.Exit.RiskAversion = Math.Clamp(await GetIntOmniSetting("CS2ArbitrageRiskAversionTenths", 20), 0, 200) / 10.0;
            s.Exit.RelistHorizonDays = Math.Clamp(await GetIntOmniSetting("CS2ArbitrageRelistHorizonDays", 21), 3, 120);
            s.Exit.MinimumSteamBuyOrders = s.Evaluation.MinimumSteamBuyOrders;
            s.AutoManageRelists = await GetBoolOmniSetting("CS2ArbitrageAutoManageRelists", true);
            s.AutoSendSales = await GetBoolOmniSetting(AutoSendSalesSettingName, true);
            s.SteamConfirmHours = Math.Clamp(await GetIntOmniSetting("CS2ArbitrageSteamConfirmHours", 12), 0, 168);
            s.SteamWalletCapUsd = Math.Max(0, await GetIntOmniSetting("CS2ArbitrageSteamWalletCapDollars", 2000));
            return s;
        }

        private async Task RefreshExchangeRatesAsync(bool throwOnFailure)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var rates = await CSFloatWrapper.GetExchangeRatesAsync(csFloatWrapper.Client, cancellationToken.Token);
                    UsdExchangeRates = rates;
                    ExchangeRate = rates["gbp"];
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (attempt >= 3)
                    {
                        await ServiceLogError(ex, "Couldn't fetch exchange rates from CSFloat; valuation waits until they load.", false);
                        if (throwOnFailure) throw;
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
                }
            }
        }

        private void TimeManager_TaskDue(object? sender, TimeManager.ScheduledTask e)
        {
            if (e?.taskName == null) return;
            // Only where automation runs: off the server this would trigger a Steam login (and its Discord prompts).
            if (e.taskName == "RecordCSFloatAndSteamBalance" && automationEnabled) _ = RecordDailyBalancesAsync();
            // Legacy chains ("SnipeCS2Deals", "CompareLiquidItemOptions", "SellCS2ArbitrageListingOnSteam…") are
            // superseded by the engine's own loops and the persisted sale schedule; let them lapse.
        }

        private async Task RecordDailyBalancesAsync()
        {
            try
            {
                if (initialised.Task.IsCompletedSuccessfully) await scanalytics.RecordAccountInfoAsync();
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error recording daily CS2 balances.");
            }
            await ServiceCreateScheduledTask(DateTime.Today.AddDays(1).AddHours(12), "RecordCSFloatAndSteamBalance", "CS2ArbitrageLabs", "Record daily balances of CSFloat account and Steam account.", false);
        }

        // ───────────────────────────── ISnipeHost ─────────────────────────────

        CSFloatWrapper ISnipeHost.CSFloat => csFloatWrapper;
        SteamMarketClient ISnipeHost.SteamMarket => steamAPIWrapper.Market;
        SteamReferencePrices ISnipeHost.ReferencePrices => referencePrices;
        Scanalytics ISnipeHost.Analytics => scanalytics;
        EngineSettings ISnipeHost.Settings => engineSettings;
        double ISnipeHost.GbpPerUsd => ExchangeRate ?? 0;
        double ISnipeHost.ConversionCoefficient => CurrentConversionCoefficient;
        int? ISnipeHost.BalanceCents => csfloatAccountInformation?.BalanceInCents;
        ExitSignalsProvider ISnipeHost.ExitSignals => exitSignals;
        MarketDriftModel ISnipeHost.MarketModel => marketModel;
        ExitCalibrationSnapshot ISnipeHost.ExitCalibration => CurrentExitCalibration;
        string? ISnipeHost.OwnSteamId => OwnSteamId;

        /// <summary>What the bot's own exits say about the exit model (recomputed at most every 10 minutes).</summary>
        public ExitCalibrationSnapshot CurrentExitCalibration
        {
            get
            {
                var cached = exitCalibration;
                if (DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(10)) return cached.Value;
                var fresh = scanalytics == null ? ExitCalibrationSnapshot.Neutral : ExitCalibration.Compute(scanalytics.PurchasesSnapshot(), DateTime.UtcNow);
                exitCalibration = (DateTime.UtcNow, fresh);
                return fresh;
            }
        }

        public string? OwnSteamId => string.IsNullOrEmpty(csfloatAccountInformation?.SteamID) ? null : csfloatAccountInformation.SteamID;

        private object CurrentExitEnvironmentSummary()
        {
            var env = CurrentExitEnvironment;
            return new
            {
                timeline = env.Timeline.Describe(),
                converterHoldGrowth = Math.Round(env.ConverterHoldGrowth, 4),
                converterHoldSigma = Math.Round(env.ConverterHoldSigma, 4),
                steamWalletHeadroomGbp = env.SteamWalletHeadroomPence is double h ? Math.Round(h / 100, 2) : (double?)null,
                csfloatSellingPaused = env.CSFloatSellingPaused,
            };
        }

        ExitEnvironment ISnipeHost.ExitEnvironment => CurrentExitEnvironment;
        ExitEnvironment IExitHost.ExitEnvironment => CurrentExitEnvironment;

        /// <summary>
        /// The locks, holds and limits every exit decision runs against: the measured trade timeline (with the human
        /// confirmation step from settings), the converters' price risk over Steam's 7-day hold, the room left in the
        /// Steam wallet (after Steam sales still pending), Steam's listing limit, and whether CSFloat selling is paused.
        /// </summary>
        public ExitEnvironment CurrentExitEnvironment
        {
            get
            {
                var settings = engineSettings;
                var timeline = tradeTimeline.Clone();
                timeline.SteamConfirmDays = settings.SteamConfirmHours / 24.0;
                var (growth, sigma) = ConversionModel.HoldRisk(CurrentConversionModel, marketModel, timeline.ConverterHoldDays);
                double fx = ExchangeRate ?? 0;
                double? headroom = null;
                if (steamBalance is { } wallet && fx > 0 && settings.SteamWalletCapUsd > 0)
                {
                    double pendingProceeds = scanalytics == null ? 0 : PendingSteamProceedsPence(scanalytics.PurchasesSnapshot(), DateTime.UtcNow);
                    headroom = settings.SteamWalletCapUsd * 100 * fx - wallet.TotalBalanceInPounds * 100 - pendingProceeds;
                }
                return new ExitEnvironment
                {
                    Timeline = timeline,
                    ConverterHoldGrowth = growth,
                    ConverterHoldSigma = sigma,
                    SteamWalletHeadroomPence = headroom,
                    SteamMaxListingPence = fx > 0 && settings.SteamMaxListingUsd > 0 ? settings.SteamMaxListingUsd * 100 * fx : null,
                    CSFloatSellingPaused = csfloatAccountInformation?.Away ?? false,
                    SteamUnavailableReason = steamAPIWrapper?.profileWrapper?.SessionProblem,
                };
            }
        }

        /// <summary>
        /// How long a Steam listing's proceeds count as still to come. A listing goes into the highest buy order and is
        /// recorded only once Klives has confirmed it, so it sells within moments (a day or two if the buy order moved)
        /// and the money is then in the wallet balance. Nothing moves a position on from WaitingForMarketSaleOnSteam, so
        /// counting every such listing took the bot's lifetime Steam sales off the headroom a second time, until the
        /// wallet looked full for good and the Steam exit stopped.
        /// </summary>
        internal static readonly TimeSpan SteamSalePendingFor = TimeSpan.FromDays(2);

        /// <summary>Seller proceeds (pence) of the Steam listings made within <see cref="SteamSalePendingFor"/>.</summary>
        internal static double PendingSteamProceedsPence(IEnumerable<PurchasedListing> positions, DateTime nowUtc) =>
            positions
                .Where(p => p.CurrentStrategicStage == StrategicStages.WaitingForMarketSaleOnSteam && p.ActualSalePriceOnSteam > 0
                            && p.ActualTimeResoldOnSteam != default && nowUtc - p.ActualTimeResoldOnSteam.ToUniversalTime() < SteamSalePendingFor)
                .Sum(p => (double)ArbitrageMath.SteamSellerReceives((int)Math.Round(p.ActualSalePriceOnSteam * 100)));

        // ───────────────────────────── IExitHost ─────────────────────────────

        ExitSignalsProvider IExitHost.ExitSignals => exitSignals;
        EngineSettings IExitHost.Settings => engineSettings;
        double IExitHost.GbpPerUsd => ExchangeRate ?? 0;
        double IExitHost.ConversionCoefficient => CurrentConversionCoefficient;
        MarketDriftModel IExitHost.MarketModel => marketModel;
        ExitCalibrationSnapshot IExitHost.ExitCalibration => CurrentExitCalibration;
        string? IExitHost.OwnSteamId => OwnSteamId;
        bool IExitHost.SendsSales => engineSettings.AutoSendSales && SendingNow?.State == SaleSendingState.Ready;
        Task<SteamSellResult> IExitHost.SellOnSteamAsync(PurchasedListing position, int pricePence) => SellSkinOnSteam(position, pricePence);
        Task<string?> IExitHost.ListOnCSFloatAsync(PurchasedListing position, int priceCents, CancellationToken ct) => ListOnCSFloatAsync(position, priceCents, ct);
        Task IExitHost.SaveAsync(PurchasedListing position) => scanalytics.UpdatePurchasedListing(position);
        Task IExitHost.NotifyAsync(PurchasedListing position, string title, string message) =>
            SendEmbedAsync(title, message, DiscordColor.Teal, position.comparison?.CSFloatListing.ImageURL);
        Task IExitHost.AlertAsync(string key, string title, string message) => AlertKlivesAsync(key, title, message, TimeSpan.FromHours(12));
        void IExitHost.Log(string message) => _ = ServiceLog(message, false);

        async Task<bool> IExitHost.RepriceOnCSFloatAsync(PurchasedListing position, int priceCents, CancellationToken ct)
        {
            try
            {
                int? confirmed = await csFloatWrapper.UpdateListingPriceAsync(position.CSFloatResaleListingID, priceCents, ct);
                if (confirmed is int c && c != priceCents)
                    await ServiceLogError($"CSFloat re-priced {position.ItemMarketHashName} to {c}c instead of {priceCents}c.", false);
                return true;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                // CSFloat only re-prices a live listing ("you can only modify listed contracts"), so the listing has
                // sold or been taken down. The exit manager now asks CSFloat which (ExitManager.SettleRelistAsync) and
                // settles the position, saying so itself; only a listing CSFloat still shows as live is alerted.
                await ServiceLog($"CSFloat refused to re-price {position.ItemMarketHashName}: {ex.Message}", false);
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ServiceLogError(ex, $"Couldn't re-price the CSFloat listing for {position.ItemMarketHashName}.", false);
                return false;
            }
        }

        async Task IExitHost.DelistFromCSFloatAsync(PurchasedListing position, CancellationToken ct) =>
            await csFloatWrapper.DelistAsync(position.CSFloatResaleListingID, ct);

        Task<RelistFacts> IExitHost.InspectRelistAsync(PurchasedListing position, CancellationToken ct) => InspectRelistAsync(position, ct);
        bool IExitHost.TryStartSale(PurchasedListing position, Func<Task> sale) => TryStartSale(position, sale);

        /// <summary>
        /// The relist's own state on CSFloat (one single-listing request) and, when it is not live, whether the unit is
        /// still in the inventory (read through CSFloat, so no Steam login is needed). Unreadable parts stay null.
        /// </summary>
        private async Task<RelistFacts> InspectRelistAsync(PurchasedListing p, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(p.CSFloatResaleListingID)) return RelistFacts.Unknown;
            string? state = null;
            int? price = null;
            try
            {
                var listing = await csFloatWrapper.GetListingAsync(p.CSFloatResaleListingID, ct);
                if (listing == null) state = "missing";
                else
                {
                    state = string.IsNullOrWhiteSpace(listing.State) ? null : listing.State.Trim().ToLowerInvariant();
                    price = listing.PriceCents > 0 ? listing.PriceCents : null;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ServiceLog($"Couldn't read CSFloat listing {p.CSFloatResaleListingID} ({p.ItemMarketHashName}): {ex.Message}", false);
            }

            bool? inInventory = null;
            if (state is not null and not "listed")
            {
                try
                {
                    var inventory = await csFloatWrapper.GetInventoryAsync(ct);
                    // An empty answer is likelier a hiccup than an emptied inventory: never settle on it.
                    if (inventory.Count > 0) inInventory = PositionsWithoutAUnit(new[] { p }, inventory).Count == 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await ServiceLog($"Couldn't read the inventory while checking the relist of {p.ItemMarketHashName}: {ex.Message}", false);
                }
            }
            var facts = new RelistFacts(state, price, inInventory);
            await ServiceLog($"Relist check for {p.ItemMarketHashName} ({p.CSFloatResaleListingID}): listing {state ?? "unreadable"}, unit {(inInventory == null ? "unknown" : inInventory.Value ? "still in the inventory" : "gone")}.", false);
            return facts;
        }

        public async Task RefreshBalanceAsync(bool force, CancellationToken ct)
        {
            if (!force && DateTime.UtcNow - balanceFetchedUtc < TimeSpan.FromSeconds(60)) return;
            await balanceLock.WaitAsync(ct);
            try
            {
                if (!force && DateTime.UtcNow - balanceFetchedUtc < TimeSpan.FromSeconds(60)) return;
                csfloatAccountInformation = await csFloatWrapper.GetAccountInformation();
                balanceFetchedUtc = DateTime.UtcNow;
            }
            finally
            {
                balanceLock.Release();
            }
        }

        void ISnipeHost.DebitBalance(int cents)
        {
            var account = csfloatAccountInformation;
            if (account == null) return;
            account.BalanceInCents = Math.Max(0, account.BalanceInCents - cents);
            account.BalanceInPence = CentsToPence(account.BalanceInCents);
            account.BalanceInPounds = account.BalanceInPence / 100f;
        }

        private int CentsToPence(int cents) => ArbitrageMath.UsdCentsToPenceFloor(cents, ExchangeRate ?? 0);

        /// <summary>Units of this item bought and not yet sold (concentration limit).</summary>
        public int OpenPositionsFor(string marketHashName) =>
            scanalytics.PurchasesSnapshot().Count(p => p.ItemMarketHashName == marketHashName && IsHolding(p));

        /// <summary>Anything not finished (shown on the status route).</summary>
        private static bool IsOpen(PurchasedListing p) =>
            p.CurrentStrategicStage is not (StrategicStages.StrategyCompleted or StrategicStages.TradeCancelled or StrategicStages.LeftInventory);

        /// <summary>The item itself is still ours: bought, in trade, in protection, or relisted on CSFloat.</summary>
        private static bool IsHolding(PurchasedListing p) =>
            p.CurrentStrategicStage <= StrategicStages.JustRetrieved || p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale;

        int ISnipeHost.SpentTodayPence => scanalytics.PurchasesSnapshot()
            .Where(p => p.TimeOfPurchase.ToUniversalTime().Date == DateTime.UtcNow.Date && p.CurrentStrategicStage != StrategicStages.TradeCancelled)
            .Sum(p => p.PurchaseCostPence > 0 ? p.PurchaseCostPence : (int)Math.Round((p.comparison?.CSFloatListing.PriceInPounds ?? 0) * 100));

        double ISnipeHost.TargetConversionVolumePence
        {
            get
            {
                double wallet = (steamBalance?.TotalBalanceInPounds ?? 0) * 100;
                double pendingSteam = scanalytics.PurchasesSnapshot()
                    .Where(p => IsHolding(p) && p.PlannedExit == nameof(ExitRoute.SteamMarket))
                    .Sum(p => p.PurchaseCostPence * 1.25);
                return Math.Max(2500, wallet + pendingSteam);
            }
        }

        PendingPurchaseStore ISnipeHost.PendingPurchases => pendingPurchases;

        async Task ISnipeHost.OnPurchasedAsync(CSFloatListing listing, OpportunityEvaluation evaluation, SteamOrderBook? book)
        {
            double fx = ExchangeRate ?? 0;
            var chosen = evaluation.BestRoute == ExitRoute.CSFloatRelist ? evaluation.Relist : evaluation.Steam;
            // The exit model's valuation (risk-adjusted, after time and fees) when it ran; the screen's otherwise.
            var plan = evaluation.ExitPlan;
            int expectedCash = plan?.Best != null ? (int)Math.Floor(plan.Best.CertaintyEquivalentPence) : chosen.NetCashPence;
            int expectedProfit = plan?.Best != null ? plan.ProfitPence : chosen.ProfitPence;
            double expectedRoi = plan?.Best != null ? plan.Roi : chosen.Roi;
            int anchor = SnipeEngine.PurchaseAnchorCents(listing);
            var purchase = new PurchasedListing
            {
                comparison = ScannedComparison.FromEvaluation(listing, book, evaluation, fx),
                CSFloatListingID = listing.Id,
                TimeOfPurchase = DateTime.Now,
                ItemMarketHashName = listing.MarketHashName,
                ItemFloatValue = (float)(listing.FloatValue ?? 0),
                CurrentStrategicStage = StrategicStages.WaitingForCSFloatSellerToAcceptSale,
                PlannedExit = evaluation.BestRoute.ToString(),
                PurchasePriceCents = listing.PriceCents,
                PurchaseCostPence = evaluation.CostPence,
                ExpectedNetCashPence = expectedCash,
                ExpectedAbsoluteProfitInPence = expectedProfit,
                ExpectedAbsoluteProfitInPounds = expectedProfit / 100f,
                ExpectedProfitPercentage = (float)(expectedRoi * 100),
                ConversionCoefficientAtPurchase = evaluation.ConversionCoefficient,
                PurchaseSource = evaluation.Source,
                AnchorCentsAtPurchase = anchor,
                AnchorFloatFactor = listing.BasePriceCents is > 0 && anchor > 0 ? anchor / (double)listing.BasePriceCents.Value : 1,
                PurchasePlan = plan == null ? null : ExitDecision.From(plan, "purchase", "buy", book?.PriceAtBuyDepth(3) ?? 0, anchor),
            };
            await scanalytics.UpdatePurchasedListing(purchase);
            await ServiceLog($"Bought {listing.MarketHashName} ({listing.Id}) for ${listing.PriceCents / 100.0:F2}: {evaluation.Reason}");
            await SendEmbedAsync("CS2 Snipe Purchased ✓", DescribeOpportunity(listing, evaluation) + "\n\nThe seller now has to accept and send the trade.", DiscordColor.Green, listing.ImageUrl);
        }

        async Task ISnipeHost.OnOpportunityNotBoughtAsync(CSFloatListing listing, OpportunityEvaluation evaluation, string why)
        {
            // A listing that stays up is re-screened every sweep with the same verdict. Logged every time, one
            // listing filled 386 of the 4000-line log buffer in a day and pushed everything else out of it.
            if (TryTakeCooldown("unbought-log:" + listing.Id, TimeSpan.FromHours(6)))
                await ServiceLog($"Opportunity not bought — {listing.MarketHashName} ({listing.Id}): {why}");
            if (!engineSettings.AlertOnUnboughtOpportunities) return;
            // At most one alert per item per hour and ten per hour overall.
            if (!TryTakeCooldown("unbought:" + listing.MarketHashName, TimeSpan.FromHours(1))) return;
            DateTime now = DateTime.UtcNow;
            while (unboughtAlertTimes.TryPeek(out var t) && now - t > TimeSpan.FromHours(1)) unboughtAlertTimes.TryDequeue(out _);
            if (unboughtAlertTimes.Count >= 10) return;
            unboughtAlertTimes.Enqueue(now);
            await SendEmbedAsync("CS2 Opportunity Not Bought", DescribeOpportunity(listing, evaluation) + $"\n\n**Not bought:** {why}", DiscordColor.Orange, listing.ImageUrl);
        }

        async Task ISnipeHost.OnConversionModelComputedAsync(ConversionModelSnapshot snapshot, LiquidityPlan plan)
        {
            CurrentConversionModel = snapshot;
            CurrentLiquidityPlan = plan;
            var planSnapshot = new JsonSnapshot { GeneratedAtUtc = DateTime.UtcNow, Json = JsonConvert.SerializeObject(plan) };
            Volatile.Write(ref liquidityPlanSnapshot, planSnapshot);
            Directory.CreateDirectory(LabsDirectory);
            await GetDataHandler().WriteToFile(ConversionModelPath, JsonConvert.SerializeObject(snapshot, Formatting.Indented));
            await GetDataHandler().WriteToFile(LiquidityPlanSnapshotPath, JsonConvert.SerializeObject(planSnapshot));
            await ServiceLog($"Conversion model: k = {snapshot.Coefficient:F3} ({snapshot.Basis}).", false);
            QueueAnalyticsRefresh();
        }

        void ISnipeHost.Log(string message) => _ = ServiceLog(message, false);
        void ISnipeHost.LogError(Exception? ex, string message)
        {
            if (ex != null) _ = ServiceLogError(ex, message, false);
            else _ = ServiceLogError(message, false);
        }

        /// <summary>Throttled sink for Steam client errors (the client reports every failed fetch).</summary>
        public void NoteSteamIssue(string message)
        {
            if (DateTime.UtcNow - lastSteamIssueLogUtc < TimeSpan.FromMinutes(1)) return;
            lastSteamIssueLogUtc = DateTime.UtcNow;
            _ = ServiceLogError("Steam market data: " + message, false);
        }

        private string DescribeOpportunity(CSFloatListing listing, OpportunityEvaluation e)
        {
            string Exit(ExitEstimate x, string label) => x.Available
                ? $"{label}: **{x.Roi:P1}** (profit £{x.ProfitPence / 100.0:F2}, cash back £{x.NetCashPence / 100.0:F2})"
                : $"{label}: n/a ({x.UnavailableReason})";
            return $"**{listing.MarketHashName}**" + (listing.FloatValue is double f ? $" (float {f:F5})" : "") + "\n" +
                   $"CSFloat price: **${listing.PriceCents / 100.0:F2}** (£{e.CostPence / 100.0:F2}); CSFloat value ${(listing.BasePriceCents ?? 0) / 100.0:F2}\n" +
                   $"Steam: buy order £{e.SteamHighestBuyOrderPence / 100.0:F2}, ask £{e.SteamLowestSellOrderPence / 100.0:F2}, {e.SteamBuyOrderCount} orders\n" +
                   Exit(e.Steam, $"Sell on Steam (k={e.ConversionCoefficient:F2})") + "\n" +
                   Exit(e.Relist, "Relist on CSFloat") + "\n" +
                   (e.ExitModelChecked
                       ? $"**Exit model** (live evidence; worth {e.BestRoi:P1} after time, risk and fees): {e.ExitModelSummary}" +
                         (e.CSFloatSalesPerDay > 0 ? $"\nCSFloat demand: {e.CSFloatSalesPerDay:0.##} sales/day" : "") +
                         (e.MissingSignals is { Count: > 0 } missing ? $"\nMissing evidence: {string.Join("; ", missing)}" : "") + "\n"
                       : "") +
                   $"Found via {e.Source}, listed {FormatAgo(DateTime.UtcNow - listing.CreatedAtUtc)}\n" +
                   $"{listing.ListingUrl}\nhttps://steamcommunity.com/market/listings/730/{Uri.EscapeDataString(listing.MarketHashName)}";
        }

        /// <summary>"45 seconds ago", "12 minutes ago", "3 hours ago", "9 days ago" — largest whole unit, rounded down.</summary>
        internal static string FormatAgo(TimeSpan age)
        {
            static string Unit(double n, string unit) => $"{(long)n} {unit}{((long)n == 1 ? "" : "s")} ago";
            if (age < TimeSpan.FromSeconds(1)) return "just now";
            if (age.TotalMinutes < 1) return Unit(age.TotalSeconds, "second");
            if (age.TotalHours < 1) return Unit(age.TotalMinutes, "minute");
            if (age.TotalDays < 1) return Unit(age.TotalHours, "hour");
            return Unit(age.TotalDays, "day");
        }

        // ───────────────────────────── Trades ─────────────────────────────

        /// <summary>
        /// Follows every open purchase (and relisted item) through CSFloat's trade states. Polls every 90s
        /// while anything is in flight and every 15 minutes otherwise — the trades endpoint allows 100 per window.
        /// </summary>
        private async Task TradeMonitorLoopAsync(CancellationToken ct)
        {
            DateTime nextPoll = DateTime.MinValue, monitoringSinceUtc = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var purchases = scanalytics.PurchasesSnapshot();
                    await RefreshSaleSendingAsync(purchases, ct);
                    bool active = purchases.Any(p => p.CurrentStrategicStage < StrategicStages.JustRetrieved || FollowsSellerSide(p))
                                  || Engine?.HasUnansweredPurchases == true;
                    if (tradePollInFlight is { IsCompleted: false })
                    {
                        // Never start a second poll behind one that has not returned: it would hang the same way.
                        TimeSpan stuck = DateTime.UtcNow - tradePollStartedUtc;
                        lastTradePollError = $"the trade poll started {tradePollStartedUtc:u} has not returned ({FormatAgo(stuck)})";
                        if (stuck > TradePollStuckAlertAfter)
                            await AlertKlivesAsync("trade-poll-stuck", "CS2 Arbitrage — trade tracking is stuck",
                                $"The CSFloat trade monitor's poll has not returned for {FormatAgo(stuck).Replace(" ago", "")}. Sales, deliveries and resales are not being followed until it does (a restart clears it).",
                                TimeSpan.FromHours(12));
                    }
                    else if (DateTime.UtcNow >= nextPoll && (active || lastTradePollUtc == null || DateTime.UtcNow - lastTradePollUtc > TimeSpan.FromMinutes(15)))
                    {
                        nextPoll = DateTime.UtcNow + (active ? TimeSpan.FromSeconds(90) : TimeSpan.FromMinutes(15));
                        tradePollStartedUtc = DateTime.UtcNow;
                        tradePollInFlight = PollTradesOnceAsync(purchases, ct);
                        bool returned = true;
                        try { await tradePollInFlight.WaitAsync(TradePollTimeout, ct); }
                        catch (TimeoutException)
                        {
                            returned = false;
                            lastTradePollError = $"the trade poll did not return within {TradePollTimeout.TotalMinutes:0} minutes";
                            await ServiceLogError(new TimeoutException(lastTradePollError), "CS2 trade monitor poll is hanging.", false);
                        }
                        if (returned)
                        {
                            lastTradePollUtc = DateTime.UtcNow;
                            lastTradePollError = null;
                        }
                    }
                }
                catch (CSFloatRateLimitedException ex)
                {
                    nextPoll = ex.RetryAtUtc;
                    lastTradePollError = ex.Message;
                }
                catch (CSFloatAuthException ex)
                {
                    nextPoll = DateTime.UtcNow.AddMinutes(30);
                    lastTradePollError = ex.Message;
                    await AlertKlivesAsync("csfloat-auth", "CS2 Arbitrage — CSFloat API key rejected", ex.Message, TimeSpan.FromHours(6));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastTradePollError = ex.Message;
                    await ServiceLogError(ex, "CS2 trade monitor poll failed.", false);
                }
                await TellOfUnseenSalesAsync(monitoringSinceUtc);
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
                catch (OperationCanceledException) { return; }
            }
        }

        private sealed record HeldSession(SteamWebSession Session, DateTime ReadUtc);
        private volatile HeldSession? heldSession;

        /// <summary>
        /// The Steam session for trades. One delivery asks for it at every step, and while a login prompt is open each
        /// answer takes half a minute, so one is used for a minute.
        /// </summary>
        private async Task<SteamWebSession?> SteamTradeSessionAsync()
        {
            if (heldSession is { } held && DateTime.UtcNow - held.ReadUtc < TimeSpan.FromMinutes(1)) return held.Session;
            try
            {
                var session = await steamAPIWrapper.profileWrapper.TradeSessionAsync();
                heldSession = session == null ? null : new HeldSession(session, DateTime.UtcNow);
                return session;
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Couldn't get the Steam session for a trade.", false);
                return null;
            }
        }

        /// <summary>Whether the bot can send a sale at this moment: the last check of the confirmation, unless the Steam login has gone since.</summary>
        private SaleSendingStatus? SendingNow
        {
            get
            {
                if (saleSender?.Status is not { } status) return null;
                if (status.State is SaleSendingState.Off or SaleSendingState.NeedsSecret || steamAPIWrapper?.profileWrapper is not { SessionProblem: { } login } profile) return status;
                return status with { State = SaleSendingState.Problem, Problem = $"the Steam login isn't working ({login})", SinceUtc = profile.SessionProblemSinceUtc };
            }
        }

        /// <summary>A relist that is up or sold, or one whose cancelled sale may have left a trade offer open.</summary>
        private static bool FollowsSellerSide(PurchasedListing p) =>
            p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale || (p.CurrentStrategicStage == StrategicStages.JustRetrieved && SaleSender.HasOpenDelivery(p));

        /// <summary>
        /// Finds out ahead of any sale whether the bot can confirm a trade, and says so once a day while it has not been
        /// able to for half an hour and something is up for sale.
        /// </summary>
        private async Task RefreshSaleSendingAsync(List<PurchasedListing> purchases, CancellationToken ct)
        {
            if (saleSender is not { } sender || DateTime.UtcNow < nextSaleSendingCheckUtc) return;
            nextSaleSendingCheckUtc = DateTime.UtcNow.AddMinutes(1);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(1));
                await sender.RefreshStatusAsync(engineSettings.AutoSendSales, limit.Token);
                if (SendingNow is { State: SaleSendingState.Problem, SinceUtc: DateTime since } status && DateTime.UtcNow - since > TimeSpan.FromMinutes(30)
                    && purchases.Any(p => p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale))
                    await AlertKlivesAsync("sale-sending", "CS2 Arbitrage — the bot can't send sold items right now",
                        $"The reason: {status.Problem}. " + (steamAPIWrapper.profileWrapper.SessionNeedsApproval ? "You can approve a new Steam login from the CS2 page. " : "")
                        + "If something sells before this works again, you'll get a message to send it yourself.", TimeSpan.FromHours(24));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await ServiceLogError(ex, "Couldn't check whether the bot can confirm Steam trades.", false);
            }
        }

        /// <summary>Most of a poll's time (<see cref="TradePollTimeout"/>); what is left over is picked up by the next one.</summary>
        internal static readonly TimeSpan DeliveryTimeLimit = TimeSpan.FromSeconds(100);

        private readonly ConcurrentDictionary<string, DateTime> deliveryTurns = new(StringComparer.Ordinal);

        /// <summary>Sends what sold, and takes back the offers of sales that fell through (see <see cref="SaleSender"/>).</summary>
        private async Task DeliverSalesAsync(List<PurchasedListing> purchases, JArray trades, Dictionary<string, JObject> newestByContract, CancellationToken ct)
        {
            if (saleSender is not { } sender) return;
            bool maySend = engineSettings.AutoSendSales && sender.Status.State is not (SaleSendingState.Off or SaleSendingState.NeedsSecret);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(DeliveryTimeLimit);
            // Whoever waited longest goes first, so one slow delivery can't keep the others from their turn.
            foreach (var p in purchases.Where(p => p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale || p.DeliveryTradeId.Length > 0)
                         .OrderBy(p => deliveryTurns.GetValueOrDefault(p.CSFloatListingID)).ToList())
            {
                if (limit.IsCancellationRequested) return; // the next trade check starts with the rest
                deliveryTurns[p.CSFloatListingID] = DateTime.UtcNow;
                newestByContract.TryGetValue(p.CSFloatResaleListingID ?? "", out var newest);
                var tradeOfDelivery = p.DeliveryTradeId.Length == 0 ? null : trades.OfType<JObject>().FirstOrDefault(t => t["id"]?.ToString() == p.DeliveryTradeId);
                if (newest != null) saleSeen[p.CSFloatListingID] = (DateTime.UtcNow, TradeProgress.ReadUtc((newest["steam_offer"] as JObject)?["sent_at"]) != null);
                // Left from a turn the server stopped in: this one may start by clearing the record of that trade.
                await TellOfConfirmedTradeAsync(p, new(null, false));
                SaleSender.DeliveryTurn turn;
                try
                {
                    turn = await sender.TakeTurnAsync(p, tradeOfDelivery, newest, maySend, limit.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await ServiceLog($"Delivering {p.ItemMarketHashName} took too long; the next trade check carries on.", false);
                    turn = SaleSender.Interrupted(p, tradeOfDelivery, newest, "Steam or CSFloat took too long to answer");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await ServiceLogError(ex, $"Couldn't deliver the sale of {p.ItemMarketHashName}.", false);
                    turn = SaleSender.Interrupted(p, tradeOfDelivery, newest, "the bot ran into an error (it is in its log)");
                }
                foreach (var alert in DeliveryAlerts(p, turn, DateTime.UtcNow)) await TellOnceAsync(alert, p);
                await TellOfConfirmedTradeAsync(p, turn);
            }
        }

        /// <summary>When CSFloat last showed the newest sale of a position's listing, and whether its trade offer had been sent by then.</summary>
        private readonly ConcurrentDictionary<string, (DateTime Utc, bool OfferSent)> saleSeen = new(StringComparer.Ordinal);

        /// <summary>
        /// A sale is only delivered while CSFloat's trades can be read. When they can't, Klives still has to hear of one that
        /// waits, so this runs at every tick, whatever became of the trade check.
        /// </summary>
        private async Task TellOfUnseenSalesAsync(DateTime monitoringSinceUtc)
        {
            try
            {
                foreach (var p in scanalytics.PurchasesSnapshot())
                {
                    var (seenUtc, offerSent) = saleSeen.GetValueOrDefault(p.CSFloatListingID, (monitoringSinceUtc, false));
                    if (UnseenSaleAlert(p, seenUtc, offerSent, DateTime.UtcNow) is { } alert) await TellOnceAsync(alert, p);
                }
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Couldn't check for sales that are out of sight.", false);
            }
        }

        /// <summary>The seller's trades are read every five minutes, so a sale that hasn't been seen for longer than this is out of sight.</summary>
        internal static readonly TimeSpan UnseenAfter = TimeSpan.FromMinutes(10);

        /// <summary>The message for a sale that waits to be delivered while CSFloat's trades don't show it (or can't be read), or null. Pure.</summary>
        internal static (string Key, string Title, string Message)? UnseenSaleAlert(PurchasedListing p, DateTime lastSeenUtc, bool offerSent, DateTime nowUtc)
        {
            if (p.CurrentStrategicStage != StrategicStages.WaitingForCSFloatResale || p.LastTradeState is not ("resale:queued" or "resale:pending")
                || string.IsNullOrEmpty(p.ResaleTradeId) || p.ResaleSoldAtUtc == default) return null;
            var left = p.ResaleSoldAtUtc + RelistReconciliation.SendDeadline - nowUtc;
            if (nowUtc - p.ResaleSoldAtUtc < DeliveryAlertAfter || nowUtc - lastSeenUtc < UnseenAfter || left <= TimeSpan.Zero) return null;
            bool onRecord = p.DeliveryTradeId == p.ResaleTradeId;
            DeliveryHelp? help = p.DeliveryProblem.Length > 0 ? p.DeliveryHelp : null;
            bool accept = help == DeliveryHelp.AcceptSale; // the buyer has the offer, but CSFloat will cancel a sale nobody accepted
            if (!accept && (offerSent || (onRecord && p.DeliveryConfirmedUtc != default) || left < SaleSender.LastSendBefore
                            || help is DeliveryHelp.AgreeToCancel or DeliveryHelp.LeaveIt or DeliveryHelp.Nothing)) return null;
            string todo = accept ? "The buyer has the trade offer already: please accept the sale on the Trades page on CSFloat."
                : onRecord && p.DeliveryOfferId.Length > 0 ? "Its trade offer is made: please confirm it in the Steam app." : "Please send it from the Trades page on CSFloat, unless you already have.";
            return ($"deliver:{p.ResaleTradeId}:{(accept ? "accept" : "send")}", "CS2 sale — the bot can't see it on CSFloat right now",
                $"**{p.ItemMarketHashName}** sold for ${p.CSFloatResalePriceCents / 100.0:F2}, but for {(nowUtc - lastSeenUtc).TotalMinutes:0} minutes the bot hasn't been able to read that sale from CSFloat, so it can't deliver it.\n{todo} About {left.TotalMinutes:0} minutes are left before CSFloat cancels the sale. The bot keeps trying, and notices if you do it first.");
        }

        /// <summary>Tells Klives of a trade the bot confirmed, once and for sure (see <see cref="MessageOutbox"/>).</summary>
        private async Task TellOfConfirmedTradeAsync(PurchasedListing p, SaleSender.DeliveryTurn turn)
        {
            bool askedKlives = new[] { "deliver:" + p.DeliveryTradeId + ":send", "deliver:" + p.DeliveryTradeId + ":confirm", "deliver:" + p.DeliveryTradeId + ":accept", "send-trade:" + p.DeliveryTradeId }
                .Any(key => alertLedger.LastSent(key) != null);
            if (SentMessage(p, turn, askedKlives) is not { } sent) return;
            outbox!.Add(sent.Title, sent.Message, p.comparison?.CSFloatListing.ImageURL);
            _ = SendOutboxAsync();
            // Remembered with the sale itself: the alert ledger forgets after a month, and would have it told again.
            p.DeliveryTold = sent.Kind;
            await scanalytics.UpdatePurchasedListing(p);
            alertLedger.TryTake($"deliver:{p.DeliveryTradeId}:{sent.Kind}", TimeSpan.FromDays(31), DateTime.UtcNow, sent.Title); // the page lists what was sent
            await SaveAlertLedgerAsync();
        }

        private MessageOutbox? outbox;

        private async Task SendOutboxAsync()
        {
            try { await outbox!.SendAsync(); }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't send the messages that wait for Discord.", false); }
        }

        private async Task OutboxLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await SendOutboxAsync();
                try { await Task.Delay(TimeSpan.FromMinutes(1), ct); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>
        /// Sends a message about a trade once. One that Discord didn't take is offered again at the next trade check: a
        /// sale has two hours, so a lost message must not count as sent.
        /// </summary>
        private async Task TellOnceAsync((string Key, string Title, string Message) alert, PurchasedListing p)
        {
            if (!alertLedger.TryTake(alert.Key, TimeSpan.FromDays(31), DateTime.UtcNow, alert.Title)) return;
            if (!await SendEmbedAsync(alert.Title, alert.Message, DiscordColor.Orange, p.comparison?.CSFloatListing.ImageURL)) alertLedger.Release(alert.Key);
            await SaveAlertLedgerAsync();
        }

        /// <summary>
        /// Every trade the bot confirms is told to Klives, whatever came of the sale after that: a confirmation they never
        /// heard of would mean that something else has got to the secret. Once for each of its two kinds. Pure.
        /// </summary>
        internal static (string Kind, string Title, string Message)? SentMessage(PurchasedListing p, SaleSender.DeliveryTurn turn, bool askedKlives)
        {
            if (p.DeliveryTradeId.Length == 0) return null;
            bool through = p.DeliveryConfirmedUtc != default, settled = through && turn.OpenSaleId == p.DeliveryTradeId && p.DeliveryProblem.Length == 0;
            if (p.DeliveryTold == (through ? "done" : "asked") || (!p.DeliveryConfirmedByBot && !(askedKlives && settled))) return null;
            string what = $"**{p.ItemMarketHashName}** (sold for ${p.CSFloatResalePriceCents / 100.0:F2}) ";
            if (!through)
                return ("asked", "CS2 sale — the bot confirmed a trade offer", $"The bot asked Steam to confirm the trade offer for {what}and hasn't seen the result yet.\n" + SentOffersLink);
            return ("done", askedKlives ? "CS2 sale — sent after all" : "CS2 sale — sent and confirmed",
                (p.DeliveryConfirmedByBot && !askedKlives ? $"The bot sent {what}to its buyer and confirmed the trade itself." : $"{what}has now been sent and confirmed.")
                + (settled ? " There is nothing left for you to do." : "") + "\n" + SentOffersLink);
        }

        private const string SentOffersLink = "[Your sent trade offers](https://steamcommunity.com/my/tradeoffers/sent/)";

        /// <summary>How long the bot keeps trying a delivery that might still work before Klives hears about it.</summary>
        internal static readonly TimeSpan DeliveryAlertAfter = TimeSpan.FromMinutes(30);

        /// <summary>
        /// The messages for a delivery the bot can't finish. For an open sale: at once when trying again won't help, and
        /// otherwise after <see cref="DeliveryAlertAfter"/>, which leaves most of CSFloat's two hours to do it by hand.
        /// For a sale that fell through whose offer is still out: at once when the buyer can accept it. Each is sent once
        /// per sale and kind of trouble, so an early one doesn't silence a later one. In the last minutes before the
        /// deadline nobody is asked to send or confirm any more. Pure.
        /// </summary>
        internal static IReadOnlyList<(string Key, string Title, string Message)> DeliveryAlerts(PurchasedListing p, SaleSender.DeliveryTurn turn, DateTime nowUtc)
        {
            var alerts = new List<(string, string, string)>();
            if (string.IsNullOrEmpty(p.DeliveryProblem)) return alerts;
            string name = p.ItemMarketHashName;
            if (turn.OfLostSale)
            {
                bool taken = p.DeliveryAcceptedUtc != default, buyerCanTakeIt = p.DeliveryConfirmedUtc != default;
                // Its own key: "it may still be open" can be followed minutes later by "the buyer has it".
                if (taken)
                    alerts.Add(($"withdraw-offer:{p.DeliveryTradeId}:taken", "CS2 sale cancelled — but the buyer has the item",
                        $"**{name}**: {p.DeliveryProblem}.\nIf the buyer reversed the trade, Steam gives the item back by itself. If not, ask CSFloat's support about this sale.\n{SentOffersLink}"));
                else if (turn.NeedsKlives || buyerCanTakeIt || nowUtc - p.DeliveryLastAttemptUtc > DeliveryAlertAfter)
                    alerts.Add(($"withdraw-offer:{p.DeliveryTradeId}", "CS2 sale cancelled — check its trade offer",
                        $"**{name}**: {p.DeliveryProblem}.\n" + (buyerCanTakeIt ? "The buyer can still accept it without paying, so cancel it on Steam if it is still there." : "Cancel it on Steam if it is still there.") + "\n" + SentOffersLink));
            }

            string? openSaleId = turn.OpenSaleId;
            if (string.IsNullOrEmpty(openSaleId) || p.ResaleSoldAtUtc == default || (!turn.NeedsKlives && nowUtc - p.ResaleSoldAtUtc < DeliveryAlertAfter)) return alerts;
            // What is on record about an earlier sale says nothing about how far this one is.
            bool isThisSale = p.DeliveryTradeId == openSaleId;
            bool confirmed = isThisSale && p.DeliveryConfirmedUtc != default, accepted = isThisSale && p.DeliveryAcceptedUtc != default;
            var left = p.ResaleSoldAtUtc + RelistReconciliation.SendDeadline - nowUtc;
            string time = left > TimeSpan.Zero ? $" About {left.TotalMinutes:0} minutes are left before CSFloat cancels the sale." : " CSFloat's two hours are over.";
            string trying = turn.NeedsKlives ? "" : " The bot keeps trying, and notices if you do it first.";
            var help = turn.OfLostSale ? DeliveryHelp.Send : p.DeliveryHelp;
            if (help == DeliveryHelp.Nothing) return alerts;
            if (left < SaleSender.LastSendBefore && (help is DeliveryHelp.Confirm or DeliveryHelp.SendAgain || (help == DeliveryHelp.Send && (turn.OfLostSale ? p.DeliveryAcceptedUtc == default : !confirmed && !accepted))))
                help = DeliveryHelp.LeaveIt;
            var (kind, todo) = turn.OfLostSale && help != DeliveryHelp.LeaveIt
                ? ("send", p.DeliveryAcceptedUtc != default ? "It is a new sale of the same listing, and the last buyer already has the item, so there may be nothing to send." : "It is a new sale of the same listing. Cancel the last buyer's trade offer on Steam first, then send the new one from the Trades page on CSFloat." + time)
                : help switch
                {
                    DeliveryHelp.AcceptSale => ("accept", "Please accept the sale on the Trades page on CSFloat." + time + trying),
                    DeliveryHelp.AgreeToCancel => ("cancel", "Don't send the item. Agree to cancel the sale on the Trades page on CSFloat." + trying),
                    DeliveryHelp.LeaveIt => ("late", "Don't send or confirm it any more: CSFloat could cancel the sale while the item is on its way. After that it is sold again."
                                                     + (isThisSale && p.DeliveryOfferId.Length > 0 ? " Cancel its trade offer on Steam if it is still there.\n" + SentOffersLink : "")),
                    _ when accepted => ("told", "The buyer has the item."),
                    DeliveryHelp.Look => ("look", "Please look at it on the Trades page on CSFloat and decide." + time),
                    DeliveryHelp.SendAgain => ("over:" + p.DeliveryOfferId, "The bot won't send another offer by itself. If the buyer still wants it, send it from the Trades page on CSFloat." + time),
                    DeliveryHelp.Confirm => ("confirm", "Please confirm the trade offer in the Steam app." + time + trying),
                    _ when confirmed => ("told", "The trade offer is with the buyer." + time),
                    _ => ("send", "Please send it from the Trades page on CSFloat." + time + trying),
                };
            alerts.Add(($"deliver:{openSaleId}:{kind}", kind == "cancel" ? "CS2 sale — the buyer wants to cancel" : "CS2 sale — the bot couldn't finish sending it",
                $"**{name}** sold for ${p.CSFloatResalePriceCents / 100.0:F2}, but {p.DeliveryProblem}.\n{todo}"));
            return alerts;
        }

        private async Task PollTradesOnceAsync(List<PurchasedListing> purchases, CancellationToken ct)
        {
            JArray trades = await csFloatWrapper.GetTradesAsync(100, ct);
            // While a relist is open, the seller side too: the newest 100 trades were all purchases on the live account,
            // so a relist's sale could sit outside them and never be followed (salesObserved 0 on 2026-11-13).
            if (purchases.Any(FollowsSellerSide) && DateTime.UtcNow - lastSellerTradesUtc >= TimeSpan.FromMinutes(5))
            {
                lastSellerTradesUtc = DateTime.UtcNow;
                try
                {
                    trades = MergeTrades(trades, await csFloatWrapper.GetTradesAsync(100, ct, role: "seller"));
                    lastSellerTradesError = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not CSFloatAuthException)
                {
                    if (lastSellerTradesError != ex.Message) await ServiceLog($"Couldn't read the seller side of the CSFloat trades: {ex.Message}", false);
                    lastSellerTradesError = ex.Message;
                }
            }
            Engine?.NoteTrades(trades.OfType<JObject>().ToList());
            // The same trades measure the locks and holds every exit decision depends on.
            var measured = tradeTimeline.Clone();
            measured.Measure(trades, DateTime.UtcNow);
            tradeTimeline = measured;
            // Newest first: a contract can have an old cancelled trade and a newer live one.
            var newestByContract = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var trade in trades.OfType<JObject>())
            {
                string? contractId = trade.Value<string>("contract_id");
                if (!string.IsNullOrEmpty(contractId) && !newestByContract.ContainsKey(contractId)) newestByContract[contractId] = trade;
            }

            foreach (var purchase in purchases)
            {
                TradeTransition transition = TradeTransition.None;
                string before = purchase.LastTradeState;
                if (purchase.CurrentStrategicStage < StrategicStages.JustRetrieved && newestByContract.TryGetValue(purchase.CSFloatListingID, out var trade))
                    transition = TradeProgress.ApplyPurchaseTrade(purchase, trade, DateTime.UtcNow);
                else if (purchase.CurrentStrategicStage < StrategicStages.JustRetrieved && purchase.TimeOfPurchase != default
                         && DateTime.UtcNow - purchase.TimeOfPurchase.ToUniversalTime() > TimeSpan.FromDays(14))
                {
                    // CSFloat settles or cancels a purchase within days; one missing from the recent trades
                    // after two weeks is not coming back, and would otherwise keep this loop polling every 90s.
                    purchase.CurrentStrategicStage = StrategicStages.TradeCancelled;
                    purchase.Notes = (string.IsNullOrEmpty(purchase.Notes) ? "" : purchase.Notes + Environment.NewLine)
                                     + $"No CSFloat trade found 14 days after purchase ({DateTime.UtcNow:u}).";
                    transition = TradeTransition.Cancelled;
                }
                else if (purchase.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale && !string.IsNullOrEmpty(purchase.CSFloatResaleListingID)
                         && newestByContract.TryGetValue(purchase.CSFloatResaleListingID, out var resale))
                    transition = TradeProgress.ApplyResaleTrade(purchase, resale, DateTime.UtcNow, ExchangeRate ?? 0, csfloatAccountInformation?.Fee is double fee and > 0 and < 0.5 ? fee : 0.02);
                else
                    continue;

                if (transition == TradeTransition.None && before == purchase.LastTradeState) continue;
                await scanalytics.UpdatePurchasedListing(purchase);
                if (transition != TradeTransition.None) await NotifyTradeTransitionAsync(purchase, transition);
            }
            await DeliverSalesAsync(purchases, trades, newestByContract, ct);
            foreach (var purchase in purchases)
            {
                newestByContract.TryGetValue(purchase.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale ? purchase.CSFloatResaleListingID ?? "" : purchase.CSFloatListingID, out var trade);
                if (WaitingTradeReminder(purchase, trade, DateTime.UtcNow) is { } reminder) await TellOnceAsync(reminder, purchase);
            }
        }

        /// <summary>How long an incoming trade offer may wait before Klives is asked to accept it by hand.</summary>
        internal static readonly TimeSpan AcceptOfferReminderAfter = TimeSpan.FromMinutes(10);
        /// <summary>How long before CSFloat's deadline a sold item that has not been sent is brought up again.</summary>
        internal static readonly TimeSpan SendTradeReminderBefore = TimeSpan.FromMinutes(45);

        /// <summary>
        /// The message for a trade that is waiting for a person, or null: an incoming offer nobody accepted, or a sold
        /// item whose trade offer has not been sent with CSFloat's deadline near. Pure; the caller sends each key once.
        /// </summary>
        internal static (string Key, string Title, string Message)? WaitingTradeReminder(PurchasedListing p, JObject? trade, DateTime nowUtc)
        {
            string name = p.ItemMarketHashName;
            if (p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatTradeToBeAccepted && p.TimeOfSellerToSendTradeOffer != default)
            {
                var waited = nowUtc - p.TimeOfSellerToSendTradeOffer.ToUniversalTime();
                if (waited < AcceptOfferReminderAfter) return null;
                return ("accept-offer:" + p.CSFloatListingID, "CS2 trade offer still waiting — accept it",
                    $"The offer for **{name}** has waited {waited.TotalMinutes:0} minutes. Accept it in Steam: {p.CSFloatToSteamTradeOfferLink}");
            }
            if (p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale && p.ResaleSoldAtUtc != default
                && p.LastTradeState is "resale:queued" or "resale:pending" && trade != null)
            {
                // Nothing may be sent any more, or it already has been, or Klives was told to look at it.
                if (SaleSender.AsksToCancel(trade) || (p.DeliveryProblem.Length > 0 && p.DeliveryHelp is not (DeliveryHelp.Send or DeliveryHelp.Confirm))) return null;
                // What the bot knows counts only if it is about this sale: the same listing can sell again after a cancelled sale.
                string sale = trade["id"]?.ToString() is { Length: > 0 } id ? id : p.CSFloatResaleListingID ?? "";
                bool offerMade = p.DeliveryTradeId == sale && p.DeliveryOfferId.Length > 0;
                // An offer that still waits for the mobile confirmation hasn't reached the buyer, whatever CSFloat calls it.
                if (offerMade && p.DeliveryConfirmedUtc != default) return null;
                if (!offerMade && TradeProgress.ReadUtc((trade["steam_offer"] as JObject)?["sent_at"]) != null) return null;
                var left = p.ResaleSoldAtUtc + RelistReconciliation.SendDeadline - nowUtc;
                if (left > SendTradeReminderBefore || left < SaleSender.LastSendBefore) return null;
                if (offerMade)
                    return ("send-trade:" + sale, "CS2 sale not confirmed yet",
                        $"**{name}** sold for ${p.CSFloatResalePriceCents / 100.0:F2}. The bot made the trade offer but couldn't confirm it, and about {left.TotalMinutes:0} minutes are left before CSFloat cancels the sale. Confirm it in your Steam authenticator.");
                return ("send-trade:" + sale, "CS2 sale not sent yet",
                    $"**{name}** sold for ${p.CSFloatResalePriceCents / 100.0:F2} and its trade offer has not been sent. About {left.TotalMinutes:0} minutes are left before CSFloat cancels the sale. Send it from the Trades page on CSFloat.");
            }
            return null;
        }

        /// <summary>Both pages of trades as one newest-first list, each trade once (by id).</summary>
        internal static JArray MergeTrades(JArray first, JArray second)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var all = new List<JObject>();
            foreach (var trade in first.OfType<JObject>().Concat(second.OfType<JObject>()))
            {
                string id = trade.Value<string>("id") ?? trade.ToString(Formatting.None);
                if (seen.Add(id)) all.Add(trade);
            }
            return new JArray(all
                .Select((t, i) => (Trade: t, Index: i, At: TradeProgress.ReadUtc(t["created_at"]) ?? DateTime.MinValue))
                .OrderByDescending(x => x.At).ThenBy(x => x.Index)
                .Select(x => x.Trade));
        }

        private async Task NotifyTradeTransitionAsync(PurchasedListing p, TradeTransition transition)
        {
            string name = p.ItemMarketHashName;
            string price = p.comparison?.CSFloatListing.PriceText ?? "";
            string? image = p.comparison?.CSFloatListing.ImageURL;
            switch (transition)
            {
                case TradeTransition.SellerAccepted:
                    await ServiceLog($"The seller accepted the sale of {name} ({price}); waiting for their trade offer.", false);
                    break;
                case TradeTransition.TradeOfferSent:
                    // The live account accepts CSFloat's offers by itself within a minute, at any hour. Only one that is
                    // still waiting after AcceptOfferReminderAfter is worth a message (WaitingTradeReminder).
                    await ServiceLog($"The seller sent the trade offer for {name} ({price}): {p.CSFloatToSteamTradeOfferLink}", false);
                    break;
                case TradeTransition.Retrieved:
                    await SendEmbedAsync("CS2 item received", $"**{name}** ({price}) is in the inventory. Trade protection lifts around {p.PredictedTimeToBeResoldOnSteam:dd/MM HH:mm} UTC; it will be sold ({p.PlannedExit}) then.", DiscordColor.Green, image);
                    break;
                case TradeTransition.Cancelled:
                    await SendEmbedAsync("CSFloat trade cancelled", $"The trade for **{name}** ({price}) was {p.LastTradeState}. CSFloat refunds the purchase.\n{p.Notes}", DiscordColor.Red, image);
                    break;
                case TradeTransition.ResaleSold:
                    if (engineSettings.AutoSendSales && SendingNow?.State == SaleSendingState.Ready)
                    {
                        await SendEmbedAsync("CSFloat resale sold", $"**{name}** sold on CSFloat for ${p.CSFloatResalePriceCents / 100.0:F2}. The bot is sending it; there is nothing for you to do.", DiscordColor.Green, image);
                        break;
                    }
                    await SendEmbedAsync("CSFloat resale sold — send the trade", $"**{name}** sold on CSFloat for ${p.CSFloatResalePriceCents / 100.0:F2}. Send the trade offer from CSFloat (Trades page) before the deadline.", DiscordColor.Orange, image);
                    break;
                case TradeTransition.ResaleCompleted:
                    await SendEmbedAsync("CS2 arbitrage completed ✓", $"**{name}**: profit £{p.ActualAbsoluteProfitInPounds:F2} ({p.ActualProfitPercentage:F1}%).", DiscordColor.Green, image);
                    break;
                case TradeTransition.ResaleCancelled:
                    await SendEmbedAsync("CSFloat resale cancelled", $"The resale of **{name}** was cancelled ({p.LastTradeState}). " +
                        (p.CurrentStrategicStage == StrategicStages.JustRetrieved ? "It will be re-sold automatically." : "The listing is still up."), DiscordColor.Red, image);
                    break;
            }
        }

        // ───────────────────────────── Selling ─────────────────────────────

        /// <summary>
        /// Sells items whose trade protection has lifted. The schedule lives in the purchase records, so it
        /// survives restarts — unlike the old one-shot TimeManager tasks (which also double-fired).
        /// </summary>
        private async Task SaleSchedulerLoopAsync(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Positions whose unit has gone (sold or moved by hand) are closed first, so nothing below tries to
                    // sell them or reports them.
                    await ReconcileHeldPositionsAsync(ct);
                    await WakeSalesWaitingForSteamAsync();

                    // Only items whose trade protection has lifted (the exact moment CSFloat reported) can be sold.
                    var due = scanalytics.PurchasesSnapshot().Where(p =>
                        p.CurrentStrategicStage == StrategicStages.JustRetrieved
                        && p.PredictedTimeToBeResoldOnSteam != default && p.PredictedTimeToBeResoldOnSteam.ToUniversalTime() <= DateTime.UtcNow
                        && p.SaleDeferredUntilUtc <= DateTime.UtcNow
                        && !SaleSender.HasOpenDelivery(p) // the last buyer could still accept its trade offer
                        && (p.LastSaleAttemptUtc == default || DateTime.UtcNow - p.LastSaleAttemptUtc >= TimeSpan.FromHours(6))).ToList();
                    if (due.Count > 0) await RefreshAccountForExitsAsync(ct);
                    await ReportPositionsNeedingAttentionAsync(due.Where(p => !IsAutoSellable(p, DateTime.UtcNow)).ToList());
                    foreach (var p in due)
                    {
                        if (!IsAutoSellable(p, DateTime.UtcNow)) continue;
                        TryStartSale(p, async () =>
                        {
                            string outcome = await Exits!.RunSaleAsync(p, ct);
                            await ServiceLog($"Sale decision for {p.ItemMarketHashName} ({p.CSFloatListingID}): {outcome}.", false);
                        });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await ServiceLogError(ex, "CS2 sale scheduler tick failed.", false);
                }
                try { await Task.Delay(TimeSpan.FromMinutes(5), ct); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>
        /// Runs a sale in the background under the position's in-flight claim, which the scheduler and the inventory
        /// check respect; false when a sale already holds the position. The relist review hands its Steam sales over
        /// here too, so one that waits a day for Klives's confirmation neither stalls the review loop nor gets sold twice.
        /// </summary>
        private bool TryStartSale(PurchasedListing p, Func<Task> sale)
        {
            if (!salesInFlight.TryAdd(p.CSFloatListingID, 0)) return false;
            _ = Task.Run(async () =>
            {
                try { await sale(); }
                catch (Exception ex) { await ServiceLogError(ex, $"Selling {p.ItemMarketHashName} failed."); }
                finally { salesInFlight.TryRemove(p.CSFloatListingID, out _); }
            }, CancellationToken.None);
            return true;
        }

        public const int MaxSaleAttempts = 5;

        // ── Positions the inventory no longer has ──
        // Positions Klives had sold by hand stayed "in inventory" for ever: every sale attempt failed (no unit to sell),
        // each one ran out of attempts, and each was reported as "needs a manual look" — again on every restart, because
        // the alert's cooldown lived in memory. The inventory (read through CSFloat, so no Steam login is needed) is now
        // checked every hour, and a position with no unit on two checks at least an hour apart is closed.
        internal static readonly TimeSpan InventoryCheckInterval = TimeSpan.FromHours(1);
        internal static readonly TimeSpan MissingConfirmAfter = TimeSpan.FromHours(1);
        private DateTime lastInventoryCheckUtc;
        private DateTime lastInventoryCheckOkUtc;

        /// <summary>Held, unlocked positions the bot means to sell: their unit should be in the inventory.</summary>
        internal static bool ShouldBeInInventory(PurchasedListing p, DateTime nowUtc) =>
            p.CurrentStrategicStage == StrategicStages.JustRetrieved
            && (p.PredictedTimeToBeResoldOnSteam == default || p.PredictedTimeToBeResoldOnSteam.ToUniversalTime() <= nowUtc);

        /// <summary>
        /// The positions the inventory has no unit for. Units are matched per item — a skin to the unit with its float
        /// first — and only a shortfall counts, so units of the same item Klives keeps himself never close a position
        /// (at worst a sold one stays open).
        /// </summary>
        internal static List<PurchasedListing> PositionsWithoutAUnit(IEnumerable<PurchasedListing> held, IReadOnlyCollection<CSFloatWrapper.InventoryItem> inventory)
        {
            var missing = new List<PurchasedListing>();
            foreach (var group in held.GroupBy(p => p.ItemMarketHashName, StringComparer.Ordinal))
            {
                var units = inventory.Where(i => string.Equals(i.MarketHashName, group.Key, StringComparison.Ordinal)).ToList();
                // First each position whose float matches a unit exactly; then the rest by count, newest purchases first
                // (an older position is the likelier one to have been sold by hand).
                // One whose buyer has the item although the sale was cancelled comes last.
                var unmatched = group.OrderBy(SaleSender.BuyerTookTheUnit).ThenByDescending(p => p.TimeOfPurchase).ToList();
                foreach (var p in unmatched.Where(p => p.ItemFloatValue > 0).ToList())
                {
                    var unit = units.FirstOrDefault(u => u.FloatValue is double f && Math.Abs(f - p.ItemFloatValue) < 1e-5);
                    if (unit == null) continue;
                    units.Remove(unit);
                    unmatched.Remove(p);
                }
                foreach (var p in unmatched)
                {
                    if (units.Count > 0) units.RemoveAt(0);
                    else missing.Add(p);
                }
            }
            return missing;
        }

        private async Task ReconcileHeldPositionsAsync(CancellationToken ct)
        {
            DateTime now = DateTime.UtcNow;
            if (now - lastInventoryCheckUtc < InventoryCheckInterval) return;
            // A sale in flight may be moving the unit into a Steam listing right now.
            var held = scanalytics.PurchasesSnapshot().Where(p => ShouldBeInInventory(p, now) && !salesInFlight.ContainsKey(p.CSFloatListingID)).ToList();
            if (held.Count == 0) return;
            lastInventoryCheckUtc = now;

            List<CSFloatWrapper.InventoryItem> inventory;
            try { inventory = await csFloatWrapper.GetInventoryAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ServiceLog($"Couldn't read the inventory to check held positions: {ex.Message}", false);
                return;
            }
            // An empty answer is far more likely a CSFloat/Steam hiccup than an emptied inventory: never close on it.
            if (inventory.Count == 0)
            {
                await ServiceLog("The inventory came back empty; not closing any position on that.", false);
                return;
            }
            lastInventoryCheckOkUtc = now;

            var missing = PositionsWithoutAUnit(held, inventory).ToHashSet();
            var closed = new List<PurchasedListing>();
            foreach (var p in held)
            {
                if (!missing.Contains(p))
                {
                    if (p.MissingFromInventorySinceUtc != default)
                    {
                        p.MissingFromInventorySinceUtc = default;
                        await scanalytics.UpdatePurchasedListing(p);
                    }
                    continue;
                }
                if (p.MissingFromInventorySinceUtc == default)
                {
                    p.MissingFromInventorySinceUtc = now;
                    await scanalytics.UpdatePurchasedListing(p);
                    continue;
                }
                if (now - p.MissingFromInventorySinceUtc < MissingConfirmAfter) continue;
                p.CurrentStrategicStage = StrategicStages.LeftInventory;
                p.WaitingForSteamLoginSinceUtc = default;
                p.Notes = (string.IsNullOrEmpty(p.Notes) ? "" : p.Notes + Environment.NewLine)
                          + $"Closed {now:u}: no longer in the inventory (missing since {p.MissingFromInventorySinceUtc:u}) — sold or moved outside the bot.";
                await scanalytics.UpdatePurchasedListing(p);
                closed.Add(p);
            }
            if (closed.Count == 0) return;
            await ServiceLog($"Closed {closed.Count} position(s) whose unit left the inventory: {string.Join(", ", closed.Select(p => p.ItemMarketHashName))}.", false);
            await SendEmbedAsync("CS2 Arbitrage — positions closed",
                $"{closed.Count} position{(closed.Count == 1 ? " is" : "s are")} no longer in the inventory (sold or moved by hand), so the bot has stopped trying to sell {(closed.Count == 1 ? "it" : "them")}:\n" +
                BulletList(closed.Select(p => $"**{p.ItemMarketHashName}**")), DiscordColor.Teal, null);
        }

        /// <summary>
        /// One message for every position that has just stopped being sold automatically — not one alert each, and
        /// never again after a restart (the time it was reported is saved on the position). A position the latest
        /// inventory check could not vouch for is left to <see cref="ReconcileHeldPositionsAsync"/> rather than reported.
        /// </summary>
        private async Task ReportPositionsNeedingAttentionAsync(List<PurchasedListing> stuck)
        {
            DateTime now = DateTime.UtcNow;
            bool inventoryVouches = now - lastInventoryCheckOkUtc < InventoryCheckInterval + TimeSpan.FromMinutes(30);
            var fresh = stuck.Where(p => p.ManualAttentionAlertedUtc == default && p.MissingFromInventorySinceUtc == default && inventoryVouches).ToList();
            if (fresh.Count == 0) return;
            foreach (var p in fresh)
            {
                p.ManualAttentionAlertedUtc = now;
                await scanalytics.UpdatePurchasedListing(p);
            }
            string Reason(PurchasedListing p) => p.SaleAttempts >= MaxSaleAttempts
                ? $"{p.SaleAttempts} sale attempts failed" + (string.IsNullOrWhiteSpace(p.LastSaleFailure) ? "" : $" (last: {p.LastSaleFailure})")
                : "a pre-rewrite position whose sale date passed long ago";
            await ServiceLogError($"{fresh.Count} CS2 position(s) are no longer sold automatically: {string.Join("; ", fresh.Select(p => p.ItemMarketHashName + " — " + Reason(p)))}", false);
            await SendEmbedAsync("CS2 Arbitrage — positions need a manual look",
                $"{(fresh.Count == 1 ? "This item is" : $"These {fresh.Count} items are")} still in the inventory but no longer sold automatically:\n" +
                BulletList(fresh.Select(p => $"**{p.ItemMarketHashName}** — {Reason(p)}")) +
                "\nYou won't be told about these again.", DiscordColor.Red, null);
        }

        private static string BulletList(IEnumerable<string> lines, int max = 15)
        {
            var all = lines.ToList();
            string shown = string.Join("\n", all.Take(max).Select(l => "• " + l));
            return all.Count > max ? shown + $"\n…and {all.Count - max} more" : shown;
        }

        /// <summary>
        /// Sales parked on a lapsed Steam login: once the login works again they go now (not at their next check), and
        /// while it doesn't, Klives is asked to approve one — a single prompt that says what is waiting, rate-limited by
        /// the profile wrapper.
        /// </summary>
        private async Task WakeSalesWaitingForSteamAsync()
        {
            var profile = steamAPIWrapper?.profileWrapper;
            if (profile == null) return;
            DateTime now = DateTime.UtcNow;
            var waiting = scanalytics.PurchasesSnapshot()
                .Where(p => p.CurrentStrategicStage == StrategicStages.JustRetrieved && p.WaitingForSteamLoginSinceUtc != default && p.MissingFromInventorySinceUtc == default)
                .ToList();
            if (waiting.Count == 0) return;
            bool steamExitOff = !engineSettings.Evaluation.AllowSteamExit;
            if (steamExitOff || profile.SessionKnownGood)
            {
                // Switched off: these no longer wait for a login, so they are decided again now without Steam.
                if (steamExitOff) foreach (var p in waiting) p.WaitingForSteamLoginSinceUtc = default;
                foreach (var p in waiting.Where(p => steamExitOff || p.SaleDeferredUntilUtc > now))
                {
                    p.SaleDeferredUntilUtc = default;
                    await scanalytics.UpdatePurchasedListing(p);
                }
                return;
            }
            if (!profile.SessionNeedsApproval || profile.LoginPromptOpen) return; // Steam being unreachable is nothing Klives can approve
            string reason = $"{waiting.Count} item{(waiting.Count == 1 ? " is" : "s are")} waiting to be sold on Steam: " +
                            string.Join(", ", waiting.Take(5).Select(p => p.ItemMarketHashName)) + (waiting.Count > 5 ? $" and {waiting.Count - 5} more" : "") + ".";
            _ = Task.Run(async () =>
            {
                try { await profile.RequestInteractiveLoginAsync(reason); }
                catch (Exception ex) { await ServiceLogError(ex, "Asking for a Steam login failed.", false); }
            }, CancellationToken.None);
        }

        /// <summary>
        /// Exit decisions depend on the account's state (away mode blocks CSFloat selling; the fee is the account's),
        /// so it is refreshed (at most once a minute) before any are made. A failure keeps the last known state.
        /// </summary>
        private async Task RefreshAccountForExitsAsync(CancellationToken ct)
        {
            try { await RefreshBalanceAsync(false, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { await ServiceLogError(ex, "Couldn't refresh the CSFloat account before exit decisions; using the last known state.", false); }
        }

        /// <summary>
        /// Whether the scheduler may sell this position. Old (pre-rewrite) positions whose sale date passed
        /// weeks ago were most likely handled by hand; retrying them would just spam failure alerts.
        /// </summary>
        internal static bool IsAutoSellable(PurchasedListing p, DateTime nowUtc)
        {
            if (p.SaleAttempts >= MaxSaleAttempts) return false;
            bool legacy = p.PurchaseCostPence <= 0;
            return !(legacy && p.PredictedTimeToBeResoldOnSteam.ToUniversalTime() < nowUtc.AddDays(-30));
        }

        /// <summary>
        /// Re-checks live CSFloat relists with the exit model (see <see cref="ExitManager.ReviewListingAsync"/>):
        /// a listing that is not selling is re-priced, or withdrawn and sold on Steam, once the evidence says so.
        /// </summary>
        private async Task ListingReviewLoopAsync(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromMinutes(2), ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var due = scanalytics.PurchasesSnapshot().Where(p =>
                        p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale && !string.IsNullOrEmpty(p.CSFloatResaleListingID)
                        && p.NextExitReviewUtc <= DateTime.UtcNow).ToList();
                    if (due.Count > 0) await RefreshAccountForExitsAsync(ct);
                    foreach (var p in due)
                    {
                        if (!reviewsInFlight.TryAdd(p.CSFloatListingID, 0)) continue;
                        try
                        {
                            string outcome = await Exits!.ReviewListingAsync(p, ct);
                            if (outcome is not ("keep" or "skip" or "deferred")) await ServiceLog($"Relist review for {p.ItemMarketHashName}: {outcome}.", false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            p.NextExitReviewUtc = DateTime.UtcNow.AddHours(1);
                            await ServiceLogError(ex, $"Reviewing the relist of {p.ItemMarketHashName} failed.", false);
                        }
                        finally { reviewsInFlight.TryRemove(p.CSFloatListingID, out _); }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await ServiceLogError(ex, "CS2 relist review tick failed.", false);
                }
                try { await Task.Delay(TimeSpan.FromMinutes(10), ct); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>Lists the unit on CSFloat at the price the exit model chose; null when it is not tradable there yet.</summary>
        private async Task<string?> ListOnCSFloatAsync(PurchasedListing p, int priceCents, CancellationToken ct)
        {
            var item = await FindUnitToListAsync(csFloatWrapper, p, ct, SaleSender.UnitsInOpenOffers(scanalytics.PurchasesSnapshot()));
            if (item == null)
            {
                await ServiceLog($"{p.ItemMarketHashName} isn't tradable in the CSFloat inventory yet; retrying the sale later.");
                return null;
            }
            string? listingId = await csFloatWrapper.CreateListingAsync(item.AssetId, priceCents, ct);
            if (string.IsNullOrEmpty(listingId)) throw new InvalidOperationException($"CSFloat created a listing for {p.ItemMarketHashName} without returning its id.");
            return listingId;
        }

        /// <summary>
        /// Reads the inventory and picks the position's unit (see <see cref="UnitToList"/>). A failed read, or an empty
        /// answer (far likelier a hiccup than an emptied inventory), is an <see cref="InventoryUnreadableException"/>, so
        /// the exit manager waits instead of counting a failed sale. Rate limits and key errors pass through as they are.
        /// </summary>
        internal static async Task<CSFloatWrapper.InventoryItem?> FindUnitToListAsync(CSFloatWrapper client, PurchasedListing p, CancellationToken ct, IReadOnlySet<string>? inOpenOffers = null)
        {
            List<CSFloatWrapper.InventoryItem> inventory;
            try { inventory = await client.GetInventoryAsync(ct); }
            catch (Exception ex) when (ex is not (CSFloatRateLimitedException or CSFloatAuthException))
            {
                throw new InventoryUnreadableException($"the CSFloat inventory couldn't be read: {ex.Message}", ex);
            }
            if (inventory.Count == 0) throw new InventoryUnreadableException("the CSFloat inventory came back empty");
            return UnitToList(p, inventory, inOpenOffers);
        }

        /// <summary>
        /// The inventory unit that is this position's, if CSFloat shows it as tradable. A skin is its own unit only at
        /// the bought float: the nearest float used to be taken, so while the bot's unit was still locked another unit
        /// of the same item (one Klives keeps) could be listed at the price modelled for the bot's. Null means not
        /// tradable yet (or which unit is ours can't be told yet); throws when no unit has the bought float at all.
        /// </summary>
        internal static CSFloatWrapper.InventoryItem? UnitToList(PurchasedListing p, IReadOnlyCollection<CSFloatWrapper.InventoryItem> inventory, IReadOnlySet<string>? inOpenOffers = null)
        {
            // A unit in a trade offer that may still be open could leave at any moment (see SaleSender.UnitsInOpenOffers).
            bool Free(CSFloatWrapper.InventoryItem i) => i.Tradable && inOpenOffers?.Contains(i.AssetId) != true;
            var units = inventory.Where(i => string.Equals(i.MarketHashName, p.ItemMarketHashName, StringComparison.Ordinal)).ToList();
            if (p.ItemFloatValue <= 0) // no float: the units are interchangeable
                return SaleSender.BuyerTookTheUnit(p) ? throw new UnitNotInInventoryException(SaleSender.UnitTaken) : units.FirstOrDefault(Free);
            var own = units.Where(i => i.FloatValue is double f && Math.Abs(f - p.ItemFloatValue) < 1e-5).ToList();
            if (own.Count > 0) return own.FirstOrDefault(Free);
            if (inventory.Count == 0 || units.Any(i => i.FloatValue == null)) return null;
            throw new UnitNotInInventoryException($"No unit of {p.ItemMarketHashName} with the bought float {p.ItemFloatValue:0.######} is in the inventory, so nothing was listed.");
        }

        /// <summary>
        /// Lists the unit on the Steam Market. Discord hears about it only when it is listed (the confirmation prompt,
        /// then "Listed ✓"): a failed attempt is recorded on the position and retried, and only a position that keeps
        /// failing is reported, once (see the sale scheduler). It used to post "Listing on Steam" and "Failed to List"
        /// on every attempt.
        /// </summary>
        private async Task<SteamSellResult> SellSkinOnSteam(PurchasedListing data, int salePriceInPence)
        {
            try
            {
                var result = await steamAPIWrapper.profileWrapper.SellItem(data, salePriceInPence);
                if (result.Listed)
                {
                    data.ActualSalePriceOnSteam = salePriceInPence / 100f;
                    data.CurrentStrategicStage = StrategicStages.WaitingForMarketSaleOnSteam;
                    data.ActualTimeResoldOnSteam = DateTime.Now;
                    await scanalytics.UpdatePurchasedListing(data);
                    await SendEmbedAsync("CS2 Arbitrage — Listed on Steam ✓",
                        $"Item: {data.ItemMarketHashName}\nListed for: **£{data.ActualSalePriceOnSteam:F2}** (highest buy order; you receive £{ArbitrageMath.SteamSellerReceives(salePriceInPence) / 100.0:F2})\n" +
                        $"Bought on CSFloat for: {data.comparison?.CSFloatListing.PriceText}\nConvert the Steam wallet back with the liquidity plan (KM → CS2 Arbitrage).", DiscordColor.Green, null);
                    return result;
                }
                await ServiceLogError($"Couldn't list {data.ItemMarketHashName} on the Steam Market: {result.Outcome} — {result.Detail}.", false);
                return result;
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Error in SellSkinOnSteam for {data.ItemMarketHashName}");
                // No answer, or one that can't be read, is an outage and not a refusal. If it did list, the unit is gone from the inventory next time.
                bool outage = ex is HttpRequestException or TaskCanceledException or JsonException;
                return new SteamSellResult(outage ? SteamSellOutcome.MarketUnavailable : SteamSellOutcome.Refused, "listing threw: " + ex.Message);
            }
        }

        // ───────────────────────────── Manual purchase ─────────────────────────────

        /// <summary>Buys a specific CSFloat listing on request (not a snipe), valuing it the same way.</summary>
        public async Task<PurchasedListing?> FindAndPurchaseParticularListing(string CSFloatListingID)
        {
            await initialised.Task;
            var listing = await csFloatWrapper.GetListingAsync(CSFloatListingID, cancellationToken.Token)
                          ?? throw new Exception($"CSFloat listing {CSFloatListingID} was not found.");
            var book = await steamAPIWrapper.Market.GetOrderBookAsync(listing.MarketHashName, TimeSpan.FromMinutes(2), RequestPriority.Critical, cancellationToken.Token);
            var evaluation = OpportunityEvaluator.Evaluate(listing, book, CurrentConversionCoefficient, ExchangeRate ?? 0, engineSettings.Evaluation, DateTime.UtcNow, "manual");
            // A manual buy goes ahead regardless, but its plan (exit, trade lock, value) is still made and recorded
            // so the sale and the track record treat it like any other position.
            var engine = Engine ?? throw new InvalidOperationException("The CS2 engine is not running.");
            try { evaluation = await engine.ConfirmWithExitModelAsync(listing, evaluation, book, cancellationToken.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { await ServiceLogError(ex, "Couldn't plan the exit of a manual purchase; buying anyway.", false); }
            await RefreshBalanceAsync(true, cancellationToken.Token);
            if ((csfloatAccountInformation?.BalanceInCents ?? 0) < listing.PriceCents) return null;
            if (evaluation.BestRoute == ExitRoute.None)
                evaluation.BestRoute = engineSettings.Evaluation.AllowSteamExit ? ExitRoute.SteamMarket : ExitRoute.CSFloatRelist;
            await engine.BuyOnRequestAsync(listing, evaluation, book, cancellationToken.Token);
            return scanalytics.PurchasesSnapshot().FirstOrDefault(p => p.CSFloatListingID == listing.Id)
                ?? throw new Exception($"{listing.MarketHashName} ({listing.Id}) was bought but could not be recorded yet; it is being tried again.");
        }

        // ───────────────────────────── Housekeeping & health ─────────────────────────────

        private async Task HousekeepingLoopAsync(CancellationToken ct)
        {
            DateTime nextSettings = DateTime.UtcNow.AddMinutes(1), nextRates = DateTime.UtcNow.AddMinutes(30), nextBookSave = DateTime.UtcNow.AddMinutes(10);
            _ = Task.Run(() => { try { Interlocked.Exchange(ref legacyFilesOnDisk, Scanalytics.CountLegacyFiles(ct)); } catch { } });
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await scanalytics.FlushAsync();
                    PruneExpiredCooldowns(alertCooldowns, DateTime.UtcNow);
                    if (DateTime.UtcNow >= nextSettings)
                    {
                        engineSettings = await LoadEngineSettingsAsync();
                        nextSettings = DateTime.UtcNow.AddMinutes(1);
                    }
                    if (DateTime.UtcNow >= nextRates || ExchangeRate == null)
                    {
                        await RefreshExchangeRatesAsync(throwOnFailure: false);
                        nextRates = DateTime.UtcNow.AddMinutes(30);
                    }
                    if (DateTime.UtcNow >= nextBookSave)
                    {
                        var books = steamAPIWrapper.Market.CachedBooks
                            .Where(b => DateTime.UtcNow - b.FetchedAtUtc < TimeSpan.FromHours(24))
                            .OrderByDescending(b => b.FetchedAtUtc).Take(8000).ToList();
                        await GetDataHandler().WriteToFile(BookCachePath, JsonConvert.SerializeObject(books));
                        await GetDataHandler().WriteToFile(MarketModelPath, marketModel.ToJson());
                        await GetDataHandler().WriteToFile(TradeTimelinePath, JsonConvert.SerializeObject(tradeTimeline));
                        nextBookSave = DateTime.UtcNow.AddMinutes(15);
                    }
                    if (automationEnabled && DateTime.UtcNow.Minute % 10 == 0)
                    {
                        try { steamBalance = await steamAPIWrapper.profileWrapper.GetSteamBalance() ?? steamBalance; } catch { }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await ServiceLogError(ex, "CS2 housekeeping failed.", false);
                }
                try { await analyticsRefreshRequested.WaitAsync(TimeSpan.FromSeconds(60), ct); }
                catch (OperationCanceledException) { return; }
                analyticsSnapshot = null; // rebuilt lazily by the route
            }
        }

        private async Task HealthLoopAsync(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromMinutes(10), ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var market = steamAPIWrapper.Market;
                    if (market.ConsecutiveFailures >= 15 && (market.LastSuccessUtc == null || DateTime.UtcNow - market.LastSuccessUtc > TimeSpan.FromMinutes(30)))
                        await AlertKlivesAsync("steam-source", "CS2 Arbitrage — Steam prices unavailable",
                            $"{market.ConsecutiveFailures} consecutive Steam order-book failures. Last error: {market.LastError}\nSteam may have changed its market endpoints again.", TimeSpan.FromHours(6));
                    var status = Engine?.GetStatus();
                    if (engineSettings.ScanningEnabled && status?.LastFeedPollUtc is DateTime last && DateTime.UtcNow - last > TimeSpan.FromMinutes(20) && status.CSFloatPausedUntilUtc == null)
                        await AlertKlivesAsync("feed-stalled", "CS2 Arbitrage — listing feed stalled",
                            $"No CSFloat feed poll since {last:HH:mm} UTC. Recent errors:\n{string.Join("\n", status.RecentErrors.Take(5))}", TimeSpan.FromHours(6));
                    var facts = CurrentBuyingFacts();
                    if (BuyingDiagnosis.From(facts, DateTime.UtcNow).Alert(facts, DateTime.UtcNow) is { } buying)
                        await AlertKlivesAsync(buying.Key, buying.Title, buying.Message, TimeSpan.FromDays(7));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await ServiceLogError(ex, "CS2 health check failed.", false);
                }
                try { await Task.Delay(TimeSpan.FromMinutes(5), ct); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>What holds the bot's buying back right now (shown on the status route and behind the weekly alert).</summary>
        private BuyingFacts CurrentBuyingFacts()
        {
            DateTime now = DateTime.UtcNow;
            var settings = engineSettings;
            var purchases = scanalytics.PurchasesSnapshot();
            var held = purchases.Where(IsHolding).ToList();
            const int windowDays = 7;
            var days = scanalytics.SnapshotAggregate().Daily
                .Where(d => string.CompareOrdinal(d.Key, now.AddDays(-(windowDays - 1)).ToString("yyyy-MM-dd")) >= 0).Select(d => d.Value).ToList();
            var unlocks = held.Where(p => p.CurrentStrategicStage == StrategicStages.JustRetrieved && p.PredictedTimeToBeResoldOnSteam.ToUniversalTime() > now)
                .Select(p => p.PredictedTimeToBeResoldOnSteam.ToUniversalTime()).ToList();
            return new BuyingFacts
            {
                ScanningOn = settings.ScanningEnabled,
                PurchasingOn = settings.PurchasingEnabled,
                ScanningPausedUntilUtc = Engine?.GetStatus().CSFloatPausedUntilUtc,
                BalanceCents = csfloatAccountInformation?.BalanceInCents,
                MaxShareOfBalancePerItem = settings.MaxSpendPerItemFraction,
                MinimumPriceCents = settings.Evaluation.MinimumPriceCents,
                TiedUpGbp = held.Sum(p => p.PurchaseCostPence) / 100.0,
                NextMoneyBackUtc = unlocks.Count > 0 ? unlocks.Min() : null,
                Checked = days.Sum(d => d.ModelChecked),
                Confirmed = days.Sum(d => d.ModelConfirmed),
                Blocked = days.Sum(d => d.Blocked),
                BestValue = days.Max(d => d.BestModelRoi),
                MinimumRoiPercent = settings.Evaluation.AllowRelistExit ? settings.Evaluation.MinimumRelistRoiPercent : settings.Evaluation.MinimumSteamRoiPercent,
                RelistTimeMultiplier = CurrentExitCalibration.RelistTimeMultiplier,
                LastPurchaseUtc = purchases.Where(p => p.TimeOfPurchase != default).Select(p => (DateTime?)p.TimeOfPurchase.ToUniversalTime()).Max(),
                WindowDays = windowDays,
            };
        }

        private bool TryTakeCooldown(string key, TimeSpan cooldown)
        {
            DateTime now = DateTime.UtcNow;
            if (alertCooldowns.TryGetValue(key, out var until) && now < until) return false;
            alertCooldowns[key] = now + cooldown;
            return true;
        }

        /// <summary>
        /// Drops cooldowns that have run out. Every skipped listing takes one ("unbought-log:" + its id), and they
        /// used to be kept for the life of the process.
        /// </summary>
        internal static int PruneExpiredCooldowns(ConcurrentDictionary<string, DateTime> cooldowns, DateTime nowUtc)
        {
            int removed = 0;
            foreach (var entry in cooldowns)
                if (entry.Value <= nowUtc && cooldowns.TryRemove(KeyValuePair.Create(entry.Key, entry.Value))) removed++;
            return removed;
        }

        private async Task AlertKlivesAsync(string key, string title, string message, TimeSpan cooldown)
        {
            DateTime now = DateTime.UtcNow;
            if (alertRetryUtc.TryGetValue(key, out DateTime again) && now < again) return;
            if (!alertLedger.TryTake(key, cooldown, now, title)) return;
            await ServiceLogError($"{title}: {message}", false);
            if (await SendEmbedAsync(title, message, DiscordColor.Red, null)) alertRetryUtc.TryRemove(key, out _);
            else
            {
                // Not heard is not told: it used to stay silent for the whole cooldown, a day for most of these.
                alertLedger.Release(key);
                alertRetryUtc[key] = now + AlertRetryAfter;
            }
            await SaveAlertLedgerAsync();
        }

        private async Task SaveAlertLedgerAsync()
        {
            try { await alertLedger.SaveIfChangedAsync((path, json) => GetDataHandler().WriteToFile(path, json), DateTime.UtcNow); }
            catch (Exception ex) { await ServiceLogError(ex, "Couldn't save the CS2 alert ledger; an alert may repeat after a restart.", false); }
        }

        /// <summary>An alert's key as pages may show it: the ones about a sale carry the id of a CSFloat trade.</summary>
        internal static string PublicAlertKey(string key) =>
            key.StartsWith("deliver:", StringComparison.Ordinal) || key.StartsWith("withdraw-offer:", StringComparison.Ordinal) || key.StartsWith("send-trade:", StringComparison.Ordinal)
                ? key[..key.IndexOf(':')] : key;

        private static readonly TimeSpan AlertRetryAfter = TimeSpan.FromMinutes(15);
        private readonly ConcurrentDictionary<string, DateTime> alertRetryUtc = new(StringComparer.Ordinal);

        /// <summary>True when Discord took it. The Discord service answers a failure with no message rather than an exception.</summary>
        private async Task<bool> SendEmbedAsync(string title, string description, DiscordColor color, string? imageUrl)
        {
            try
            {
                if (description.Length > 3900) description = description[..3900] + "…";
                var builder = Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) && uri.Scheme.StartsWith("http")
                    ? KliveBot_Discord.KliveBotDiscord.MakeSimpleEmbed(title, description, color, uri)
                    : KliveBot_Discord.KliveBotDiscord.MakeSimpleEmbed(title, description, color);
                return await ExecuteServiceMethod<KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", builder) != null;
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Couldn't send a CS2 Discord message.", false);
                return false;
            }
        }

        // ───────────────────────────── Routes ─────────────────────────────

        internal void QueueAnalyticsRefresh()
        {
            try { analyticsRefreshRequested.Release(); }
            catch (SemaphoreFullException) { }
        }

        private Omnipotent.Services.KliveAPI.KliveAPI? routeApi;

        private async Task RegisterRouteAsync(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler, HttpMethod method, PermissionDef permission)
        {
            routeApi ??= injectedApi;
            if (routeApi == null)
            {
                var deadline = DateTime.UtcNow.AddSeconds(90);
                while ((routeApi = FindKliveApi()) == null)
                {
                    if (DateTime.UtcNow >= deadline) throw new InvalidOperationException("KliveAPI did not appear within 90s; CS2 routes are unavailable.");
                    await Task.Delay(100);
                }
            }
            await routeApi.CreateRoute(path, handler, method, permission);
        }

        private Omnipotent.Services.KliveAPI.KliveAPI? FindKliveApi()
        {
            try { return GetActiveServices().ToArray().OfType<Omnipotent.Services.KliveAPI.KliveAPI>().FirstOrDefault(); }
            catch (InvalidOperationException) { return null; }
            catch (ArgumentException) { return null; }
        }

        private async Task CreateRoutesAsync()
        {
            var routes = new (string Path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> Handler, HttpMethod Method, PermissionDef Permission, bool NeedsData)[]
            {
                ("/cs2arbitragebot/status", StatusRoute, HttpMethod.Get, Cs2Perms.StatusView, false),
                ("/cs2arbitragebot/getscanalytics", AnalyticsRoute, HttpMethod.Get, Cs2Perms.ScansRead, true),
                ("/cs2arbitragebot/scanresults", async request =>
                {
                    CacheDeps.MarkUncacheable("cs2 live scan cycles");
                    await request.ReturnResponse(JsonConvert.SerializeObject(scanalytics.RecentCycles(200)), code: HttpStatusCode.OK);
                }, HttpMethod.Get, Cs2Perms.ScansRead, true),
                ("/cs2arbitragebot/opportunities", async request =>
                {
                    CacheDeps.MarkUncacheable("cs2 live opportunities");
                    int max = int.TryParse(request.userParameters["limit"], out int l) ? Math.Clamp(l, 1, 300) : 100;
                    await request.ReturnResponse(JsonConvert.SerializeObject(scanalytics.RecentNotable(max)), code: HttpStatusCode.OK);
                }, HttpMethod.Get, Cs2Perms.ScansRead, true),
                ("/cs2arbitragebot/latestliquidityplan", async request =>
                {
                    CacheDeps.MarkUncacheable("cs2 liquidity plan");
                    string? json = Volatile.Read(ref liquidityPlanSnapshot)?.Json;
                    await request.ReturnResponse(json ?? "{\"error\":\"The conversion plan has not been computed yet.\"}",
                        code: json == null ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                }, HttpMethod.Get, Cs2Perms.ScansRead, true),
                ("/cs2arbitragebot/balanceHistory", BalanceHistoryRoute, HttpMethod.Get, Cs2Perms.ScansRead, true),
                ("/cs2arbitragebot/scanNow", async request =>
                {
                    CacheDeps.MarkUncacheable("cs2 action");
                    if (Engine == null || !Engine.Running)
                    {
                        await request.ReturnResponse(JsonConvert.SerializeObject(new { error = "The engine is not running on this machine." }), code: HttpStatusCode.Conflict);
                        return;
                    }
                    Engine.RequestScanNow();
                    await request.ReturnResponse(JsonConvert.SerializeObject(new { queued = true }), code: HttpStatusCode.Accepted);
                }, HttpMethod.Post, Cs2Perms.ScansRun, true),
                ("/cs2arbitragebot/steam/login", SteamLoginRoute, HttpMethod.Post, Cs2Perms.Manage, true),
                (IdentitySecretRoutePath, IdentitySecretRoute, HttpMethod.Post, Cs2Perms.SteamSecret, true),
                (RemoveIdentitySecretRoutePath, RemoveIdentitySecretRoute, HttpMethod.Post, Cs2Perms.SteamSecret, false),
                ("/cs2arbitragebot/positions/recheck", RecheckPositionRoute, HttpMethod.Post, Cs2Perms.Manage, true),
                ("/cs2arbitragebot/positions/close", ClosePositionRoute, HttpMethod.Post, Cs2Perms.Manage, true),
            };

            MarkSecretRoutes();
            int registered = 0;
            foreach (var (path, handler, method, permission, needsData) in routes)
            {
                try
                {
                    await RegisterRouteAsync(path, Guard(path, handler, needsData), method, permission);
                    registered++;
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex, $"CS2ArbitrageBot: failed to register route {path}");
                }
            }
            await ServiceLog($"CS2ArbitrageBot: {registered}/{routes.Length} routes registered {startupClock.ElapsedMilliseconds} ms after start.", false);
        }

        private Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> Guard(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler, bool needsData) => async request =>
        {
            try
            {
                // A short wait: start-up takes minutes (237 s live), and every gated request used to hang 20 s before its
                // 503. The page reads /status (not gated) for the start-up state.
                if (needsData && !initialised.Task.IsCompleted) await Task.WhenAny(initialised.Task, Task.Delay(TimeSpan.FromSeconds(3)));
                if (needsData && !initialised.Task.IsCompletedSuccessfully)
                {
                    string why = startupFailure is string failure ? "CS2ArbitrageBot failed to start and is trying again: " + failure : "CS2ArbitrageBot is still starting (" + startupState + ").";
                    await request.ReturnResponse(JsonConvert.SerializeObject(new { error = why, pending = true }), code: HttpStatusCode.ServiceUnavailable);
                    return;
                }
                await handler(request);
            }
            catch (Exception e)
            {
                await request.ReturnResponse(JsonConvert.SerializeObject(new { error = e.Message }), code: HttpStatusCode.InternalServerError);
                await ServiceLogError(e, $"Error in {path} route.");
            }
        };

        private async Task AnalyticsRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.NoteTimeBucket(TimeSpan.FromSeconds(30));
            bool compact = request.userParameters["compact"] is "1" or "true";
            var snapshot = Volatile.Read(ref analyticsSnapshot);
            if (snapshot == null || DateTime.UtcNow - snapshot.GeneratedAtUtc > TimeSpan.FromSeconds(30))
            {
                string json = AnalyticsJson(scanalytics.BuildAnalytics(CurrentConversionCoefficient));
                snapshot = new JsonSnapshot { GeneratedAtUtc = DateTime.UtcNow, Json = json, CompactJson = CompactAnalyticsJson(json) };
                Volatile.Write(ref analyticsSnapshot, snapshot);
            }
            await request.ReturnResponse((compact ? snapshot.CompactJson : null) ?? snapshot.Json!, code: HttpStatusCode.OK);
        }

        /// <summary>Who bought an item and in which trade is for the bot's own records, so no page gets it.</summary>
        private sealed class WithoutTheBuyer : Newtonsoft.Json.Serialization.DefaultContractResolver
        {
            private static readonly HashSet<string> Own = new(StringComparer.Ordinal)
            {
                nameof(PurchasedListing.DeliveryBuyerSteamId), nameof(PurchasedListing.DeliveryTradeId), nameof(PurchasedListing.DeliveryAssetId),
                nameof(PurchasedListing.DeliveryOfferId), nameof(PurchasedListing.ResaleTradeId),
            };

            protected override Newtonsoft.Json.Serialization.JsonProperty CreateProperty(System.Reflection.MemberInfo member, MemberSerialization memberSerialization)
            {
                var property = base.CreateProperty(member, memberSerialization);
                if (member.DeclaringType == typeof(PurchasedListing) && Own.Contains(member.Name)) property.Ignored = true;
                return property;
            }
        }

        private static readonly JsonSerializerSettings ForPages = new() { ContractResolver = new WithoutTheBuyer() };
        internal static string AnalyticsJson(object analytics) => JsonConvert.SerializeObject(analytics, ForPages);

        /// <summary>
        /// The analytics without what the page never draws: the Steam order books and listing details copied into every
        /// purchase, all but the last three exit decisions of each position (the count is kept), unset fields, and the
        /// purchase-latency list. The page fetched the full 526 KB every minute (563 times in 30 days); on that captured
        /// payload this is 42% of the size (30 KB against 87 KB gzipped).
        /// </summary>
        internal static string CompactAnalyticsJson(string fullJson)
        {
            var root = JObject.Parse(fullJson);
            root.Remove("TimeTakenToPurchaseAllPurchasedItems");
            if (root["AllPurchasedItems"] is JArray items)
            {
                foreach (var item in items.OfType<JObject>())
                {
                    if (item["comparison"] is JObject c)
                    {
                        var listing = c["CSFloatListing"] as JObject;
                        var steam = c["SteamListing"] as JObject;
                        item["comparison"] = new JObject
                        {
                            ["CSFloatURL"] = c["CSFloatURL"],
                            ["CSFloatListing"] = listing == null ? null : new JObject
                            {
                                ["PriceText"] = listing["PriceText"],
                                ["PriceInPounds"] = listing["PriceInPounds"],
                                ["ImageURL"] = listing["ImageURL"],
                            },
                            ["SteamListing"] = steam == null ? null : new JObject
                            {
                                ["PriceText"] = steam["PriceText"],
                                ["HighestBuyOrderPriceInPounds"] = steam["HighestBuyOrderPriceInPounds"],
                            },
                        };
                    }
                    if (item["ExitHistory"] is JArray history)
                    {
                        item["ExitHistoryCount"] = history.Count;
                        if (history.Count > 3) item["ExitHistory"] = new JArray(history.Skip(history.Count - 3));
                    }
                    // Unset fields (null, "", never-happened dates, empty lists) repeated across every position were most of
                    // what was left; numbers and flags are kept, so stage 0 and a zero result still read as such.
                    foreach (var property in item.Properties().ToList())
                        if (IsEmptyValue(property.Value)) property.Remove();
                }
            }
            return root.ToString(Formatting.None);
        }

        private static bool IsEmptyValue(JToken value) => value.Type switch
        {
            JTokenType.Null or JTokenType.Undefined => true,
            JTokenType.String => value.Value<string>() is not { Length: > 0 } s || s.StartsWith("0001-01-01", StringComparison.Ordinal),
            JTokenType.Date => value.Value<DateTime>() == DateTime.MinValue,
            JTokenType.Array => !value.HasValues,
            _ => false,
        };

        private static JObject ReadBody(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            try { return string.IsNullOrWhiteSpace(request.userMessageContent) ? new JObject() : JObject.Parse(request.userMessageContent); }
            catch (JsonException) { return new JObject(); }
        }

        private Task Reply(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request, object body, HttpStatusCode code) =>
            request.ReturnResponse(JsonConvert.SerializeObject(body), code: code);

        /// <summary>
        /// Klives asks for a Steam login from the page: one Discord prompt and a sign-in request in his Steam app. The
        /// bot otherwise asks only when a sale is waiting for Steam, so a dead login with nothing to sell (live: since
        /// 28 Oct) was never put to him at all.
        /// </summary>
        private async Task SteamLoginRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.MarkUncacheable("cs2 action");
            var profile = automationEnabled ? steamAPIWrapper?.profileWrapper : null;
            if (profile == null)
            {
                await Reply(request, new { error = "Steam logins are only handled where the bot's automation runs (the server)." }, HttpStatusCode.Conflict);
                return;
            }
            if (profile.LoginPromptOpen || profile.InteractiveLoginRunning)
            {
                await Reply(request, new { requested = false, open = true, message = "A login request is already waiting for approval in the Steam app." }, HttpStatusCode.OK);
                return;
            }
            string who = request.user?.Name ?? "Klives";
            await ServiceLog($"{who} asked for a Steam login from the KM page.");
            _ = Task.Run(async () =>
            {
                try
                {
                    bool ok = await profile.RequestInteractiveLoginAsync($"{who} asked from the KM CS2 Arbitrage page.", askedByKlives: true);
                    await ServiceLog(ok ? "Steam login approved; selling on Steam works again." : $"The Steam login asked for from the page did not complete ({profile.SessionProblem ?? profile.LastLoginPromptOutcome ?? "no answer"}).");
                }
                catch (Exception ex) { await ServiceLogError(ex, "Asking for a Steam login from the page failed.", false); }
            }, CancellationToken.None);
            await Reply(request, new { requested = true, message = "Approve the sign-in request in the Steam app (a Discord message explains it)." }, HttpStatusCode.Accepted);
        }

        internal const string IdentitySecretRoutePath = "/cs2arbitragebot/steam/identity-secret";
        internal const string RemoveIdentitySecretRoutePath = IdentitySecretRoutePath + "/remove";

        /// <summary>There from the first moment of the start. Private, and it has no way to return what it keeps.</summary>
        private SteamIdentityVault? identityVault;

        /// <summary>The secret must not end up in OmniDefence's request log, so this goes before the routes exist.</summary>
        internal static void MarkSecretRoutes()
        {
            Omnipotent.Services.KliveAPI.KliveAPI.MarkSecretBodyRoute(IdentitySecretRoutePath);
            Omnipotent.Services.KliveAPI.KliveAPI.MarkSecretBodyRoute(RemoveIdentitySecretRoutePath);
        }

        /// <summary>
        /// An owner session the server made for its own calls. Agents' code can get one, and it looks like Klives's.
        /// </summary>
        internal static bool IsTheServersOwn(Omnipotent.Profiles.Sessions.KMSession? session) => session?.Kind == Omnipotent.Profiles.Sessions.SessionKind.Internal;

        /// <summary>
        /// Klives hands over the Steam identity secret on the CS2 page. It is tried on Steam before it is kept
        /// (<see cref="SteamIdentityVault"/>), and neither the answer, the log nor the Discord message repeats it.
        /// </summary>
        private async Task IdentitySecretRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.MarkUncacheable("cs2 action");
            if (IsTheServersOwn(request.session)) { await Reply(request, new { error = SteamIdentityVault.Refusal }, HttpStatusCode.Forbidden); return; }
            if (!automationEnabled || saleSender is not { } sender || identityVault is not { } vault)
            {
                await Reply(request, new { error = "The Steam identity secret is only used where the bot's automation runs (the server)." }, HttpStatusCode.Conflict);
                return;
            }
            string who = request.user?.Name ?? "Klives";
            var body = ReadBody(request);
            string? Text(string field) => (body[field] as JValue)?.Value as string;
            string change = vault.KeptSecret != null ? "replaced" : "entered";
            bool enabled = engineSettings.AutoSendSales;
            string? note = null;
            SecretEntry outcome;
            string message;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                (outcome, message) = await sender.TakeSecretAsync(Text("secret"), Text("steamId"), enabled, async secret =>
                {
                    // Written down before the change, so that Klives hears of it even if the server stops right after.
                    note = NoteForKlives(SecretMessage(change, who));
                    try { vault.Store(secret); return true; }
                    catch (Exception ex)
                    {
                        await ServiceLogError(ex, "Couldn't save the Steam identity secret.", false);
                        return false;
                    }
                }, limit.Token);
            }
            catch (OperationCanceledException)
            {
                (outcome, message) = (SecretEntry.NotSaved, "Steam took too long to answer, so nothing was saved. Try again in a few minutes.");
            }
            bool saved = outcome is SecretEntry.Works or SecretEntry.SavedUntested;
            if (note != null) outbox!.Withdraw(note);
            if (saved) NoteForKlives(SecretMessage(change, who, outcome, enabled));
            await ServiceLog($"{who} entered a Steam identity secret on the CS2 page: {outcome}.");
            if (saved) await Reply(request, new { saved = true, works = outcome == SecretEntry.Works, message }, HttpStatusCode.OK);
            else await Reply(request, new { error = message }, outcome == SecretEntry.Refused ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.ServiceUnavailable);
            await SendOutboxAsync();
        }

        /// <summary>
        /// One click destroys the secret and its key on the server; sales go back to being sent by hand. It needs nothing but
        /// the vault, so it also works while the bot is starting or can't start.
        /// </summary>
        private async Task RemoveIdentitySecretRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.MarkUncacheable("cs2 action");
            if (IsTheServersOwn(request.session)) { await Reply(request, new { error = SteamIdentityVault.Refusal }, HttpStatusCode.Forbidden); return; }
            string who = request.user?.Name ?? "Klives";
            string note = NoteForKlives(SecretMessage("removed", who));
            bool had = false;
            string? left;
            try { (had, left) = identityVault!.Remove(); }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Couldn't remove the Steam identity secret.", false);
                left = "the server ran into an error";
            }
            // Asks Steam nothing: there is no secret to try.
            if (identityVault!.KeptSecret == null && saleSender is { } sender) await sender.RefreshStatusAsync(engineSettings.AutoSendSales, CancellationToken.None);
            if (left != null)
            {
                outbox!.Withdraw(note);
                NoteForKlives(("CS2 Arbitrage — the Steam identity secret couldn't be removed completely", $"{who} tried to remove it on the CS2 page: {left}. Try again; to be sure, remove the authenticator in the Steam app, which makes every copy of the secret useless."));
                await ServiceLogError($"{who} tried to remove the Steam identity secret: {left}.", false);
                await Reply(request, new { error = $"It couldn't be removed completely: {left}. Try again; to be sure, remove the authenticator in the Steam app." }, HttpStatusCode.ServiceUnavailable);
            }
            else
            {
                if (!had) outbox!.Withdraw(note);
                else await ServiceLog($"{who} removed the Steam identity secret from the server.");
                await Reply(request, new { removed = had, message = had ? "The secret and its key are gone from the server. Sold items have to be sent by hand again." : "There was no secret on the server." }, HttpStatusCode.OK);
            }
            await SendOutboxAsync();
        }

        private string NoteForKlives((string Title, string Message) note) => outbox!.Add(note.Title, note.Message);

        /// <summary>What Klives hears when the secret changes: enough to notice that it was someone else. Pure.</summary>
        /// <param name="outcome">What Steam said about a new one; null while that isn't known.</param>
        /// <param name="sendingOn">Whether sending sold items is switched on.</param>
        internal static (string Title, string Message) SecretMessage(string change, string who, SecretEntry? outcome = null, bool sendingOn = true) =>
            ($"CS2 Arbitrage — the Steam identity secret was {change}",
             $"By {who}, on the CS2 page. " + (change == "removed" ? "The bot can no longer confirm trades, so sold items have to be sent by hand."
                 : outcome != SecretEntry.Works ? "The bot confirms nothing with it until Steam has accepted it."
                 : sendingOn ? "The bot can now confirm the trades of sold items by itself, and tells you about each one."
                 : "Steam accepted it. Sending sold items is switched off in the bot's settings, so it isn't used until that is on.")
             + "\nIf this wasn't you: remove the authenticator in the Steam app, which makes every copy of the secret useless, and change your Steam and KM passwords.");

        private PurchasedListing? FindPosition(JObject body)
        {
            string id = body.Value<string>("id") ?? "";
            return string.IsNullOrEmpty(id) ? null : scanalytics.PurchasesSnapshot().FirstOrDefault(p => p.CSFloatListingID == id);
        }

        /// <summary>Asks CSFloat now what became of a relist and settles the position if it is no longer live.</summary>
        private async Task RecheckPositionRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.MarkUncacheable("cs2 action");
            var p = FindPosition(ReadBody(request));
            if (p == null) { await Reply(request, new { error = "No position with that id." }, HttpStatusCode.NotFound); return; }
            if (p.CurrentStrategicStage != StrategicStages.WaitingForCSFloatResale || string.IsNullOrEmpty(p.CSFloatResaleListingID))
            {
                await Reply(request, new { error = "Only a position relisted on CSFloat can be checked there." }, HttpStatusCode.Conflict);
                return;
            }
            if (SaleSender.IsBeingDelivered(p))
            {
                await Reply(request, new { outcome = "unchanged", message = "It has a buyer, and the bot follows that trade: it closes by itself once CSFloat pays out. If that never happens, close the position by hand.", stage = p.CurrentStrategicStage.ToString(), lastTradeState = p.LastTradeState }, HttpStatusCode.OK);
                return;
            }
            if (!reviewsInFlight.TryAdd(p.CSFloatListingID, 0))
            {
                await Reply(request, new { error = "A review of this relist is running right now; try again in a moment." }, HttpStatusCode.Conflict);
                return;
            }
            try
            {
                // Checked after the review claim: a review hands its withdrawal over to a background sale before it lets
                // go, and settling the relist while that takes the unit to Steam would close the position as gone.
                if (salesInFlight.ContainsKey(p.CSFloatListingID))
                {
                    await Reply(request, new { error = "The bot is selling this position right now; try again in a moment." }, HttpStatusCode.Conflict);
                    return;
                }
                string? outcome = await Exits!.SettleRelistAsync(p, DateTime.UtcNow, cancellationToken.Token);
                string message = outcome switch
                {
                    null => p.LastTradeState == "resale:listed" || p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale
                        ? "CSFloat still shows the listing as live (or couldn't be read); nothing changed."
                        : "Nothing changed.",
                    "sold" => "CSFloat shows it sold; its trade isn't among the recent trades. Send it from CSFloat's Trades page if it's waiting.",
                    "completed" => "Sold and delivered: the position is closed with the profit worked out from the listing price.",
                    "relist-gone" => "The listing is no longer up and the unit is still in the inventory: the bot will decide its exit again.",
                    _ => "The listing is gone and so is the unit: the position is closed.",
                };
                await Reply(request, new { outcome = outcome ?? "unchanged", message, stage = p.CurrentStrategicStage.ToString(), lastTradeState = p.LastTradeState }, HttpStatusCode.OK);
            }
            finally { reviewsInFlight.TryRemove(p.CSFloatListingID, out _); }
        }

        /// <summary>
        /// Closes a position Klives settled himself. With a sale price (USD cents on CSFloat) it is recorded as completed
        /// with that result; without one it is closed as having left the bot (no result). The note says who closed it.
        /// </summary>
        private async Task ClosePositionRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.MarkUncacheable("cs2 action");
            var body = ReadBody(request);
            var p = FindPosition(body);
            if (p == null) { await Reply(request, new { error = "No position with that id." }, HttpStatusCode.NotFound); return; }
            if (!IsOpen(p)) { await Reply(request, new { error = "That position is already closed." }, HttpStatusCode.Conflict); return; }
            if (salesInFlight.ContainsKey(p.CSFloatListingID) || reviewsInFlight.ContainsKey(p.CSFloatListingID))
            {
                await Reply(request, new { error = "The bot is selling or reviewing this position right now; try again in a moment." }, HttpStatusCode.Conflict);
                return;
            }
            int? soldCents = body["soldForCents"]?.Type is JTokenType.Integer or JTokenType.Float ? (int?)Math.Round(body.Value<double>("soldForCents")) : null;
            if (soldCents is <= 0 or > 10_000_000) { await Reply(request, new { error = "soldForCents must be a positive price in US cents." }, HttpStatusCode.BadRequest); return; }
            string note = (body.Value<string>("note") ?? "").Trim();
            if (note.Length > 300) note = note[..300];
            string who = request.user?.Name ?? "Klives";
            DateTime now = DateTime.UtcNow;
            string summary = ClosePositionByHand(p, soldCents, note, who, now, ExchangeRate ?? 0, csfloatAccountInformation?.Fee is double fee and > 0 and < 0.5 ? fee : engineSettings.Exit.SellerFee);
            await scanalytics.UpdatePurchasedListing(p);
            await ServiceLog($"{who} closed the position {p.ItemMarketHashName} ({p.CSFloatListingID}) by hand: {summary}");
            await Reply(request, new { closed = true, stage = p.CurrentStrategicStage.ToString(), message = summary }, HttpStatusCode.OK);
        }

        /// <summary>Applies a by-hand close (pure apart from the position; unit-tested).</summary>
        internal static string ClosePositionByHand(PurchasedListing p, int? soldForCents, string note, string who, DateTime nowUtc, double gbpPerUsd, double sellerFee)
        {
            string summary;
            if (soldForCents is int cents)
            {
                double netPounds = ArbitrageMath.CSFloatNetProceedsCents(cents, sellerFee) * gbpPerUsd / 100.0;
                double costPounds = p.PurchaseCostPence > 0 ? p.PurchaseCostPence / 100.0 : p.comparison?.CSFloatListing.PriceInPounds ?? 0;
                if (gbpPerUsd > 0)
                {
                    p.ActualAbsoluteProfitInPounds = (float)(netPounds - costPounds);
                    p.ActualAbsoluteProfitInPence = (float)Math.Round((netPounds - costPounds) * 100);
                    p.ActualProfitPercentage = costPounds > 0 ? (float)((netPounds / costPounds - 1) * 100) : 0;
                }
                p.CSFloatResalePriceCents = cents;
                p.TimeOfCollectedRevenue = nowUtc;
                if (p.ResaleSoldAtUtc == default) p.ResaleSoldAtUtc = nowUtc;
                p.LastTradeState = "closed:sold";
                p.CurrentStrategicStage = StrategicStages.StrategyCompleted;
                summary = $"sold for ${cents / 100.0:F2}" + (gbpPerUsd > 0 ? $" (profit £{p.ActualAbsoluteProfitInPounds:F2})" : "");
            }
            else
            {
                p.LastTradeState = "closed:gone";
                p.CurrentStrategicStage = StrategicStages.LeftInventory;
                summary = "closed with no recorded result";
            }
            p.WaitingForSteamLoginSinceUtc = default;
            string line = $"Closed by hand by {who} {nowUtc:u}: {summary}" + (string.IsNullOrEmpty(note) ? "." : $" — {note}");
            p.Notes = string.IsNullOrEmpty(p.Notes) ? line : p.Notes + Environment.NewLine + line;
            return summary;
        }

        private async Task BalanceHistoryRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.NoteTimeBucket(TimeSpan.FromMinutes(5));
            var snapshot = Volatile.Read(ref balanceHistorySnapshot);
            if (snapshot == null || DateTime.UtcNow - snapshot.GeneratedAtUtc > TimeSpan.FromMinutes(5))
            {
                snapshot = new JsonSnapshot { GeneratedAtUtc = DateTime.UtcNow, Json = JsonConvert.SerializeObject(await scanalytics.GetAllLogsOfCSFloatAndSteamBalance()) };
                Volatile.Write(ref balanceHistorySnapshot, snapshot);
            }
            await request.ReturnResponse(snapshot.Json!, code: HttpStatusCode.OK);
        }

        private async Task StatusRoute(Omnipotent.Services.KliveAPI.KliveAPI.UserRequest request)
        {
            CacheDeps.MarkUncacheable("cs2 live status");
            bool ready = initialised.Task.IsCompletedSuccessfully;
            var market = ready ? steamAPIWrapper.Market : null;
            var aggregate = ready ? scanalytics.SnapshotAggregate() : null;
            var purchases = ready ? scanalytics.PurchasesSnapshot() : new List<PurchasedListing>();
            var payload = new
            {
                startupState,
                automationEnabled,
                startupMs = startupClock.ElapsedMilliseconds,
                settings = ready ? engineSettings : null,
                exchangeRateGbpPerUsd = ExchangeRate,
                conversion = new
                {
                    coefficient = CurrentConversionCoefficient,
                    computedAtUtc = CurrentConversionModel?.ComputedAtUtc,
                    basis = CurrentConversionModel?.Basis ?? "default (no model computed yet)",
                    topConverters = CurrentConversionModel?.Converters.Take(8).Select(c => new { c.MarketHashName, c.Coefficient, c.CSFloatSales7d, c.WeeklyCapacityPence, c.VerifiedBySales }),
                },
                balances = new
                {
                    csfloatUsd = csfloatAccountInformation?.BalanceInCents / 100.0,
                    csfloatGbp = csfloatAccountInformation?.BalanceInPounds,
                    csfloatFetchedUtc = balanceFetchedUtc == DateTime.MinValue ? (DateTime?)null : balanceFetchedUtc,
                    steamGbp = steamBalance?.TotalBalanceInPounds,
                },
                engine = Engine?.GetStatus(),
                buying = ready ? BuyingDiagnosis.From(CurrentBuyingFacts(), DateTime.UtcNow) : null,
                csfloatRateLimits = ready ? csFloatWrapper.RateLimits.Snapshot() : null,
                steam = market == null ? null : new
                {
                    market.Requests, market.Successes, market.Failures, market.FallbackUses, market.CacheHits,
                    market.ConsecutiveFailures, market.LastSuccessUtc, market.LastFailureUtc, market.LastError,
                    cachedBooks = market.CachedCount,
                    misses = market.Misses,
                    missSkips = market.MissSkips,
                    knownMisses = market.KnownMisses,
                    backedOff = market.BackedOffItems(5).Select(m => new { name = m.Name, untilUtc = m.UntilUtc, misses = m.Count }),
                    pacerIntervalMs = market.Pacer.CurrentInterval.TotalMilliseconds,
                    pacerQueue = market.Pacer.QueueLength,
                    pacerPausedUntilUtc = market.Pacer.PausedUntilUtc > DateTime.UtcNow ? market.Pacer.PausedUntilUtc : (DateTime?)null,
                },
                bulkSteamPrices = new { referencePrices.Count, referencePrices.LoadedAtUtc, referencePrices.LastError },
                trades = new
                {
                    lastPollUtc = lastTradePollUtc,
                    lastError = lastTradePollError,
                    pollRunningSinceUtc = tradePollInFlight is { IsCompleted: false } ? tradePollStartedUtc : (DateTime?)null,
                    sellerSideUtc = lastSellerTradesUtc == default ? (DateTime?)null : lastSellerTradesUtc,
                    sellerSideError = lastSellerTradesError,
                },
                steamSecretKept = identityVault?.KeptSecret != null, // that there is one, never which; also while the bot is starting
                sending = SendingNow is not { } sending ? null : new
                {
                    state = sending.State.ToString(),
                    problem = sending.Problem,
                    checkedUtc = sending.CheckedUtc,
                    lastSent = purchases.Where(p => p.DeliveryConfirmedUtc != default).OrderByDescending(p => p.DeliveryConfirmedUtc)
                        .Select(p => new { name = p.ItemMarketHashName, atUtc = p.DeliveryConfirmedUtc }).FirstOrDefault(),
                },
                startupSteps = StartupStepsSnapshot().Select(s => new { step = s.Step, ms = s.Ms }),
                // The Discord alerts the bot sent (last 31 days, newest first): each standing one is sent once per cooldown.
                alerts = alertLedger.Recent(10).Select(a => new { key = PublicAlertKey(a.Key), atUtc = a.AtUtc, title = a.Title }),
                steamSession = !ready || steamAPIWrapper?.profileWrapper is not { } profile ? null : new
                {
                    problem = profile.SessionProblem,
                    needsApproval = profile.SessionNeedsApproval,
                    approvalEndsUtc = profile.ApprovalEndsUtc,
                    problemSinceUtc = profile.SessionProblemSinceUtc,
                    lastWorkedUtc = profile.SessionOkUtc,
                    checkedUtc = profile.SessionCheckedUtc,
                    loginPromptOpen = profile.LoginPromptOpen || profile.InteractiveLoginRunning,
                    lastLoginPromptUtc = profile.LastLoginPromptUtc,
                    lastLoginPromptOutcome = profile.LastLoginPromptOutcome,
                    refreshTokenRejectedUtc = profile.RefreshTokenRejectedUtc,
                },
                inventoryCheck = new
                {
                    lastCheckUtc = lastInventoryCheckUtc == default ? (DateTime?)null : lastInventoryCheckUtc,
                    lastOkUtc = lastInventoryCheckOkUtc == default ? (DateTime?)null : lastInventoryCheckOkUtc,
                },
                exitModel = !ready ? null : new
                {
                    settings = engineSettings.Exit,
                    autoManageRelists = engineSettings.AutoManageRelists,
                    locks = CurrentExitEnvironmentSummary(),
                    market = marketModel.Describe(),
                    calibration = CurrentExitCalibration,
                    signals = new { exitSignals.Fetches, exitSignals.CacheHits, exitSignals.SkippedForBudget },
                },
                positions = purchases.Where(IsOpen).Select(p => new
                {
                    p.ItemMarketHashName, p.CSFloatListingID, stage = p.CurrentStrategicStage.ToString(), p.PlannedExit, p.PredictedTimeToBeResoldOnSteam, p.LastTradeState,
                    relist = p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale
                        ? new
                        {
                            priceCents = p.CSFloatResalePriceCents, listedUtc = p.ListedOnCSFloatAtUtc, p.RelistRepriceCount, expectedDaysToSell = p.RelistBaseDaysToSell,
                            p.RelistModelExposure, totalExposure = p.RelistTotalExposure, nextReviewUtc = p.NextExitReviewUtc, listingId = p.CSFloatResaleListingID,
                            soldUtc = p.ResaleSoldAtUtc == default ? (DateTime?)null : p.ResaleSoldAtUtc,
                            overdue = p.ResaleSoldAtUtc == default && p.RelistTotalExposure >= ExitManager.OverdueExpectedSales,
                            // Of the sale that is open now, not of an earlier one of the same listing.
                            sentUtc = p.DeliveryConfirmedUtc == default || p.DeliveryTradeId != p.ResaleTradeId ? (DateTime?)null : p.DeliveryConfirmedUtc,
                            buyerAcceptedUtc = p.DeliveryAcceptedUtc == default || p.DeliveryTradeId != p.ResaleTradeId ? (DateTime?)null : p.DeliveryAcceptedUtc,
                            sendProblem = string.IsNullOrEmpty(p.DeliveryProblem) || p.DeliveryHelp == DeliveryHelp.Nothing ? null : p.DeliveryProblem,
                            botSends = engineSettings.AutoSendSales && SendingNow?.State == SaleSendingState.Ready && string.IsNullOrEmpty(p.DeliveryProblem),
                        }
                        : null,
                    saleDeferrals = p.SaleDeferrals,
                    saleAttempts = p.SaleAttempts,
                    lastSaleFailure = string.IsNullOrEmpty(p.LastSaleFailure) ? null : p.LastSaleFailure,
                    autoSelling = p.CurrentStrategicStage != StrategicStages.JustRetrieved || IsAutoSellable(p, DateTime.UtcNow),
                    waitingForSteamLoginSinceUtc = p.WaitingForSteamLoginSinceUtc == default ? (DateTime?)null : p.WaitingForSteamLoginSinceUtc,
                    missingFromInventorySinceUtc = p.MissingFromInventorySinceUtc == default ? (DateTime?)null : p.MissingFromInventorySinceUtc,
                    lastDecision = p.ExitHistory?.LastOrDefault() ?? p.PurchasePlan,
                }),
                totals = aggregate == null ? null : new { aggregate.TotalEvaluated, aggregate.QualifiedOpportunities, aggregate.PurchaseAttempts, aggregate.Purchases, aggregate.HighestRoi, aggregate.HighestRoiItem },
                legacyFilesOnDisk = Interlocked.Read(ref legacyFilesOnDisk),
            };
            await request.ReturnResponse(JsonConvert.SerializeObject(payload), code: HttpStatusCode.OK);
        }
    }
}
