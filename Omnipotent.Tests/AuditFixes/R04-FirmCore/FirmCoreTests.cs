using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Journal;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P010_OmniTrader;

namespace Omnipotent.Tests.AuditFixes.R04_FirmCore
{
    public sealed class FirmCoreTests : IDisposable
    {
        private readonly string dbPath = Path.Combine(Path.GetTempPath(), $"ot-r04-{Guid.NewGuid():N}.db");
        private readonly OmniTraderDb db;
        private readonly VenueRegistry venues = new();
        private readonly EmergencyControls emergency = new();
        private readonly FirmOrderRepository orders;
        private readonly InstrumentMaster instruments;
        private readonly FirmLedger ledger;
        private readonly OrderService service;
        private readonly ScriptedVenue venue = new();
        private readonly string apple;

        public FirmCoreTests()
        {
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            venues.Register(venue);
            orders = new FirmOrderRepository(db);
            instruments = new InstrumentMaster(new InstrumentRepository(db), venues);
            instruments.Upsert(new VenueInstrumentDescriptor
            {
                Venue = VenueId.Trading212, VenueSymbol = "AAPL_US_EQ", DisplayName = "AAPL",
                AssetClass = AssetClass.Equity, BaseAsset = "AAPL", QuoteCurrency = "USD"
            }, ExposureKind.Inventory);
            apple = instruments.Resolve("AAPL_US_EQ", VenueId.Trading212)!.Id;
            instruments.NoteDataUpdate(apple, "test");
            ledger = new FirmLedger(new LedgerRepository(db), new ReconciliationRepository(db), instruments);
            service = new OrderService(venues, instruments, new RiskEngine(() => new RiskLimits()), emergency, orders,
                new RiskDecisionRepository(db), ledger, new AlertService(new AlertRepository(db)), new AuditRepository(db),
                () => Task.FromResult(Book()));
        }

        public void Dispose()
        {
            db.Dispose();
            try { File.Delete(dbPath); } catch { }
        }

        private RiskPortfolioState Book() => new()
        {
            Equity = 5_000m, PeakEquity = 5_000m,
            HeldQuantity = ledger.Positions.ToDictionary(p => RiskPortfolioState.PositionKey(p.InstrumentId, p.Venue, p.Environment), p => p.Quantity),
            FreeInventory = new() { ["AAPL"] = Math.Max(0m, ledger.Positions.Sum(p => p.Quantity)) },
            Accounts = accounts()
        };

        /// <summary>The accounts the valuation read, if a test wants it to have read any.</summary>
        private Func<Dictionary<string, RiskAccountState>> accounts = () => new(StringComparer.OrdinalIgnoreCase);

        private Task HoldAsync(decimal quantity) => ledger.AdoptExternalHoldingAsync(VenueId.Trading212, TradingEnvironment.Live,
            apple, ExposureKind.Inventory, quantity, 100m);

        private TradeProposal Ticket(OrderSide side, decimal quantity, decimal? stop = null, decimal price = 100m,
            ExecutionAuthority authority = ExecutionAuthority.ApprovalRequired) => new()
        {
            Id = Guid.NewGuid().ToString("N"), InstrumentId = apple, Venue = VenueId.Trading212, Environment = TradingEnvironment.Live,
            AccountId = "trading212-live", Side = side, Type = OrderType.Market, Quantity = quantity, DecisionPrice = price,
            StopLossPrice = stop, Authority = authority
        };

        private FirmOrder Stored(string id, OrderSide side, decimal quantity, FirmOrderState state) => new()
        {
            Id = id, ClientReference = "OT" + id, ProposalId = "p" + id, RiskDecisionId = "d", Venue = VenueId.Trading212,
            Environment = TradingEnvironment.Live, AccountId = "trading212-live", InstrumentId = apple, VenueSymbol = "AAPL_US_EQ",
            Side = side, Type = OrderType.Market, Quantity = quantity, DecisionPrice = 100m, State = state
        };

        // ── I0374: closing under safe mode and kill switches ──────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACloseIsAcceptedWhileTradingIsStopped_AndAnOpeningIsNot(bool killSwitch)
        {
            await HoldAsync(5m);
            if (killSwitch) emergency.Engage(new KillSwitch { Kind = KillScopeKind.Firm, Reason = "stop", TriggeredBy = "klives" });
            else emergency.EnterSafeMode("breach", "risk-engine", automatic: true);

            Assert.Equal(RiskVerdict.Rejected, (await service.SubmitProposalAsync(Ticket(OrderSide.Buy, 1m), "t")).Decision.Verdict);
            Assert.Equal(RiskVerdict.Rejected, (await service.SubmitProposalAsync(Ticket(OrderSide.Sell, 6m), "t")).Decision.Verdict);
            Assert.Equal(RiskVerdict.Rejected, (await service.SubmitProposalAsync(Ticket(OrderSide.Sell, 5m, stop: 120m), "t")).Decision.Verdict);
            Assert.Equal(0, venue.Submissions);

            var close = await service.SubmitProposalAsync(Ticket(OrderSide.Sell, 5m), "t");
            Assert.True(close.AwaitingApproval, close.Decision.Summary);
            var sent = await service.ApproveAsync(close.Order!.Id, "klives");
            Assert.Equal(1, venue.Submissions);
            Assert.Equal(FirmOrderState.Acknowledged, sent!.State);

            // All of it is spoken for by the order at the venue, so another close would open a short.
            Assert.Equal(RiskVerdict.Rejected, (await service.SubmitProposalAsync(Ticket(OrderSide.Sell, 1m), "t")).Decision.Verdict);
            Assert.Equal(1, venue.Submissions);
        }

