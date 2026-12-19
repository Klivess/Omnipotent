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
            AssetClasses = new[] { AssetClass.Equity }
        };
        public bool IsConfigured => true;
        public VenueHealthSnapshot Health => new() { Venue = Venue, Environment = Environment, Configured = true };

        public int Submissions;
        public TimeSpan SubmitDelay = TimeSpan.Zero;
        public ConcurrentQueue<string> Queried { get; } = new();
        public Func<string, VenueOrderSnapshot?> Snapshot { get; set; } = _ => null;

        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<VenueInstrumentDescriptor>> GetInstrumentsAsync(string? search = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VenueInstrumentDescriptor>>(Array.Empty<VenueInstrumentDescriptor>());
        public Task<VenueAccountSnapshot> GetAccountAsync(CancellationToken ct = default)
            => Task.FromResult(new VenueAccountSnapshot { Venue = Venue, AccountId = "a", Environment = Environment, AsOfUtc = DateTime.UtcNow });
        public Task<IReadOnlyList<VenuePositionSnapshot>> GetPositionsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VenuePositionSnapshot>>(Array.Empty<VenuePositionSnapshot>());
        public Task<IReadOnlyList<VenueOrderSnapshot>> GetWorkingOrdersAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VenueOrderSnapshot>>(Array.Empty<VenueOrderSnapshot>());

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
            if (SubmitDelay > TimeSpan.Zero) await Task.Delay(SubmitDelay, ct);
            return VenueSubmissionResult.Accepted("venue-1", clientReference);
        }

        public Task<bool> CancelOrderAsync(string venueOrderId, CancellationToken ct = default) => Task.FromResult(true);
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
        private readonly OrderService service;

        public OrderServiceAuditTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), $"ot-p010-{Guid.NewGuid():N}.db");
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            orders = new FirmOrderRepository(db);
            ledgerRepo = new LedgerRepository(db);
            var instruments = new InstrumentMaster(new InstrumentRepository(db), venues);
            var ledger = new FirmLedger(ledgerRepo, new ReconciliationRepository(db), instruments);
            service = new OrderService(venues, instruments, new RiskEngine(() => new RiskLimits()), emergency, orders,
                new RiskDecisionRepository(db), ledger, new AlertService(new AlertRepository(db)), new AuditRepository(db),
                () => Task.FromResult(new RiskPortfolioState()));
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
    }
}
