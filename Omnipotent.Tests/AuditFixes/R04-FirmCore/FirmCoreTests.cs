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
            FreeInventory = new() { ["AAPL"] = Math.Max(0m, ledger.Positions.Sum(p => p.Quantity)) }
        };

        private Task HoldAsync(decimal quantity) => ledger.AdoptExternalHoldingAsync(VenueId.Trading212, TradingEnvironment.Live,
            apple, ExposureKind.Inventory, quantity, 100m);

        private TradeProposal Ticket(OrderSide side, decimal quantity, decimal? stop = null) => new()
        {
            Id = Guid.NewGuid().ToString("N"), InstrumentId = apple, Venue = VenueId.Trading212, Environment = TradingEnvironment.Live,
            AccountId = "trading212-live", Side = side, Type = OrderType.Market, Quantity = quantity, DecisionPrice = 100m,
            StopLossPrice = stop, Authority = ExecutionAuthority.ApprovalRequired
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

        private async Task<FirmPosition> HoldWithARestingExitAsync()
        {
            await HoldAsync(5m);
            var exit = Stored("exit", OrderSide.Sell, 5m, FirmOrderState.Working);
            exit.VenueOrderId = "v-exit";
            await orders.UpsertAsync(exit);
            service.CancelCheckInterval = TimeSpan.Zero;
            emergency.EnterSafeMode("breach", "risk-engine", automatic: true);
            return Assert.Single(ledger.Positions);
        }

        private Task<(OrderSubmissionResult? Result, string? Refusal)> ReduceAsync(FirmPosition position) => service.ReduceAsync(position, 5m, quantity => new TradeProposal
        {
            Id = Guid.NewGuid().ToString("N"), InstrumentId = apple, Venue = VenueId.Trading212, Environment = TradingEnvironment.Live,
            AccountId = "trading212-live", Side = OrderSide.Sell, Type = OrderType.Market, Quantity = quantity, DecisionPrice = 40m,
            Authority = ExecutionAuthority.Automated
        }, "klives");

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
        public async Task TheReducePreviewNamesTheOrdersItCancels()
        {
            var position = await HoldWithARestingExitAsync();
            FirmRoutes.ReducePlanLine Line(params FirmOrder[] cancels) => new()
            {
                Position = position, DisplayName = "AAPL", Quantity = 5m, Price = 100m, Cancels = cancels
            };
            var with = new[] { Line((await orders.GetAsync("exit"))!) };
            Assert.Contains("cancelled first: 1 for 5 of AAPL on trading212-live", FirmRoutes.ReduceWarning(with));
            Assert.NotEqual(FirmRoutes.ReduceToken(null, with), FirmRoutes.ReduceToken(null, new[] { Line() }));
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
            before.Engage(new KillSwitch { Kind = KillScopeKind.Venue, Scope = "Kraken", Reason = "stop it", TriggeredBy = "klives" });
            before.EnterSafeMode("breach", "klives");
            await UntilAsync(async () => await settings.GetAsync<EmergencyControlsState>(EmergencyStateStore.SettingKey) is { SafeModeActive: true, Switches.Count: 1 });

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