        [Fact]
        public async Task AHeldCloseIsMeasuredAgain_WhenItIsApproved()
        {
            await HoldAsync(5m);
            await orders.UpsertAsync(Stored("a", OrderSide.Sell, 5m, FirmOrderState.AwaitingApproval));
            await orders.UpsertAsync(Stored("b", OrderSide.Sell, 5m, FirmOrderState.AwaitingApproval));
            emergency.EnterSafeMode("breach", "risk-engine");

            // The first is at the venue and speaks for everything held.
            Assert.Equal(FirmOrderState.Acknowledged, (await service.ApproveAsync("a", "klives"))!.State);
            var second = await service.ApproveAsync("b", "klives");
            Assert.Equal(FirmOrderState.RiskRejected, second!.State);
            Assert.Equal(1, venue.Submissions);

            // Closed elsewhere since it was proposed: nothing left to reduce.
            await orders.UpsertAsync(Stored("c", OrderSide.Sell, 1m, FirmOrderState.AwaitingApproval));
            await HoldAsync(0m);
            Assert.Equal(FirmOrderState.RiskRejected, (await service.ApproveAsync("c", "klives"))!.State);
            Assert.Equal(1, venue.Submissions);
        }

        private VenueOrderSnapshot AtVenue(string id, decimal quantity, decimal filled, OrderStatus status) => new()
        {
            Venue = VenueId.Trading212, VenueOrderId = id, VenueSymbol = "AAPL_US_EQ", Side = OrderSide.Sell,
            Quantity = quantity, FilledQuantity = filled, AverageFillPrice = filled > 0m ? 100m : null, Status = status
        };

        private void AtBroker(decimal quantity) => venue.Holdings = () => new[]
        {
            new VenuePositionSnapshot { Venue = VenueId.Trading212, VenueSymbol = "AAPL_US_EQ", Quantity = quantity, Exposure = ExposureKind.Inventory }
        };

        private async Task<FirmPosition> HoldWithARestingExitAsync()
        {
            await HoldAsync(5m);
            AtBroker(5m);
            var exit = Stored("exit", OrderSide.Sell, 5m, FirmOrderState.Working);
            exit.VenueOrderId = "v-exit";
            await orders.UpsertAsync(exit);
            service.CancelCheckInterval = TimeSpan.Zero;
            emergency.EnterSafeMode("breach", "risk-engine", automatic: true);
            return Assert.Single(ledger.Positions);
        }

        private Task<(OrderSubmissionResult? Result, string? Refusal)> ReduceAsync(FirmPosition position, decimal price = 40m, decimal quantity = 5m)
            => service.ReduceAsync(position, quantity, q => new TradeProposal
        {
            Id = Guid.NewGuid().ToString("N"), InstrumentId = position.InstrumentId, Venue = position.Venue, Environment = position.Environment,
            AccountId = position.AccountId, Side = OrderSide.Sell, Type = OrderType.Market, Quantity = q, DecisionPrice = price,
            Authority = ExecutionAuthority.Automated
        }, "klives");

        private Task<List<Alert>> OpenAlertsAsync() => new AlertRepository(db).ListAsync(openOnly: true, limit: 50);

        [Fact]
        public async Task TheReductionTakesARestingExitBack_ThenCloses()
        {
            var position = await HoldWithARestingExitAsync();
            Assert.Equal("exit", Assert.Single(await service.ListClosesAsync(apple, VenueId.Trading212, TradingEnvironment.Live, 5m)).Id);
            // The venue takes a moment to show it gone, and nothing may be sent before that.
            int asked = 0;
            venue.Snapshot = id =>
            {
                if (id != "v-exit") return AtVenue(id, 5m, 0m, OrderStatus.Open);
                Assert.Equal(0, venue.Submissions);
                return AtVenue(id, 5m, 0m, ++asked < 3 ? OrderStatus.Open : OrderStatus.Cancelled);
            };
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(refusal);
            Assert.True(result!.Submitted, result.Decision.Summary);
            Assert.Equal(5m, result.Order!.Quantity);
            Assert.Equal(1, venue.Submissions);
            Assert.Equal(FirmOrderState.Cancelled, (await orders.GetAsync("exit"))!.State);
        }

        [Fact]
        public async Task TheReductionClosesOnlyWhatACancelledExitLeft()
        {
            var position = await HoldWithARestingExitAsync();
            venue.Snapshot = id => id == "v-exit" ? AtVenue(id, 5m, 2m, OrderStatus.Cancelled) : AtVenue(id, 3m, 0m, OrderStatus.Open);
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(refusal);
            Assert.True(result!.Submitted, result.Decision.Summary);
            Assert.Equal(3m, result.Order!.Quantity);
        }

