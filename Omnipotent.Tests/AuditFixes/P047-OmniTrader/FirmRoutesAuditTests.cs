using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Tests.AuditFixes.P047_OmniTrader
{
    public class FirmRoutesAuditTests
    {
        private static FirmPosition Position(string account, string instrument, decimal qty) => new()
        {
            InstrumentId = instrument,
            Venue = VenueId.Kraken,
            Environment = TradingEnvironment.Live,
            AccountId = account,
            Exposure = ExposureKind.Inventory,
            Quantity = qty,
            AveragePrice = 100m
        };

        private static FirmRoutes.ReducePlanLine Line(FirmPosition p, decimal price) => new()
        {
            Position = p,
            DisplayName = p.InstrumentId,
            Quantity = p.Quantity,
            Price = price,
            Notional = Math.Abs(p.Quantity) * price
        };

        private static TradingAccount Account(TradingEnvironment env, ExecutionAuthority authority) => new()
        {
            Id = $"kraken-{env}".ToLowerInvariant(),
            Venue = VenueId.Kraken,
            Environment = env,
            DisplayName = "Kraken",
            Authority = authority
        };

        private static TradeProposal Proposal(OrderSide side, OrderType type, decimal? limit = null) => new()
        {
            Id = "p",
            InstrumentId = "crypto:BTC/USD",
            Venue = VenueId.Kraken,
            Environment = TradingEnvironment.Live,
            AccountId = "kraken-live",
            Side = side,
            Type = type,
            Quantity = 1m,
            LimitPrice = limit,
            Authority = ExecutionAuthority.ApprovalRequired
        };

        // I0340: the token follows positions and quantities, not their live-marked value.
        [Fact]
        public void ReduceToken_IgnoresPriceMoves_ButNotBookChanges()
        {
            var btc = Position("kraken-live", "crypto:BTC/USD", 0.5m);
            var eth = Position("kraken-live", "crypto:ETH/USD", 2m);
            string before = FirmRoutes.ReduceToken(null, new[] { Line(btc, 60000m), Line(eth, 3000m) });
            string afterTick = FirmRoutes.ReduceToken(null, new[] { Line(eth, 3001.37m), Line(btc, 60123.45m) });
            Assert.Equal(before, afterTick);

            var moved = Position("kraken-live", "crypto:BTC/USD", 0.4m);
            Assert.NotEqual(before, FirmRoutes.ReduceToken(null, new[] { Line(moved, 60000m), Line(eth, 3000m) }));
            Assert.NotEqual(before, FirmRoutes.ReduceToken("Kraken", new[] { Line(btc, 60000m), Line(eth, 3000m) }));
            // A different account is a different book even for the same instrument and size.
            var other = Position("kraken", "crypto:BTC/USD", 0.5m);
            Assert.NotEqual(before, FirmRoutes.ReduceToken(null, new[] { Line(other, 60000m), Line(eth, 3000m) }));
            Assert.StartsWith("REDUCE-2-", before);
        }

        // I0314: the account's own authority bounds the order's.
        [Fact]
        public void AccountAuthority_IsEnforced()
        {
            Assert.NotNull(FirmRoutes.TradingRefusal(Account(TradingEnvironment.Live, ExecutionAuthority.Observe), "kraken-live", VenueId.Kraken, TradingEnvironment.Live));
            Assert.NotNull(FirmRoutes.TradingRefusal(null, "kraken", VenueId.Kraken, TradingEnvironment.Live));
            Assert.NotNull(FirmRoutes.TradingRefusal(Account(TradingEnvironment.Live, ExecutionAuthority.Automated), "kraken-live", VenueId.Kraken, TradingEnvironment.Paper));
            Assert.Null(FirmRoutes.TradingRefusal(Account(TradingEnvironment.Live, ExecutionAuthority.ApprovalRequired), "kraken-live", VenueId.Kraken, TradingEnvironment.Live));

            var approvalOnly = Account(TradingEnvironment.Live, ExecutionAuthority.ApprovalRequired);
            Assert.Equal(ExecutionAuthority.ApprovalRequired, FirmRoutes.EffectiveAuthority(approvalOnly, ExecutionAuthority.Automated));
            Assert.Equal(ExecutionAuthority.ApprovalRequired, FirmRoutes.EffectiveAuthority(approvalOnly, ExecutionAuthority.Paper));
            var automated = Account(TradingEnvironment.Live, ExecutionAuthority.Automated);
            Assert.Equal(ExecutionAuthority.Automated, FirmRoutes.EffectiveAuthority(automated, ExecutionAuthority.Automated));
            Assert.Equal(ExecutionAuthority.ApprovalRequired, FirmRoutes.EffectiveAuthority(automated, ExecutionAuthority.ApprovalRequired));
            var paper = Account(TradingEnvironment.Paper, ExecutionAuthority.Paper);
            Assert.Equal(ExecutionAuthority.Paper, FirmRoutes.EffectiveAuthority(paper, ExecutionAuthority.Automated));
            Assert.Equal(ExecutionAuthority.ApprovalRequired, FirmRoutes.EffectiveAuthority(paper, ExecutionAuthority.ApprovalRequired));
        }

        // I0313: no live price means no market order; limits far through the mark are refused.
        [Fact]
        public void PriceRefusal_GuardsTheNotionalTheRiskEngineSees()
        {
            Assert.NotNull(FirmRoutes.PriceRefusal(Proposal(OrderSide.Buy, OrderType.Market), 0m));
            Assert.Null(FirmRoutes.PriceRefusal(Proposal(OrderSide.Buy, OrderType.Market), 90000m));
            Assert.NotNull(FirmRoutes.PriceRefusal(Proposal(OrderSide.Sell, OrderType.Limit, 0.01m), 90000m));
            Assert.Null(FirmRoutes.PriceRefusal(Proposal(OrderSide.Sell, OrderType.Limit, 95000m), 90000m));
            Assert.Null(FirmRoutes.PriceRefusal(Proposal(OrderSide.Buy, OrderType.Limit, 50000m), 90000m));
            Assert.NotNull(FirmRoutes.PriceRefusal(Proposal(OrderSide.Buy, OrderType.Limit, 200000m), 90000m));
            Assert.Null(FirmRoutes.PriceRefusal(Proposal(OrderSide.Buy, OrderType.Limit, 50000m), 0m));
        }

        // I0355: the same key gives the same proposal id, so the same client reference.
        [Fact]
        public void IdempotencyKey_MapsToAStableProposalId()
        {
            Assert.True(FirmRoutes.TryIdempotentProposalId("ticket-1234abcd", "Klives", out var a));
            Assert.True(FirmRoutes.TryIdempotentProposalId("ticket-1234abcd", "Klives", out var b));
            Assert.Equal(a, b);
            Assert.Equal(32, a!.Length);
            Assert.True(FirmRoutes.TryIdempotentProposalId(null, "Klives", out var none));
            Assert.Null(none);
            Assert.False(FirmRoutes.TryIdempotentProposalId("bad key!", "Klives", out _));
            Assert.False(FirmRoutes.TryIdempotentProposalId("short", "Klives", out _));
        }

        // I0353: a 1-day window still finds the point from a day ago.
        [Fact]
        public void OneDayTrend_FindsThePointBeforeTheWindow()
        {
            var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            var points = new[]
            {
                new FirmValueTrendPoint { Ts = now.AddHours(-24).AddMinutes(-3), Value = 1000m },
                new FirmValueTrendPoint { Ts = now.AddHours(-23).AddMinutes(-58), Value = 1010m },
                new FirmValueTrendPoint { Ts = now.AddMinutes(-2), Value = 1100m }
            };
            var trend = FirmRoutes.BuildValueTrendFromOrdered(points, 1, 1, now);
            Assert.Equal(100m, trend.Change24h);
            Assert.Equal(2, trend.Points.Count);
        }

        // I0354: London hours follow BST.
        [Fact]
        public void LondonSession_FollowsSummerTime()
        {
            // 15 July 2026 (BST): open 07:00-15:30 UTC.
            Assert.True(FirmRoutes.IsLondonSessionOpen(new DateTime(2026, 7, 15, 7, 30, 0, DateTimeKind.Utc)));
            Assert.False(FirmRoutes.IsLondonSessionOpen(new DateTime(2026, 7, 15, 15, 45, 0, DateTimeKind.Utc)));
            // 15 January 2026 (GMT): open 08:00-16:30 UTC.
            Assert.False(FirmRoutes.IsLondonSessionOpen(new DateTime(2026, 1, 15, 7, 30, 0, DateTimeKind.Utc)));
            Assert.True(FirmRoutes.IsLondonSessionOpen(new DateTime(2026, 1, 15, 16, 15, 0, DateTimeKind.Utc)));
            Assert.False(FirmRoutes.IsLondonSessionOpen(new DateTime(2026, 7, 18, 10, 0, 0, DateTimeKind.Utc)));
        }

        // I0351: long windows come back thinned, ends kept.
        [Fact]
        public void Thin_KeepsEndsAndCapsCount()
        {
            var points = Enumerable.Range(0, 210_000).ToList();
            var thinned = FirmRoutes.Thin(points, 1500);
            Assert.Equal(1500, thinned.Count);
            Assert.Equal(0, thinned[0]);
            Assert.Equal(209_999, thinned[^1]);
            Assert.Equal(10, FirmRoutes.Thin(Enumerable.Range(0, 10).ToList(), 1500).Count);
        }

        // I0343: status.view alone does not see the firm's money.
        [Fact]
        public void Overview_WithoutMoney_BlanksRealFigures()
        {
            string body = new JObject
            {
                ["AsOfUtc"] = DateTime.UtcNow,
                ["Portfolio"] = new JObject
                {
                    ["ReportingCurrency"] = "GBP",
                    ["TotalValue"] = 12345.67m,
                    ["Cash"] = 1000m,
                    ["RealizedPnLToday"] = 12m,
                    ["HasRealAccounts"] = true,
                    ["Warnings"] = new JArray("crypto:BTC/USD: internal 1 vs venue 2.")
                },
                ["Simulated"] = new JObject { ["TotalValue"] = 500m },
                ["Health"] = new JObject { ["TradingPermitted"] = true },
                ["Trend"] = new JObject { ["WindowDays"] = 30, ["Points"] = new JArray(new JObject { ["Value"] = 12000m }) }
            }.ToString();

            var hidden = JObject.Parse(FirmRoutes.WithoutMoney(body, 30));
            Assert.Equal(JTokenType.Null, hidden["Portfolio"]!["TotalValue"]!.Type);
            Assert.Equal(JTokenType.Null, hidden["Portfolio"]!["Cash"]!.Type);
            Assert.Empty((JArray)hidden["Portfolio"]!["Warnings"]!);
            Assert.Empty((JArray)hidden["Trend"]!["Points"]!);
            Assert.Equal("GBP", (string?)hidden["Portfolio"]!["ReportingCurrency"]);
            Assert.True((bool)hidden["Health"]!["TradingPermitted"]!);
            Assert.True((bool)hidden["MoneyHidden"]!);
            Assert.DoesNotContain("12345", hidden.ToString());
        }
    }
}
