using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Strategy;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>
    /// Live session: real Kraken order execution behind a RiskGate. Starts in armed=false state;
    /// only places orders after Arm() is called.
    /// </summary>
    public sealed class LiveSession : ILiveSession, IAsyncDisposable
    {
        public string DeploymentId { get; }
        public DeploymentConfig Config { get; }
        public TradingStrategy Strategy { get; }
        public RiskGate Risk { get; }
        public bool IsArmed { get; private set; }

        private readonly MarketDataRouter marketData;
        private readonly IOrderRouter exchange;
        private readonly OrderRepository orderRepo;
        private readonly FillRepository fillRepo;
        private readonly EquityRepository equityRepo;
        private readonly DeploymentRepository deploymentRepo;
        private readonly Action<string> log;
        private readonly Action<string, Exception?> err;

        private readonly StrategyContext context;
        private CancellationTokenSource? cts;
        private Task? loopTask;
        private bool isRunning;
        private readonly LiveLedger ledger;
        private decimal lastMarkPrice;
        private DateTime? lastCandleTs;

        // Placing, fill reconciliation, bracket legs and flattening; thread-safe, since Pause/Kill and
        // webhook submits arrive on request threads while the loop reconciles.
        private readonly LiveOrderDesk desk;
        private readonly LiveBookKeeper? keeper;

        /// <summary>Price for sizing an order before any bar has come in; null uses the market data router (tests replace it).</summary>
        internal Func<string, CancellationToken, Task<decimal>>? PriceSource { get; set; }

        /// <summary>Historical candles to seed so indicator strategies have warmup immediately.</summary>
        private const int PreloadCandles = 500;

        public LiveSession(
            string deploymentId,
            DeploymentConfig config,
            TradingStrategy strategy,
            MarketDataRouter marketData,
            IOrderRouter exchange,
            OrderRepository orderRepo,
            FillRepository fillRepo,
            EquityRepository equityRepo,
            DeploymentRepository deploymentRepo,
            Action<string> log,
            Action<string, Exception?> err,
            decimal? startingQuote = null,
            decimal? startingBase = null,
            LiveBookStore? books = null,
            LiveBook? restore = null)
        {
            DeploymentId = deploymentId;
            Config = config;
            Strategy = strategy;
            this.marketData = marketData;
            this.exchange = exchange;
            this.orderRepo = orderRepo;
            this.fillRepo = fillRepo;
            this.equityRepo = equityRepo;
            this.deploymentRepo = deploymentRepo;
            this.log = log;
            this.err = err;

            Risk = new RiskGate(config.Caps ?? new RiskCaps());
            ledger = restore != null
                ? new LiveLedger(restore.Quote, restore.Base, LiveBook.ToPosition(restore.Positions.Values.FirstOrDefault()))
                : new LiveLedger(startingQuote ?? config.InitialQuoteBalance, startingBase ?? config.InitialBaseBalance);
            desk = new LiveOrderDesk(deploymentId, exchange, orderRepo, fillRepo, log, err);
            if (restore != null) desk.Restore(restore.Desk);
            Unverified = restore?.HasExposure == true;
            if (books != null)
            {
                keeper = new LiveBookKeeper(books, CaptureBook, (m, e) => err($"[{deploymentId}] {m}", e));
                desk.Persist = keeper.SaveAsync;
                desk.PersistWithRow = keeper.SaveWithAsync;
            }

            // Equity = cash + base at the last mark (the host used to report cash alone; see PaperSession).
            var host = new StrategyHost(deploymentId, config.Mode, config.Symbol, config.Interval,
                SubmitOrderAsync, CancelByIntentAsync,
                () => ledger.Position, () => ledger.QuoteBalance, () => ledger.BaseBalance,
                m => log($"[{deploymentId}] {m}"), (m, e) => err($"[{deploymentId}] {m}", e),
                config.Margin.ClampedLeverage,
                equityFunc: GetEquity,
                workingOrdersFunc: desk.WorkingOrders);
            context = new StrategyContext { Host = host };
            strategy.Attach(context);
        }

        private readonly DateTime startedUtc = DateTime.UtcNow;
        private DateTime? lastBarSeenUtc;
        private int barsThisRun;

        public SessionPulse Pulse() => new()
        {
            Kind = "single",
            StartedUtc = startedUtc,
            LastBarUtc = lastCandleTs,
            LastBarSeenUtc = lastBarSeenUtc,
            BarsThisRun = barsThisRun,
            BarsTotal = barsThisRun,
            SymbolsTracked = 1,
        };

        // Counted, so an arm that was still being checked when a disarm came does not undo it.
        private readonly object armLock = new();
        private int disarms;
        public int Disarms { get { lock (armLock) return disarms; } }
        public void Arm() { lock (armLock) { IsArmed = true; Risk.Reset(); desk.ForgetClosing(); } }
        public bool ArmUnlessDisarmedSince(int seen) { lock (armLock) { if (disarms != seen) return false; Arm(); return true; } }
        public void Disarm() { lock (armLock) { disarms++; IsArmed = false; } }

        public async Task StartAsync(CancellationToken externalToken = default)
        {
            if (isRunning) return;
            isRunning = true;
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            if (keeper != null) await keeper.SaveAsync();
            await PreloadHistoryAsync(cts.Token);
            try { await Strategy.OnStart(cts.Token); } catch (Exception ex) { err($"[{DeploymentId}] OnStart failed", ex); }
            loopTask = Task.Run(() => RunLoopAsync(cts.Token));
        }

        /// <summary>Seed CandleHistory with recent closed candles so the strategy can act on the next
        /// live bar rather than after hundreds of hours of streaming.</summary>
        private async Task PreloadHistoryAsync(CancellationToken ct)
        {
            try
            {
                var hist = await marketData.GetHistoricalCandlesAsync(Config.Symbol, Config.Interval, PreloadCandles, ct);
                foreach (var c in hist)
                {
                    context.CandleHistory.Add(c);
                    lastCandleTs = c.Timestamp;
                    lastMarkPrice = c.Close;
                }
                if (context.CandleHistory.Count > 5000)
                    context.CandleHistory.RemoveRange(0, context.CandleHistory.Count - 5000);
                log($"[{DeploymentId}] preloaded {hist.Count} {Config.Interval} candles for {Config.Symbol}.");
            }
            catch (Exception ex) { err($"[{DeploymentId}] history preload failed", ex); }
        }

        public async Task StopAsync()
        {
            if (!isRunning) return;
            isRunning = false;
            Disarm();
            cts?.Cancel();
            if (loopTask != null) { try { await loopTask; } catch { } }
            try { await Strategy.OnStop(CancellationToken.None); } catch { }
        }

        public decimal GetEquity() => ledger.QuoteBalance + ledger.BaseBalance * lastMarkPrice;
        public Position? GetPosition() => ledger.Position;
        public decimal GetQuoteBalance() => ledger.QuoteBalance;
        public decimal GetBaseBalance() => ledger.BaseBalance;

        // ── the saved book, and checking it after a restart ──────────────────────

        public decimal Leverage => Config.Margin.ClampedLeverage;
        public IReadOnlyDictionary<string, decimal> Holdings
        {
            get
            {
                lock (desk.BookLock)
                    return ledger.Position is { Qty: not 0m } p ? new Dictionary<string, decimal> { [p.Symbol] = p.Qty } : new Dictionary<string, decimal>();
            }
        }
        public bool HasOpenOrders => desk.HasWork;
        public string? LeftBehind => desk.LeftBehind;
        public bool StillClosing => desk.StillClosing(Holdings);
        public int UnknownOrders => desk.UnknownCount;
        public bool Unverified { get; private set; }
        public void MarkVerified() => Unverified = false;
        public Func<CancellationToken, Task<string?>>? Verify { get; set; }
        public int AdoptUnknownRows(IEnumerable<OrderRecord> rows, DateTime savedUtc)
        {
            int adopted = desk.AdoptUnknownRows(rows, savedUtc);
            if (adopted > 0) Unverified = true;
            return adopted;
        }

        LiveBook ILiveSession.CaptureBook() => CaptureBook();
        internal LiveBook CaptureBook()
        {
            lock (desk.BookLock)
            {
                var book = new LiveBook { DeploymentId = DeploymentId, Quote = ledger.QuoteBalance, Base = ledger.BaseBalance, Desk = desk.Capture() };
                if (ledger.Position is { Qty: not 0m } p) book.Positions[p.Symbol] = LiveBook.Copy(p);
                return book;
            }
        }

        /// <summary>Why the last flatten could not finish; null once one has.</summary>
        public string? FlattenFailure { get; private set; }

        /// <summary>
        /// Cancel everything resting at the venue and close the position at market. Throws
        /// <see cref="LiveFlattenException"/> when that could not be shown done (a refused close, a cancel
        /// not confirmed, a close that ended short), after logging and alerting: the position may still be open.
        /// A closing order that is accepted but still working is watched on the next bars.
        /// </summary>
        public async Task FlattenAsync(CancellationToken ct = default)
        {
            try
            {
                // Bypasses the RiskGate: an emergency flatten must not be refused by a tripped gate.
                await desk.FlattenAsync(
                    () => ledger.Position is { Qty: not 0m } pos ? new Dictionary<string, decimal> { [Config.Symbol] = pos.Qty } : new Dictionary<string, decimal>(),
                    WithLeverage, BookFillAsync, ct, (_, missing) => { lock (desk.BookLock) ledger.WriteOff(missing); });
                FlattenFailure = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                FlattenFailure = ex.Message;
                err($"[{DeploymentId}] flatten failed; the live position may still be open: {ex.Message}", ex is LiveFlattenException ? null : ex);
                await LiveOrderGate.AlertAsync("Live flatten failed", $"{DeploymentId} ({Config.Symbol}): {ex.Message}", $"flatten-failed:{DeploymentId}");
                throw;
            }
        }

        // Book one fill increment into the ledger, the RiskGate and the strategy (the desk stored it).
        private async Task BookFillAsync(LiveFill f)
        {
            var fill = f.Fill;
            decimal realized;
            lock (desk.BookLock)
            {
                realized = ledger.ApplyFill(f.Side, fill.Qty, fill.Price, fill.Fee, string.IsNullOrEmpty(fill.Symbol) ? Config.Symbol : fill.Symbol, fill.FilledUtc);
                f.Booked();
            }
            if (realized != 0m) Risk.RecordRealizedPnL(realized);
            if (keeper != null) await keeper.SaveAsync();
            try { await Strategy.OnOrderFilled(fill, CancellationToken.None); } catch (Exception ex) { err($"[{DeploymentId}] OnOrderFilled failed", ex); }
            log($"[{DeploymentId}] live fill {f.Side} {fill.Qty} {fill.Symbol} @ {fill.Price:F2} (realized {realized:F2})");
        }

        // Poll the exchange and book any incremental fills, including the venue's bracket close orders.
        public Task ReconcileFillsAsync(CancellationToken ct) => desk.ReconcileAsync(BookFillAsync, ct);

        // Keep the bracket legs in step with the position; a bar also has the take-profits judged on it.
        private async Task TendBracketsAsync(OHLCCandle? bar, CancellationToken ct)
        {
            // Nothing is sold on the word of a restored book that Kraken has not borne out yet; the stop there still rests.
            if (Unverified && Verify != null && bar != null && await Verify(ct) == null) MarkVerified();
            if (Unverified) return;
            try { await desk.ManageBracketsAsync(_ => bar, Config.Interval, _ => ledger.Position?.Qty ?? 0m, WithLeverage, BookFillAsync, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { err($"[{DeploymentId}] bracket management failed", ex); }
        }

        /// <summary>Book what the strategy's orders just did and take the legs of a position it closed or
        /// reduced off the venue now: left for the next bar, a stop could sell coins that are already gone.</summary>
        internal async Task SettleAfterStrategyAsync(CancellationToken ct)
        {
            await SettleOrdersAsync(ct);
            await TendBracketsAsync(null, ct);
        }

        // A market order's fill can take a moment to show.
        private Task SettleOrdersAsync(CancellationToken ct) => desk.SettleAsync(BookFillAsync, ct);

        // Inject the deployment's leverage so the exchange opens/closes on margin. No-op at 1x.
        private OrderRequest WithLeverage(OrderRequest req)
        {
            decimal lev = Config.Margin.ClampedLeverage;
            if (lev <= 1m) return req;
            return new OrderRequest
            {
                IntentId = req.IntentId,
                Side = req.Side,
                Type = req.Type,
                Symbol = req.Symbol,
                Qty = req.Qty,
                LimitPrice = req.LimitPrice,
                StopPrice = req.StopPrice,
                Leverage = lev,
                ReduceOnly = req.ReduceOnly,
                // The bracket is the only exit IBS, FlowSignal, TCN and many scripts have; dropping it sent
                // every leveraged entry to Kraken with no stop.
                TakeProfitPrice = req.TakeProfitPrice,
                StopLossPrice = req.StopLossPrice,
            };
        }

        // A covering kill switch or safe mode set by hand stops this deployment: disarm, say so and record the
        // pause. Asked before every order and on every bar; returns the reason when it blocks.
        private async Task<string?> HonourFirmBlockAsync()
        {
            string? reason = LiveOrderGate.BlockReason(DeploymentId, Config.StrategyClass);
            if (reason == null || !IsArmed) return reason;
            Disarm();
            err($"[{DeploymentId}] disarmed: {reason}", null);
            try { await deploymentRepo.SetPausedAsync(DeploymentId, DateTime.UtcNow, CancellationToken.None); } catch (Exception ex) { err($"[{DeploymentId}] could not record the pause", ex); }
            await LiveOrderGate.ReportDisarmedAsync(DeploymentId, Config.StrategyClass, reason, ledger.Position is { } held ? new Dictionary<string, decimal> { [held.Symbol] = held.Qty } : new Dictionary<string, decimal>(), desk.HasWork);
            return reason;
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            SessionManager.NameWork(Config, Strategy);
            try
            {
                await foreach (var candle in marketData.StreamCandlesAsync(Config.Symbol, Config.Interval, ct))
                {
                    await OnBarAsync(candle, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                err($"[{DeploymentId}] live session loop crashed", ex);
                try { await deploymentRepo.UpdateStatusAsync(DeploymentId, DeploymentStatus.Errored, ex.Message); } catch { }
            }
        }

        /// <summary>Everything one closed bar causes, in order.</summary>
        internal async Task OnBarAsync(OHLCCandle candle, CancellationToken ct)
        {
            if (lastCandleTs.HasValue && candle.Timestamp <= lastCandleTs.Value) return;
            lastCandleTs = candle.Timestamp;
            lastMarkPrice = candle.Close;
            lastBarSeenUtc = DateTime.UtcNow;
            barsThisRun++;
            context.CandleHistory.Add(candle);
            if (context.CandleHistory.Count > 5000) context.CandleHistory.RemoveAt(0);

            // Book any fills from orders placed on previous bars before the strategy acts,
            // so it sees an accurate position/balance; then run the bracket's second leg.
            await ReconcileFillsAsync(ct);
            await TendBracketsAsync(candle, ct);
            // The exit just sent must be booked before the strategy sees the position, or a bar that is both
            // target and exit signal sells it twice. One still open after this is refused by the desk.
            if (desk.HasUnsettledOrder) await SettleOrdersAsync(ct);
            await desk.WatchClosingAsync(Holdings, deploymentRepo);
            await HonourFirmBlockAsync();

            using var stratCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stratCts.CancelAfter(TimeSpan.FromSeconds(10));
            try { await Strategy.OnCandleClose(candle, stratCts.Token); }
            catch (OperationCanceledException) { err($"[{DeploymentId}] strategy OnCandleClose timed out", null); }
            catch (Exception ex) { err($"[{DeploymentId}] strategy OnCandleClose failed", ex); }

            // And again after, to catch fills from orders the strategy just placed.
            await SettleAfterStrategyAsync(ct);

            decimal equity = GetEquity();
            try
            {
                await equityRepo.InsertAsync(DeploymentId, new EquityPoint
                {
                    Ts = candle.Timestamp,
                    MarkPrice = candle.Close,
                    QuoteBalance = ledger.QuoteBalance,
                    BaseBalance = ledger.BaseBalance,
                    Equity = equity
                }, ct);
                await deploymentRepo.UpdateEquityAsync(DeploymentId, equity, ct);
            }
            catch { }

            if (Risk.Tripped && IsArmed)
            {
                err($"[{DeploymentId}] RiskGate tripped: {Risk.TripReason}", null);
                Disarm();
                bool flat = true;
                try { await FlattenAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { flat = false; }
                // A flatten that failed must not read as a tidy pause: the position may be open.
                try
                {
                    if (flat) await deploymentRepo.SetPausedAsync(DeploymentId, DateTime.UtcNow, ct);
                    else await deploymentRepo.UpdateStatusAsync(DeploymentId, DeploymentStatus.Errored,
                        $"RiskGate tripped ({Risk.TripReason}) and the flatten failed; the position may still be open: {FlattenFailure}", ct);
                }
                catch (Exception ex) { err($"[{DeploymentId}] could not record the trip", ex); }
            }
        }

        private async Task<OrderIntent> SubmitOrderAsync(OrderRequest req, CancellationToken ct)
        {
            if (!IsArmed) return Reject(req, "Deployment not armed for live trading");
            if (await HonourFirmBlockAsync() is { } blocked) return Reject(req, $"Blocked by the firm's emergency controls: {blocked}");
            if (await orderRepo.ExistsByIntentAsync(DeploymentId, req.IntentId, ct)) return Reject(req, "duplicate intent_id");
            // The cap cannot size an order without a price, and a webhook can arrive before the first bar.
            decimal mark = lastMarkPrice > 0m ? lastMarkPrice : await PriceNowAsync(req.Symbol, ct);
            // The row is written before the order is sent (see LiveOrderDesk), so dedupe and cancel see it.
            return await desk.PlaceAsync(WithLeverage(req), ct, () => ledger.Position?.Qty ?? 0m,
                held => Risk.Check(req, mark, held, out string? reason) == RiskCheckOutcome.Allow ? null : reason ?? "refused", () => IsArmed);
        }

        private async Task<decimal> PriceNowAsync(string symbol, CancellationToken ct)
        {
            try { return await (PriceSource ?? marketData.GetLatestPriceAsync)(symbol, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { err($"[{DeploymentId}] no price for {symbol}", ex); return 0m; }
        }

        private OrderIntent Reject(OrderRequest req, string error) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            IntentId = req.IntentId,
            DeploymentId = DeploymentId,
            Request = req,
            Status = OrderStatus.Rejected,
            PlacedUtc = DateTime.UtcNow,
            Error = error
        };

        private async Task CancelByIntentAsync(string intentId, CancellationToken ct)
        {
            // The session follows every order it sent, whether or not its row could be written.
            if (await desk.CancelByIntentAsync(intentId)) return;
            var openOrders = await orderRepo.ListOpenAsync(DeploymentId, ct);
            var match = openOrders.FirstOrDefault(o => o.IntentId == intentId);
            if (match == null || string.IsNullOrEmpty(match.ExchangeOrderId)) return;
            var stub = new OrderIntent
            {
                Id = match.Id,
                IntentId = match.IntentId,
                DeploymentId = match.DeploymentId,
                Request = new OrderRequest
                {
                    IntentId = match.IntentId,
                    Side = match.Side == "buy" ? OrderSide.Buy : OrderSide.Sell,
                    Type = OrderType.Market,
                    Symbol = match.Symbol,
                    Qty = match.Qty
                },
                Status = OrderStatus.Open,
                PlacedUtc = match.PlacedUtc,
                ExchangeOrderId = match.ExchangeOrderId
            };
            await exchange.CancelOrderAsync(stub, ct);
            if (stub.Status == OrderStatus.Cancelled)
                try { await orderRepo.UpdateStatusAsync(match.Id, OrderStatus.Cancelled, ct: ct); } catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            cts?.Dispose();
        }
    }
}