        [Fact]
        public async Task TheReductionSendsNothing_WhileAnExitMayStillFill()
        {
            var position = await HoldWithARestingExitAsync();
            venue.Snapshot = id => AtVenue(id, 5m, 0m, OrderStatus.Open);
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(result);
            Assert.Contains("not confirmed", refusal);
            Assert.Equal(0, venue.Submissions);

            // One whose outcome is unknown may have sold it all already.
            var lost = (await orders.GetAsync("exit"))!;
            lost.State = FirmOrderState.Unknown;
            await orders.UpsertAsync(lost);
            (result, refusal) = await ReduceAsync(position);
            Assert.Null(result);
            Assert.Contains("outcome is unknown", refusal);
            Assert.Equal(0, venue.Submissions);
        }

        [Fact]
        public async Task TheReductionIsSizedByTheVenue_WhenItHoldsLessThanTheBook()
        {
            await HoldAsync(10m);
            AtBroker(6m);
            emergency.EnterSafeMode("breach", "risk-engine", automatic: true);
            var position = Assert.Single(ledger.Positions);
            Assert.True(await service.ReadVenueQuantitiesAsync(VenueId.Trading212, TradingEnvironment.Live));
            Assert.Equal(6m, position.VenueQuantity);

            var (result, refusal) = await ReduceAsync(position, 40m, 10m);
            Assert.Null(refusal);
            Assert.True(result!.Submitted, result.Decision.Summary);
            Assert.Equal(6m, Assert.Single(venue.Sent).Qty);

            position.VenueQuantity = -1m;
            (result, refusal) = await ReduceAsync(position, 40m, 10m);
            Assert.Null(result);
            Assert.Contains("Nothing is left", refusal);
            Assert.Equal(1, venue.Submissions);
        }

        [Theory]
        [InlineData(10, 6, 6)]
        [InlineData(6, 10, 6)]
        [InlineData(-10, -6, -6)]
        [InlineData(10, -6, 0)]
        [InlineData(10, 0, 0)]
        [InlineData(10, null, 10)]
        public void WhatMayBeClosed_IsTheSmallerOfBookAndVenue(int book, int? atVenue, int closable)
            => Assert.Equal(closable, FirmPosition.ClosableOf(book, atVenue));

        [Fact]
        public async Task ACloseThatNeedsApproval_LeavesTheStopWorking_UntilItIsApproved()
        {
            var position = await HoldWithARestingExitAsync();
            var (result, refusal) = await ReduceAsync(position, 60m); // 300, above the soft cap of 250
            Assert.Null(refusal);
            Assert.True(result!.AwaitingApproval, result.Decision.Summary);
            Assert.Equal(5m, result.Order!.Quantity);
            Assert.Empty(venue.Cancelled);
            Assert.Equal(0, venue.Submissions);
            Assert.Equal(FirmOrderState.Working, (await orders.GetAsync("exit"))!.State);

            // The stop sold two before the approval.
            venue.Snapshot = id => id == "v-exit" ? AtVenue(id, 5m, 2m, OrderStatus.Cancelled) : AtVenue(id, 3m, 0m, OrderStatus.Open);
            AtBroker(3m);
            var sent = await service.ApproveAsync(result.Order.Id, "klives");
            Assert.Equal(FirmOrderState.Working, sent!.State);
            Assert.Contains("v-exit", venue.Cancelled);
            Assert.Equal(3m, Assert.Single(venue.Sent).Qty);
            Assert.Equal(3m, (await orders.GetAsync(sent.Id))!.Quantity);
            Assert.DoesNotContain(await OpenAlertsAsync(), a => a.Title == "Position without an exit");
        }

        [Fact]
        public async Task AnApprovedReductionWithNothingLeft_TouchesNoOrder()
        {
            var position = await HoldWithARestingExitAsync();
            var (result, _) = await ReduceAsync(position, 60m);
            AtBroker(0m);
            Assert.Equal(FirmOrderState.RiskRejected, (await service.ApproveAsync(result!.Order!.Id, "klives"))!.State);
            Assert.Empty(venue.Cancelled);
            Assert.Equal(0, venue.Submissions);
        }

        [Fact]
        public async Task ACloseTheRiskEngineRefuses_LeavesTheStopWorking()
        {
            var position = await HoldWithARestingExitAsync();
            var (result, refusal) = await ReduceAsync(position, 0m); // no usable price
            Assert.Null(refusal);
            Assert.Equal(RiskVerdict.Rejected, result!.Decision.Verdict);
            Assert.Null(result.Order);
            Assert.Empty(venue.Cancelled);
            Assert.Equal(0, venue.Submissions);
            Assert.Equal(FirmOrderState.Working, (await orders.GetAsync("exit"))!.State);
        }

