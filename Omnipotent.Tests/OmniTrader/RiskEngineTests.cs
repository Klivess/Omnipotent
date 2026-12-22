using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// The risk engine is the mandatory gate between every proposal and every broker submission, so
    /// these tests assert the *blocking* behaviour rule by rule rather than just the happy path.
    /// </summary>
    public class RiskEngineTests
    {
        private static RiskLimits Limits() => new()
        {
            MaxOrderNotional = 500m,
            SoftOrderNotional = 250m,
            MaxStrategyDailyLoss = 100m,
            MaxConcurrentPositionsPerStrategy = 5,
            MaxGrossExposure = 5000m,
            MaxNetExposure = 3000m,
            MaxSingleInstrumentExposure = 1000m,
            MaxVenueExposure = 4000m,
            MaxFirmDailyLoss = 250m,
            MaxDrawdownPercent = 15m,
            MaxPriceAge = TimeSpan.FromMinutes(15)
        };

        private static Instrument SpotInstrument(VenueId venue = VenueId.Kraken, ExposureKind exposure = ExposureKind.Inventory,
            decimal? maxQuantity = null, decimal? marginFactor = null, bool tradeable = true) => new()
        {
            Id = "crypto:BTC/USD",
            DisplayName = "BTC/USD",
            AssetClass = AssetClass.Crypto,
            BaseAsset = "BTC",
            QuoteCurrency = "USD",
            Exposure = exposure,
            Venues =
            {
                new VenueMapping
                {
                    Venue = venue, VenueSymbol = "XBTUSD",
                    TickSize = 0.1m, QuantityStep = 0.00001m, MinQuantity = 0.0001m, Tradeable = tradeable,
                    MaxQuantity = maxQuantity, MarginFactor = marginFactor
                }
            }
        };

        private static VenueCapabilities SpotCapabilities(bool supportsShort = false, ExposureKind exposure = ExposureKind.Inventory) => new()
        {
            Venue = VenueId.Kraken,
            DisplayName = "Kraken (Spot)",
            Exposure = exposure,
            AssetClasses = new[] { AssetClass.Crypto },
            SupportsShort = supportsShort,
            SupportsAttachedProtection = true,
            OrderTypes = new[] { OrderType.Market, OrderType.Limit, OrderType.StopLoss, OrderType.TakeProfit },
            Limitations = { ["SupportsShort"] = "spot cannot short" }
        };

        private static DataFreshness Fresh() => new()
        { InstrumentId = "crypto:BTC/USD", Age = TimeSpan.FromSeconds(5), Stale = false, LastUpdateUtc = DateTime.UtcNow };

        private static DataFreshness Stale() => new()
        { InstrumentId = "crypto:BTC/USD", Age = TimeSpan.FromHours(2), Stale = true, Issue = "feed stale" };

        private static RiskPortfolioState Portfolio(decimal freeBtc = 10m, decimal equity = 10_000m) => new()
        {
            Equity = equity,
            PeakEquity = equity,
            FreeInventory = { ["BTC"] = freeBtc },
            AvailableFunds = 10_000m
        };

        private static RiskOperationalState Clean() => new() { VenueOrderPathHealthy = true };

        private static TradeProposal Proposal(
            OrderSide side = OrderSide.Buy, decimal qty = 0.001m, decimal price = 100_000m,
            ExecutionAuthority authority = ExecutionAuthority.Automated,
            OrderType type = OrderType.Market, decimal? stopLoss = null, DateTime? dataTs = null,
            decimal? takeProfit = null) => new()
            {
                Id = Guid.NewGuid().ToString("N"),
                InstrumentId = "crypto:BTC/USD",
                Venue = VenueId.Kraken,
                Environment = TradingEnvironment.Live,
                AccountId = "kraken-live",
                Side = side,
                Type = type,
                Quantity = qty,
                DecisionPrice = price,
                StopLossPrice = stopLoss,
                TakeProfitPrice = takeProfit,
                Authority = authority,
                DataTimestampUtc = dataTs ?? DateTime.UtcNow,
                StrategyId = "strategy-a"
            };

        private static RiskDecision Evaluate(TradeProposal proposal, RiskPortfolioState? portfolio = null,
            RiskOperationalState? ops = null, DataFreshness? freshness = null,
            VenueCapabilities? capabilities = null, Instrument? instrument = null, RiskLimits? limits = null)
        {
            var engine = new RiskEngine(() => limits ?? Limits());
            return engine.Evaluate(proposal, instrument ?? SpotInstrument(), capabilities ?? SpotCapabilities(),
                freshness ?? Fresh(), portfolio ?? Portfolio(), ops ?? Clean());
        }

        private static bool Failed(RiskDecision decision, string rule)
            => decision.Rules.Any(r => r.Rule == rule && r.Severity != RiskSeverity.Pass);

        [Fact]
        public void CleanProposalIsApproved()
        {
            // 0.001 BTC at 100k = $100 notional, inside both the soft and hard caps, with a stop.
            var decision = Evaluate(Proposal(stopLoss: 95_000m));
            Assert.Equal(RiskVerdict.Approved, decision.Verdict);
            Assert.Empty(decision.Failures);
        }

        [Fact]
        public void StaleFeedBlocksTheOrder()
        {
            var decision = Evaluate(Proposal(stopLoss: 95_000m), freshness: Stale());
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "feed.stale"));
        }

        [Fact]
        public void StaleDecisionDataBlocksTheOrder()
        {
            var decision = Evaluate(Proposal(stopLoss: 95_000m, dataTs: DateTime.UtcNow.AddHours(-1)));
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "price.decision_stale"));
        }

        [Fact]
        public void ExpiredProposalIsNotExecuted()
        {
            var proposal = new TradeProposal
            {
                Id = "p1",
                InstrumentId = "crypto:BTC/USD",
                Venue = VenueId.Kraken,
                Environment = TradingEnvironment.Live,
                AccountId = "kraken-live",
                Side = OrderSide.Buy,
                Type = OrderType.Market,
                Quantity = 0.001m,
                DecisionPrice = 100_000m,
                Authority = ExecutionAuthority.Automated,
                ExpiresUtc = DateTime.UtcNow.AddSeconds(-1)
            };
            var decision = Evaluate(proposal);
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "proposal.expired"));
        }

        [Fact]
        public void HardNotionalCapBlocks_SoftCapEscalatesToApproval()
        {
            // $600 > the 500 hard cap.
            var hard = Evaluate(Proposal(qty: 0.006m, stopLoss: 95_000m));
            Assert.Equal(RiskVerdict.Rejected, hard.Verdict);
            Assert.True(Failed(hard, "order.notional"));

            // $300 is over the 250 soft cap but under the hard cap: a human decides.
            var soft = Evaluate(Proposal(qty: 0.003m, stopLoss: 95_000m));
            Assert.Equal(RiskVerdict.RequiresApproval, soft.Verdict);
            Assert.True(Failed(soft, "order.notional_soft"));
        }

        [Fact]
        public void SpotSellCannotExceedFreeInventory()
        {
            var decision = Evaluate(Proposal(side: OrderSide.Sell, qty: 5m, stopLoss: 105_000m),
                portfolio: Portfolio(freeBtc: 1m));
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "inventory.insufficient"));

            var rule = decision.Rules.First(r => r.Rule == "inventory.insufficient");
            // The message must carry the venue's own stated reason, not merely "not enough size".
            Assert.Contains("spot cannot short", rule.Detail);
        }

        [Fact]
        public void ObserveAuthorityCannotPlaceOrders()
        {
            var decision = Evaluate(Proposal(authority: ExecutionAuthority.Observe, stopLoss: 95_000m));
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "authority.observe_only"));
        }

        [Fact]
        public void ApprovalRequiredAuthorityNeedsAHumanEvenWhenEveryRulePasses()
        {
            var decision = Evaluate(Proposal(authority: ExecutionAuthority.ApprovalRequired, stopLoss: 95_000m));
            Assert.Equal(RiskVerdict.RequiresApproval, decision.Verdict);
            Assert.Contains(decision.Rules, r => r.Rule == "authority.approval_required");
        }

        [Fact]
        public void UnsupportedOrderTypeIsBlockedWithTheVenueReason()
        {
            var capabilities = new VenueCapabilities
            {
                Venue = VenueId.Kraken,
                DisplayName = "Kraken (Spot)",
                Exposure = ExposureKind.Inventory,
                AssetClasses = new[] { AssetClass.Crypto },
                SupportsAttachedProtection = false,
                OrderTypes = new[] { OrderType.Market },
                Limitations = { ["SupportsAttachedProtection"] = "no brackets here" }
            };
            var decision = Evaluate(Proposal(type: OrderType.Limit, stopLoss: 95_000m), capabilities: capabilities);
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "ordertype.unsupported"));
            Assert.True(Failed(decision, "protection.unsupported"));
            Assert.Contains(decision.Rules, r => r.Rule == "protection.unsupported" && r.Detail == "no brackets here");
        }

        [Fact]
        public void StopOnTheWrongSideOfEntryIsRejected()
        {
            // A buy with a stop *above* entry would trigger the moment it is placed.
            var decision = Evaluate(Proposal(side: OrderSide.Buy, stopLoss: 105_000m));
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "stoploss.wrong_side"));
        }

        [Fact]
        public void QuantityBelowVenueMinimumIsRejected()
        {
            var decision = Evaluate(Proposal(qty: 0.00001m, stopLoss: 95_000m));
            Assert.True(Failed(decision, "qty.below_minimum"));
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
        }

        [Fact]
        public void PortfolioLimitsMeasureTheAfterPictureNotJustTheOrder()
        {
            var portfolio = new RiskPortfolioState
            {
                GrossExposure = 4_950m,
                Equity = 10_000m,
                PeakEquity = 10_000m,
                FreeInventory = { ["BTC"] = 10m },
                AvailableFunds = 10_000m
            };
            // $100 on its own is fine; it is the resulting 5,050 gross that breaches.
            var decision = Evaluate(Proposal(stopLoss: 95_000m), portfolio: portfolio);
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "portfolio.gross_exposure"));
            Assert.Equal(5_050m, decision.ProjectedGrossExposure);
        }

        [Fact]
        public void FirmDailyLossAndDrawdownBlockNewExposure()
        {
            var lossy = new RiskPortfolioState
            {
                Equity = 10_000m,
                PeakEquity = 10_000m,
                DailyRealizedPnL = -300m,
                FreeInventory = { ["BTC"] = 10m }
            };
            Assert.True(Failed(Evaluate(Proposal(stopLoss: 95_000m), portfolio: lossy), "firm.daily_loss"));

            var drawn = new RiskPortfolioState
            {
                Equity = 8_000m,
                PeakEquity = 10_000m,
                FreeInventory = { ["BTC"] = 10m }
            };
            Assert.True(Failed(Evaluate(Proposal(stopLoss: 95_000m), portfolio: drawn), "firm.drawdown"));
        }

        [Fact]
        public void AnUnknownOrderBlocksAllNewExposure()
        {
            var ops = new RiskOperationalState { UnknownOrders = 1, VenueOrderPathHealthy = true };
            var decision = Evaluate(Proposal(stopLoss: 95_000m), ops: ops);
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "orders.unknown_outstanding"));
        }

        [Fact]
        public void UnreconciledBreaksAndSafeModeBlock()
        {
            Assert.True(Failed(Evaluate(Proposal(stopLoss: 95_000m),
                ops: new RiskOperationalState { UnreconciledBreaks = 2, VenueOrderPathHealthy = true }),
                "reconciliation.breaks"));

            Assert.True(Failed(Evaluate(Proposal(stopLoss: 95_000m),
                ops: new RiskOperationalState { SafeModeActive = true, SafeModeReason = "tripped", VenueOrderPathHealthy = true }),
                "safemode.active"));
        }

        [Fact]
        public void DegradedOrderPathBlocksSubmission()
        {
            var decision = Evaluate(Proposal(stopLoss: 95_000m),
                ops: new RiskOperationalState { VenueOrderPathHealthy = false });
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.True(Failed(decision, "venue.order_path_down"));
        }

        [Fact]
        public void EveryLayerIsRepresentedInTheDecisionRecord()
        {
            // A rejection has to be explainable, so the record keeps passes as well as failures.
            var decision = Evaluate(Proposal(stopLoss: 95_000m));
            foreach (var layer in new[] { RiskLayer.DataIntegrity, RiskLayer.OrderValidity, RiskLayer.TradeRisk,
                                          RiskLayer.StrategyRisk, RiskLayer.VenueRisk, RiskLayer.PortfolioRisk,
                                          RiskLayer.OperationalRisk })
                Assert.Contains(decision.Rules, r => r.Layer == layer);
        }

        [Fact]
        public void MissingProtectionIsASoftControlNotAHardBlock()
        {
            var decision = Evaluate(Proposal());
            Assert.Equal(RiskVerdict.RequiresApproval, decision.Verdict);
            Assert.Contains(decision.Rules, r => r.Rule == "trade.no_protection" && r.Severity == RiskSeverity.Soft);
        }

        // ── the remaining hard stops, each just past its limit and (where there is one) just inside it ──

        private static void AssertBlockedBy(string rule, RiskDecision decision)
        {
            Assert.Equal(RiskVerdict.Rejected, decision.Verdict);
            Assert.Contains(decision.Rules, r => r.Rule == rule && r.Severity == RiskSeverity.Hard);
        }

        /// <summary>A clean $100 buy with its stop, so only the rule under test can reject it.</summary>
        private static TradeProposal Buy() => Proposal(stopLoss: 95_000m);

        private static TradeProposal Sell() => Proposal(side: OrderSide.Sell, stopLoss: 105_000m);

        private static RiskPortfolioState Holding(decimal net = 0m, decimal funds = 10_000m, decimal? dailyPnL = null,
            int? openPositions = null, decimal instrument = 0m, decimal venue = 0m)
        {
            var state = new RiskPortfolioState
            {
                Equity = 10_000m, PeakEquity = 10_000m, NetExposure = net, AvailableFunds = funds, FreeInventory = { ["BTC"] = 10m },
                ExposureByInstrument = { ["crypto:BTC/USD"] = instrument }, ExposureByVenue = { [VenueId.Kraken] = venue }
            };
            if (dailyPnL is { } pnl) state.DailyPnLByStrategy["strategy-a"] = pnl;
            if (openPositions is { } open) state.OpenPositionsByStrategy["strategy-a"] = open;
            return state;
        }

        [Fact]
        public void AStrategyAtItsDailyLossBudgetIsStopped()
        {
            AssertBlockedBy("strategy.daily_loss", Evaluate(Buy(), Holding(dailyPnL: -100m)));
            AssertBlockedBy("strategy.daily_loss", Evaluate(Buy(), Holding(dailyPnL: -250m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), Holding(dailyPnL: -99.99m)).Verdict);
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), Holding(dailyPnL: 250m)).Verdict); // a good day is not a loss
        }

        [Fact]
        public void AnotherStrategysLossesAndPositionsDoNotStopThisOne()
        {
            var state = Holding();
            state.DailyPnLByStrategy["strategy-b"] = -1_000m;
            state.OpenPositionsByStrategy["strategy-b"] = 50;
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), state).Verdict);
        }

        [Fact]
        public void AStrategyHoldingItsMaximumPositionsCannotOpenAnother()
        {
            AssertBlockedBy("strategy.position_count", Evaluate(Buy(), Holding(openPositions: 5)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), Holding(openPositions: 4)).Verdict);
        }

        [Fact]
        public void ASpotBuyCannotSpendMoreThanTheCash()
        {
            AssertBlockedBy("cash.insufficient", Evaluate(Buy(), Holding(funds: 99.99m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), Holding(funds: 100m)).Verdict);
        }

        [Fact]
        public void ADerivativeBuyNeedsItsMarginFree()
        {
            RiskDecision Decide(decimal funds, decimal? marginFactor) => Evaluate(Buy(), Holding(funds: funds),
                capabilities: SpotCapabilities(supportsShort: true, exposure: ExposureKind.Derivative),
                instrument: SpotInstrument(exposure: ExposureKind.Derivative, marginFactor: marginFactor));

            // $100 at a 20% margin factor needs $20; with no factor published it needs the whole $100.
            AssertBlockedBy("margin.insufficient", Decide(19.99m, 20m));
            Assert.Equal(RiskVerdict.Approved, Decide(20m, 20m).Verdict);
            AssertBlockedBy("margin.insufficient", Decide(99.99m, null));
        }

        [Fact]
        public void ADerivativeCannotBeSoldWhereTheVenueHasNoShorts()
        {
            var derivative = SpotInstrument(exposure: ExposureKind.Derivative);
            var decision = Evaluate(Sell(), instrument: derivative,
                capabilities: SpotCapabilities(supportsShort: false, exposure: ExposureKind.Derivative));
            AssertBlockedBy("short.unsupported", decision);
            Assert.Contains(decision.Rules, r => r.Rule == "short.unsupported" && r.Detail == "spot cannot short");
            Assert.Equal(RiskVerdict.Approved, Evaluate(Sell(), instrument: derivative,
                capabilities: SpotCapabilities(supportsShort: true, exposure: ExposureKind.Derivative)).Verdict);
        }

        [Fact]
        public void NetExposureIsLimitedBothWays()
        {
            AssertBlockedBy("portfolio.net_exposure", Evaluate(Buy(), Holding(net: 2_900.01m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), Holding(net: 2_900m)).Verdict);
            AssertBlockedBy("portfolio.net_exposure", Evaluate(Sell(), Holding(net: -2_900.01m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Sell(), Holding(net: 3_050m)).Verdict); // selling down an excess
        }

        [Fact]
        public void ConcentrationInOneInstrumentAndAtOneVenueIsLimited()
        {
            AssertBlockedBy("portfolio.concentration", Evaluate(Buy(), Holding(instrument: 900.01m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), Holding(instrument: 900m)).Verdict);
            AssertBlockedBy("portfolio.venue_exposure", Evaluate(Buy(), Holding(venue: 3_900.01m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), Holding(venue: 3_900m)).Verdict);
        }

        [Fact]
        public void AQuantityOffTheVenueStepIsRejected()
        {
            AssertBlockedBy("qty.precision", Evaluate(Proposal(qty: 0.001005m, stopLoss: 95_000m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Proposal(qty: 0.00101m, stopLoss: 95_000m)).Verdict);
        }

        [Fact]
        public void AQuantityMustBePositiveAndWithinTheVenueMaximum()
        {
            AssertBlockedBy("qty.positive", Evaluate(Proposal(qty: 0m, stopLoss: 95_000m)));
            AssertBlockedBy("qty.positive", Evaluate(Proposal(qty: -0.001m, stopLoss: 95_000m)));
            AssertBlockedBy("qty.above_maximum", Evaluate(Buy(), instrument: SpotInstrument(maxQuantity: 0.00099m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Buy(), instrument: SpotInstrument(maxQuantity: 0.001m)).Verdict);
        }

        [Fact]
        public void LimitAndStopOrdersNeedTheirPrice()
        {
            AssertBlockedBy("limit.price_required", Evaluate(Proposal(type: OrderType.Limit, stopLoss: 95_000m)));
            AssertBlockedBy("stop.price_required", Evaluate(Proposal(type: OrderType.StopLoss, stopLoss: 95_000m)));
        }

        [Fact]
        public void ATargetOnTheWrongSideOfEntryIsRejected()
        {
            AssertBlockedBy("takeprofit.wrong_side", Evaluate(Proposal(stopLoss: 95_000m, takeProfit: 99_000m)));
            AssertBlockedBy("takeprofit.wrong_side", Evaluate(Proposal(side: OrderSide.Sell, stopLoss: 105_000m, takeProfit: 101_000m)));
            Assert.Equal(RiskVerdict.Approved, Evaluate(Proposal(stopLoss: 95_000m, takeProfit: 110_000m)).Verdict);
            Assert.Equal(RiskVerdict.Approved, Evaluate(Proposal(side: OrderSide.Sell, stopLoss: 105_000m, takeProfit: 90_000m)).Verdict);
        }

        [Fact]
        public void AnInstrumentTheVenueCannotTradeIsRejected()
        {
            AssertBlockedBy("market.not_tradeable", Evaluate(Buy(), instrument: SpotInstrument(tradeable: false)));
            AssertBlockedBy("venue.no_mapping", Evaluate(Buy(), instrument: SpotInstrument(venue: VenueId.Binance)));
            var unknown = new RiskEngine(Limits).Evaluate(Buy(), null, SpotCapabilities(), Fresh(), Portfolio(), Clean());
            AssertBlockedBy("instrument.unknown", unknown);
        }

        [Fact]
        public void AnOrderWithNoUsablePriceIsRejected() =>
            AssertBlockedBy("price.unusable", Evaluate(Proposal(price: 0m)));

        [Fact]
        public void RepeatedBrokerRejectionsStopNewOrders()
        {
            RiskDecision After(int rejections) => Evaluate(Buy(), ops: new RiskOperationalState { RecentRejections = rejections });
            int threshold = Limits().RepeatedRejectionThreshold;
            AssertBlockedBy("orders.repeated_rejection", After(threshold));
            Assert.Equal(RiskVerdict.Approved, After(threshold - 1).Verdict);
        }
    }
}
