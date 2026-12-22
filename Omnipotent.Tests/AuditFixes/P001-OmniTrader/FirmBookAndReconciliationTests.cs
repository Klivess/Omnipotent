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
        private readonly FakeVenue kraken = new(VenueId.Kraken, TradingEnvironment.Live, Account);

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
            TestSqlitePools.ClearUnder(dbPath);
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

        private static FirmOrder Order(OrderSide side, decimal qty, string strategy = "strat-a", string account = Account,
            VenueId venue = VenueId.Kraken, TradingEnvironment environment = TradingEnvironment.Live) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            ClientReference = Guid.NewGuid().ToString("N"),
            ProposalId = "p",
            RiskDecisionId = "r",
            Venue = venue,
            Environment = environment,
            AccountId = account,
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

        [Fact]
        public async Task TimingBreakThatOutlivesTiming_BecomesOneMaterialBreak()
        {
            var ledger = NewLedger();
            var order = Order(OrderSide.Buy, 1m);
            order.State = FirmOrderState.Filled;
            order.FilledQuantity = 1m;
            order.CompletedUtc = DateTime.UtcNow;
            await firmOrders.UpsertAsync(order);
            await ledger.BookFillAsync(order, 1m, 100m, 0m);
            kraken.Positions[Coin] = 0.4m;
            var (recon, _) = NewRecon(ledger);

            var first = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(0, first.MaterialBreaks);
            Assert.Equal(BreakClassification.Timing, Assert.Single(await recon.ListOpenBreaksAsync()).Classification);
            Assert.False(emergency.SafeModeActive);

            // The same difference once the fill is no longer recent.
            order.CompletedUtc = DateTime.UtcNow.AddMinutes(-10);
            await firmOrders.UpsertAsync(order);
            var second = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(1, second.MaterialBreaks);
            Assert.Equal(0, second.SuppressedDuplicates);
            var open = Assert.Single(await recon.ListOpenBreaksAsync());
            Assert.Equal(BreakClassification.Unexplained, open.Classification);
            Assert.NotNull(await alertRepo.FindOpenByDedupeAsync("recon-break:Kraken:Live"));
            Assert.True(emergency.SafeModeActive);

            var third = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Empty(third.Breaks);
            Assert.Equal(1, third.CarriedMaterialBreaks);

            // Another recent fill makes it look like timing again; the material row stands.
            order.CompletedUtc = DateTime.UtcNow;
            await firmOrders.UpsertAsync(order);
            Assert.Equal(1, (await recon.ReconcileVenueAsync(kraken, "scheduled")).MaterialBreaks);
            Assert.Equal(open.Id, Assert.Single(await recon.ListOpenBreaksAsync()).Id);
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
            await ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, Coin,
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

        /// <summary>A firm limit order resting at the venue for hours, stored and known to it.</summary>
        private async Task<FirmOrder> RestingOrder(FirmOrderState state = FirmOrderState.Working, bool venueKnowsIt = true)
        {
            var order = Order(OrderSide.Buy, 1m);
            order.State = state;
            order.VenueOrderId = "TX-REST";
            order.SubmittedUtc = DateTime.UtcNow.AddHours(-3);
            await firmOrders.UpsertAsync(order);
            if (venueKnowsIt) kraken.Orders["TX-REST"] = Resting(0m);
            return order;
        }

        private static VenueOrderSnapshot Resting(decimal filled, OrderStatus status = OrderStatus.Open) => new()
        {
            Venue = VenueId.Kraken, VenueOrderId = "TX-REST", VenueSymbol = Coin, Side = OrderSide.Buy,
            Quantity = 1m, FilledQuantity = filled, AverageFillPrice = filled > 0m ? 100m : null, Status = status
        };

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RestingFirmOrder_DoesNotTurnAnExplainedChangeIntoABreak(bool engineTraded)
        {
            var ledger = NewLedger();
            if (engineTraded) await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            else await ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, Coin, ExposureKind.Inventory, 1m, 100m);
            await RestingOrder();
            var (recon, _) = NewRecon(ledger, new FakeEngine { Traded = engineTraded });

            foreach (decimal quantity in new[] { 0.6m, 1.3m })
            {
                kraken.Positions[Coin] = quantity;
                var run = await recon.ReconcileVenueAsync(kraken, "scheduled");
                Assert.Empty(run.Breaks);
                Assert.Equal(1, run.Aligned);
                Assert.Equal(quantity, ledger.GetPosition(Account, Coin)!.Quantity);
            }

            // When the order does fill, the fill is booked once on top of the aligned quantity.
            kraken.Orders["TX-REST"] = Resting(1m, OrderStatus.Filled);
            kraken.Positions[Coin] = 2.3m;
            var filled = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Empty(filled.Breaks);
            Assert.Equal(0, filled.Aligned);
            Assert.Equal(2.3m, ledger.GetPosition(Account, Coin)!.Quantity);
            Assert.False(emergency.SafeModeActive);
        }

        [Fact]
        public async Task FillLandingDuringTheSweep_WaitsAsTimingAndIsNotCountedTwice()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            await RestingOrder();
            kraken.Positions[Coin] = 1.2m;
            // 0.2 of the order fills after the sweep reconciled it and before it reads the positions.
            kraken.OnPositionsRead = () => kraken.Orders["TX-REST"] = Resting(0.2m);
            var (recon, _) = NewRecon(ledger, new FakeEngine { Traded = true });

            var run = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(BreakClassification.Timing, Assert.Single(run.Breaks).Classification);
            Assert.Equal(0, run.Aligned);
            Assert.Equal(1m, ledger.GetPosition(Account, Coin)!.Quantity);
            Assert.False(emergency.SafeModeActive);

            var next = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Empty(next.Breaks);
            Assert.Equal(1, next.AutoResolved);
            Assert.Equal(1.2m, ledger.GetPosition(Account, Coin)!.Quantity);
            Assert.DoesNotContain(await ledgerRepo.ListAsync(), e => e.SourceType == "reconciliation");
        }

        [Theory]
        [InlineData(FirmOrderState.Unknown)]
        [InlineData(FirmOrderState.Working)]
        public async Task OrderTheVenueCannotAccountFor_BlocksTheAlignment(FirmOrderState state)
        {
            var ledger = NewLedger();
            await ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, Coin, ExposureKind.Inventory, 1m, 100m);
            await RestingOrder(state, venueKnowsIt: false);
            kraken.Positions[Coin] = 2m; // what a fill of that order would look like
            var (recon, _) = NewRecon(ledger);

            var run = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(0, run.Aligned);
            Assert.Equal(BreakClassification.Unexplained, run.Breaks.Single(b => b.Kind == BreakKind.Position).Classification);
            Assert.Equal(1m, ledger.GetPosition(Account, Coin)!.Quantity);
            Assert.True(emergency.SafeModeActive);
        }

        [Fact]
        public async Task RestingFirmOrder_OnAFirmTradedHoldingWithoutEngineActivity_StillBreaks()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            await RestingOrder();
            kraken.Positions[Coin] = 0.6m;
            var (recon, _) = NewRecon(ledger, new FakeEngine { Traded = false });

            var run = await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(BreakClassification.Unexplained, Assert.Single(run.Breaks).Classification);
            Assert.True(emergency.SafeModeActive);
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

        private static OrderRequest Request(OrderSide side, decimal qty, string? id = null, decimal? stopLoss = null) => new()
        {
            IntentId = id ?? Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market,
            Symbol = "BTCUSDT", Qty = qty, StopLossPrice = stopLoss
        };

        [Fact]
        public async Task GatedRouter_BlocksNewExposure_AndPassesReductions()
        {
            var inner = new RecordingRouter();
            EmergencyControls? controls = null;
            decimal held = 0.5m;
            var gate = new FirmGatedOrderRouter(inner, () => controls, id => symbol => id == "dep" && symbol == "BTCUSDT" ? held : 0m);

            async Task AssertOnlyReductionsPass(string why, bool staysArmed = false)
            {
                held = 0.5m;
                int before = inner.Placed.Count;
                var buy = await gate.PlaceOrderAsync("dep", Request(OrderSide.Buy, 0.01m));
                Assert.Equal(OrderStatus.Rejected, buy.Status);
                Assert.Contains(why, buy.Error);
                // Its attached close would be a buy, resting after the position is gone.
                foreach (var tooMuch in new[] { Request(OrderSide.Sell, 0.51m), Request(OrderSide.Sell, 0.5m, stopLoss: 1m) })
                {
                    var answer = await gate.PlaceOrderAsync("dep", tooMuch);
                    if (!staysArmed) { Assert.Equal(OrderStatus.Rejected, answer.Status); continue; }
                    // The session goes on, so the part that closes is sent without the rest.
                    Assert.Equal(OrderStatus.Open, answer.Status);
                    Assert.Contains(why, answer.Error);
                    var sent = inner.Placed[before++];
                    Assert.Equal((0.5m, (decimal?)null), (sent.Qty, sent.StopLossPrice));
                    held = 0m;
                    await gate.PlaceOrderAsync("dep", Request(OrderSide.Buy, 0.01m)); // sees it booked
                    held = 0.5m;
                }
                // The id is no pass: another deployment holds nothing here.
                Assert.Equal(OrderStatus.Rejected, (await gate.PlaceOrderAsync("other", Request(OrderSide.Sell, 0.5m, "flatten-x"))).Status);
                Assert.Equal(before, inner.Placed.Count);

                Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("dep", Request(OrderSide.Sell, 0.2m))).Status);
                // Not booked yet, so 0.3 is left.
                Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("dep", Request(OrderSide.Sell, 0.3m))).Status);
                Assert.Equal(before + 2, inner.Placed.Count);
                held = 0m;
                await gate.PlaceOrderAsync("dep", Request(OrderSide.Sell, 0.01m));
            }

            await AssertOnlyReductionsPass("firm layer is not running");

            controls = new EmergencyControls();
            Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("dep", Request(OrderSide.Buy, 0.01m))).Status);

            controls.EnterSafeMode("reconciliation break", "reconciliation", automatic: true);
            await AssertOnlyReductionsPass("reconciliation break", staysArmed: true);
            controls.ExitSafeMode("klives");

            controls.Engage(new KillSwitch { Kind = KillScopeKind.Strategy, Scope = "dep", Reason = "stop it", TriggeredBy = "klives" });
            Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("other", Request(OrderSide.Buy, 0.01m))).Status);
            controls.Engage(new KillSwitch { Kind = KillScopeKind.Firm, Reason = "stop it", TriggeredBy = "klives" });
            await AssertOnlyReductionsPass("stop it");

            // A short is reduced by buying, and only up to its size.
            held = -0.5m;
            Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("dep", Request(OrderSide.Buy, 0.5m))).Status);
            Assert.Equal(OrderStatus.Rejected, (await gate.PlaceOrderAsync("dep", Request(OrderSide.Buy, 0.6m))).Status);
            Assert.Equal(OrderStatus.Rejected, (await gate.PlaceOrderAsync("dep", Request(OrderSide.Sell, 0.1m))).Status);
        }

        [Fact]
        public async Task GatedRouter_KilledDeploymentStillFlattens()
        {
            var inner = new RecordingRouter();
            var controls = new EmergencyControls();
            decimal held = 0m;
            bool running = true;
            var gate = new FirmGatedOrderRouter(inner, () => controls, _ => running ? _ => held : null);
            await gate.PlaceOrderAsync("dep", Request(OrderSide.Buy, 0.3m));
            held = 0.3m;

            // KillAsync takes the session off the running list before it flattens; the id is a plain GUID.
            controls.EnterSafeMode("x", "test");
            running = false;
            Assert.Equal(OrderStatus.Open, (await gate.PlaceOrderAsync("dep", Request(OrderSide.Sell, 0.3m))).Status);
            Assert.Equal(2, inner.Placed.Count);
        }

        // ── clearing position breaks ──────────────────────────────────────────────

        [Fact]
        public async Task ResolvedFirmTradedBreak_AlignsTheBookAndStaysResolved()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            kraken.Positions[Coin] = 0.4m; // sold by hand at the venue
            var (recon, _) = NewRecon(ledger);
            var found = Assert.Single((await recon.ReconcileVenueAsync(kraken, "scheduled")).Breaks);
            Assert.True(emergency.SafeModeActive);

            kraken.Positions[Coin] = 0.3m; // and some more since the sweep: the current quantity counts
            await recon.ResolveBreakAsync(found.Id, "sold by hand", "klives");
            Assert.False(emergency.SafeModeActive);
            Assert.Equal(0.3m, ledger.GetPosition(Account, Coin)!.Quantity);
            var entry = (await ledgerRepo.ListAsync()).Single(e => e.SourceType == "reconciliation");
            Assert.Contains("sold by hand", entry.Note);
            Assert.Contains("klives", entry.Note);

            foreach (var book in new[] { ledger, await Restarted() })
            {
                var next = await NewRecon(book).Recon.ReconcileVenueAsync(kraken, "scheduled");
                Assert.Empty(next.Breaks);
                Assert.Equal(0, next.MaterialBreaks);
                Assert.Equal(0, next.Aligned);
            }
            Assert.False(emergency.SafeModeActive);
        }

        [Fact]
        public async Task ResolvingWhileTheVenueIsUnreachable_UsesItsLastReportedQuantity()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            kraken.Positions[Coin] = 0.4m;
            var (recon, _) = NewRecon(ledger);
            var found = Assert.Single((await recon.ReconcileVenueAsync(kraken, "scheduled")).Breaks);

            kraken.Offline = true;
            await recon.ResolveBreakAsync(found.Id, "sold by hand", "klives");
            Assert.Equal(0.4m, ledger.GetPosition(Account, Coin)!.Quantity);
        }

        [Fact]
        public async Task BreakThatRetiresItself_DoesNotTouchTheBook()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            var (recon, _) = NewRecon(ledger);
            await recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Single(await recon.ListOpenBreaksAsync());

            kraken.Positions[Coin] = 1m;
            Assert.Equal(1, (await recon.ReconcileVenueAsync(kraken, "scheduled")).AutoResolved);
            Assert.DoesNotContain(await ledgerRepo.ListAsync(), e => e.SourceType == "reconciliation");
        }

        [Theory]
        [InlineData("paper")]
        [InlineData("internal")]
        [InlineData("internal-paper")]
        public async Task ReplayedPaperPosition_WithAnEmptySimulator_IsAlignedWithoutABreak(string account)
        {
            await NewLedger().BookFillAsync(Order(OrderSide.Buy, 1m, account: account, venue: VenueId.Internal,
                environment: TradingEnvironment.Paper), 1m, 100m, 0m);
            var paper = new FakeVenue(VenueId.Internal, TradingEnvironment.Paper, "paper") { Cash = 10_000m };
            venues.Register(paper);

            var ledger = await Restarted();
            Assert.Equal(1m, ledger.GetPosition("internal-paper", Coin)!.Quantity);
            var (recon, _) = NewRecon(ledger);
            var run = await recon.ReconcileVenueAsync(paper, "startup");
            Assert.Empty(run.Breaks);
            Assert.Equal(1, run.Aligned);
            Assert.False(emergency.SafeModeActive);
            Assert.Empty((await Restarted()).Positions);
        }

        [Fact]
        public async Task FillsBookedUnderAnotherAccountName_AreOneHolding()
        {
            // The emergency reduce used to book its closing order to "kraken", leaving the real position
            // open and an opposite one beside it.
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            await ledger.BookFillAsync(Order(OrderSide.Sell, 0.6m, account: "kraken"), 0.6m, 150m, 0m);
            Assert.Equal(30m, (await ledgerRepo.ListAsync()).Single(e => e.Kind == LedgerEntryKind.RealizedPnL).Amount);
            kraken.Positions[Coin] = 0.4m;

            foreach (var book in new[] { ledger, await Restarted() })
            {
                var position = Assert.Single(book.Positions);
                Assert.Equal(Account, position.AccountId);
                Assert.Equal(0.4m, position.Quantity);
                var run = await NewRecon(book).Recon.ReconcileVenueAsync(kraken, "startup");
                Assert.Empty(run.Breaks);
                Assert.Equal(0, run.Aligned);
            }
        }

        // ── cost basis and the traded flag ────────────────────────────────────────

        [Fact]
        public async Task UpwardAlignment_AveragesTheAddedUnitsInAtTheVenueMark()
        {
            var ledger = NewLedger();
            await ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, Coin, ExposureKind.Inventory, 0.1m, 30_000m);
            kraken.Positions[Coin] = 1.1m;
            kraken.Marks[Coin] = 100_000m;

            // Reconciled on a restarted book, whose own mark is still the 30,000 of the last entry.
            var restarted = await Restarted();
            Assert.Equal(1, (await NewRecon(restarted).Recon.ReconcileVenueAsync(kraken, "startup")).Aligned);
            decimal expected = (0.1m * 30_000m + 1m * 100_000m) / 1.1m;
            foreach (var book in new[] { restarted, await Restarted() })
            {
                var position = book.GetPosition(Account, Coin)!;
                Assert.Equal(1.1m, position.Quantity);
                Assert.Equal(expected, position.AveragePrice);
                Assert.Equal(100_000m, position.MarkPrice);
            }

            // Shrinking keeps the basis; the adapter's latest price is used when the position has no mark.
            kraken.Marks.Clear();
            kraken.LatestPrice = 90_000m;
            kraken.Positions[Coin] = 0.5m;
            await NewRecon(restarted).Recon.ReconcileVenueAsync(kraken, "scheduled");
            Assert.Equal(expected, restarted.GetPosition(Account, Coin)!.AveragePrice);
            Assert.Equal(90_000m, restarted.GetPosition(Account, Coin)!.MarkPrice);

            // Turning over to the other side is a new holding at the new price.
            await restarted.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, Coin, ExposureKind.Inventory, -0.5m, 80_000m);
            Assert.Equal(80_000m, restarted.GetPosition(Account, Coin)!.AveragePrice);
        }

        [Fact]
        public async Task HoldingAdoptedAfterTheFirmWentFlat_FollowsTheVenue()
        {
            var ledger = NewLedger();
            await ledger.BookFillAsync(Order(OrderSide.Buy, 1m), 1m, 100m, 0m);
            await ledger.BookFillAsync(Order(OrderSide.Sell, 1m), 1m, 110m, 0m);
            Assert.False(ledger.HasPlatformFills(Account, Coin));
            await ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, Coin, ExposureKind.Inventory, 2m, 100m);

            var restarted = await Restarted(); // read before the first book aligns, so both see the same sale
            kraken.Positions[Coin] = 0.5m;
            foreach (var book in new[] { ledger, restarted })
            {
                Assert.False(book.HasPlatformFills(Account, Coin));
                var run = await NewRecon(book).Recon.ReconcileVenueAsync(kraken, "scheduled");
                Assert.Equal(1, run.Aligned);
                Assert.Empty(run.Breaks);
            }
        }

        [Fact]
        public async Task KrakenCloseLeg_CarriesItsParentAndIsNotExternalActivity()
        {
            // A canned OpenOrders entry: the close leg Kraken opened under its own txid when the entry filled.
            var open = Newtonsoft.Json.Linq.JObject.Parse("""
                { "refid": "TX-ENTRY", "userref": 0, "status": "open", "opentm": 1766000000.1234, "vol": "0.01", "vol_exec": "0.0",
                  "cost": "0.0", "fee": "0.0", "descr": { "pair": "XBTUSD", "type": "sell", "ordertype": "stop-loss", "price": "45000.0" } }
                """);
            var toSnapshot = typeof(KrakenVenueAdapter).GetMethod("ToSnapshot",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var leg = (VenueOrderSnapshot)toSnapshot.Invoke(null, new object[] { "TX-CLOSE", open })!;
            Assert.Equal("TX-ENTRY", leg.ParentVenueOrderId);

            var entry = Order(OrderSide.Buy, 0.01m);
            entry.VenueOrderId = "TX-ENTRY";
            await firmOrders.UpsertAsync(entry);
            kraken.Working.Add(leg);
            Assert.Empty((await NewRecon(NewLedger()).Recon.ReconcileVenueAsync(kraken, "scheduled")).Breaks);
        }

        private async Task<FirmLedger> Restarted()
        {
            var ledger = NewLedger();
            await ledger.RehydrateAsync();
            return ledger;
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

        private sealed class FakeVenue(VenueId venue, TradingEnvironment environment, string accountId) : IVenueAdapter
        {
            public Dictionary<string, decimal> Positions { get; } = new();
            public Dictionary<string, decimal> Marks { get; } = new();
            public List<VenueOrderSnapshot> Working { get; } = new();
            /// <summary>What the venue answers when asked about an order, by its id.</summary>
            public Dictionary<string, VenueOrderSnapshot> Orders { get; } = new();
            public Action? OnPositionsRead { get; set; }
            public decimal LatestPrice { get; set; } = 100m;
            public decimal? Cash { get; init; }
            public bool Offline { get; set; }

            public VenueId Venue => venue;
            public TradingEnvironment Environment => environment;
            public VenueCapabilities Capabilities { get; } = new()
            {
                Venue = venue, DisplayName = $"{venue} (test)", Exposure = ExposureKind.Inventory,
                AssetClasses = Array.Empty<AssetClass>()
            };
            public bool IsConfigured => true;
            public VenueHealthSnapshot Health => new() { Venue = venue, Environment = environment, Configured = true };

            public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
            public Task<IReadOnlyList<VenueInstrumentDescriptor>> GetInstrumentsAsync(string? search = null, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<VenueInstrumentDescriptor>>(Array.Empty<VenueInstrumentDescriptor>());
            public Task<VenueAccountSnapshot> GetAccountAsync(CancellationToken ct = default)
                => Task.FromResult(new VenueAccountSnapshot { Venue = venue, AccountId = accountId, Environment = environment, BaseCurrency = "USD", Balance = Cash, AsOfUtc = DateTime.UtcNow });
            public Task<IReadOnlyList<VenuePositionSnapshot>> GetPositionsAsync(CancellationToken ct = default)
            {
                if (Offline) throw new HttpRequestException("offline");
                OnPositionsRead?.Invoke();
                return Task.FromResult<IReadOnlyList<VenuePositionSnapshot>>(Positions.Select(p => new VenuePositionSnapshot
                {
                    Venue = venue, VenueSymbol = p.Key, Quantity = p.Value, Exposure = ExposureKind.Inventory,
                    MarkPrice = Marks.TryGetValue(p.Key, out var mark) ? mark : null
                }).ToList());
            }
            public Task<IReadOnlyList<VenueOrderSnapshot>> GetWorkingOrdersAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<VenueOrderSnapshot>>(Working.ToList());
            public Task<IReadOnlyList<VenueOrderSnapshot>> QueryOrdersAsync(IEnumerable<string> venueOrderIds, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<VenueOrderSnapshot>>(venueOrderIds.Where(Orders.ContainsKey).Select(id => Orders[id]).ToList());
            public Task<VenueSubmissionResult> SubmitOrderAsync(OrderRequest request, string clientReference, CancellationToken ct = default)
                => throw new NotSupportedException();
            public Task<bool> CancelOrderAsync(string venueOrderId, CancellationToken ct = default) => Task.FromResult(false);
            public Task<decimal> GetLatestPriceAsync(string venueSymbol, CancellationToken ct = default) => Task.FromResult(LatestPrice);
            public Task<IReadOnlyList<OHLCCandle>> GetHistoricalCandlesAsync(string venueSymbol, TimeInterval interval, int count, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<OHLCCandle>>(Array.Empty<OHLCCandle>());
        }
    }
}
