using Omnipotent.Services.OmniTrader.Contracts;

namespace Omnipotent.Services.OmniTrader.Execution
{
    /// <summary>
    /// In-memory order router that fills orders against candle highs/lows.
    /// Used by both BacktestSession and PaperSession. Maintains its own balance/position state
    /// (the session reads back via the OnFill callback to update its own ledger).
    ///
    /// Spot vs margin: when <see cref="State.Leverage"/> is 1 the router behaves exactly like the
    /// original spot engine (buys bounded by quote balance, sells bounded by base balance, no
    /// shorting, no liquidation). When leverage &gt; 1, margin mode is enabled: positions (long or
    /// short) may be opened up to equity × leverage, a per-bar borrow/rollover fee accrues on the
    /// borrowed notional, and the position is force-liquidated if the margin level falls to
    /// <see cref="State.LiquidationMarginLevel"/>.
    /// </summary>
    public sealed class SimulatedOrderRouter : IOrderRouter
    {
        private const decimal YearSeconds = 365m * 24m * 3600m;

        public sealed class State
        {
            public decimal QuoteBalance;
            public decimal BaseBalance;
            public decimal Fees;
            public Position? Position;
            public decimal FeeFraction;
            public decimal SlippageFraction;

            // ── Margin (only consulted when Leverage > 1) ───────────────────────────
            public decimal Leverage = 1m;
            public decimal LiquidationMarginLevel = 0.40m;
            public decimal BorrowAnnualRate = 0.20m;
            public decimal OpeningFeeFraction = 0.0002m;
            public int SecondsPerBar = 3600;
            public bool Liquidated;

            public List<OrderIntent> OpenOrders { get; } = new();

            public decimal EffectiveLeverage => Math.Clamp(Leverage, 1m, 10m);
            public bool MarginEnabled => EffectiveLeverage > 1m;

            // ── Portfolio mode (multi-symbol) ───────────────────────────────────────
            // When false, the single Position/BaseBalance fields above are used exactly as the
            // original single-symbol engine. When true, per-symbol books below are used instead and
            // margin/liquidation are evaluated portfolio-wide (gross notional vs equity × leverage).
            public bool PortfolioMode;
            /// <summary>Portfolio mode only: when <see cref="ExecutionTiming.NextOpen"/>, market orders
            /// queue in <see cref="PendingMarket"/> and fill at the next bar's open.</summary>
            public ExecutionTiming Execution = ExecutionTiming.SignalClose;
            public List<OrderIntent> PendingMarket { get; } = new();
            public Dictionary<string, decimal> BaseBalances { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Position> Positions { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, decimal> Marks { get; } = new(StringComparer.OrdinalIgnoreCase);
            public DateTime CurrentBarTs;

            public decimal GetBaseBalance(string symbol) => BaseBalances.TryGetValue(symbol, out var b) ? b : 0m;
            public decimal Mark(string symbol) => Marks.TryGetValue(symbol, out var m) ? m : 0m;

            /// <summary>Cash + marked value of every position.</summary>
            public decimal PortfolioEquity()
            {
                decimal eq = QuoteBalance;
                foreach (var kv in BaseBalances) eq += kv.Value * Mark(kv.Key);
                return eq;
            }

            /// <summary>Σ |position notional| across all symbols at current marks.</summary>
            public decimal GrossNotional()
            {
                decimal g = 0m;
                foreach (var kv in BaseBalances) g += Math.Abs(kv.Value) * Mark(kv.Key);
                return g;
            }

            /// <summary>Net signed quantity per symbol, flat symbols omitted.</summary>
            public IReadOnlyDictionary<string, decimal> NonZeroPositions()
            {
                var d = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in BaseBalances) if (kv.Value != 0m) d[kv.Key] = kv.Value;
                return d;
            }
        }

        private readonly State state;
        private readonly Func<FillEvent, Task> onFillAsync;
        private readonly Action<string>? log;
        private OHLCCandle? lastCandle;

        public SimulatedOrderRouter(State state, Func<FillEvent, Task> onFillAsync, Action<string>? log = null)
        {
            this.state = state;
            this.onFillAsync = onFillAsync;
            this.log = log;
        }

        public void UpdateLastCandle(OHLCCandle candle) => lastCandle = candle;