        [Fact]
        public async Task ACloseTheBrokerRefuses_SaysWhichExitIsGone()
        {
            var position = await HoldWithARestingExitAsync();
            venue.Snapshot = id => AtVenue(id, 5m, 0m, OrderStatus.Cancelled);
            venue.Answer = _ => VenueSubmissionResult.Rejected("market closed");
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(refusal);
            Assert.Equal(FirmOrderState.Rejected, result!.Order!.State);
            Assert.Contains("market closed", result.Order.Error);
            Assert.Contains("OTexit", result.Order.Error);
            Assert.Equal(result.Order.Error, (await orders.GetAsync(result.Order.Id))!.Error);
            var alert = Assert.Single(await OpenAlertsAsync(), a => a.Title == "Position without an exit");
            Assert.Equal(AlertSeverity.Critical, alert.Severity);
            Assert.Contains("OTexit", alert.Message);
        }

        /// <summary>Five coins from a filled firm entry, whose attached stop the venue holds as an order of its own.</summary>
        private async Task<(ScriptedVenue Kraken, FirmPosition Position, List<VenueOrderSnapshot> Working)> HoldWithAnAttachedStopAsync()
        {
            var kraken = new ScriptedVenue { Venue = VenueId.Kraken };
            venues.Register(kraken);
            instruments.Upsert(new VenueInstrumentDescriptor
            {
                Venue = VenueId.Kraken, VenueSymbol = "BTCUSD", DisplayName = "BTC/USD",
                AssetClass = AssetClass.Crypto, BaseAsset = "BTC", QuoteCurrency = "USD"
            }, ExposureKind.Inventory);
            string coin = instruments.Resolve("BTCUSD", VenueId.Kraken)!.Id;
            instruments.NoteDataUpdate(coin, "test");
            await ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, coin, ExposureKind.Inventory, 5m, 40m);
            await orders.UpsertAsync(new FirmOrder
            {
                Id = "entry", ClientReference = "OTentry", ProposalId = "pentry", RiskDecisionId = "d", Venue = VenueId.Kraken,
                Environment = TradingEnvironment.Live, AccountId = "kraken-live", InstrumentId = coin, VenueSymbol = "BTCUSD", Side = OrderSide.Buy,
                Type = OrderType.Market, Quantity = 5m, FilledQuantity = 5m, DecisionPrice = 40m, StopLossPrice = 30m, VenueOrderId = "O-ENTRY",
                State = FirmOrderState.Filled
            });
            VenueOrderSnapshot Leg(string id, string parent) => new()
            {
                Venue = VenueId.Kraken, VenueOrderId = id, ParentVenueOrderId = parent, VenueSymbol = "XBTUSD", Side = OrderSide.Sell,
                Quantity = 5m, Status = OrderStatus.Open, Price = 30m
            };
            // The second belongs to a live session: its entry is not one of the firm's orders.
            var working = new List<VenueOrderSnapshot> { Leg("O-STOP", "O-ENTRY"), Leg("O-SESSION", "O-ELSEWHERE") };
            kraken.Working = () => working.Where(o => !kraken.Cancelled.Contains(o.VenueOrderId)).ToList();
            kraken.Holdings = () => new[]
            {
                new VenuePositionSnapshot { Venue = VenueId.Kraken, VenueSymbol = "BTCUSD", Quantity = 5m, Exposure = ExposureKind.Inventory }
            };
            kraken.Account = account =>
            {
                account.Inventory["BTC"] = 5m;
                account.Reserved["BTC"] = kraken.Working().Where(o => o.VenueOrderId == "O-STOP").Sum(o => o.Quantity);
                return account;
            };
            service.CancelCheckInterval = TimeSpan.Zero;
            emergency.EnterSafeMode("breach", "risk-engine", automatic: true);
            return (kraken, Assert.Single(ledger.Positions), working);
        }

        [Fact]
        public async Task AnAttachedStopAtKrakenIsCancelled_ThenThePositionCloses()
        {
            var (kraken, position, _) = await HoldWithAnAttachedStopAsync();
            var (exits, unknown) = await service.ListRestingClosesAsync(position.InstrumentId, VenueId.Kraken, TradingEnvironment.Live, 5m);
            var stop = Assert.Single(exits);
            Assert.Equal(("O-STOP", OrderType.StopLoss, 5m, (decimal?)30m, 0m), (stop.Id, stop.Type, stop.Quantity, stop.StopPrice, unknown));

            // Kraken goes on listing it for a moment, and nothing may be sent before it is gone.
            var before = kraken.Working;
            int asked = 0;
            kraken.Working = () =>
            {
                Assert.Equal(0, kraken.Submissions);
                return kraken.Cancelled.Contains("O-STOP") && ++asked > 2 ? before() : before().Append(new VenueOrderSnapshot
                {
                    Venue = VenueId.Kraken, VenueOrderId = "O-STOP", ParentVenueOrderId = "O-ENTRY", VenueSymbol = "XBTUSD",
                    Side = OrderSide.Sell, Quantity = 5m, Status = OrderStatus.Open, Price = 30m
                }).DistinctBy(o => o.VenueOrderId).ToList();
            };
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(refusal);
            Assert.True(result!.Submitted, result.Decision.Summary);
            Assert.Equal("O-STOP", Assert.Single(kraken.Cancelled.Distinct()));
            Assert.Equal(5m, Assert.Single(kraken.Sent).Qty);
        }

