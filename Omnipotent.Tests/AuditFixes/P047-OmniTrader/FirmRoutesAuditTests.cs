using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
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
            // With no mark, only a buy limit bounds the order.
            Assert.NotNull(FirmRoutes.PriceRefusal(Proposal(OrderSide.Buy, OrderType.Market, 50000m), 0m));
            Assert.NotNull(FirmRoutes.PriceRefusal(Proposal(OrderSide.Sell, OrderType.Limit, 0.01m), 0m));
            Assert.NotNull(FirmRoutes.PriceRefusal(Proposal(OrderSide.Sell, OrderType.Market), 0m));
        }

        private static ProposeOrderDto Ticket(string type, decimal? limit, string venue = "Kraken") => new()
        {
            InstrumentId = "crypto:BTC/USD",
            Venue = venue,
            Environment = "Live",
            AccountId = $"{venue}-live",
            Side = "Buy",
            Type = type,
            Quantity = 1m,
            LimitPrice = limit
        };

        // I0313: a limit price left on a market ticket must not size the order.
        [Fact]
        public void AMarketOrderWithALimitPrice_IsSizedAtTheMark()
        {
            var proposal = Ticket("Market", 0.01m).ToProposal(90000m, ExecutionAuthority.Automated);
            Assert.Null(proposal.LimitPrice);

            var instrument = new Instrument
            {
                Id = "crypto:BTC/USD",
                DisplayName = "BTC/USD",
                AssetClass = AssetClass.Crypto,
                BaseAsset = "BTC",
                QuoteCurrency = "USD",
                Exposure = ExposureKind.Inventory,
                Venues = { new VenueMapping { Venue = VenueId.Kraken, VenueSymbol = "XBTUSD", Tradeable = true } }
            };
            var capabilities = new VenueCapabilities
            {
                Venue = VenueId.Kraken,
                DisplayName = "Kraken",
                Exposure = ExposureKind.Inventory,
                AssetClasses = new[] { AssetClass.Crypto },
                OrderTypes = new[] { OrderType.Market, OrderType.Limit }
            };
            var decision = new RiskEngine(() => new RiskLimits { MaxOrderNotional = 500m }).Evaluate(proposal, instrument,
                capabilities, new DataFreshness { InstrumentId = instrument.Id, Age = TimeSpan.Zero, Stale = false, LastUpdateUtc = DateTime.UtcNow },
                new RiskPortfolioState(), new RiskOperationalState { VenueOrderPathHealthy = true });
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.Contains(decision.Rules, r => r.Rule == "order.notional" && r.Observed == 90000m);

            Assert.Null(Ticket("StopLoss", 0.01m).ToProposal().LimitPrice);
            Assert.Equal(50000m, Ticket("Limit", 50000m).ToProposal().LimitPrice);
            // Kraken reads a take-profit order's trigger from the limit price; IG ignores it.
            Assert.Equal(95000m, Ticket("TakeProfit", 95000m).ToProposal().LimitPrice);
            Assert.Null(Ticket("TakeProfit", 0.01m, "IG").ToProposal().LimitPrice);
        }

        // I0314: a request that names no account books to the venue's real one.
        [Fact]
        public void AnUnnamedAccount_ResolvesToTheRealOne()
        {
            var defaults = new ProposeOrderDto { InstrumentId = "crypto:BTC/USD", Quantity = 1m }.ToProposal();
            Assert.Equal("internal-paper", defaults.AccountId);
            var paper = new TradingAccount
            {
                Id = "internal-paper",
                Venue = VenueId.Internal,
                Environment = TradingEnvironment.Paper,
                DisplayName = "Paper",
                Authority = ExecutionAuthority.Paper
            };
            Assert.Null(FirmRoutes.TradingRefusal(paper, defaults.AccountId, defaults.Venue, defaults.Environment));

            Assert.Equal("internal-paper", new ProposeOrderDto { AccountId = "paper" }.ToProposal().AccountId);
            Assert.Equal("kraken-live", new ProposeOrderDto { Venue = "Kraken", Environment = "Live", AccountId = "kraken" }.ToProposal().AccountId);
            Assert.Equal("kraken-live", new ProposeOrderDto { Venue = "Kraken", Environment = "Live", AccountId = "Kraken-Live" }.ToProposal().AccountId);
            Assert.Equal("ig-demo", new ProposeOrderDto { Venue = "Kraken", Environment = "Live", AccountId = "ig-demo" }.ToProposal().AccountId);
        }

        // I0352: coins a session holds and has reserved under its own stop are counted once.
        [Fact]
        public void FirmFreeToSell_CountsSessionCoinsOnce()
        {
            // 1 BTC held, 0.5 of it a session's and resting under that session's stop.
            Assert.Equal(0.5m, FirmRoutes.FirmFreeToSell(1m, 0.5m, 0m));
            // The firm's own resting sell does count.
            Assert.Equal(0.3m, FirmRoutes.FirmFreeToSell(1m, 0.5m, 0.2m));
            Assert.Equal(0m, FirmRoutes.FirmFreeToSell(0.4m, 0.5m, 0m));
        }

        // I0308: a position the reduction leaves open is named, never shown as an empty book.
        [Fact]
        public void ReduceWarning_NamesWhatStaysOpen()
        {
            FirmRoutes.ReducePlanLine Planned(string instrument, decimal held, string? skip) => new()
            {
                Position = Position("kraken-live", instrument, 1m),
                DisplayName = instrument,
                Quantity = 1m - held,
                Price = 100m,
                SessionHeld = held,
                Skip = skip
            };
            string allSkipped = FirmRoutes.ReduceWarning(new[]
            {
                Planned("BTC/USD", 0m, "Kraken is set to Observe: nothing is submitted to it."),
                Planned("ETH/USD", 1m, "Held by a live engine session.")
            });
            Assert.StartsWith("2 position(s) will stay open: BTC/USD on kraken-live - Kraken is set to Observe", allSkipped);
            Assert.Contains("ETH/USD on kraken-live - Held by a live engine session", allSkipped);
            Assert.Contains("Nothing can be closed", allSkipped);

            string partial = FirmRoutes.ReduceWarning(new[] { Planned("BTC/USD", 0.4m, null) });
            Assert.Contains("0.4 of BTC/USD on kraken-live", partial);
            Assert.Contains("Review each line", partial);
            Assert.DoesNotContain("stay open", FirmRoutes.ReduceWarning(new[] { Planned("BTC/USD", 0m, null) }));
            Assert.DoesNotContain("stay open", FirmRoutes.ReduceWarning(Array.Empty<FirmRoutes.ReducePlanLine>()));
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

        // I0355: the replay lookup runs before the mark and the account are read, so neither may
        // change the reference it looks up.
        [Fact]
        public void ReplayReference_DoesNotDependOnMarkOrAuthority()
        {
            var ticket = Ticket("Market", 0.01m);
            string early = OrderService.BuildClientReference(ticket.ToProposal(id: "ticket"));
            ticket.LimitPrice = null;
            Assert.Equal(early, OrderService.BuildClientReference(ticket.ToProposal(90000m, ExecutionAuthority.Automated, "ticket")));
            ticket.Quantity = 2m;
            Assert.NotEqual(early, OrderService.BuildClientReference(ticket.ToProposal(id: "ticket")));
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
                ["Health"] = new JObject
                {
                    ["TradingPermitted"] = false,
                    ["Summary"] = "Trading blocked: safe mode: Daily loss -523.10 breached the 500.00 firm limit; 1 order(s) with an unproven outcome",
                    ["Blockers"] = new JArray("safe mode: Daily loss -523.10 breached the 500.00 firm limit",
                        "kill switch venue:kraken: lost 523.10 today", "1 order(s) with an unproven outcome")
                },
                ["Controls"] = new JObject
                {
                    ["SafeModeActive"] = true,
                    ["SafeModeReason"] = "Daily loss -523.10 breached the 500.00 firm limit",
                    ["SafeModeSinceUtc"] = DateTime.UtcNow,
                    ["KillSwitches"] = new JArray(new JObject { ["Key"] = "venue:kraken", ["Reason"] = "lost 523.10 today" })
                },
                ["Alerts"] = new JArray(new JObject
                {
                    ["Severity"] = "Medium",
                    ["Title"] = "Order awaiting approval",
                    ["Message"] = "Buy 0.517 crypto:BTC/USD on Kraken needs a decision: notional 46530",
                    ["RecoveryHint"] = "sell 0.517"
                }),
                ["Trend"] = new JObject { ["WindowDays"] = 30, ["Points"] = new JArray(new JObject { ["Value"] = 12000m }) }
            }.ToString();

            var hidden = JObject.Parse(FirmRoutes.WithoutMoney(body, 30));
            Assert.Equal(JTokenType.Null, hidden["Portfolio"]!["TotalValue"]!.Type);
            Assert.Equal(JTokenType.Null, hidden["Portfolio"]!["Cash"]!.Type);
            Assert.Empty((JArray)hidden["Portfolio"]!["Warnings"]!);
            Assert.Empty((JArray)hidden["Trend"]!["Points"]!);
            Assert.Equal("GBP", (string?)hidden["Portfolio"]!["ReportingCurrency"]);
            Assert.False((bool)hidden["Health"]!["TradingPermitted"]!);
            Assert.Equal(3, ((JArray)hidden["Health"]!["Blockers"]!).Count);
            Assert.Contains("1 order(s) with an unproven outcome", (string?)hidden["Health"]!["Summary"]);
            Assert.True((bool)hidden["Controls"]!["SafeModeActive"]!);
            Assert.Equal("venue:kraken", (string?)hidden["Controls"]!["KillSwitches"]![0]!["Key"]);
            Assert.Equal("Order awaiting approval", (string?)hidden["Alerts"]![0]!["Title"]);
            foreach (string figure in new[] { "523.10", "500.00", "0.517", "46530" })
                Assert.DoesNotContain(figure, hidden.ToString());
            Assert.True((bool)hidden["MoneyHidden"]!);
            Assert.DoesNotContain("12345", hidden.ToString());
        }

        // I0343: /firm/systems carries the same reasons, and the audit log's details.
        [Fact]
        public void Systems_WithoutMoney_HidesReasonsAndAuditDetail()
        {
            const string reason = "Daily loss -523.10 breached the 500.00 firm limit";
            var health = new FirmHealth
            {
                TradingPermitted = false,
                Summary = $"Trading blocked: safe mode: {reason}; kill switch venue:kraken: lost 523.10 today; no venue has a healthy order path",
                Blockers = new() { $"safe mode: {reason}", "kill switch venue:kraken: lost 523.10 today", "no venue has a healthy order path" },
                Areas = new()
                {
                    new HealthArea
                    {
                        Area = "Controls", Healthy = false, Detail = "safe mode engaged",
                        Signals = new()
                        {
                            new() { Name = HealthMonitor.SafeModeSignal, Ok = false, Value = "ACTIVE", Detail = reason },
                            new() { Name = "Kill switches", Ok = false, Value = "1", Detail = "venue:kraken" }
                        }
                    }
                }
            };

            var hidden = FirmRoutes.HealthWithoutMoney(health);
            Assert.DoesNotContain("523.10", hidden.ToString());
            Assert.DoesNotContain("500.00", hidden.ToString());
            Assert.False((bool)hidden["TradingPermitted"]!);
            Assert.Equal(new[] { "safe mode is active", "a kill switch is engaged", "no venue has a healthy order path" },
                hidden["Blockers"]!.Select(b => (string?)b));
            var signals = hidden["Areas"]![0]!["Signals"]!;
            Assert.Equal("ACTIVE", (string?)signals[0]!["Value"]);
            Assert.Equal("venue:kraken", (string?)signals[1]!["Detail"]);
            Assert.Equal(reason, health.Areas[0].Signals[0].Detail);

            var ts = DateTime.UtcNow;
            var audit = Assert.Single(FirmRoutes.AuditWithoutDetail(new[]
            {
                new AuditEvent { Ts = ts, Actor = "klives", Action = "order.risk_rejected", Scope = "crypto:BTC/USD",
                    Detail = "cash.insufficient: Buy of 620.00 exceeds available cash 512.30" }
            }));
            Assert.Null(audit.Detail);
            Assert.Equal((ts, "klives", "order.risk_rejected", "crypto:BTC/USD"), (audit.Ts, audit.Actor, audit.Action, audit.Scope));
        }
    }
}
