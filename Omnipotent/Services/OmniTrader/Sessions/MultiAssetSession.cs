using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Strategy;
using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>
    /// Live counterpart of <see cref="Backtesting.BacktestSession"/>'s portfolio core: drives a
    /// cross-sectional (multi-asset) strategy over a dynamically-resolved universe, or over the fixed
    /// basket the strategy declares, in PAPER (against the portfolio-mode <see cref="SimulatedOrderRouter"/>)
    /// or real-money LIVE (per-symbol Kraken orders).
    /// <para>Bar stepping is REST-poll driven (robust — it advances even when websockets are blocked),
    /// mirroring the backtest's deterministic stepping. A fast tick poll keeps live marks fresh. A dynamic
    /// universe is re-resolved periodically; a basket never changes. Live starts disarmed and routes through
    /// a per-order risk check; live positions and cash move only on the fills the venue reports, which feed
    /// the daily-loss cap. Brackets (TP/SL) are engine-managed in paper; in live the venue holds one leg
    /// (Kraken close order) and <see cref="LiveOrderDesk"/> runs the other.</para>
    /// </summary>
    public sealed class MultiAssetSession : ILiveSession, IAsyncDisposable
    {
        public string DeploymentId { get; }
        public DeploymentConfig Config { get; }
        public TradingStrategy Strategy { get; }
        public SessionMode Mode { get; }
        public bool IsArmed { get; private set; }

        private readonly MarketDataRouter marketData;
        private readonly BinanceUniverseProvider universeProvider;
        private readonly IOrderRouter? exchange;          // null for paper
        private readonly OrderRepository orderRepo;
        private readonly FillRepository fillRepo;
        private readonly EquityRepository equityRepo;
        private readonly DeploymentRepository deploymentRepo;
        private readonly PaperBookStore? books;
        private readonly RiskGate risk;
        private readonly Action<string> log;
        private readonly Action<string, Exception?> err;

        private readonly UniverseSpec spec;
        /// <summary>The fixed symbols of a basket strategy; null for a dynamic top-N universe.</summary>
        private readonly IReadOnlyList<string>? basket;
        private readonly StrategyContext context;

        // Paper book.
        private readonly SimulatedOrderRouter.State? simState;
        private readonly SimulatedOrderRouter? router;
        // Live book, moved only by the fills the venue reports (the desk polls them). It used to move at the
        // mark the moment any order was accepted, limits included, with no fee, and was never reconciled.
        private decimal liveQuote;
        private readonly ConcurrentDictionary<string, decimal> livePositions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, LiveLedger> liveBooks = new(StringComparer.OrdinalIgnoreCase);
        private readonly LiveOrderDesk? desk;
        private readonly LiveBookKeeper? keeper;

        /// <summary>Price for sizing an order in a symbol with no bars yet; null uses the market data router (tests replace it).</summary>
        internal Func<string, CancellationToken, Task<decimal>>? PriceSource { get; set; }
        public string? FlattenFailure { get; private set; }

        // Written by the step loop and the 5 s tick loop, read by the health check's Pulse.
        private readonly ConcurrentDictionary<string, List<OHLCCandle>> histories = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, decimal> marks = new(StringComparer.OrdinalIgnoreCase);
        private volatile List<string> universe = new();
        private DateTime lastBarTs;
        private DateTime lastUniverseResolve;

        private CancellationTokenSource? cts;
        private Task? loopTask;
        private bool isRunning;

        // Pulse for the health check.
        private readonly DateTime startedUtc = DateTime.UtcNow;
        private DateTime? lastBarSeenUtc;
        private int barsThisRun;
        private readonly int barsBefore;
        private readonly SessionErrors errors = new();

        // Market orders can fill inside PlaceOrderAsync (SignalClose), before the order row exists; their
        // fills wait here until it does (see PaperSession).
        private int placing;
        private readonly Queue<FillEvent> deferredFills = new();

        public const int PreloadBars = 400;

        public MultiAssetSession(
            string deploymentId, DeploymentConfig config, TradingStrategy strategy, SessionMode mode,
            MarketDataRouter marketData, BinanceUniverseProvider universeProvider, IOrderRouter? exchange,
            OrderRepository orderRepo, FillRepository fillRepo, EquityRepository equityRepo, DeploymentRepository deploymentRepo,
            Action<string> log, Action<string, Exception?> err, decimal? startingQuote = null,
            IReadOnlyList<string>? basket = null, PaperBookStore? books = null, PaperBook? restore = null,
            LiveBookStore? liveBooks = null, LiveBook? restoreLive = null)
        {
            DeploymentId = deploymentId;
            Config = config;
            Strategy = strategy;
            Mode = mode;
            this.marketData = marketData;
            this.universeProvider = universeProvider;
            this.exchange = exchange;
            this.orderRepo = orderRepo;
            this.fillRepo = fillRepo;
            this.equityRepo = equityRepo;
            this.deploymentRepo = deploymentRepo;
            this.books = books;
            this.log = log;
            this.err = (m, e) => { errors.Note(e == null ? m : $"{m}: {e.Message}"); err(m, e); };
            this.risk = new RiskGate(config.Caps ?? new RiskCaps());
            this.basket = basket is { Count: > 0 }
                ? basket.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : null;
            // A basket clocks off its first symbol, as the backtest does (PreparedData.RegimeSymbol = Primary).
            spec = this.basket != null
                ? new UniverseSpec { TopN = this.basket.Count, RegimeSymbol = this.basket[0] }
                : strategy.DeclareSymbols().Universe ?? new UniverseSpec();
            liveQuote = startingQuote ?? config.InitialQuoteBalance;
            if (mode == SessionMode.Live && exchange != null)
            {
                desk = new LiveOrderDesk(deploymentId, exchange, orderRepo, fillRepo, log, this.err);
                if (restoreLive != null)
                {
                    liveQuote = restoreLive.Quote;
                    foreach (var p in restoreLive.Positions.Values.Where(p => p.Qty != 0m))
                    {
                        this.liveBooks[p.Symbol] = new LiveLedger(0m, p.Qty, LiveBook.ToPosition(p));
                        livePositions[p.Symbol] = p.Qty;
                    }
                    desk.Restore(restoreLive.Desk);
                    Unverified = restoreLive.HasExposure;
                }
                if (liveBooks != null)
                {
                    keeper = new LiveBookKeeper(liveBooks, CaptureBook, (m, e) => this.err($"[{deploymentId}] {m}", e));
                    desk.Persist = keeper.SaveAsync;
                    desk.PersistWithRow = keeper.SaveWithAsync;
                }
            }

            if (mode == SessionMode.Paper)
            {
                simState = new SimulatedOrderRouter.State
                {
                    PortfolioMode = true,
                    QuoteBalance = startingQuote ?? config.InitialQuoteBalance,
                    FeeFraction = config.FeeFraction,
                    SlippageFraction = config.SlippageFraction,
                    Leverage = config.Margin.ClampedLeverage,
                    LiquidationMarginLevel = config.Margin.LiquidationMarginLevel,
                    BorrowAnnualRate = config.Margin.BorrowAnnualRate,
                    OpeningFeeFraction = config.Margin.OpeningFeeFraction,
                    SecondsPerBar = (int)config.Interval * 60,
                    Execution = config.Execution ?? ExecutionTiming.SignalClose,
                };
                if (restore != null)
                {
                    restore.ApplyTo(simState);
                    barsBefore = restore.Bars;
                }
                router = new SimulatedOrderRouter(simState, OnPaperFillAsync, m => log($"[{deploymentId}] {m}"));
            }

            var host = new StrategyHost(
                deploymentId, mode, spec.RegimeSymbol, config.Interval,
                SubmitOrderAsync, CancelByIntentAsync,
                () => null, () => Mode == SessionMode.Paper ? simState!.QuoteBalance : liveQuote, () => 0m,
                m => log($"[{deploymentId}] {m}"), (m, e) => this.err($"[{deploymentId}] {m}", e),
                config.Margin.ClampedLeverage,
                portfolioPositionsFunc: PortfolioPositions,
                equityFunc: Equity,
                workingOrdersFunc: () => simState != null ? simState.PendingMarket.Concat(simState.OpenOrders).ToList()
                    : desk?.WorkingOrders() ?? Array.Empty<OrderIntent>());
            context = new StrategyContext { Host = host };
            strategy.Attach(context);
        }

        public bool IsBasket => basket != null;
        public IReadOnlyList<string> Universe => universe;

        // Counted, so an arm that was still being checked when a disarm came does not undo it.
        private readonly object armLock = new();
        private int disarms;
        public int Disarms { get { lock (armLock) return disarms; } }
        public void Arm() { lock (armLock) { IsArmed = true; risk.Reset(); desk?.ForgetClosing(); } }
        public bool ArmUnlessDisarmedSince(int seen) { lock (armLock) { if (disarms != seen) return false; Arm(); return true; } }
        public void Disarm() { lock (armLock) { disarms++; IsArmed = false; } }

        public SessionPulse Pulse()
        {
            var (count, last, lastUtc) = errors.Read();
            return new SessionPulse
            {
                Kind = basket != null ? "basket" : "universe",
                StartedUtc = startedUtc,
                LastBarUtc = lastBarTs == default ? null : lastBarTs,
                LastBarSeenUtc = lastBarSeenUtc,
                BarsThisRun = barsThisRun,
                BarsTotal = barsBefore + barsThisRun,
                SymbolsTracked = histories.Count(h => h.Value.Count > 0),
                Errors = count,
                LastError = last,
                LastErrorUtc = lastUtc,
            };
        }

        public decimal Equity()
        {
            if (Mode == SessionMode.Paper) return simState!.PortfolioEquity();
            decimal eq = liveQuote;
            foreach (var kv in livePositions) eq += kv.Value * Mark(kv.Key);
            return eq;
        }

        public IReadOnlyDictionary<string, decimal> PortfolioPositions()
        {
            if (Mode == SessionMode.Paper) return simState!.NonZeroPositions();
            var d = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in livePositions) if (kv.Value != 0m) d[kv.Key] = kv.Value;
            return d;
        }

        // ── the saved live book, and checking it after a restart ─────────────────

        public decimal Leverage => Config.Margin.ClampedLeverage;
        public IReadOnlyDictionary<string, decimal> Holdings => PortfolioPositions();
        public bool HasOpenOrders => desk?.HasWork == true;
        public string? LeftBehind => desk?.LeftBehind;
        public bool StillClosing => desk?.StillClosing(Holdings) == true;
        public int UnknownOrders => desk?.UnknownCount ?? 0;
        public bool Unverified { get; private set; }
        public void MarkVerified() => Unverified = false;
        public Func<CancellationToken, Task<string?>>? Verify { get; set; }
        public Task ReconcileFillsAsync(CancellationToken ct) => desk?.ReconcileAsync(BookLiveFillAsync, ct) ?? Task.CompletedTask;
        public int AdoptUnknownRows(IEnumerable<OrderRecord> rows, DateTime savedUtc)
        {
            int adopted = desk?.AdoptUnknownRows(rows, savedUtc) ?? 0;
            if (adopted > 0) Unverified = true;
            return adopted;
        }

        LiveBook ILiveSession.CaptureBook() => CaptureBook();
        internal LiveBook CaptureBook()
        {
            lock (desk!.BookLock)
            {
                var book = new LiveBook { DeploymentId = DeploymentId, Quote = liveQuote, Desk = desk.Capture() };
                foreach (var (symbol, held) in liveBooks)
                    if (held.Position is { Qty: not 0m } p) book.Positions[symbol] = LiveBook.Copy(p);
                return book;
            }
        }

        private void WriteOff(string symbol, decimal missing)
        {
            lock (desk!.BookLock)
            {
                if (!liveBooks.TryGetValue(symbol, out var held)) return;
                held.WriteOff(missing);
                livePositions[symbol] = held.BaseBalance;
            }
        }

        private decimal Mark(string symbol) => marks.TryGetValue(symbol, out var m) ? m : 0m;

        public async Task StartAsync(CancellationToken externalToken = default)
        {
            if (isRunning) return;
            isRunning = true;
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            if (keeper != null) await keeper.SaveAsync();

            try { await ResolveUniverseAsync(cts.Token); } catch (Exception ex) { err($"[{DeploymentId}] universe resolve failed", ex); }
            try { await PreloadAsync(cts.Token); } catch (Exception ex) { err($"[{DeploymentId}] preload failed", ex); }
            try { await Strategy.OnStart(cts.Token); } catch (Exception ex) { err($"[{DeploymentId}] OnStart failed", ex); }

            loopTask = Task.Run(() => RunLoopAsync(cts.Token));
        }

        public async Task StopAsync()
        {
            if (!isRunning) return;
            isRunning = false;
            Disarm();
            cts?.Cancel();
            if (loopTask != null) { try { await loopTask; } catch { } }
            try { await Strategy.OnStop(CancellationToken.None); } catch { }
            try { await deploymentRepo.UpdateEquityAsync(DeploymentId, Equity()); } catch { }
            await SaveBookAsync(CancellationToken.None);
        }

        internal async Task ResolveUniverseAsync(CancellationToken ct)
        {
            if (basket != null)
            {
                // A basket trades exactly what the strategy names. This used to resolve Binance's top-N
                // coins for every multi-asset session, so an ETF basket would have been handed crypto.
                universe = basket.ToList();
                lastUniverseResolve = DateTime.UtcNow;
                return;
            }
            var resolved = await universeProvider.ResolveUniverseAsync(spec.TopN, ct);
            if (!resolved.Contains(spec.RegimeSymbol, StringComparer.OrdinalIgnoreCase)) resolved.Add(spec.RegimeSymbol);
            universe = resolved;
            lastUniverseResolve = DateTime.UtcNow;
            log($"[{DeploymentId}] universe resolved: {resolved.Count} symbols.");
        }

        private async Task PreloadAsync(CancellationToken ct)
        {
            var loaded = new Dictionary<string, IReadOnlyList<OHLCCandle>>(StringComparer.OrdinalIgnoreCase);
            int bars = Math.Clamp(Config.HistoryBars ?? PreloadBars, 50, 3000);
            foreach (var sym in universe)
            {
                ct.ThrowIfCancellationRequested();
                try { loaded[sym] = await marketData.GetHistoricalCandlesAsync(sym, Config.Interval, bars, ct); }
                catch (Exception ex) { err($"[{DeploymentId}] preload {sym} failed", ex); }
            }
            Seed(loaded);
            log($"[{DeploymentId}] preloaded {Config.Interval} history for {loaded.Count(l => l.Value.Count > 0)} of {universe.Count} symbol(s).");
        }

        /// <summary>Load closed history without dispatching it (preload; tests).</summary>
        internal void Seed(IReadOnlyDictionary<string, IReadOnlyList<OHLCCandle>> loaded)
        {
            foreach (var (sym, bars) in loaded)
            {
                histories[sym] = bars.Select(ToUsdVolume).ToList();
                if (histories[sym].Count > 0) marks[sym] = histories[sym][^1].Close;
            }
            if (universe.Count == 0) universe = loaded.Keys.ToList();
            // Clock off the regime symbol's latest bar.
            if (histories.TryGetValue(spec.RegimeSymbol, out var rh) && rh.Count > 0)
                lastBarTs = rh[^1].Timestamp;
        }

        // Convert a candle's base volume into approximate USD quote volume (×close) so the momentum
        // liquidity filter and volume ranking see USD, matching the backtest's universe data.
        private static OHLCCandle ToUsdVolume(OHLCCandle c)
            => new(c.Timestamp, c.Open, c.High, c.Low, c.Close, c.Volume * c.Close);

        private async Task RunLoopAsync(CancellationToken ct)
        {
            SessionManager.NameWork(Config, Strategy);
            int barSeconds = (int)Config.Interval * 60;
            var step = TimeSpan.FromSeconds(Math.Clamp(barSeconds / 6.0, 20, 600));
            var tickTask = Task.Run(() => TickLoopAsync(ct), ct);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try { await StepAsync(ct); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { err($"[{DeploymentId}] step error", ex); }
                    try { await Task.Delay(step, ct); } catch { break; }
                }
            }
            finally { try { await tickTask; } catch { } }
        }

        private async Task TickLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Refresh the regime mark cheaply for the live equity/chart.
                    decimal px = await marketData.GetLatestPriceAsync(spec.RegimeSymbol, ct);
                    if (px > 0m) marks[spec.RegimeSymbol] = px;
                }
                catch { }
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch { break; }
            }
        }

        private async Task StepAsync(CancellationToken ct)
        {
            // Periodically re-resolve the universe (new listings / volume shifts).
            if ((DateTime.UtcNow - lastUniverseResolve) > TimeSpan.FromHours(6))
            {
                try { await ResolveUniverseAsync(ct); } catch { }
            }

            // Pull the latest candles for every universe symbol.
            var latest = new Dictionary<string, IReadOnlyList<OHLCCandle>>(StringComparer.OrdinalIgnoreCase);
            foreach (var sym in universe.ToList())
            {
                try { latest[sym] = await marketData.GetHistoricalCandlesAsync(sym, Config.Interval, 3, ct); }
                catch { /* skip this symbol this step */ }
            }
            await IngestAsync(latest, ct);
            if (Mode == SessionMode.Live) await TendLiveAsync(ct);
        }

        /// <summary>Live upkeep each step: book fills, run bracket legs, honour the firm's emergency controls
        /// and the daily-loss cap (which only real fills can trip).</summary>
        internal async Task TendLiveAsync(CancellationToken ct)
        {
            if (desk == null) return;
            await desk.ReconcileAsync(BookLiveFillAsync, ct);
            // Nothing is sold on the word of a restored book that Kraken has not borne out yet; the stops there still rest.
            if (Unverified && Verify != null && await Verify(ct) == null) MarkVerified();
            try
            {
                if (!Unverified) await desk.ManageBracketsAsync(sym => histories.TryGetValue(sym, out var h) && h.Count > 0 ? (OHLCCandle?)h[^1] : null,
                    Config.Interval, sym => livePositions.TryGetValue(sym, out var q) ? q : 0m, WithLeverage, BookLiveFillAsync, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { err($"[{DeploymentId}] bracket management failed", ex); }

            await desk.WatchClosingAsync(Holdings, deploymentRepo);
            await HonourFirmBlockAsync();

            if (risk.Tripped && IsArmed)
            {
                err($"[{DeploymentId}] RiskGate tripped: {risk.TripReason}", null);
                Disarm();
                bool flat = true;
                try { await FlattenAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { flat = false; }
                try
                {
                    if (flat) await deploymentRepo.SetPausedAsync(DeploymentId, DateTime.UtcNow, ct);
                    else await deploymentRepo.UpdateStatusAsync(DeploymentId, DeploymentStatus.Errored,
                        $"RiskGate tripped ({risk.TripReason}) and the flatten failed; positions may still be open: {FlattenFailure}", ct);
                }
                catch (Exception ex) { err($"[{DeploymentId}] could not record the trip", ex); }
            }
        }

        // A covering kill switch or safe mode set by hand stops this deployment: disarm, say so and record the
        // pause. Asked before every live order and on every step; returns the reason when it blocks.
        private async Task<string?> HonourFirmBlockAsync()
        {
            string? reason = LiveOrderGate.BlockReason(DeploymentId, Config.StrategyClass);
            if (reason == null || !IsArmed) return reason;
            Disarm();
            err($"[{DeploymentId}] disarmed: {reason}", null);
            try { await deploymentRepo.SetPausedAsync(DeploymentId, DateTime.UtcNow, CancellationToken.None); } catch (Exception ex) { err($"[{DeploymentId}] could not record the pause", ex); }
            await LiveOrderGate.ReportDisarmedAsync(DeploymentId, Config.StrategyClass, reason, PortfolioPositions(), desk?.HasWork == true);
            return reason;
        }

        /// <summary>Live only: cancel everything resting and close every held symbol at market. Throws
        /// <see cref="LiveFlattenException"/> (after logging and alerting) when that could not be shown done.</summary>
        public async Task FlattenAsync(CancellationToken ct = default)
        {
            if (desk == null) return;
            try
            {
                await desk.FlattenAsync(() => PortfolioPositions(), WithLeverage, BookLiveFillAsync, ct, WriteOff);
                FlattenFailure = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                FlattenFailure = ex.Message;
                err($"[{DeploymentId}] flatten failed; live positions may still be open: {ex.Message}", ex is LiveFlattenException ? null : ex);
                await LiveOrderGate.AlertAsync("Live flatten failed", $"{DeploymentId}: {ex.Message}", $"flatten-failed:{DeploymentId}");
                throw;
            }
        }

        // Book one venue fill: per-symbol cost basis for realized P&L (the RiskGate's daily-loss cap), cash net of fee.
        private async Task BookLiveFillAsync(LiveFill f)
        {
            var fill = f.Fill;
            decimal realized;
            lock (desk!.BookLock)
            {
                if (!liveBooks.TryGetValue(fill.Symbol, out var book)) { book = new LiveLedger(0m, 0m); liveBooks[fill.Symbol] = book; }
                realized = book.ApplyFill(f.Side, fill.Qty, fill.Price, fill.Fee, fill.Symbol, fill.FilledUtc);
                liveQuote += f.Side == OrderSide.Buy ? -(fill.Qty * fill.Price + fill.Fee) : fill.Qty * fill.Price - fill.Fee;
                livePositions[fill.Symbol] = book.BaseBalance;
                f.Booked();
            }
            if (realized != 0m) risk.RecordRealizedPnL(realized);
            if (keeper != null) await keeper.SaveAsync();
            try { await Strategy.OnOrderFilled(fill, CancellationToken.None); } catch (Exception ex) { err($"[{DeploymentId}] OnOrderFilled failed", ex); }
            log($"[{DeploymentId}] live fill {f.Side} {fill.Qty} {fill.Symbol} @ {fill.Price:F2} (realized {realized:F2})");
        }

        /// <summary>Append newly-closed bars and, when the clock moved, run one portfolio bar. True when a bar was dispatched.</summary>
        internal async Task<bool> IngestAsync(IReadOnlyDictionary<string, IReadOnlyList<OHLCCandle>> latest, CancellationToken ct)
        {
            DateTime newest = lastBarTs;
            foreach (var (sym, bars) in latest)
            {
                if (!histories.TryGetValue(sym, out var h)) { h = new List<OHLCCandle>(); histories[sym] = h; }
                DateTime last = h.Count > 0 ? h[^1].Timestamp : DateTime.MinValue;
                foreach (var b in bars)
                {
                    if (b.Timestamp > last) { h.Add(ToUsdVolume(b)); if (h.Count > 5000) h.RemoveAt(0); }
                }
                if (h.Count > 0) marks[sym] = h[^1].Close;
                if (h.Count > 0 && h[^1].Timestamp > newest) newest = h[^1].Timestamp;
            }

            if (newest <= lastBarTs) return false; // no new bar yet
            lastBarTs = newest;
            lastBarSeenUtc = DateTime.UtcNow;
            barsThisRun++;

            // Paper: process marks, margin/borrow, and bracket fills via the router before dispatch.
            if (Mode == SessionMode.Paper && router != null)
            {
                var bar = new Dictionary<string, OHLCCandle>(StringComparer.OrdinalIgnoreCase);
                foreach (var (sym, h) in histories) if (h.Count > 0) bar[sym] = h[^1];
                try { await router.OnPortfolioCandlesAsync(bar, ct); } catch (Exception ex) { err($"[{DeploymentId}] router bar failed", ex); }
            }

            // Live: a stop or limit that filled since the last step is booked before the strategy decides, or it
            // sells a holding that is already gone.
            if (desk != null) await desk.ReconcileAsync(BookLiveFillAsync, ct);

            var presentHistories = new Dictionary<string, IReadOnlyList<OHLCCandle>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (sym, h) in histories) if (h.Count > 0) presentHistories[sym] = h;

            var pbar = new PortfolioBar { T = lastBarTs, Histories = presentHistories, MarketCaps = new Dictionary<string, decimal>() };
            using var stratCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stratCts.CancelAfter(TimeSpan.FromSeconds(30));
            try { await Strategy.OnUniverseBar(pbar, stratCts.Token); }
            catch (OperationCanceledException) { err($"[{DeploymentId}] OnUniverseBar timed out", null); }
            catch (Exception ex) { err($"[{DeploymentId}] OnUniverseBar failed", ex); }

            decimal equity = Equity();
            try
            {
                await equityRepo.InsertAsync(DeploymentId, new EquityPoint
                {
                    Ts = lastBarTs, MarkPrice = Mark(spec.RegimeSymbol),
                    QuoteBalance = Mode == SessionMode.Paper ? simState!.QuoteBalance : liveQuote,
                    BaseBalance = 0m, Equity = equity
                }, ct);
                await deploymentRepo.UpdateEquityAsync(DeploymentId, equity, ct);
            }
            catch { }
            await SaveBookAsync(ct);
            return true;
        }

        private async Task SaveBookAsync(CancellationToken ct)
        {
            if (books == null || simState == null) return;
            try { await books.SaveAsync(PaperBook.Capture(DeploymentId, simState, lastBarTs == default ? null : lastBarTs, barsBefore + barsThisRun), ct); }
            catch (Exception ex) { err($"[{DeploymentId}] paper book save failed", ex); }
        }

        // ── Order routing ────────────────────────────────────────────────────────

        private async Task<OrderIntent> SubmitOrderAsync(OrderRequest req, CancellationToken ct)
        {
            if (Mode == SessionMode.Paper)
            {
                if (await orderRepo.ExistsByIntentAsync(DeploymentId, req.IntentId, ct))
                    return Reject(req, "duplicate intent_id");
                OrderIntent intent;
                placing++;
                try { intent = await router!.PlaceOrderAsync(DeploymentId, req, ct); }
                finally { placing--; }
                try { await orderRepo.InsertAsync(intent, ct); }
                catch (Exception ex) { err($"[{DeploymentId}] order {intent.Id} could not be recorded", ex); }
                if (placing == 0) await FlushDeferredFillsAsync();
                return intent;
            }

            // Live.
            if (!IsArmed || desk == null) return Reject(req, "Deployment not armed for live trading");
            if (await HonourFirmBlockAsync() is { } blocked) return Reject(req, $"Blocked by the firm's emergency controls: {blocked}");
            if (await orderRepo.ExistsByIntentAsync(DeploymentId, req.IntentId, ct)) return Reject(req, "duplicate intent_id");
            decimal mark = Mark(req.Symbol);
            if (mark <= 0m) mark = await PriceNowAsync(req.Symbol, ct);   // the cap cannot size an order without a price
            // Written before it is sent; the book moves when the venue reports fills (TendLiveAsync).
            return await desk.PlaceAsync(WithLeverage(req), ct, () => livePositions.TryGetValue(req.Symbol, out var q) ? q : 0m,
                held => risk.Check(req, mark, held, out string? reason) == RiskCheckOutcome.Allow ? null : reason ?? "refused", () => IsArmed);
        }

        private async Task<decimal> PriceNowAsync(string symbol, CancellationToken ct)
        {
            try { return await (PriceSource ?? marketData.GetLatestPriceAsync)(symbol, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { err($"[{DeploymentId}] no price for {symbol}", ex); return 0m; }
        }

        private async Task CancelByIntentAsync(string intentId, CancellationToken ct)
        {
            if (Mode == SessionMode.Paper && router != null && simState != null)
            {
                var match = simState.OpenOrders.FirstOrDefault(o => o.IntentId == intentId);
                if (match != null) await router.CancelOrderAsync(match, ct);
            }
            else if (desk != null) await desk.CancelByIntentAsync(intentId);
        }

        private async Task OnPaperFillAsync(FillEvent fill)
        {
            if (placing > 0) { deferredFills.Enqueue(fill); return; }
            await RecordFillAsync(fill);
        }

        private async Task FlushDeferredFillsAsync()
        {
            while (deferredFills.TryDequeue(out var fill)) await RecordFillAsync(fill);
        }

        private async Task RecordFillAsync(FillEvent fill)
        {
            try { await fillRepo.InsertAsync(fill); }
            catch (Exception ex) { err($"[{DeploymentId}] fill for order {fill.OrderId} could not be recorded", ex); }
            try { await orderRepo.UpdateStatusAsync(fill.OrderId, OrderStatus.Filled); } catch { }
            try { await Strategy.OnOrderFilled(fill, CancellationToken.None); } catch (Exception ex) { err($"[{DeploymentId}] OnOrderFilled failed", ex); }
        }

        private OrderRequest WithLeverage(OrderRequest req)
        {
            decimal lev = Config.Margin.ClampedLeverage;
            if (lev <= 1m) return req;
            return new OrderRequest
            {
                IntentId = req.IntentId, Side = req.Side, Type = req.Type, Symbol = req.Symbol, Qty = req.Qty,
                LimitPrice = req.LimitPrice, StopPrice = req.StopPrice, Leverage = lev, ReduceOnly = req.ReduceOnly,
                TakeProfitPrice = req.TakeProfitPrice, StopLossPrice = req.StopLossPrice,
            };
        }

        private OrderIntent Reject(OrderRequest req, string error) => new()
        {
            Id = Guid.NewGuid().ToString("N"), IntentId = req.IntentId, DeploymentId = DeploymentId,
            Request = req, Status = OrderStatus.Rejected, PlacedUtc = DateTime.UtcNow, Error = error,
        };

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            cts?.Dispose();
        }
    }
}