        /// <summary>Portfolio mode: set the current mark price for each symbol and the bar timestamp.
        /// Market orders fill at these marks and equity/margin is evaluated against them.</summary>
        public void UpdateMarks(IReadOnlyDictionary<string, decimal> marks, DateTime ts)
        {
            foreach (var kv in marks) state.Marks[kv.Key] = kv.Value;
            state.CurrentBarTs = ts;
        }

        public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
        {
            string orderId = Guid.NewGuid().ToString("N");
            var intent = new OrderIntent
            {
                Id = orderId,
                IntentId = request.IntentId,
                DeploymentId = deploymentId,
                Request = request,
                Status = OrderStatus.Pending,
                PlacedUtc = DateTime.UtcNow
            };

            switch (request.Type)
            {
                case OrderType.Market:
                    if (state.PortfolioMode)
                    {
                        decimal mark = state.Mark(request.Symbol);
                        if (mark <= 0m)
                        {
                            intent.Status = OrderStatus.Rejected;
                            intent.Error = $"No mark for {request.Symbol}";
                            return intent;
                        }
                        if (state.Execution == ExecutionTiming.NextOpen)
                        {
                            state.PendingMarket.Add(intent);
                            break;
                        }
                        await FillMarketAsync(intent, request, ApplySlippage(mark, request.Side), state.CurrentBarTs);
                        break;
                    }
                    if (!lastCandle.HasValue)
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = "No market data yet";
                        return intent;
                    }
                    decimal price = ApplySlippage(lastCandle.Value.Close, request.Side);
                    await FillMarketAsync(intent, request, price, lastCandle.Value.Timestamp);
                    break;
                case OrderType.Limit:
                case OrderType.StopLoss:
                case OrderType.TakeProfit:
                    intent.Status = OrderStatus.Open;
                    state.OpenOrders.Add(intent);
                    break;
            }
            return intent;
        }

        public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default)
        {
            state.OpenOrders.RemoveAll(o => o.Id == intent.Id);
            state.PendingMarket.RemoveAll(o => o.Id == intent.Id);
            intent.Status = OrderStatus.Cancelled;
            return Task.CompletedTask;
        }

