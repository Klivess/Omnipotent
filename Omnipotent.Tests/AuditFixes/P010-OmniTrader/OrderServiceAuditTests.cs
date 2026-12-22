using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using System.Collections.Concurrent;

namespace Omnipotent.Tests.AuditFixes.P010_OmniTrader
{
    /// <summary>A venue whose answers the test scripts, counting what it was asked.</summary>
    internal sealed class ScriptedVenue : IVenueAdapter
    {
        public VenueId Venue { get; init; } = VenueId.Trading212;
        public TradingEnvironment Environment { get; init; } = TradingEnvironment.Live;
        public VenueCapabilities Capabilities => new()
        {
            Venue = Venue, DisplayName = Venue.ToString(), Exposure = ExposureKind.Inventory,
            AssetClasses = new[] { AssetClass.Equity, AssetClass.Crypto }, OrderTypes = new[] { OrderType.Market, OrderType.Limit },
            SupportsAttachedProtection = Venue == VenueId.Kraken
        };
        public bool IsConfigured => true;
        public VenueHealthSnapshot Health => new() { Venue = Venue, Environment = Environment, Configured = true };

        public int Submissions;
        public TimeSpan SubmitDelay = TimeSpan.Zero;
        public ConcurrentQueue<string> Queried { get; } = new();
        public Func<string, VenueOrderSnapshot?> Snapshot { get; set; } = _ => null;
        public Func<IReadOnlyList<VenuePositionSnapshot>> Holdings { get; set; } = () => Array.Empty<VenuePositionSnapshot>();
        public Func<IReadOnlyList<VenueOrderSnapshot>> Working { get; set; } = () => Array.Empty<VenueOrderSnapshot>();
        public Func<VenueAccountSnapshot, VenueAccountSnapshot> Account { get; set; } = account => account;
        public Func<string, VenueSubmissionResult> Answer { get; set; } = reference => VenueSubmissionResult.Accepted("venue-1", reference);
        public ConcurrentQueue<string> Cancelled { get; } = new();
        public ConcurrentQueue<OrderRequest> Sent { get; } = new();

        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<VenueInstrumentDescriptor>> GetInstrumentsAsync(string? search = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VenueInstrumentDescriptor>>(Array.Empty<VenueInstrumentDescriptor>());
        public Task<VenueAccountSnapshot> GetAccountAsync(CancellationToken ct = default)
            => Task.FromResult(Account(new VenueAccountSnapshot { Venue = Venue, AccountId = "a", Environment = Environment, AsOfUtc = DateTime.UtcNow }));
        public Task<IReadOnlyList<VenuePositionSnapshot>> GetPositionsAsync(CancellationToken ct = default)
            => Task.FromResult(Holdings());
        public Task<IReadOnlyList<VenueOrderSnapshot>> GetWorkingOrdersAsync(CancellationToken ct = default)
            => Task.FromResult(Working());

        public async Task<IReadOnlyList<VenueOrderSnapshot>> QueryOrdersAsync(IEnumerable<string> venueOrderIds, CancellationToken ct = default)
        {
            var list = new List<VenueOrderSnapshot>();
            foreach (var id in venueOrderIds)
            {
                Queried.Enqueue(id);
                await Task.Yield();
                var snapshot = Snapshot(id);
                if (snapshot != null) list.Add(snapshot);
            }
            return list;
        }

        public async Task<VenueSubmissionResult> SubmitOrderAsync(OrderRequest request, string clientReference, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Submissions);
            Sent.Enqueue(request);
            if (SubmitDelay > TimeSpan.Zero) await Task.Delay(SubmitDelay, ct);
            return Answer(clientReference);
        }

        public Task<bool> CancelOrderAsync(string venueOrderId, CancellationToken ct = default)
        {
            Cancelled.Enqueue(venueOrderId);
            return Task.FromResult(true);
        }
        public Task<decimal> GetLatestPriceAsync(string venueSymbol, CancellationToken ct = default) => Task.FromResult(0m);
        public Task<IReadOnlyList<OHLCCandle>> GetHistoricalCandlesAsync(string venueSymbol, TimeInterval interval, int count, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OHLCCandle>>(Array.Empty<OHLCCandle>());
    }

