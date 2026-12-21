using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;

namespace Omnipotent.Tests.AuditFixes.P020OmniTrader
{
    public class RiskGateSizingTests
    {
        private static OrderRequest Req(OrderSide side, OrderType type, decimal qty, decimal? stop = null, decimal? limit = null) => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = type, Symbol = "BTCUSD", Qty = qty,
            StopPrice = stop, LimitPrice = limit,
        };

        private static RiskGate Gate(decimal cap = 100m) => new(new RiskCaps { MaxPositionQuoteUsd = cap, MaxOrdersPerHour = 1000 });

        [Fact]
        public void StopAndTakeProfitOrders_AreSizedAgainstTheCap()
        {
            var gate = Gate();
            Assert.Equal(RiskCheckOutcome.Block, gate.Check(Req(OrderSide.Buy, OrderType.StopLoss, 50m, stop: 110m), 100m, 0m, out _));
            Assert.Equal(RiskCheckOutcome.Block, gate.Check(Req(OrderSide.Buy, OrderType.TakeProfit, 50m, limit: 90m), 100m, 0m, out _));
            Assert.Equal(RiskCheckOutcome.Allow, gate.Check(Req(OrderSide.Buy, OrderType.StopLoss, 0.5m, stop: 110m), 100m, 0m, out _));
        }

        [Fact]
        public void StopIsPricedAtTheWorseOfTriggerAndMark()
        {
            // 0.95 at the mark of 100 is under the cap, but at the 110 trigger it is not.
            Assert.Equal(RiskCheckOutcome.Block, Gate().Check(Req(OrderSide.Buy, OrderType.StopLoss, 0.95m, stop: 110m), 100m, 0m, out _));
        }

        [Fact]
        public void ExistingPositionCountsTowardTheCap()
        {
            var gate = Gate();
            // 0.6 already held at 100: another 0.6 makes 120 of exposure.
            Assert.Equal(RiskCheckOutcome.Block, gate.Check(Req(OrderSide.Buy, OrderType.Market, 0.6m), 100m, 0.6m, out _));
            Assert.Equal(RiskCheckOutcome.Allow, gate.Check(Req(OrderSide.Buy, OrderType.Market, 0.3m), 100m, 0.6m, out _));
        }

        [Fact]
        public void ReducingOrdersAlwaysPass()
        {
            var gate = Gate();
            // Held 5 (500 of notional, over the cap after a rally): selling any part of it is allowed.
            Assert.Equal(RiskCheckOutcome.Allow, gate.Check(Req(OrderSide.Sell, OrderType.Market, 5m), 100m, 5m, out _));
            Assert.Equal(RiskCheckOutcome.Allow, gate.Check(Req(OrderSide.Sell, OrderType.StopLoss, 5m, stop: 90m), 100m, 5m, out _));
            // Flipping through flat is sized by what is left on the other side.
            Assert.Equal(RiskCheckOutcome.Block, gate.Check(Req(OrderSide.Sell, OrderType.Market, 7m), 100m, 5m, out _));
        }

        [Fact]
        public void CallerThatDoesNotSayWhatItHolds_KeepsItsProtectiveStops()
        {
#pragma warning disable CS0618 // the overload under test
            // A long worth more than the cap after a rally: its StopSell must not be refused.
            Assert.Equal(RiskCheckOutcome.Allow, Gate().Check(Req(OrderSide.Sell, OrderType.StopLoss, 1.1m, stop: 95m), 100m, out _));
            Assert.Equal(RiskCheckOutcome.Block, Gate().Check(Req(OrderSide.Buy, OrderType.Market, 1.1m), 100m, out _));
#pragma warning restore CS0618
        }

        [Fact]
        public void OpeningOrderWithNoPriceIsBlocked()
        {
            Assert.Equal(RiskCheckOutcome.Block, Gate().Check(Req(OrderSide.Buy, OrderType.Market, 1m), 0m, 0m, out var reason));
            Assert.NotNull(reason);
        }
    }

    public class BracketResizeTests
    {
        private static readonly DateTime T0 = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static OHLCCandle C(decimal o, decimal h, decimal l, decimal c) => new(T0, o, h, l, c, 1_000m);

        private static OrderRequest Market(OrderSide side, decimal qty, decimal? sl = null, decimal? tp = null) => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market, Symbol = "BTCUSD", Qty = qty,
            StopLossPrice = sl, TakeProfitPrice = tp,
        };

        [Fact]
        public async Task PartialClose_TrimsBracketLegs_SoAStopCannotFlipTheBook()
        {
            var s = new SimulatedOrderRouter.State { QuoteBalance = 10_000m, FeeFraction = 0m, SlippageFraction = 0m, Leverage = 2m };
            var r = new SimulatedOrderRouter(s, _ => Task.CompletedTask);
            r.UpdateLastCandle(C(100, 100, 100, 100));
            await r.PlaceOrderAsync("d", Market(OrderSide.Buy, 10m, sl: 90m, tp: 110m));
            await r.PlaceOrderAsync("d", Market(OrderSide.Sell, 5m));

            Assert.Equal(5m, s.BaseBalance);
            Assert.Equal(2, s.OpenOrders.Count);
            Assert.All(s.OpenOrders, o => Assert.Equal(5m, o.Request.Qty));

            await r.OnCandleAsync(C(95, 96, 85, 88));   // stop at 90 triggers
            Assert.Equal(0m, s.BaseBalance);            // flat, not short
            Assert.Empty(s.OpenOrders);                 // take-profit cancelled with it
        }
    }
}