        /// <summary>
        /// Conditional-order trigger and fill price for one bar, gap-aware: a stop the bar opened
        /// through fills at the open (worse than the stop), a limit the bar opened through fills at
        /// the open (better than the limit). Returns null when the order does not trigger.
        /// </summary>
        internal static (decimal Price, string Reason)? TriggerPrice(OrderRequest req, OHLCCandle candle)
        {
            switch (req.Type)
            {
                case OrderType.Limit when req.LimitPrice is { } limit:
                    if (req.Side == OrderSide.Buy && candle.Low <= limit) return (Math.Min(candle.Open, limit), "limit");
                    if (req.Side == OrderSide.Sell && candle.High >= limit) return (Math.Max(candle.Open, limit), "limit");
                    return null;
                case OrderType.StopLoss when req.StopPrice is { } stop:
                    if (req.Side == OrderSide.Sell && candle.Low <= stop) return (Math.Min(candle.Open, stop), "stop");
                    if (req.Side == OrderSide.Buy && candle.High >= stop) return (Math.Max(candle.Open, stop), "stop");
                    return null;
                case OrderType.TakeProfit when req.LimitPrice is { } target:
                    if (req.Side == OrderSide.Sell && candle.High >= target) return (Math.Max(candle.Open, target), "target");
                    if (req.Side == OrderSide.Buy && candle.Low <= target) return (Math.Min(candle.Open, target), "target");
                    return null;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Per-bar processing: accrue margin borrow cost, check for liquidation, then fill any
        /// open conditional orders against the candle highs/lows.
        /// </summary>
        public async Task OnCandleAsync(OHLCCandle candle, CancellationToken ct = default)
        {
            lastCandle = candle;

            if (state.MarginEnabled)
            {
                AccrueBorrowFee(candle.Close);
                await CheckLiquidationAsync(candle, ct);
            }

            // Snapshot to allow mutation during iteration.
            var toCheck = state.OpenOrders.ToList();
            foreach (var snapshot in toCheck)
            {
                // By id: a bracket leg resized earlier this bar is a new object with the same id.
                var intent = state.OpenOrders.Find(o => o.Id == snapshot.Id);
                if (intent == null) continue; // OCO sibling already cancelled this bar
                if (intent.Status != OrderStatus.Open && intent.Status != OrderStatus.PartiallyFilled) continue;
                var req = intent.Request;
                var trigger = TriggerPrice(req, candle);
                if (trigger == null) continue;

                state.OpenOrders.Remove(intent);
                await FillMarketAsync(intent, req, ApplySlippage(trigger.Value.Price, req.Side), candle.Timestamp, trigger.Value.Reason);
            }
        }

        private async Task FillMarketAsync(OrderIntent intent, OrderRequest req, decimal price, DateTime ts, string reason = "market")
        {
            if (state.PortfolioMode)
            {
                await FillPortfolioAsync(intent, req, price, ts, reason);
                return;
            }

            decimal notional = req.Qty * price;
            decimal fee = notional * state.FeeFraction;

            if (!state.MarginEnabled)
            {
                // ── Spot mode (unchanged from the original engine) ─────────────────
                if (req.Side == OrderSide.Buy)
                {
                    decimal cost = notional + fee;
                    if (cost > state.QuoteBalance)
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = "Insufficient quote balance";
                        return;
                    }
                    state.QuoteBalance -= cost;
                    state.BaseBalance += req.Qty;
                }
                else
                {
                    if (req.Qty > state.BaseBalance)
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = "Insufficient base balance";
                        return;
                    }
                    state.BaseBalance -= req.Qty;
                    state.QuoteBalance += notional - fee;
                }
            }
            else
            {
                // ── Margin mode: allow leveraged longs and shorts up to equity × leverage ──
                decimal signed = req.Side == OrderSide.Buy ? req.Qty : -req.Qty;
                decimal newBase = state.BaseBalance + signed;
                decimal equity = state.QuoteBalance + state.BaseBalance * price;
                bool increasing = Math.Abs(newBase) > Math.Abs(state.BaseBalance) + 1e-12m;

                if (increasing)
                {
                    decimal newNotional = Math.Abs(newBase) * price;
                    decimal maxNotional = Math.Max(0m, equity) * state.EffectiveLeverage;
                    if (newNotional > maxNotional * 1.0000001m)
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = $"Exceeds margin: notional {newNotional:F2} > {maxNotional:F2} ({state.EffectiveLeverage:F1}x)";
                        return;
                    }
                    fee += notional * state.OpeningFeeFraction; // margin opening fee
                }

                // Balances may go negative (quote = borrowed cash; base = short).
                if (req.Side == OrderSide.Buy) state.QuoteBalance -= notional + fee;
                else                            state.QuoteBalance += notional - fee;
                state.BaseBalance = newBase;
            }

            state.Fees += fee;
            UpdatePosition(req.Side, req.Qty, price, ts, req.Symbol);
            SyncBrackets(req.Symbol, req);

