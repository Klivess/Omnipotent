using Omnipotent.Services.OmniTrader.Contracts;

namespace Omnipotent.Services.OmniTrader.Execution
{
    public enum RiskCheckOutcome { Allow, Block, Trip }

    public sealed class RiskGate
    {
        private readonly RiskCaps caps;
        private readonly Queue<DateTime> recentOrders = new();
        private readonly object syncRoot = new();
        private decimal dailyRealizedPnL;
        private DateTime currentDay = DateTime.UtcNow.Date;

        public bool Tripped { get; private set; }
        public string? TripReason { get; private set; }

        public RiskGate(RiskCaps caps)
        {
            this.caps = caps;
        }

        /// <summary>
        /// Pre-trade check for a caller that does not say what it holds. Market and limit orders are
        /// sized on their own; a stop or take-profit is not sized, because it may be the exit of a
        /// position the gate was not told about and blocking it would leave that position unprotected.
        /// </summary>
        [Obsolete("Pass the held signed quantity, so the cap covers the position and stop orders are sized.")]
        public RiskCheckOutcome Check(OrderRequest request, decimal markPrice, out string? reason)
            => CheckCore(request, markPrice, null, out reason);

        /// <summary>
        /// Pre-trade check. Every order type is priced (a stop or take-profit at the worse of its own
        /// price and the mark) and the position it would leave, |currentPositionQty + order|, is
        /// compared with <see cref="RiskCaps.MaxPositionQuoteUsd"/>. An order that only shrinks the
        /// position (an exit, a protective stop) is never blocked by the size cap.
        /// </summary>
        public RiskCheckOutcome Check(OrderRequest request, decimal markPrice, decimal currentPositionQty, out string? reason)
            => CheckCore(request, markPrice, currentPositionQty, out reason);

        // heldQty null = the caller did not say what it holds.
        private RiskCheckOutcome CheckCore(OrderRequest request, decimal markPrice, decimal? heldQty, out string? reason)
        {
            reason = null;
            lock (syncRoot)
            {
                RollDayIfNeeded();
                if (Tripped) { reason = TripReason; return RiskCheckOutcome.Block; }

                if (caps.AllowedSymbols.Count > 0 && !caps.AllowedSymbols.Contains(request.Symbol))
                {
                    reason = $"Symbol {request.Symbol} not in allow-list";
                    return RiskCheckOutcome.Block;
                }

                if (request.Qty <= 0m)
                {
                    reason = $"Order quantity {request.Qty} must be positive";
                    return RiskCheckOutcome.Block;
                }

                decimal currentPositionQty = heldQty ?? 0m;
                bool maybeUnseenExit = heldQty == null && request.Type is (OrderType.StopLoss or OrderType.TakeProfit);
                decimal signedQty = request.Side == OrderSide.Buy ? request.Qty : -request.Qty;
                decimal projected = currentPositionQty + signedQty;
                bool reducesOnly = Math.Abs(projected) <= Math.Abs(currentPositionQty) && Math.Sign(projected) * Math.Sign(currentPositionQty) >= 0;
                if (!reducesOnly && !maybeUnseenExit)
                {
                    decimal price = PriceFor(request, markPrice);
                    if (price <= 0m)
                    {
                        reason = "No price to size the order against";
                        return RiskCheckOutcome.Block;
                    }
                    decimal notional = Math.Abs(projected) * price;
                    if (notional > caps.MaxPositionQuoteUsd)
                    {
                        reason = currentPositionQty == 0m
                            ? $"Notional {notional:F2} exceeds MaxPositionQuoteUsd {caps.MaxPositionQuoteUsd:F2}"
                            : $"Position notional after this order {notional:F2} exceeds MaxPositionQuoteUsd {caps.MaxPositionQuoteUsd:F2}";
                        return RiskCheckOutcome.Block;
                    }
                }

                var cutoff = DateTime.UtcNow.AddHours(-1);
                while (recentOrders.Count > 0 && recentOrders.Peek() < cutoff) recentOrders.Dequeue();
                if (recentOrders.Count >= caps.MaxOrdersPerHour)
                {
                    reason = $"Order rate cap of {caps.MaxOrdersPerHour}/hr exceeded";
                    return RiskCheckOutcome.Block;
                }

                recentOrders.Enqueue(DateTime.UtcNow);
                return RiskCheckOutcome.Allow;
            }
        }

        // Market and limit orders keep their own price (limit, else mark). Stops and take-profits
        // execute at a price the gate cannot know, so they are sized at the highest of their
        // trigger/limit price and the mark.
        private static decimal PriceFor(OrderRequest request, decimal markPrice)
        {
            switch (request.Type)
            {
                case OrderType.Market:
                    return markPrice;
                case OrderType.Limit:
                    return request.LimitPrice ?? markPrice;
                default:
                    decimal p = markPrice;
                    if (request.StopPrice is decimal sp && sp > p) p = sp;
                    if (request.LimitPrice is decimal lp && lp > p) p = lp;
                    return p;
            }
        }

        public void RecordRealizedPnL(decimal pnl)
        {
            lock (syncRoot)
            {
                RollDayIfNeeded();
                dailyRealizedPnL += pnl;
                if (dailyRealizedPnL <= -Math.Abs(caps.MaxDailyLossUsd))
                {
                    Tripped = true;
                    TripReason = $"Daily loss {dailyRealizedPnL:F2} exceeded cap {-Math.Abs(caps.MaxDailyLossUsd):F2}";
                }
            }
        }

        public void Trip(string reason)
        {
            lock (syncRoot)
            {
                Tripped = true;
                TripReason = reason;
            }
        }

        public void Reset()
        {
            lock (syncRoot)
            {
                Tripped = false;
                TripReason = null;
                dailyRealizedPnL = 0;
                recentOrders.Clear();
            }
        }

        private void RollDayIfNeeded()
        {
            var today = DateTime.UtcNow.Date;
            if (today != currentDay)
            {
                currentDay = today;
                dailyRealizedPnL = 0;
            }
        }
    }
}