        [Fact]
        public async Task NothingIsSent_WhenKrakenCannotSayWhatRestsOrWhatIsLeft()
        {
            var (kraken, position, _) = await HoldWithAnAttachedStopAsync();
            var working = kraken.Working;
            kraken.Working = () => throw new HttpRequestException("down");
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(result);
            Assert.Contains("could not be asked", refusal);
            Assert.Empty(kraken.Cancelled);

            // The stop is off, and may have sold before it went.
            kraken.Working = working;
            kraken.Holdings = () => throw new HttpRequestException("down");
            (result, refusal) = await ReduceAsync(position);
            Assert.Null(result);
            Assert.Contains("could not be asked what is left", refusal);
            Assert.Contains("O-STOP", refusal);
            Assert.Equal(0, kraken.Submissions);
            Assert.Contains(await OpenAlertsAsync(), a => a.Title == "Position without an exit");
        }

        [Fact]
        public async Task OnceTheStopIsOff_AFailedReadIsTriedAgain_AndTheCloseIsSent()
        {
            var (kraken, position, _) = await HoldWithAnAttachedStopAsync();
            var (working, holdings) = (kraken.Working, kraken.Holdings);
            int failures = 0;
            IReadOnlyList<T> Limited<T>(Func<IReadOnlyList<T>> read)
                => !kraken.Cancelled.IsEmpty && ++failures is 1 or 3 or 4 ? throw new InvalidOperationException("EAPI:Rate limit exceeded") : read();
            kraken.Working = () => Limited(working);   // fails, then answers
            kraken.Holdings = () => Limited(holdings); // fails twice, then answers
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(refusal);
            Assert.True(result!.Submitted, result.Decision.Summary);
            Assert.Equal(5, failures);
            Assert.Equal(5m, Assert.Single(kraken.Sent).Qty);
            // It was accepted the first time; only the answer to the read was missing.
            Assert.Single(kraken.Cancelled);
            Assert.DoesNotContain(await OpenAlertsAsync(), a => a.Title == "Position without an exit");
        }

        [Fact]
        public async Task APlanOverManyPositions_ReadsTheWorkingOrdersOnce()
        {
            var (kraken, _, _) = await HoldWithAnAttachedStopAsync();
            await HoldAsync(5m);
            foreach (var coin in new[] { "ETH", "SOL" })
            {
                instruments.Upsert(new VenueInstrumentDescriptor
                {
                    Venue = VenueId.Kraken, VenueSymbol = coin + "USD", DisplayName = coin + "/USD",
                    AssetClass = AssetClass.Crypto, BaseAsset = coin, QuoteCurrency = "USD"
                }, ExposureKind.Inventory);
                await ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, instruments.Resolve(coin + "USD", VenueId.Kraken)!.Id,
                    ExposureKind.Inventory, 1m, 10m);
            }
            int reads = 0;
            var working = kraken.Working;
            kraken.Working = () => { reads++; return working(); };
            var positions = ledger.Positions.ToList();
            Assert.Equal(4, positions.Count);
            var closes = await service.ListRestingClosesAsync(positions);
            Assert.Equal(1, reads);
            for (int i = 0; i < positions.Count; i++)
                Assert.Equal(positions[i].InstrumentId.Contains("BTC") ? new[] { "O-STOP" } : Array.Empty<string>(), closes[i].Resting.Select(r => r.Id));