            intent.Status = OrderStatus.Filled;
            var fill = new FillEvent
            {
                OrderId = intent.Id,
                IntentId = intent.IntentId,
                Qty = req.Qty,
                Price = price,
                Fee = fee,
                FeeCurrency = "USD",
                FilledUtc = ts,
                Symbol = req.Symbol,
                StopLoss = req.StopLossPrice,
                TakeProfit = req.TakeProfitPrice,
                Reason = reason
            };
            await onFillAsync(fill);
        }

        // ══ Portfolio mode ═══════════════════════════════════════════════════════

        /// <summary>
        /// Portfolio-mode fill: one shared cash account, per-symbol base balances. Spot (1×) forbids
        /// shorting and bounds buys by cash, exactly like the single-symbol path but keyed by symbol.
        /// Margin (&gt;1×) is evaluated portfolio-wide: an increase is rejected if it would push gross
        /// notional beyond equity × leverage.
        /// </summary>
        private async Task FillPortfolioAsync(OrderIntent intent, OrderRequest req, decimal price, DateTime ts, string reason = "market")
        {
            string sym = req.Symbol;
            decimal notional = req.Qty * price;
            decimal fee = notional * state.FeeFraction;
            decimal curBase = state.GetBaseBalance(sym);

            if (!state.MarginEnabled)
            {
                if (req.Side == OrderSide.Buy)
                {
                    decimal cost = notional + fee;
                    if (cost > state.QuoteBalance)
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = "Insufficient quote balance";
                        return;
                    }
                    state.QuoteBalance -= cost;
                    state.BaseBalances[sym] = curBase + req.Qty;
                }
                else
                {
                    if (req.Qty > curBase)
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = "Insufficient base balance";
                        return;
                    }
                    state.BaseBalances[sym] = curBase - req.Qty;
                    state.QuoteBalance += notional - fee;
                }
            }
            else
            {
                decimal signed = req.Side == OrderSide.Buy ? req.Qty : -req.Qty;
                decimal newBase = curBase + signed;
                bool increasing = Math.Abs(newBase) > Math.Abs(curBase) + 1e-12m;

                if (increasing)
                {
                    // Replace this symbol's contribution to gross with its post-fill notional.
                    decimal grossOthers = state.GrossNotional() - Math.Abs(curBase) * state.Mark(sym);
                    decimal grossAfter = grossOthers + Math.Abs(newBase) * price;
                    decimal equity = state.PortfolioEquity();
                    decimal maxNotional = Math.Max(0m, equity) * state.EffectiveLeverage;
                    if (grossAfter > maxNotional * 1.0000001m)
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = $"Exceeds margin: gross {grossAfter:F2} > {maxNotional:F2} ({state.EffectiveLeverage:F1}x)";
                        return;
                    }
                    fee += notional * state.OpeningFeeFraction;
                }

                if (req.Side == OrderSide.Buy) state.QuoteBalance -= notional + fee;
                else                            state.QuoteBalance += notional - fee;
                state.BaseBalances[sym] = newBase;
            }

            state.Fees += fee;
            UpdatePortfolioPosition(sym, req.Side, req.Qty, price, ts);
            SyncBrackets(sym, req);

            intent.Status = OrderStatus.Filled;
            var fill = new FillEvent
            {
                OrderId = intent.Id,
                IntentId = intent.IntentId,
                Qty = req.Qty,
                Price = price,
                Fee = fee,
                FeeCurrency = "USD",
                FilledUtc = ts,
                Symbol = req.Symbol,
                StopLoss = req.StopLossPrice,
                TakeProfit = req.TakeProfitPrice,
                Reason = reason
            };
            await onFillAsync(fill);
        }

        // ══ Bracket / OCO orders ═════════════════════════════════════════════════

        /// <summary>
        /// Maintain the protective bracket for a symbol after a fill. If the position is now flat, cancel
        /// any open bracket (this is also how OCO works — one leg filling flattens the book and removes the
        /// sibling). If the fill was a bracket entry (carried TP/SL), (re)register protective conditional
        /// orders sized to the full position. Any other fill leaves the bracket in place but trims each
        /// leg to the position (and drops a leg that would now add to it), so a partial close can never
        /// leave a leg that flips the book when it triggers.
        /// </summary>
        private void SyncBrackets(string symbol, OrderRequest entryReq)
        {
            Position? pos = state.PortfolioMode
                ? (state.Positions.TryGetValue(symbol, out var p) ? p : null)
                : (state.Position != null && string.Equals(state.Position.Symbol, symbol, StringComparison.OrdinalIgnoreCase) ? state.Position : null);
            string group = "bracket:" + symbol;

            if (pos == null || pos.Qty == 0m)
            {
                state.OpenOrders.RemoveAll(o => o.OcoGroup == group);
                return;
            }
            if (entryReq.StopLossPrice.HasValue || entryReq.TakeProfitPrice.HasValue)
            {
                state.OpenOrders.RemoveAll(o => o.OcoGroup == group);
                decimal qty = Math.Abs(pos.Qty);
                var closeSide = pos.Qty > 0m ? OrderSide.Sell : OrderSide.Buy;
                if (entryReq.StopLossPrice.HasValue)
                    AddProtective(symbol, group, OrderType.StopLoss, closeSide, qty, stop: entryReq.StopLossPrice.Value);
                if (entryReq.TakeProfitPrice.HasValue)
                    AddProtective(symbol, group, OrderType.TakeProfit, closeSide, qty, limit: entryReq.TakeProfitPrice.Value);
            }
            else
            {
                decimal qty = Math.Abs(pos.Qty);
                var closeSide = pos.Qty > 0m ? OrderSide.Sell : OrderSide.Buy;
                for (int i = state.OpenOrders.Count - 1; i >= 0; i--)
                {
                    var leg = state.OpenOrders[i];
                    if (leg.OcoGroup != group) continue;
                    if (leg.Request.Side != closeSide) state.OpenOrders.RemoveAt(i);
                    else if (leg.Request.Qty > qty) state.OpenOrders[i] = WithQty(leg, qty);
                }
            }
        }

        private static OrderIntent WithQty(OrderIntent leg, decimal qty)
        {
            var r = leg.Request;
            return new OrderIntent
            {
                Id = leg.Id,
                IntentId = leg.IntentId,
                DeploymentId = leg.DeploymentId,
                Request = new OrderRequest
                {
                    IntentId = r.IntentId,
                    Side = r.Side,
                    Type = r.Type,
                    Symbol = r.Symbol,
                    Qty = qty,
                    LimitPrice = r.LimitPrice,
                    StopPrice = r.StopPrice,
                    Leverage = r.Leverage,
                },
                Status = leg.Status,
                PlacedUtc = leg.PlacedUtc,
                ExchangeOrderId = leg.ExchangeOrderId,
                Error = leg.Error,
                OcoGroup = leg.OcoGroup,
            };
        }

        private void AddProtective(string symbol, string group, OrderType type, OrderSide side, decimal qty, decimal? stop = null, decimal? limit = null)
        {
            var req = new OrderRequest
            {
                IntentId = "oco-" + Guid.NewGuid().ToString("N"),
                Side = side,
                Type = type,
                Symbol = symbol,
                Qty = qty,
                StopPrice = stop,
                LimitPrice = limit,
            };
            state.OpenOrders.Add(new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"),
                IntentId = req.IntentId,
                DeploymentId = "sim",
                Request = req,
                Status = OrderStatus.Open,
                PlacedUtc = DateTime.UtcNow,
                OcoGroup = group,
            });
        }

        /// <summary>Per-symbol mirror of <see cref="UpdatePosition"/> for portfolio mode.</summary>
        private void UpdatePortfolioPosition(string symbol, OrderSide side, decimal qty, decimal price, DateTime ts)
        {
            state.Positions.TryGetValue(symbol, out var pos);
            pos ??= new Position { Symbol = symbol, OpenedUtc = ts };
            decimal signed = side == OrderSide.Buy ? qty : -qty;
            decimal newQty = pos.Qty + signed;
            if (Math.Sign(pos.Qty) != Math.Sign(newQty) || pos.Qty == 0)
            {
                pos.AveragePrice = price;
                pos.OpenedUtc = ts;
            }
            else if (Math.Sign(signed) == Math.Sign(pos.Qty))
            {
                decimal totalCost = pos.AveragePrice * Math.Abs(pos.Qty) + price * qty;
                pos.AveragePrice = totalCost / (Math.Abs(pos.Qty) + qty);
            }
            pos.Qty = newQty;
            if (newQty == 0) state.Positions.Remove(symbol);
            else state.Positions[symbol] = pos;
        }

        /// <summary>
        /// Portfolio per-bar processing. Sets marks from the bar, accrues borrow cost on total borrowed
        /// notional, force-liquidates the whole book if the portfolio margin level breaches the
        /// threshold, then fills any open conditional orders against their symbol's candle.
        /// </summary>
        public async Task OnPortfolioCandlesAsync(IReadOnlyDictionary<string, OHLCCandle> bar, CancellationToken ct = default)
        {
            DateTime ts = state.CurrentBarTs;
            foreach (var kv in bar)
                if (kv.Value.Timestamp > ts) ts = kv.Value.Timestamp;
            state.CurrentBarTs = ts;

            // Next-open execution: orders queued at the previous bar's close fill at this bar's open,
            // with marks at the open so margin checks see the price the order actually traded at.
            if (state.PendingMarket.Count > 0)
            {
                foreach (var kv in bar) state.Marks[kv.Key] = kv.Value.Open;
                foreach (var intent in state.PendingMarket.ToList())
                {
                    if (!bar.TryGetValue(intent.Request.Symbol, out var candle)) continue;
                    state.PendingMarket.Remove(intent);
                    if (intent.Status == OrderStatus.Cancelled) continue;
                    await FillMarketAsync(intent, intent.Request, ApplySlippage(candle.Open, intent.Request.Side), candle.Timestamp);
                }
            }

            foreach (var kv in bar) state.Marks[kv.Key] = kv.Value.Close;

            if (state.MarginEnabled)
            {
                AccruePortfolioBorrowFee();
                await CheckPortfolioLiquidationAsync(bar, ts, ct);
            }

            var toCheck = state.OpenOrders.ToList();
            foreach (var snapshot in toCheck)
            {
                // By id: a bracket leg resized earlier this bar is a new object with the same id.
                var intent = state.OpenOrders.Find(o => o.Id == snapshot.Id);
                if (intent == null) continue; // OCO sibling already cancelled this bar
                if (intent.Status != OrderStatus.Open && intent.Status != OrderStatus.PartiallyFilled) continue;
                var req = intent.Request;
                if (!bar.TryGetValue(req.Symbol, out var candle)) continue;
                var trigger = TriggerPrice(req, candle);
                if (trigger == null) continue;

                state.OpenOrders.Remove(intent);
                await FillMarketAsync(intent, req, ApplySlippage(trigger.Value.Price, req.Side), candle.Timestamp, trigger.Value.Reason);
            }
        }

        /// <summary>Per-bar borrow/rollover cost on the portfolio's total borrowed notional.</summary>
        private void AccruePortfolioBorrowFee()
        {
            decimal gross = state.GrossNotional();
            if (gross <= 0m) return;
            decimal equity = state.PortfolioEquity();
            decimal borrowed = gross - Math.Max(0m, equity);
            if (borrowed <= 0m) return;
            decimal feeAmt = state.BorrowAnnualRate * borrowed * state.SecondsPerBar / YearSeconds;
            if (feeAmt <= 0m) return;
            state.QuoteBalance -= feeAmt;
            state.Fees += feeAmt;
        }

        /// <summary>
        /// Cross-margin liquidation: if the portfolio margin level breaches the threshold at the bar's
        /// worst-case (each position marked at its adverse intrabar extreme — longs at the low, shorts
        /// at the high), force-flatten the whole book at those adverse prices. For a single position
        /// this reduces to the usual intrabar liquidation on the candle low/high.
        /// </summary>
        private async Task CheckPortfolioLiquidationAsync(IReadOnlyDictionary<string, OHLCCandle> bar, DateTime ts, CancellationToken ct)
        {
            decimal AdversePrice(string sym, decimal b)
                => bar.TryGetValue(sym, out var c) ? (b > 0m ? c.Low : c.High) : state.Mark(sym);

            decimal grossAdverse = 0m, equityAdverse = state.QuoteBalance;
            foreach (var kv in state.BaseBalances)
            {
                if (kv.Value == 0m) continue;
                decimal p = AdversePrice(kv.Key, kv.Value);
                equityAdverse += kv.Value * p;
                grossAdverse += Math.Abs(kv.Value) * p;
            }
            if (grossAdverse <= 0m) return;

            decimal usedMargin = grossAdverse / state.EffectiveLeverage;
            decimal marginLevel = usedMargin <= 0m ? decimal.MaxValue : equityAdverse / usedMargin;
            if (marginLevel > state.LiquidationMarginLevel) return;

            state.Liquidated = true;
            log?.Invoke($"PORTFOLIO LIQUIDATION: marginLevel {marginLevel:F2} <= {state.LiquidationMarginLevel:F2}, " +
                        $"flattening {state.NonZeroPositions().Count} positions");
            foreach (var symbol in state.BaseBalances.Keys.ToList())
            {
                decimal b = state.GetBaseBalance(symbol);
                if (b == 0m) continue;
                var side = b > 0m ? OrderSide.Sell : OrderSide.Buy;
                var req = new OrderRequest
                {
                    IntentId = "liq-" + Guid.NewGuid().ToString("N"),
                    Side = side,
                    Type = OrderType.Market,
                    Symbol = symbol,
                    Qty = Math.Abs(b)
                };
                var intent = new OrderIntent
                {
                    Id = Guid.NewGuid().ToString("N"),
                    IntentId = req.IntentId,
                    DeploymentId = "sim",
                    Request = req,
                    Status = OrderStatus.Pending,
                    PlacedUtc = DateTime.UtcNow
                };
                await FillMarketAsync(intent, req, ApplySlippage(AdversePrice(symbol, b), side), ts, "liquidation");
            }
        }

        /// <summary>Charge the per-bar borrow/rollover cost on the borrowed notional.</summary>
        private void AccrueBorrowFee(decimal markPrice)
        {
            if (state.Position == null || state.BaseBalance == 0m) return;
            decimal equity = state.QuoteBalance + state.BaseBalance * markPrice;
            decimal notional = Math.Abs(state.BaseBalance) * markPrice;
            decimal borrowed = notional - Math.Max(0m, equity); // portion funded by the broker
            if (borrowed <= 0m) return;

            decimal feeAmt = state.BorrowAnnualRate * borrowed * state.SecondsPerBar / YearSeconds;
            if (feeAmt <= 0m) return;
            state.QuoteBalance -= feeAmt;
            state.Fees += feeAmt;
        }

        /// <summary>
        /// Force-close the position if the bar's adverse extreme reaches the liquidation price
        /// (where margin level == LiquidationMarginLevel). Solves equity/usedMargin == m for P.
        /// </summary>
        private async Task CheckLiquidationAsync(OHLCCandle candle, CancellationToken ct)
        {
            decimal b = state.BaseBalance;
            if (state.Position == null || b == 0m) return;

            decimal lev = state.EffectiveLeverage;
            decimal m = state.LiquidationMarginLevel;
            decimal absB = Math.Abs(b);

            // marginLevel(P) = lev*(Q + b*P) / (|b|*P) == m  ->  P = lev*Q / (m*|b| - lev*b)
            decimal denom = m * absB - lev * b;
            if (denom == 0m) return;
            decimal liqPrice = lev * state.QuoteBalance / denom;
            if (liqPrice <= 0m) return;

            bool hit = b > 0m ? candle.Low <= liqPrice : candle.High >= liqPrice;
            if (!hit) return;

            // Fill at the liquidation price, clamped into the candle's range.
            decimal fillP = b > 0m
                ? Math.Min(Math.Max(liqPrice, candle.Low), candle.High)
                : Math.Max(Math.Min(liqPrice, candle.High), candle.Low);

            var side = b > 0m ? OrderSide.Sell : OrderSide.Buy;
            var req = new OrderRequest
            {
                IntentId = "liq-" + Guid.NewGuid().ToString("N"),
                Side = side,
                Type = OrderType.Market,
                Symbol = state.Position!.Symbol,
                Qty = absB
            };
            var intent = new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"),
                IntentId = req.IntentId,
                DeploymentId = "sim",
                Request = req,
                Status = OrderStatus.Pending,
                PlacedUtc = DateTime.UtcNow
            };

            state.Liquidated = true;
            log?.Invoke($"LIQUIDATION: {(b > 0m ? "long" : "short")} {absB} @ {fillP:F2} " +
                        $"(liqPrice={liqPrice:F2}, {lev:F1}x)");
            await FillMarketAsync(intent, req, ApplySlippage(fillP, side), candle.Timestamp, "liquidation");
        }

        private void UpdatePosition(OrderSide side, decimal qty, decimal price, DateTime ts, string symbol)
        {
            state.Position ??= new Position { Symbol = symbol, OpenedUtc = ts };
            decimal signed = side == OrderSide.Buy ? qty : -qty;
            decimal newQty = state.Position.Qty + signed;
            if (Math.Sign(state.Position.Qty) != Math.Sign(newQty) || state.Position.Qty == 0)
            {
                state.Position.AveragePrice = price;
                state.Position.OpenedUtc = ts;
            }
            else if (Math.Sign(signed) == Math.Sign(state.Position.Qty))
            {
                decimal totalCost = state.Position.AveragePrice * Math.Abs(state.Position.Qty) + price * qty;
                state.Position.AveragePrice = totalCost / (Math.Abs(state.Position.Qty) + qty);
            }
            state.Position.Qty = newQty;
            if (newQty == 0) state.Position = null;
        }

        private decimal ApplySlippage(decimal price, OrderSide side)
            => side == OrderSide.Buy
                ? price * (1 + state.SlippageFraction)
                : price * (1 - state.SlippageFraction);
    }
}