    public sealed class OrderServiceAuditTests : IDisposable
    {
        private readonly string dbPath;
        private readonly OmniTraderDb db;
        private readonly VenueRegistry venues = new();
        private readonly EmergencyControls emergency = new();
        private readonly FirmOrderRepository orders;
        private readonly LedgerRepository ledgerRepo;
        private readonly FirmLedger ledger;
        private readonly InstrumentMaster instruments;
        private readonly OrderService service;
        private Func<Task<RiskPortfolioState>> portfolio = () => Task.FromResult(new RiskPortfolioState());

        public OrderServiceAuditTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), $"ot-p010-{Guid.NewGuid():N}.db");
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            orders = new FirmOrderRepository(db);
            ledgerRepo = new LedgerRepository(db);
            instruments = new InstrumentMaster(new InstrumentRepository(db), venues);
            ledger = new FirmLedger(ledgerRepo, new ReconciliationRepository(db), instruments);
            service = new OrderService(venues, instruments, new RiskEngine(() => new RiskLimits()), emergency, orders,
                new RiskDecisionRepository(db), ledger, new AlertService(new AlertRepository(db)), new AuditRepository(db),
                () => portfolio());
        }

        public void Dispose()
        {
            db.Dispose();
            try { File.Delete(dbPath); } catch { }
        }

        private static FirmOrder Order(VenueId venue = VenueId.Trading212, FirmOrderState state = FirmOrderState.AwaitingApproval,
            string reference = "OTREF0000000000001") => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            ClientReference = reference,
            ProposalId = "p",
            RiskDecisionId = "d",
            Venue = venue,
            Environment = TradingEnvironment.Live,
            AccountId = $"{venue}-Live".ToLowerInvariant(),
            InstrumentId = "equity:AAPL",
            VenueSymbol = "AAPL_US_EQ",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 2m,
            DecisionPrice = 100m,
            State = state
        };

        private static VenueOrderSnapshot Fill(VenueId venue, decimal filled, decimal average, decimal fee) => new()
        {
            Venue = venue,
            VenueOrderId = "venue-1",
            VenueSymbol = "AAPL_US_EQ",
            Side = OrderSide.Buy,
            Quantity = 2m,
            FilledQuantity = filled,
            AverageFillPrice = average,
            Fee = fee,
            Status = filled >= 2m ? OrderStatus.Filled : OrderStatus.PartiallyFilled
        };

        [Fact]
        public async Task ApprovingAHeldOrderUnderSafeModeRejectsItAndSendsNothing()
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            var order = Order();
            await orders.UpsertAsync(order);
            emergency.EnterSafeMode("unproven outcome", "test", automatic: true);

            var result = await service.ApproveAsync(order.Id, "klives");

            Assert.NotNull(result);
            Assert.Equal(FirmOrderState.RiskRejected, result!.State);
            Assert.Equal(0, venue.Submissions);
            Assert.Equal(FirmOrderState.RiskRejected, (await orders.GetAsync(order.Id))!.State);
        }

        [Fact]
        public async Task TwoApprovalsOfOneHeldOrderSubmitItOnce()
        {
            var venue = new ScriptedVenue { SubmitDelay = TimeSpan.FromMilliseconds(50) };
            venues.Register(venue);
            var order = Order();
            await orders.UpsertAsync(order);

            var results = await Task.WhenAll(
                Task.Run(() => service.ApproveAsync(order.Id, "a")),
                Task.Run(() => service.ApproveAsync(order.Id, "b")));

            Assert.Equal(1, venue.Submissions);
            Assert.Single(results, r => r != null);
        }

        [Fact]
        public async Task PartialFillsBookEachIncrementsOwnPriceAndFee()
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            var order = Order(state: FirmOrderState.Acknowledged);
            order.VenueOrderId = "venue-1";
            await orders.UpsertAsync(order);

            venue.Snapshot = _ => Fill(VenueId.Trading212, 1m, 100m, 1m);
            await service.ReconcileOrderAsync(order, venue);
            venue.Snapshot = _ => Fill(VenueId.Trading212, 2m, 105m, 2m);
            await service.ReconcileOrderAsync(order, venue);

            var entries = await ledgerRepo.ListAsync(limit: 100);
            var prices = entries.Where(e => e.Kind != LedgerEntryKind.Cost && e.Quantity != 0m).Select(e => e.Price).OrderBy(p => p).ToList();
            Assert.Equal(new decimal?[] { 100m, 110m }, prices);
            Assert.Equal(-2m, entries.Where(e => e.Kind == LedgerEntryKind.Cost).Sum(e => e.Amount));
        }

        [Fact]
        public async Task AStaleCopyCannotBookAFillTwice()
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            var order = Order(state: FirmOrderState.Acknowledged);
            order.VenueOrderId = "venue-1";
            await orders.UpsertAsync(order);
            venue.Snapshot = _ => Fill(VenueId.Trading212, 2m, 100m, 0m);

            // A sweep and an operator each hold a copy read before the fill.
            var sweepCopy = await orders.GetAsync(order.Id);
            var operatorCopy = await orders.GetAsync(order.Id);
            await Task.WhenAll(
                Task.Run(() => service.ReconcileOrderAsync(sweepCopy!, venue)),
                Task.Run(() => service.ReconcileOrderAsync(operatorCopy!, venue)));

            var entries = await ledgerRepo.ListAsync(limit: 100);
            Assert.Equal(2m, entries.Where(e => e.Kind == LedgerEntryKind.Inventory).Sum(e => e.Quantity));
            Assert.Equal(FirmOrderState.Filled, sweepCopy!.State);
            Assert.Equal(FirmOrderState.Filled, operatorCopy!.State);
        }

        [Fact]
        public async Task IgOrdersAreLookedUpByTheirDealReference()
        {
            var venue = new ScriptedVenue { Venue = VenueId.IG };
            venues.Register(venue);
            var order = Order(VenueId.IG, FirmOrderState.Acknowledged);
            order.VenueOrderId = "DIAAAA123";
            await orders.UpsertAsync(order);
            venue.Snapshot = id => id == order.ClientReference ? Fill(VenueId.IG, 2m, 100m, 0m) : null;

            await service.ReconcileOrderAsync(order, venue);

            Assert.Equal(new[] { order.ClientReference }, venue.Queried.ToArray());
            Assert.Equal(FirmOrderState.Filled, order.State);
        }

        [Fact]
        public void IncrementPriceIsWhatTheAverageMovedBy()
        {
            Assert.Equal(110m, OrderService.IncrementPrice(1m, 100m, 2m, 105m));
            Assert.Equal(105m, OrderService.IncrementPrice(0m, null, 2m, 105m));
        }

        [Fact]
        public void ClientReferenceIsAValidKrakenClientOrderId()
        {
            var proposal = new TradeProposal
            {
                Id = "p1", InstrumentId = "crypto:BTC/USD", Venue = VenueId.Kraken, Environment = TradingEnvironment.Live,
                AccountId = "kraken-live", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1m, DecisionPrice = 100m,
                Authority = ExecutionAuthority.ApprovalRequired
            };
            string reference = OrderService.BuildClientReference(proposal);
            // Kraken: free text of at most 18 characters (or a UUID); IG: up to 30 alphanumerics.
            Assert.True(reference.Length <= 18, reference);
            Assert.Equal(reference, IGVenueAdapter.SanitiseReference(reference));
        }

        [Fact]
        public void HeldAndWorkingOrdersCountTowardsTheLimits()
        {
            var proposal = new TradeProposal
            {
                Id = "p2", InstrumentId = "equity:AAPL", Venue = VenueId.Trading212, Environment = TradingEnvironment.Live,
                AccountId = "trading212-live", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 6m, DecisionPrice = 100m,
                Authority = ExecutionAuthority.ApprovalRequired
            };
            var held = Order();
            held.State = FirmOrderState.AwaitingApproval;
            var resting = Order(state: FirmOrderState.Working);
            var oppositeSide = new FirmOrder
            {
                Id = "sell", ClientReference = "OTSELL", ProposalId = "p", RiskDecisionId = "d", Venue = VenueId.Trading212,
                Environment = TradingEnvironment.Live, AccountId = "trading212-live", InstrumentId = "equity:AAPL",
                VenueSymbol = "AAPL_US_EQ", Side = OrderSide.Sell, Type = OrderType.Market, Quantity = 5m, DecisionPrice = 100m,
                State = FirmOrderState.Working
            };

            var state = OrderService.AddWorkingOrders(new RiskPortfolioState(), new[] { held, resting, oppositeSide }, proposal);

            // Two buys of 2 × 100 on the proposal's side; the resting sell may never fill, so it frees nothing.
            Assert.Equal(400m, state.ExposureByInstrument["equity:AAPL"]);
            Assert.Equal(400m, state.NetExposure);
            Assert.Equal(900m, state.GrossExposure);
            Assert.Equal(900m, state.ExposureByVenue[VenueId.Trading212]);
        }

        /// <summary>A share on Trading 212 with fresh data; returns its canonical id.</summary>
        private string Share(string ticker)
        {
            instruments.Upsert(new VenueInstrumentDescriptor
            {
                Venue = VenueId.Trading212, VenueSymbol = ticker + "_US_EQ", DisplayName = ticker,
                AssetClass = AssetClass.Equity, BaseAsset = ticker, QuoteCurrency = "USD"
            }, ExposureKind.Inventory);
            string id = instruments.Resolve(ticker + "_US_EQ", VenueId.Trading212)!.Id;
            instruments.NoteDataUpdate(id, "test");
            return id;
        }

        private static TradeProposal Ticket(string instrumentId, OrderSide side, decimal quantity,
            ExecutionAuthority authority = ExecutionAuthority.ApprovalRequired) => new()
        {
            Id = Guid.NewGuid().ToString("N"), InstrumentId = instrumentId, Venue = VenueId.Trading212,
            Environment = TradingEnvironment.Live, AccountId = "trading212-live", Side = side, Type = OrderType.Market,
            Quantity = quantity, DecisionPrice = 100m, Authority = authority
        };

        [Fact]
        public async Task AnOrderThatFillsWhileThePortfolioIsBuiltIsStillCounted()
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            string id = Share("AAPL");
            var working = new FirmOrder
            {
                Id = "w", ClientReference = "OTWORKING", ProposalId = "p", RiskDecisionId = "d", Venue = VenueId.Trading212,
                Environment = TradingEnvironment.Live, AccountId = "trading212-live", InstrumentId = id, VenueSymbol = "AAPL_US_EQ",
                Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 4m, DecisionPrice = 100m,
                State = FirmOrderState.Acknowledged, VenueOrderId = "venue-1"
            };
            await orders.UpsertAsync(working);
            venue.Snapshot = _ => Fill(VenueId.Trading212, 4m, 100m, 0m);
            portfolio = async () =>
            {
                var preFill = new RiskPortfolioState(); // positions read, then the other order fills
                await service.ReconcileOrderAsync((await orders.GetAsync("w"))!, venue);
                return preFill;
            };

            var result = await service.SubmitProposalAsync(Ticket(id, OrderSide.Buy, 2m), "test");

            Assert.Equal(FirmOrderState.Filled, (await orders.GetAsync("w"))!.State);
            Assert.Equal(600m, result.Decision.ProjectedGrossExposure);
            Assert.Equal(600m, result.Decision.ProjectedVenueExposure);
        }

        [Fact]
        public async Task ClosingManyPositionsInARowIsNotBlockedByTheEarlierCloses()
        {
            venues.Register(new ScriptedVenue());
            var ids = new List<string>();
            var free = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < 10; i++)
            {
                string id = Share($"SHR{i}");
                ids.Add(id);
                free[$"SHR{i}"] = 2m;
                await ledger.AdoptExternalHoldingAsync(VenueId.Trading212, TradingEnvironment.Live,
                    id, ExposureKind.Inventory, 2m, 100m);
            }
            // 3,700 at the venue against a limit of 4,000: a second 200 close counted as new exposure would break it.
            portfolio = () => Task.FromResult(new RiskPortfolioState
            {
                GrossExposure = 3_700m, NetExposure = 2_000m, Equity = 5_000m, PeakEquity = 5_000m,
                ExposureByInstrument = ids.ToDictionary(x => x, _ => 200m, StringComparer.OrdinalIgnoreCase),
                ExposureByVenue = new() { [VenueId.Trading212] = 3_700m },
                FreeInventory = free
            });

            foreach (var id in ids)
            {
                var result = await service.SubmitProposalAsync(Ticket(id, OrderSide.Sell, 2m, ExecutionAuthority.Automated), "test");
                Assert.True(result.AwaitingApproval, result.Decision.Summary);
                Assert.Equal(3_900m, result.Decision.ProjectedVenueExposure);
            }

            // A second close of a position that is already spoken for would open a short, so it counts.
            var pending = await orders.ListAwaitingApprovalAsync();
            var held = new Dictionary<string, decimal> { [OrderService.HeldKey(ids[0], VenueId.Trading212, TradingEnvironment.Live)] = 3m };
            var twice = pending.Where(o => o.InstrumentId == ids[0]).Concat(pending.Where(o => o.InstrumentId == ids[0])).ToList();
            var state = OrderService.AddWorkingOrders(new RiskPortfolioState(), twice, Ticket(ids[1], OrderSide.Buy, 1m), held);
            Assert.Equal(100m, state.GrossExposure);
        }

        [Fact]
        public void APaperHoldingDoesNotExcuseALiveShort()
        {
            var sell = new FirmOrder
            {
                Id = "s", ClientReference = "OTSHORT", ProposalId = "p", RiskDecisionId = "d", Venue = VenueId.IG,
                Environment = TradingEnvironment.Live, AccountId = "ig-live", InstrumentId = "equity:AAPL", VenueSymbol = "X",
                Side = OrderSide.Sell, Type = OrderType.Market, Quantity = 2m, DecisionPrice = 100m, State = FirmOrderState.AwaitingApproval
            };
            var held = new Dictionary<string, decimal> { [OrderService.HeldKey("equity:AAPL", VenueId.Internal, TradingEnvironment.Paper)] = 5m };

            var state = OrderService.AddWorkingOrders(new RiskPortfolioState(), new[] { sell }, Ticket("equity:AAPL", OrderSide.Sell, 1m), held);

            Assert.Equal(200m, state.GrossExposure);
        }

        [Fact]
        public void AddingWorkingOrdersKeepsEveryOtherPropertyOfThePortfolio()
        {
            var before = new RiskPortfolioState
            {
                Equity = 10m, PeakEquity = 11m, DailyRealizedPnL = -12m, AvailableFunds = 13m,
                DailyPnLByStrategy = new() { ["s"] = 1m }, OpenPositionsByStrategy = new() { ["s"] = 2 }, FreeInventory = new() { ["AAPL"] = 3m }
            };

            var after = OrderService.AddWorkingOrders(before, new[] { Order() }, Ticket("equity:AAPL", OrderSide.Buy, 1m));

            Assert.NotSame(before, after);
            var changed = new[] { "GrossExposure", "NetExposure", "ExposureByInstrument", "ExposureByVenue" };
            // By reflection, so a property added to the class later is covered too.
            foreach (var property in typeof(RiskPortfolioState).GetProperties().Where(p => !changed.Contains(p.Name)))
                Assert.Equal(property.GetValue(before), property.GetValue(after));
        }

        [Fact]
        public async Task AnApprovedOrderNothingIsSubmittingIsCancelledRatherThanCounted()
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            string id = Share("AAPL");
            var orphan = Order(state: FirmOrderState.RiskApproved);
            await orders.UpsertAsync(orphan);

            var result = await service.SubmitProposalAsync(Ticket(id, OrderSide.Buy, 1m), "test");

            Assert.Equal(100m, result.Decision.ProjectedGrossExposure);
            Assert.Equal(FirmOrderState.Cancelled, (await orders.GetAsync(orphan.Id))!.State);
            Assert.Equal(0, venue.Submissions);
        }

        [Fact]
        public async Task CancellingAStoredApprovedOrderSendsNothing()
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            var order = Order(state: FirmOrderState.RiskApproved);
            await orders.UpsertAsync(order);

            Assert.True(await service.CancelAsync(order.Id, "klives"));

            Assert.Equal(FirmOrderState.Cancelled, (await orders.GetAsync(order.Id))!.State);
            Assert.Equal(0, venue.Submissions);
        }

        [Fact]
        public async Task AnInterruptedSubmissionBecomesUnknownUntilTheVenueAnswers()
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            var order = Order(state: FirmOrderState.Submitting);
            await orders.UpsertAsync(order);

            await service.ReconcileOutstandingAsync();

            Assert.Equal(FirmOrderState.Unknown, (await orders.GetAsync(order.Id))!.State);
            Assert.True(emergency.SafeModeActive);
            Assert.Equal(0, venue.Submissions);

            venue.Snapshot = _ => Fill(VenueId.Trading212, 2m, 100m, 0m);
            await service.ReconcileOutstandingAsync();

            Assert.Equal(FirmOrderState.Filled, (await orders.GetAsync(order.Id))!.State);
            Assert.False(emergency.SafeModeActive);
        }

        [Fact]
        public async Task AnOldAcknowledgedIgDealIsNotPendingExposure()
        {
            venues.Register(new ScriptedVenue());
            string id = Share("AAPL");
            var legacy = Order(VenueId.IG, FirmOrderState.Acknowledged, "OTLEGACY");
            legacy.VenueOrderId = "DIAAAA123";
            legacy.AcknowledgedUtc = DateTime.UtcNow.AddDays(-3);
            await orders.UpsertAsync(legacy);

            var result = await service.SubmitProposalAsync(Ticket(id, OrderSide.Buy, 1m), "test");
            Assert.Equal(100m, result.Decision.ProjectedGrossExposure);

            // One acknowledged a moment ago may not be booked yet, so it still counts.
            var fresh = Order(VenueId.IG, FirmOrderState.Acknowledged, "OTFRESH");
            fresh.AcknowledgedUtc = DateTime.UtcNow;
            await orders.UpsertAsync(fresh);
            result = await service.SubmitProposalAsync(Ticket(id, OrderSide.Buy, 1m), "test");
            Assert.Equal(400m, result.Decision.ProjectedGrossExposure); // 200 fresh + 100 held above + 100 now
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnIgDealFoundOnlyByItsDealIdSettlesWithoutDoublingAnAdoptedHolding(bool adopted)
        {
            var venue = new ScriptedVenue { Venue = VenueId.IG };
            venues.Register(venue);
            var order = Order(VenueId.IG, FirmOrderState.Acknowledged);
            order.VenueOrderId = "DIAAAA123";
            order.AcknowledgedUtc = DateTime.UtcNow.AddDays(-3);
            await orders.UpsertAsync(order);
            if (adopted)
                await ledger.AdoptExternalHoldingAsync(VenueId.IG, TradingEnvironment.Live,
                    order.InstrumentId, ExposureKind.Derivative, 2m, 100m);
            venue.Snapshot = id => id == "DIAAAA123" ? Fill(VenueId.IG, 2m, 100m, 0m) : null;

            await service.ReconcileOrderAsync(order, venue);

            Assert.Equal(new[] { order.ClientReference, "DIAAAA123" }, venue.Queried.ToArray());
            Assert.Equal(FirmOrderState.Filled, order.State);
            Assert.Equal(2m, ledger.GetPosition(order.AccountId, order.InstrumentId)!.Quantity);
        }

        /// <summary>A Trading 212 order for 2 shares that filled without the platform hearing of it.</summary>
        [Theory]
        [InlineData(0, 2, 2, 1)]      // never adopted: booked
        [InlineData(2, 2, 2, 0)]      // the adopted holding is this fill
        [InlineData(5, 5, 5, 0)]      // the adopted holding includes this fill
        [InlineData(5, 7, 7, 1)]      // it rested through the adoption and filled afterwards
        [InlineData(2, null, 2, 0)]   // the venue's holding cannot be read
        public async Task ATrading212FillIsBookedOnlyIfAnAdoptedHoldingDoesNotAlreadyIncludeIt(
            int adopted, int? atVenue, int expected, int fillsBooked)
        {
            var venue = new ScriptedVenue();
            venues.Register(venue);
            string id = Share("AAPL");
            var order = new FirmOrder
            {
                Id = "t212", ClientReference = "OTT212", ProposalId = "p", RiskDecisionId = "d", Venue = VenueId.Trading212,
                Environment = TradingEnvironment.Live, AccountId = "trading212-live", InstrumentId = id, VenueSymbol = "AAPL_US_EQ",
                Side = OrderSide.Buy, Type = OrderType.Limit, Quantity = 2m, DecisionPrice = 100m, VenueOrderId = "venue-1",
                State = FirmOrderState.Acknowledged, AcknowledgedUtc = DateTime.UtcNow.AddDays(-3)
            };
            await orders.UpsertAsync(order);
            if (adopted > 0)
                await ledger.AdoptExternalHoldingAsync(VenueId.Trading212, TradingEnvironment.Live,
                    id, ExposureKind.Inventory, adopted, 100m);
            venue.Snapshot = _ => Fill(VenueId.Trading212, 2m, 100m, 0m);
            venue.Holdings = () => atVenue is { } quantity
                ? new[] { new VenuePositionSnapshot { Venue = VenueId.Trading212, VenueSymbol = "AAPL_US_EQ", Quantity = quantity, Exposure = ExposureKind.Inventory } }
                : throw new InvalidOperationException("positions unavailable");

            await service.ReconcileOrderAsync(order, venue);

            Assert.Equal(FirmOrderState.Filled, order.State);
            Assert.Equal(expected, ledger.GetPosition(order.AccountId, id)!.Quantity);
            var entries = await ledgerRepo.ListAsync(limit: 100);
            Assert.Equal(fillsBooked, entries.Count(e => e.SourceType == "fill" && e.Kind == LedgerEntryKind.Inventory));
        }

        [Theory]
        [InlineData(OrderStatus.Filled, "SUCCESS", null)]
        [InlineData(OrderStatus.Rejected, "INSUFFICIENT_FUNDS", "INSUFFICIENT_FUNDS")]
        public async Task OnlyARefusalsReasonBecomesTheOrdersError(OrderStatus status, string reason, string? expected)
        {
            var venue = new ScriptedVenue { Venue = VenueId.IG };
            venues.Register(venue);
            var order = Order(VenueId.IG, FirmOrderState.Acknowledged);
            await orders.UpsertAsync(order);
            venue.Snapshot = _ => new VenueOrderSnapshot
            {
                Venue = VenueId.IG, VenueOrderId = "DIAAAA123", VenueSymbol = "X", Side = OrderSide.Buy, Quantity = 2m,
                FilledQuantity = status == OrderStatus.Filled ? 2m : 0m, AverageFillPrice = 100m, Status = status, Reason = reason
            };

            await service.ReconcileOrderAsync(order, venue);

            Assert.Equal(expected, order.Error);
            Assert.Equal(expected, (await orders.GetAsync(order.Id))!.Error);
        }
    }
}