            // One failed read speaks for all of Kraken's, and for nobody else's.
            kraken.Working = () => { reads++; throw new HttpRequestException("down"); };
            closes = await service.ListRestingClosesAsync(positions);
            Assert.Equal(2, reads);
            for (int i = 0; i < positions.Count; i++) Assert.Equal(positions[i].Venue == VenueId.Kraken, closes[i].Unreadable != null);
        }

        [Fact]
        public async Task AReductionAsksKrakenOnceForEachDecision()
        {
            var (kraken, position, _) = await HoldWithAnAttachedStopAsync();
            int working = 0, account = 0, holdings = 0;
            var (readWorking, readHoldings) = (kraken.Working, kraken.Holdings);
            // The valuation has read the account; its balances say what the stop reserves.
            accounts = () =>
            {
                var read = kraken.GetAccountAsync().Result;
                return new(StringComparer.OrdinalIgnoreCase)
                {
                    [RiskPortfolioState.AccountKey(VenueId.Kraken, TradingEnvironment.Live)] = new RiskAccountState
                    {
                        Inventory = read.Inventory, Reserved = read.Reserved, FreeInventory = new() { ["BTC"] = 0m }, AvailableFunds = 0m
                    }
                };
            };
            kraken.Working = () => { working++; return readWorking(); };
            kraken.Holdings = () => { holdings++; return readHoldings(); };
            kraken.Account = a =>
            {
                account++;
                a.Inventory["BTC"] = 5m;
                a.Reserved["BTC"] = 5m;
                return a;
            };
            var (result, refusal) = await ReduceAsync(position);
            Assert.Null(refusal);
            Assert.True(result!.Submitted, result.Decision.Summary);
            // One to decide and one to see the stop gone; the valuation's account; what is left.
            Assert.Equal((2, 1, 1), (working, account, holdings));
        }

        [Fact]
        public async Task TheReducePreviewNamesTheOrdersItCancels()
        {
            var position = await HoldWithARestingExitAsync();
            var (exits, _) = await service.ListRestingClosesAsync(apple, VenueId.Trading212, TradingEnvironment.Live, 5m);
            FirmRoutes.ReducePlanLine Line(params RestingClose[] cancels) => new()
            {
                Position = position, DisplayName = "AAPL", Quantity = 5m, Price = 100m, Cancels = cancels
            };
            var with = new[] { Line(Assert.Single(exits)) };
            Assert.Contains("cancelled first: 1 for 5 of AAPL on trading212-live", FirmRoutes.ReduceWarning(with));
            Assert.DoesNotContain("wait for approval", FirmRoutes.ReduceWarning(with));
            Assert.NotEqual(FirmRoutes.ReduceToken(null, with), FirmRoutes.ReduceToken(null, new[] { Line() }));
        }

        [Fact]
        public async Task TheReducePreviewSaysWhatIsSmaller_WhatWaits_AndWhatIsRefused()
        {
            var position = await HoldWithARestingExitAsync();
            var (exits, _) = await service.ListRestingClosesAsync(apple, VenueId.Trading212, TradingEnvironment.Live, 5m);
            async Task<string?> WarningAsync(decimal price)
            {
                var line = new FirmRoutes.ReducePlanLine { Position = position, DisplayName = "AAPL", Quantity = 5m, Price = price, Cancels = exits };
                line.Decision = await service.AssessReductionAsync(Ticket(OrderSide.Sell, 5m, null, price, ExecutionAuthority.Automated), exits);
                return FirmRoutes.ReduceWarning(new[] { line });
            }
            Assert.DoesNotContain("Will wait for approval", await WarningAsync(40m));
            Assert.Contains("Will wait for approval", await WarningAsync(60m));
            Assert.Contains("Would be refused now", await WarningAsync(0m));
            Assert.Empty(venue.Cancelled);

            position.VenueQuantity = 3m;
            Assert.Contains("Trading212 holds 3, the book says 5", await WarningAsync(40m));
        }

        // ── I0385: controls across a restart ──────────────────────────────────────

        private static async Task UntilAsync(Func<Task<bool>> met)
        {
            for (int i = 0; i < 200; i++) { if (await met()) return; await Task.Delay(25); }
            Assert.Fail("condition not met in time");
        }

        [Fact]
        public async Task KillSwitchesAndSafeModeSurviveARestart()
        {
            var settings = new FirmSettingsRepository(db);
            var before = new EmergencyControls();
            await new EmergencyStateStore(before, settings).RestoreAsync();
            Assert.False(before.SafeModeActive);
            // Its last save must be done before the next start, or it could land on top of what that one stores.
            int saved = 0;
            var save = before.Persist!;
            before.Persist = async state => { await save(state); Interlocked.Increment(ref saved); };
            before.Engage(new KillSwitch { Kind = KillScopeKind.Venue, Scope = "Kraken", Reason = "stop it", TriggeredBy = "klives" });
            before.EnterSafeMode("breach", "klives");
            await UntilAsync(async () => await settings.GetAsync<EmergencyControlsState>(EmergencyStateStore.SettingKey) is { SafeModeActive: true, Switches.Count: 1 } && Volatile.Read(ref saved) == 2);

            var after = new EmergencyControls();
            await new EmergencyStateStore(after, settings).RestoreAsync();
            Assert.True(after.SafeModeActive);
            Assert.Equal("breach", after.SafeModeReason);
            Assert.Equal("stop it", Assert.Single(after.Active).Reason);

            // Cleared stays cleared.
            after.ExitSafeMode("klives");
            await UntilAsync(async () => await settings.GetAsync<EmergencyControlsState>(EmergencyStateStore.SettingKey) is { SafeModeActive: false });
        }

        [Fact]
        public async Task ControlsThatCannotBeRead_StopTrading_AndAreKept()
        {
            var settings = new FirmSettingsRepository(db);
            Task<string?> RawAsync(string key) => db.WithWriteLockAsync(async conn =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT value FROM firm_settings WHERE key='{key}'";
                return await cmd.ExecuteScalarAsync() as string;
            });
            await settings.SetAsync(EmergencyStateStore.SettingKey, new EmergencyControlsState());
            await db.WithWriteLockAsync(conn => OmniTraderDb.ExecuteAsync(conn, "UPDATE firm_settings SET value='{\"Switches\":[{\"Ki' WHERE key='risk.emergency'"));

            var controls = new EmergencyControls();
            await new EmergencyStateStore(controls, settings).RestoreAsync();
            Assert.True(controls.SafeModeActive);
            await UntilAsync(async () => await RawAsync("risk.emergency.unreadable") != null);
            Assert.StartsWith("{\"Switches\":[{\"Ki", await RawAsync("risk.emergency.unreadable"));
            await UntilAsync(async () => { try { return (await settings.GetAsync<EmergencyControlsState>("risk.emergency"))!.SafeModeActive; } catch { return false; } });
        }

        [Fact]
        public async Task AChangeMadeBeforeTheStoredControlsWereRead_IsAddedToThem()
        {
            var settings = new FirmSettingsRepository(db);
            await settings.SetAsync(EmergencyStateStore.SettingKey, new EmergencyControlsState
            {
                Switches = { new KillSwitch { Kind = KillScopeKind.Firm, Reason = "old", TriggeredBy = "klives" } }
            });
            var controls = new EmergencyControls();
            _ = new EmergencyStateStore(controls, settings); // never restored
            controls.EnterSafeMode("new", "klives");
            await UntilAsync(async () => await settings.GetAsync<EmergencyControlsState>(EmergencyStateStore.SettingKey) is { SafeModeActive: true, Switches.Count: 1 });
            Assert.Equal("old", Assert.Single(controls.Active).Reason);
        }

        [Fact]
        public async Task AChangeQueuedWhileTheStoredControlsAreRead_KeepsThem()
        {
            var settings = new FirmSettingsRepository(db);
            await settings.SetAsync(EmergencyStateStore.SettingKey, new EmergencyControlsState
            {
                Switches = { new KillSwitch { Kind = KillScopeKind.Firm, Reason = "old", TriggeredBy = "klives" } }
            });
            var controls = new EmergencyControls();
            var store = new EmergencyStateStore(controls, settings);
            var save = controls.Persist!;
            var saved = new TaskCompletionSource();
            controls.Persist = async state =>
            {
                // Starts, and waits for the gate, with a state taken before the stored one was restored.
                var saving = save(state);
                saved.TrySetResult();
                await saving;
            };

            await store.gate.WaitAsync();
            var restoring = store.RestoreAsync();
            controls.Engage(new KillSwitch { Kind = KillScopeKind.Venue, Scope = "Kraken", Reason = "new", TriggeredBy = "klives" });
            await saved.Task;
            store.gate.Release();
            await restoring;

            await UntilAsync(async () => (await settings.GetAsync<EmergencyControlsState>(EmergencyStateStore.SettingKey))!.Switches.Any(s => s.Reason == "new"));
            Assert.Equal(new[] { "new", "old" },
                (await settings.GetAsync<EmergencyControlsState>(EmergencyStateStore.SettingKey))!.Switches.Select(s => s.Reason).Order());
        }

        // ── I0367: firm limits over live sessions ─────────────────────────────────

        private sealed class Router : IOrderRouter
        {
            public readonly List<OrderRequest> Placed = new();
            public OrderStatus Answer = OrderStatus.Open;
            public Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
            {
                Placed.Add(request);
                return Task.FromResult(new OrderIntent
                {
                    Id = Guid.NewGuid().ToString("N"), IntentId = request.IntentId, DeploymentId = deploymentId,
                    Request = request, Status = Answer, PlacedUtc = DateTime.UtcNow,
                    ExchangeOrderId = Answer == OrderStatus.Rejected ? null : "T" + Placed.Count
                });
            }
            public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default) => Task.CompletedTask;
        }

        private static OrderRequest Coin(OrderSide side, decimal quantity) => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = quantity
        };

        [Fact]
        public async Task LiveSessionOrdersStopAtTheFirmLimits_AndClosesPass()
        {
            var limits = new RiskLimits { MaxGrossExposure = 5_000m, MaxVenueExposure = 1_000m };
            var firm = new RiskPortfolioState
            {
                GrossExposure = 2_000m, ExposureByVenue = new() { [VenueId.Kraken] = 500m }, RatesToReporting = new() { ["USD"] = 0.5m }
            };
            var refused = new List<string>();
            SessionExposureGuard guard = null!;
            guard = new SessionExposureGuard(() => limits, instruments, (_, _) => Task.FromResult(100m),
                _ => { guard.Observe(firm, SessionLimitsTests.KrakenRead(), Array.Empty<VenueMarginPosition>()); return Task.CompletedTask; },
                what => { refused.Add(what); return Task.CompletedTask; });
            var inner = new Router();
            var controls = new EmergencyControls();
            decimal held = 0m;
            var router = new FirmGatedOrderRouter(inner, () => controls, _ => _ => held, null, _ => Task.FromResult<SessionExposureGuard?>(guard));
            async Task<OrderStatus> Send(OrderSide side, decimal quantity) => (await router.PlaceOrderAsync("dep", Coin(side, quantity))).Status;

            // 500 of 1,000 is used; a unit is 100 dollars, 50 in the reporting currency.
            Assert.Equal(OrderStatus.Rejected, await Send(OrderSide.Buy, 11m));
            Assert.Contains("Kraken", Assert.Single(refused));
            Assert.Empty(inner.Placed);

            // One the exchange refuses gives its room back, one it takes keeps it.
            inner.Answer = OrderStatus.Rejected;
            await Send(OrderSide.Buy, 6m);
            inner.Answer = OrderStatus.Open;
            Assert.Equal(OrderStatus.Open, await Send(OrderSide.Buy, 6m));
            held = 6m;
            Assert.Equal(OrderStatus.Rejected, await Send(OrderSide.Buy, 5m));

            // A close is never held to a limit, and makes room.
            limits.MaxVenueExposure = 700m;
            Assert.Equal(OrderStatus.Open, await Send(OrderSide.Sell, 6m));
            held = 0m;
            Assert.Equal(OrderStatus.Open, await Send(OrderSide.Buy, 4m));
            Assert.Equal(OrderStatus.Rejected, await Send(OrderSide.Buy, 1m));

            // A reading that includes all of that replaces the running count.
            Assert.True(guard.Observe(firm, SessionLimitsTests.KrakenRead(DateTime.UtcNow.AddSeconds(1)), Array.Empty<VenueMarginPosition>()));
            Assert.Equal(OrderStatus.Open, await Send(OrderSide.Buy, 4m));
        }

        [Fact]
        public async Task WithoutAMeasurement_OnlyClosesPass()
        {
            var guard = new SessionExposureGuard(() => new RiskLimits(), instruments, (_, _) => Task.FromResult(100m),
                _ => throw new HttpRequestException("down"));
            var inner = new Router();
            var router = new FirmGatedOrderRouter(inner, () => emergency, _ => _ => 1m, null, _ => Task.FromResult<SessionExposureGuard?>(guard));

            var buy = await router.PlaceOrderAsync("dep", Coin(OrderSide.Buy, 0.1m));
            Assert.Equal(OrderStatus.Rejected, buy.Status);
            Assert.Contains("cannot be measured", buy.Error);
            Assert.Equal(OrderStatus.Open, (await router.PlaceOrderAsync("dep", Coin(OrderSide.Sell, 1m))).Status);
        }

        // ── I0364: closing the journal ────────────────────────────────────────────

        private async Task TradeAsync(JournalService journal, string id, OrderSide side, decimal quantity, decimal price)
        {
            var order = Stored(id, side, quantity, FirmOrderState.Filled);
            order.FilledQuantity = quantity;
            order.AverageFillPrice = price;
            await journal.RecordOrderAsync(order);
            await ledger.BookFillAsync(order, quantity, price, 0m);
        }

        [Fact]
        public async Task AFinishedTradeClosesItsJournalRecords_InTheReportingCurrency()
        {
            var repo = new JournalRepository(db);
            var journal = new JournalService(repo, new RiskDecisionRepository(db), instruments, null!); // no candles: no excursions
            async Task<(int Closed, bool Pending)> CloseAsync(decimal? rate)
                => await journal.CloseFinishedAsync(await ledger.FinishedTradesAsync(), "GBP", (_, _) => Task.FromResult(rate));

            await TradeAsync(journal, "open1", OrderSide.Buy, 2m, 100m);
            await TradeAsync(journal, "open2", OrderSide.Buy, 2m, 110m);
            await TradeAsync(journal, "part", OrderSide.Sell, 1m, 120m);
            Assert.Equal((0, false), await CloseAsync(0.5m));

            long before = ledger.TradesFinished;
            await TradeAsync(journal, "last", OrderSide.Sell, 3m, 120m);
            Assert.NotEqual(before, ledger.TradesFinished);
            Assert.Equal((0, true), await CloseAsync(null)); // no rate now: left for later
            Assert.Equal((2, false), await CloseAsync(0.5m));
            Assert.Equal((0, false), await CloseAsync(0.5m));

            var first = (await repo.GetAsync("order-open1"))!;
            Assert.Equal(20m, first.RealizedPnL);
            Assert.Equal("GBP", first.PnLCurrency);
            Assert.Equal(120m, first.ExitPrice);
            Assert.NotNull(first.HoldingPeriod);
            Assert.Equal(10m, (await repo.GetAsync("order-open2"))!.RealizedPnL);
            var last = (await repo.GetAsync("order-last"))!;
            Assert.True(last.ClosesPosition);
            Assert.Null(last.RealizedPnL);
        }

        [Fact]
        public async Task ATradeSoldAtTheBroker_IsClosedToo()
        {
            var repo = new JournalRepository(db);
            var journal = new JournalService(repo, new RiskDecisionRepository(db), instruments, null!);
            await TradeAsync(journal, "buy", OrderSide.Buy, 2m, 100m);
            await ledger.AdoptExternalHoldingAsync(VenueId.Trading212, TradingEnvironment.Live, apple, ExposureKind.Inventory, 0m, 90m);
            await journal.CloseFinishedAsync(await ledger.FinishedTradesAsync(), "USD", (_, _) => Task.FromResult<decimal?>(1m));
            var record = (await repo.GetAsync("order-buy"))!;
            Assert.NotNull(record.ExitTimeUtc);
            Assert.Equal("closed outside the platform", record.ExitReason);
        }

        // ── I0398: screens and alert tests ────────────────────────────────────────

        [Fact]
        public void EachCallerHasItsOwnBudgetAMinute()
        {
            var budget = new TerminalRoutes.CallBudget(2);
            var now = DateTime.UtcNow;
            Assert.True(budget.TryTake("a", now));
            Assert.True(budget.TryTake("a", now.AddSeconds(30)));
            Assert.False(budget.TryTake("a", now.AddSeconds(59)));
            Assert.True(budget.TryTake("b", now.AddSeconds(59)));
            Assert.True(budget.TryTake("a", now.AddSeconds(60)));
            Assert.False(budget.TryTake("a", now.AddSeconds(61)));
        }
    }
}
