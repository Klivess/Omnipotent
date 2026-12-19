using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Tests.OmniTrader.AuditFixes
{
    /// <summary>
    /// The firm book across restarts, reconciliation against engine sessions and re-detected breaks,
    /// the alert push outside the raise lock, and firm controls in front of live sessions.
    /// </summary>
    public sealed class FirmBookAndReconciliationTests : IDisposable
    {
        private const string Coin = "TESTCOIN";
        private const string Account = "kraken-live";

        private readonly string dbPath;
        private readonly OmniTraderDb db;
        private readonly VenueRegistry venues = new();
        private readonly InstrumentMaster instruments;
        private readonly LedgerRepository ledgerRepo;
        private readonly ReconciliationRepository reconRepo;
        private readonly FirmOrderRepository firmOrders;
        private readonly AlertRepository alertRepo;
        private readonly EmergencyControls emergency = new();
        private readonly FakeKraken kraken = new();

        public FirmBookAndReconciliationTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), $"ot-p001-{Guid.NewGuid():N}.db");
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            instruments = new InstrumentMaster(new InstrumentRepository(db), venues);
            ledgerRepo = new LedgerRepository(db);
            reconRepo = new ReconciliationRepository(db);
            firmOrders = new FirmOrderRepository(db);
            alertRepo = new AlertRepository(db);
            venues.Register(kraken);
        }

        public void Dispose()
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { File.Delete(dbPath); } catch { }
        }

        private FirmLedger NewLedger() => new(ledgerRepo, reconRepo, instruments);

        private (ReconciliationService Recon, AlertService Alerts) NewRecon(FirmLedger ledger, IEngineActivity? engine = null)
        {
            var alerts = new AlertService(alertRepo);
            var orders = new OrderService(venues, instruments, new RiskEngine(() => RiskLimits.Conservative), emergency,
                firmOrders, new RiskDecisionRepository(db), ledger, alerts, new AuditRepository(db),
                () => Task.FromResult(new RiskPortfolioState()));
            var recon = new ReconciliationService(venues, instruments, ledger, firmOrders, reconRepo,
                new AccountRepository(db), orders, alerts, emergency) { Engine = engine };
            return (recon, alerts);
        }

        private static FirmOrder Order(OrderSide side, decimal qty, string strategy = "strat-a") => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            ClientReference = Guid.NewGuid().ToString("N"),
            ProposalId = "p",
            RiskDecisionId = "r",
            Venue = VenueId.Kraken,
            Environment = TradingEnvironment.Live,
            AccountId = Account,
            InstrumentId = Coin,
            VenueSymbol = Coin,
            Side = side,
            Type = OrderType.Market,
            Quantity = qty,
            StrategyId = strategy
        };

        // ── I0305 / I0365: rehydration ────────────────────────────────────────────

        [Fact]
        public async Task Rehydrate_RestoresTradedPositionWithCostBasisAndStrategy()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 2m), 2m, 100m, 0.5m);
            await ledger.BookFillAsync(Order(OrderSide.Buy, 2m), 2m, 200m, 0.5m);
            await ledger.BookFillAsync(Order(OrderSide.Sell, 1m), 1m, 300m, 0.25m);

            var restarted = NewLedger();
            await restarted.RehydrateAsync();

            var before = ledger.GetPosition(Account, Coin)!;
            var after = restarted.GetPosition(Account, Coin);
            Assert.NotNull(after);
            Assert.Equal(3m, after!.Quantity);
            Assert.Equal(before.AveragePrice, after.AveragePrice);
            Assert.Equal(before.RealizedPnL, after.RealizedPnL);
            Assert.Equal(before.Fees, after.Fees);
            Assert.Equal("strat-a", after.StrategyId);
            Assert.True(restarted.HasPlatformFills(Account, Coin));
            Assert.Equal(ledger.CashBalances["kraken-live|USD"], restarted.CashBalances["kraken-live|USD"]);
        }

        [Fact]
        public async Task Rehydrate_DoesNotDoubleLegacyAdoptionsWrittenAfterEachRestart()
        {
            // Before the fix every restart emptied the book, so startup reconciliation appended a fresh
            // full-quantity "Adopted" entry each time. Replaying them must land on the venue's holding.
            var ts = DateTime.UtcNow.AddDays(-3);
            for (int i = 0; i < 3; i++)
            {
                await ledgerRepo.AppendAsync(new[]
                {
                    new LedgerEntry
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Ts = ts.AddHours(i),
                        AccountId = Account,
                        Venue = VenueId.Kraken,
                        Environment = TradingEnvironment.Live,
                        InstrumentId = Coin,
                        Kind = LedgerEntryKind.Inventory,
                        Asset = Coin,
                        Amount = 50m,
                        Quantity = 0.5m,
                        Price = 100m,
                        SourceType = "reconciliation",
                        Origin = EntryOrigin.ExternalManual,
                        Note = $"Adopted 0.5 {Coin} already held at Kraken. Cost basis unknown; marked at 100."
                    }
                });
            }

            var ledger = NewLedger();
            await ledger.RehydrateAsync();
            Assert.Equal(0.5m, ledger.GetPosition(Account, Coin)!.Quantity);
            Assert.False(ledger.HasPlatformFills(Account, Coin));

            // And with the position back, startup reconciliation adopts nothing again.
            kraken.Positions[Coin] = 0.5m;
            var (recon, _) = NewRecon(ledger);
            var run = await recon.ReconcileVenueAsync(kraken, "startup");
            Assert.Equal(0, run.Adopted);
            Assert.Empty(run.Breaks);
        }

        [Fact]
        public async Task LedgerReplay_ReadsEveryEntryAcrossPagesInBookingOrder()
        {
            var ts = DateTime.UtcNow;
            var ids = Enumerable.Range(0, 7).Select(i => $"e{i}").ToList();
            await ledgerRepo.AppendAsync(ids.Select(id => LedgerEntry.Cash(Account, VenueId.Kraken, TradingEnvironment.Live,
                "USD", 1m, "test", id, ts)).ToList());

            var seen = new List<string?>();
            await ledgerRepo.ForEachChronologicalAsync(e => seen.Add(e.SourceId), pageSize: 3);
            Assert.Equal(ids, seen);
        }

        // ── I0324: re-detected breaks ─────────────────────────────────────────────

        [Fact]
        public async Task RedetectedMaterialBreak_KeepsAlertOpenAndIsCounted()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            kraken.Positions[Coin] = 0.4m;
            var (recon, alerts) = NewRecon(ledger);

            var first = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(1, first.MaterialBreaks);
            Assert.True(emergency.SafeModeActive);

            emergency.ExitSafeMode("klives");
            var second = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(1, second.SuppressedDuplicates);
            Assert.Equal(1, second.MaterialBreaks);
            Assert.NotNull(await alertRepo.FindOpenByDedupeAsync("recon-break:Kraken:Live"));
            // An operator who cleared safe mode is not overruled every sweep by the same old break.
            Assert.False(emergency.SafeModeActive);
            Assert.Single(await recon.ListOpenBreaksAsync());
        }

        // ── I0312: engine sessions and adopted holdings ───────────────────────────

        [Fact]
        public async Task EngineTradedInstrument_IsAlignedNotBroken()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            kraken.Positions[Coin] = 1.25m; // a live session bought 0.25 more on the same account
            var (recon, _) = NewRecon(ledger, new FakeEngine { Traded = true });

            var run = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Empty(run.Breaks);
            Assert.Equal(1, run.Aligned);
            Assert.Equal(1.25m, ledger.GetPosition(Account, Coin)!.Quantity);
            Assert.False(emergency.SafeModeActive);

            // The alignment survives a restart.
            var restarted = NewLedger();
            await restarted.RehydrateAsync();
            Assert.Equal(1.25m, restarted.GetPosition(Account, Coin)!.Quantity);
        }

        [Fact]
        public async Task FirmTradedInstrument_WithoutEngineActivity_StillBreaks()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            kraken.Positions[Coin] = 1.25m;
            var (recon, _) = NewRecon(ledger, new FakeEngine { Traded = false });

            var run = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Single(run.Breaks);
            Assert.Equal(BreakClassification.Unexplained, run.Breaks[0].Classification);
            Assert.Equal(1m, ledger.GetPosition(Account, Coin)!.Quantity);
        }

        [Fact]
        public async Task AdoptedHolding_SoldAtTheVenue_FollowsTheVenueAndRetiresItsBreak()
        {
            var ledger = NewLedger();
            await ledger.AdoptExternalHoldingAsync(Account, VenueId.Kraken, TradingEnvironment.Live, Coin,
                ExposureKind.Inventory, 0.5m, 100m);
            // An open break left over from before the fix.
            await reconRepo.SaveRunAsync(new ReconciliationRun
            {
                Id = "old", Venue = VenueId.Kraken, Environment = TradingEnvironment.Live, Trigger = "scheduled",
                Breaks =
                {
                    new ReconciliationBreak
                    {
                        Id = "old-break", RunId = "old", Venue = VenueId.Kraken, Environment = TradingEnvironment.Live,
                        Kind = BreakKind.Position, Classification = BreakClassification.Unexplained,
                        Subject = Coin, Detail = "Internal position 0.5 vs Kraken 0"
                    }
                }
            });
            kraken.Positions.Remove(Coin);
            var (recon, _) = NewRecon(ledger);

            var run = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(1, run.Aligned);
            Assert.Equal(0, run.MaterialBreaks);
            Assert.Equal(1, run.AutoResolved);
            Assert.Equal(0m, ledger.GetPosition(Account, Coin)?.Quantity ?? 0m);
        }

        // ── I0311: engine orders resting at the venue ─────────────────────────────

        [Fact]
        public async Task EngineOrdersAndTheirCloseLegs_AreNotExternalActivity()
        {
            var deployments = new DeploymentRepository(db);
            var engineOrders = new OrderRepository(db);
            await deployments.InsertAsync(new DeploymentRow
            {
                Id = "dep-live",
                StrategyClass = "TestStrategy",
                Config = new DeploymentConfig { StrategyClass = "TestStrategy", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live },
                Mode = SessionMode.Live,
                Status = DeploymentStatus.Running,
                CreatedUtc = DateTime.UtcNow,
                EquityInitial = 100m,
                EquityCurrent = 100m
            });
            await engineOrders.InsertAsync(new OrderIntent
            {
                Id = "eng-1",
                IntentId = "intent-1",
                DeploymentId = "dep-live",
                Request = new OrderRequest { IntentId = "intent-1", Side = OrderSide.Buy, Type = OrderType.Limit, Symbol = "BTCUSDT", Qty = 0.01m, LimitPrice = 50_000m, StopLossPrice = 45_000m },
                Status = OrderStatus.Open,
                PlacedUtc = DateTime.UtcNow,
                ExchangeOrderId = "TX-ENTRY"
            });

            kraken.Working.Add(Working("TX-ENTRY", null));
            kraken.Working.Add(Working("TX-CLOSE", parent: "TX-ENTRY"));
            kraken.Working.Add(Working("TX-STRANGER", null));

            var ledger = NewLedger();
            var (recon, _) = NewRecon(ledger, new EngineActivity(engineOrders, instruments));
            var run = await recon.ReconcileVenueAsync(kraken, "scheduled");

            var orderBreaks = run.Breaks.Where(b => b.Kind == BreakKind.Order).ToList();
            Assert.Single(orderBreaks);
            Assert.Equal("TX-STRANGER", orderBreaks[0].Subject);

            Assert.True(await new EngineActivity(engineOrders, instruments)
                .TradedSinceAsync(VenueId.Kraken, "BTCUSDT", DateTime.UtcNow.AddDays(-1)));
            Assert.False(await new EngineActivity(engineOrders, instruments)
                .TradedSinceAsync(VenueId.IG, "BTCUSDT", DateTime.UtcNow.AddDays(-1)));
        }

        private static VenueOrderSnapshot Working(string id, string? parent) => new()
        {
            Venue = VenueId.Kraken,
            VenueOrderId = id,
            VenueSymbol = "XBTUSD",
            Side = OrderSide.Sell,
            Quantity = 0.01m,
            Status = OrderStatus.Open,
            ParentVenueOrderId = parent
        };

        // ── I0322: alert push outside the lock ────────────────────────────────────

        [Fact]
        public async Task StalledDiscordPush_DoesNotHoldUpOtherAlerts()
        {
            var never = new TaskCompletionSource();
            int pushes = 0;
            var alerts = new AlertService(alertRepo, push: _ => { Interlocked.Increment(ref pushes); return never.Task; });

            var raise = Task.WhenAll(
                alerts.CriticalAsync("test", "first", "a", dedupeKey: "k1"),
                alerts.HighAsync("test", "second", "b", dedupeKey: "k2"),
                alerts.RaiseAsync(AlertSeverity.Medium, "test", "third", "c", dedupeKey: "k3"));
            Assert.Same(raise, await Task.WhenAny(raise, Task.Delay(TimeSpan.FromSeconds(10))));

            var open = await alerts.ListAsync();
            Assert.Equal(3, open.Count);
            for (int i = 0; i < 50 && Volatile.Read(ref pushes) < 2; i++) await Task.Delay(20);
            Assert.Equal(2, Volatile.Read(ref pushes));
        }

        // ── I0323: firm controls in front of live sessions ────────────────────────

        [Fact]
        public async Task GatedRouter_RefusesWhileBlockedOrFirmDown_ButLetsFlattenThrough()
        {
            var inner = new RecordingRouter();
            EmergencyControls? controls = null;
            var gate = new FirmGatedOrderRouter(inner, () => controls);
            OrderRequest Entry() => new() { IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 0.01m };
            var flatten = new OrderRequest { IntentId = "flatten-" + Guid.NewGuid().ToString("N"), Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 0.01m };

            // Firm layer not running: nothing new goes out unguarded.
            var refused = await gate.PlaceOrderAsync("dep", Entry());
            Assert.Equal(OrderStatus.Rejected, refused.Status);
            Assert.Empty(inner.Placed);

            controls = new EmergencyControls();
            Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("dep", Entry())).Status);
            Assert.Single(inner.Placed);

            controls.EnterSafeMode("reconciliation break", "reconciliation", automatic: true);
            Assert.Equal(OrderStatus.Rejected, (await gate.PlaceOrderAsync("dep", Entry())).Status);
            Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("dep", flatten)).Status);
            Assert.Equal(2, inner.Placed.Count);

            controls.ExitSafeMode("klives");
            controls.Engage(new KillSwitch { Kind = KillScopeKind.Strategy, Scope = "dep", Reason = "stop it", TriggeredBy = "klives" });
            var killed = await gate.PlaceOrderAsync("dep", Entry());
            Assert.Equal(OrderStatus.Rejected, killed.Status);
            Assert.Contains("stop it", killed.Error);
            Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("other", Entry())).Status);
        }

        // ── fakes ─────────────────────────────────────────────────────────────────

        private sealed class FakeEngine : IEngineActivity
        {
            public bool Traded { get; init; }
            public Task<bool> OwnsOrderAsync(VenueOrderSnapshot order, CancellationToken ct = default) => Task.FromResult(false);
            public Task<bool> TradedSinceAsync(VenueId venue, string instrumentId, DateTime sinceUtc, CancellationToken ct = default)
                => Task.FromResult(Traded);
        }

        private sealed class RecordingRouter : IOrderRouter
        {
            public List<OrderRequest> Placed { get; } = new();
            public Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
            {
                Placed.Add(request);
                return Task.FromResult(new OrderIntent
                {
                    Id = Guid.NewGuid().ToString("N"), IntentId = request.IntentId, DeploymentId = deploymentId,
                    Request = request, Status = OrderStatus.Open, PlacedUtc = DateTime.UtcNow, ExchangeOrderId = "TX"
                });
            }
            public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default) => Task.CompletedTask;
        }

        private sealed class FakeKraken : IVenueAdapter
        {
            public Dictionary<string, decimal> Positions { get; } = new();
            public List<VenueOrderSnapshot> Working { get; } = new();

            public VenueId Venue => VenueId.Kraken;
            public TradingEnvironment Environment => TradingEnvironment.Live;
            public VenueCapabilities Capabilities { get; } = new()
            {
                Venue = VenueId.Kraken, DisplayName = "Kraken (test)", Exposure = ExposureKind.Inventory,
                AssetClasses = Array.Empty<AssetClass>()
            };
            public bool IsConfigured => true;
            public VenueHealthSnapshot Health => new() { Venue = VenueId.Kraken, Environment = TradingEnvironment.Live, Configured = true };

            public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
            public Task<IReadOnlyList<VenueInstrumentDescriptor>> GetInstrumentsAsync(string? search = null, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<VenueInstrumentDescriptor>>(Array.Empty<VenueInstrumentDescriptor>());
            public Task<VenueAccountSnapshot> GetAccountAsync(CancellationToken ct = default)
                => Task.FromResult(new VenueAccountSnapshot { Venue = VenueId.Kraken, AccountId = Account, Environment = TradingEnvironment.Live, AsOfUtc = DateTime.UtcNow });
            public Task<IReadOnlyList<VenuePositionSnapshot>> GetPositionsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<VenuePositionSnapshot>>(Positions.Select(p => new VenuePositionSnapshot
                {
                    Venue = VenueId.Kraken, VenueSymbol = p.Key, Quantity = p.Value, Exposure = ExposureKind.Inventory
                }).ToList());
            public Task<IReadOnlyList<VenueOrderSnapshot>> GetWorkingOrdersAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<VenueOrderSnapshot>>(Working.ToList());
            public Task<IReadOnlyList<VenueOrderSnapshot>> QueryOrdersAsync(IEnumerable<string> venueOrderIds, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<VenueOrderSnapshot>>(Array.Empty<VenueOrderSnapshot>());
            public Task<VenueSubmissionResult> SubmitOrderAsync(OrderRequest request, string clientReference, CancellationToken ct = default)
                => throw new NotSupportedException();
            public Task<bool> CancelOrderAsync(string venueOrderId, CancellationToken ct = default) => Task.FromResult(false);
            public Task<decimal> GetLatestPriceAsync(string venueSymbol, CancellationToken ct = default) => Task.FromResult(100m);
            public Task<IReadOnlyList<OHLCCandle>> GetHistoricalCandlesAsync(string venueSymbol, TimeInterval interval, int count, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<OHLCCandle>>(Array.Empty<OHLCCandle>());
        }
    }
}
