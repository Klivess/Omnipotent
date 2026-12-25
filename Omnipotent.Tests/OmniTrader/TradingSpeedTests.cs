using System.Reflection;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Backtesting.Studies;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Research.Alpha;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Studio;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P004OmniTrader;
using Omnipotent.Tests.AuditFixes.P010_OmniTrader;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;
using Trader = Omnipotent.Services.OmniTrader.OmniTrader;

namespace Omnipotent.Tests.TradingSpeed
{
    /// <summary>Every connection flushes its commits, whatever the pooled one was used for before.</summary>
    public sealed class DurableConnectionTests : TempDbTests
    {
        private static async Task<long> ModeAsync(SqliteConnection conn)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous";
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        [Fact]
        public async Task EveryOpenedConnectionIsFull_AlsoOneThatWasLoweredBeforeItWentBackToThePool()
        {
            for (int i = 0; i < 3; i++)
            {
                await using var conn = await Db.OpenAsync();
                Assert.Equal(2, await ModeAsync(conn)); // 2 = FULL
                await OmniTraderDb.ExecuteAsync(conn, "PRAGMA synchronous=NORMAL;");
            }
            Assert.Equal(2, await Db.WithWriteLockAsync(conn => ModeAsync(conn)));
        }
    }

    /// <summary>An order's row and the live book in one commit before it is sent, and what happens when that fails.</summary>
    public sealed class RecordedBeforeSentTests : TempDbTests
    {
        private readonly FakeVenue venue = new();
        private readonly List<string> errors = new();
        private OrderRepository orders = null!;
        private LiveBookStore books = null!;
        private LiveBookKeeper keeper = null!;
        private int separateSaves;

        // The fake keeps plain lists, so orders that arrive together are taken one at a time.
        private sealed class OneAtATime(IOrderRouter inner) : IOrderRouter
        {
            private readonly SemaphoreSlim turn = new(1, 1);
            public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
            {
                await turn.WaitAsync(ct);
                try { return await inner.PlaceOrderAsync(deploymentId, request, ct); }
                finally { turn.Release(); }
            }
            public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default) => inner.CancelOrderAsync(intent, ct);
        }

        private async Task<(LiveOrderDesk Desk, string Id)> DeskAsync()
        {
            var config = new DeploymentConfig { StrategyClass = "x", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live };
            var row = new DeploymentRow
            {
                Id = Guid.NewGuid().ToString("N"), StrategyClass = "x", Config = config, Mode = config.Mode,
                Status = DeploymentStatus.Paused, CreatedUtc = DateTime.UtcNow, EquityInitial = 1m, EquityCurrent = 1m,
            };
            await new DeploymentRepository(Db).InsertAsync(row);
            orders = new OrderRepository(Db);
            books = new LiveBookStore(Db);
            void Err(string m, Exception? _) { lock (errors) errors.Add(m); }
            var desk = new LiveOrderDesk(row.Id, new OneAtATime(venue), orders, new FillRepository(Db), _ => { }, Err);
            keeper = new LiveBookKeeper(books, () => { lock (desk.BookLock) return new LiveBook { DeploymentId = row.Id, Desk = desk.Capture() }; }, Err);
            desk.Persist = () => { Interlocked.Increment(ref separateSaves); return keeper.SaveAsync(); };
            desk.PersistWithRow = keeper.SaveWithAsync;
            return (desk, row.Id);
        }

        private static OrderRequest Buy() => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m,
        };

        private Task RefuseInsertsAsync(string table, string when = "1") => Db.WithWriteLockAsync(conn => OmniTraderDb.ExecuteAsync(conn,
            $"CREATE TRIGGER refuse_{table} BEFORE INSERT ON {table} WHEN {when} BEGIN SELECT RAISE(ABORT, 'refused'); END;"));

        [Fact]
        public async Task RowAndBookAreBothStored_WhenTheVenueIsCalled()
        {
            var (desk, id) = await DeskAsync();
            bool row = false, onItsWay = false;
            int savesBefore = -1;
            venue.BeforePlace = async r =>
            {
                savesBefore = separateSaves;
                row = await orders.ExistsByIntentAsync(id, r.IntentId);
                onItsWay = (await books.GetAsync(id))?.Desk.Unknown.Any(o => o.Request.IntentId == r.IntentId) == true;
            };
            var placed = await desk.PlaceAsync(Buy(), CancellationToken.None);
            Assert.Equal(OrderStatus.Open, placed.Status);
            Assert.True(row);
            Assert.True(onItsWay);
            Assert.Equal(0, savesBefore);
            // What came of it is in the book as before.
            var book = (await books.GetAsync(id))!;
            Assert.Empty(book.Desk.Unknown);
            Assert.Equal(placed.ExchangeOrderId, Assert.Single(book.Desk.Orders).ExchangeOrderId);
            Assert.Empty(errors);
        }

        [Fact]
        public async Task ABookThatCannotBeSaved_IsReported_AndTheOrderStillGoesOut_Once()
        {
            var (desk, id) = await DeskAsync();
            await RefuseInsertsAsync("documents", "NEW.collection = 'live-books'");
            var placed = await desk.PlaceAsync(Buy(), CancellationToken.None);
            Assert.Equal(OrderStatus.Open, placed.Status);
            Assert.Single(venue.Placed);
            Assert.Equal(placed.Id, Assert.Single(await orders.ListByDeploymentAsync(id)).Id);
            Assert.Contains(errors, e => e.Contains("live book could not be saved"));
        }

        [Fact]
        public async Task ARowThatCannotBeStored_StopsTheOrder()
        {
            var (desk, id) = await DeskAsync();
            await RefuseInsertsAsync("orders");
            var placed = await desk.PlaceAsync(Buy(), CancellationToken.None);
            Assert.Equal(OrderStatus.Rejected, placed.Status);
            Assert.Empty(venue.Placed);
            Assert.Empty(await orders.ListByDeploymentAsync(id));
            Assert.Contains(errors, e => e.Contains("could not be recorded, so it was not sent"));
            Assert.False(desk.HasWork);
            Assert.Empty((await books.GetAsync(id))?.Desk.Unknown ?? new());
        }

        [Fact]
        public async Task ACommitThatWentThroughButReportedAFailure_IsNotWrittenOrSentTwice()
        {
            var (desk, id) = await DeskAsync();
            desk.PersistWithRow = async (row, ct) => { await keeper.SaveWithAsync(row, ct); throw new IOException("the answer was lost"); };
            var placed = await desk.PlaceAsync(Buy(), CancellationToken.None);
            Assert.Equal(OrderStatus.Open, placed.Status);
            Assert.Single(venue.Placed);
            Assert.Single(await orders.ListByDeploymentAsync(id));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task ACancelledCallerSendsNothing()
        {
            var (desk, id) = await DeskAsync();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => desk.PlaceAsync(Buy(), cts.Token));
            Assert.Empty(venue.Placed);
            Assert.Empty(await orders.ListByDeploymentAsync(id));
            Assert.False(desk.HasWork);
        }

        [Fact]
        public async Task OrdersPlacedAtTheSameTime_AreEachStoredAndFollowed()
        {
            var (desk, id) = await DeskAsync();
            var placed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => desk.PlaceAsync(new OrderRequest
            {
                IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Limit, LimitPrice = 1m, Symbol = "BTCUSDT", Qty = 1m,
            }, CancellationToken.None))));
            Assert.Equal(8, (await orders.ListByDeploymentAsync(id)).Count);
            Assert.All(placed, p => Assert.Equal(OrderStatus.Open, p.Status));
            await desk.Persist!();
            Assert.Empty((await books.GetAsync(id))!.Desk.Unknown);
            Assert.Empty(errors);
        }
    }

    /// <summary>A session gets a closed bar without waiting for the cache to store it.</summary>
    public sealed class BarDeliveryTests
    {
        [Fact]
        public async Task ABarReachesTheSessionWhileItIsStillBeingStored_AndBarsAreStoredInOrder()
        {
            var first = new OHLCCandle(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1, 1, 1, 1, 1);
            var second = new OHLCCandle(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), 1, 1, 1, 1, 1);
            var stored = new List<DateTime>();
            var bothStored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async IAsyncEnumerable<OHLCCandle> Bars()
            {
                await Task.Yield();
                yield return first;
                yield return second;
            }
            Func<CancellationToken, IAsyncEnumerable<OHLCCandle>> producer = _ => Bars();
            Func<OHLCCandle, Task> onCandle = async c =>
            {
                await release.Task;
                lock (stored) { stored.Add(c.Timestamp); if (stored.Count == 2) bothStored.TrySetResult(); }
            };
            var type = typeof(MarketDataRouter).GetNestedType("StreamSubscription", BindingFlags.NonPublic)!;
            object feed = Activator.CreateInstance(type, producer, onCandle)!;
            var bars = (IAsyncEnumerable<OHLCCandle>)type.GetMethod("SubscribeAsync")!.Invoke(feed, new object[] { CancellationToken.None })!;
            await using var reader = bars.GetAsyncEnumerator();

            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal(first.Timestamp, reader.Current.Timestamp);
            lock (stored) Assert.Empty(stored);
            release.SetResult();
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
            await bothStored.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(new[] { first.Timestamp, second.Timestamp }, stored);
        }
    }

    /// <summary>Two orders to one venue: the second does not wait for the first one's read-back, and still counts it.</summary>
    public sealed class SubmitLockTests : TempDbTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheSecondOrderIsDecidedWhileTheFirstIsBeingReadBack(bool killSwitch)
        {
            var venues = new VenueRegistry();
            var venue = new ScriptedVenue();
            venues.Register(venue);
            var emergency = new EmergencyControls();
            var orders = new FirmOrderRepository(Db);
            var instruments = new InstrumentMaster(new InstrumentRepository(Db), venues);
            instruments.Upsert(new VenueInstrumentDescriptor
            {
                Venue = VenueId.Trading212, VenueSymbol = "AAPL_US_EQ", DisplayName = "AAPL",
                AssetClass = AssetClass.Equity, BaseAsset = "AAPL", QuoteCurrency = "USD"
            }, ExposureKind.Inventory);
            string apple = instruments.Resolve("AAPL_US_EQ", VenueId.Trading212)!.Id;
            instruments.NoteDataUpdate(apple, "test");
            var ledger = new FirmLedger(new LedgerRepository(Db), new ReconciliationRepository(Db), instruments);
            var service = new OrderService(venues, instruments, new RiskEngine(() => new RiskLimits()), emergency, orders,
                new RiskDecisionRepository(Db), ledger, new AlertService(new AlertRepository(Db)), new AuditRepository(Db),
                () => Task.FromResult(new RiskPortfolioState { Equity = 5_000m, PeakEquity = 5_000m }));
            await ledger.AdoptExternalHoldingAsync(VenueId.Trading212, TradingEnvironment.Live, apple, ExposureKind.Inventory, 5m, 100m);
            // The service spreads orders over 32 locks by the hash of their id, which differs per process: b must not share a's.
            static int Lock(string id) => (StringComparer.Ordinal.GetHashCode(id) & int.MaxValue) % 32;
            string other = Enumerable.Range(0, 1000).Select(i => "b" + i).First(id => Lock(id) != Lock("a"));
            foreach (var id in new[] { "a", other })
                await orders.UpsertAsync(new FirmOrder
                {
                    Id = id, ClientReference = "OT" + id, ProposalId = "p" + id, RiskDecisionId = "d", Venue = VenueId.Trading212,
                    Environment = TradingEnvironment.Live, AccountId = "trading212-live", InstrumentId = apple, VenueSymbol = "AAPL_US_EQ",
                    Side = OrderSide.Sell, Type = OrderType.Market, Quantity = 5m, DecisionPrice = 100m, State = FirmOrderState.AwaitingApproval
                });

            using var answerFirst = new ManualResetEventSlim();
            using var readFirst = new ManualResetEventSlim();
            using var reading = new ManualResetEventSlim();
            using var asked = new ManualResetEventSlim();
            venue.Answer = reference =>
            {
                if (reference != "OTa") return VenueSubmissionResult.Accepted("v-b", reference);
                asked.Set();
                answerFirst.Wait(TimeSpan.FromSeconds(60));
                return VenueSubmissionResult.Accepted("v-a", reference);
            };
            venue.Snapshot = id =>
            {
                if (id == "v-a") { reading.Set(); readFirst.Wait(TimeSpan.FromSeconds(60)); }
                return null;
            };

            var a = Task.Run(() => service.ApproveAsync("a", "klives"));
            Task<FirmOrder?> b;
            try
            {
                Assert.True(asked.Wait(TimeSpan.FromSeconds(30)));
                // Approved before any switch, and now waiting for its turn at the venue.
                b = Task.Run(() => service.ApproveAsync(other, "klives"));
                for (int i = 0; i < 1200 && (await orders.GetAsync(other))!.State != FirmOrderState.RiskApproved; i++) await Task.Delay(25);
                Assert.Equal(FirmOrderState.RiskApproved, (await orders.GetAsync(other))!.State);
                if (killSwitch) emergency.Engage(new KillSwitch { Kind = KillScopeKind.Firm, Reason = "stop", TriggeredBy = "klives" });
                answerFirst.Set();
                Assert.True(reading.Wait(TimeSpan.FromSeconds(30)));

                // The first is acknowledged and not booked: it speaks for all five that are held.
                var second = (await b.WaitAsync(TimeSpan.FromSeconds(30)))!;
                Assert.False(a.IsCompleted);
                Assert.Equal(killSwitch ? FirmOrderState.Cancelled : FirmOrderState.Acknowledged, second.State);
                Assert.Equal(killSwitch ? 1 : 2, venue.Submissions);
            }
            finally { answerFirst.Set(); readFirst.Set(); }
            // The caller still gets the order back only after it was read.
            Assert.Equal(FirmOrderState.Acknowledged, (await a.WaitAsync(TimeSpan.FromSeconds(30)))!.State);
            Assert.Equal(1, venue.Queried.Count(id => id == "v-a"));
        }
    }

    /// <summary>Kraken funds that resting orders may have taken are not free.</summary>
    public sealed class ReservedFundsTests : TempDbTests
    {
        private async Task<VenueAccountSnapshot> AccountAsync(string openOrders)
        {
            var http = new StubHandler((req, _) => StubHandler.Json(req.RequestUri!.AbsolutePath == "/0/private/OpenOrders"
                ? openOrders : """{"error":[],"result":{"ZUSD":"1000"}}"""));
            var router = new KrakenOrderRouter("k", Convert.ToBase64String(new byte[64]), new KrakenNonceStore(Db), http);
            return await new KrakenVenueAdapter(router, null!).GetAccountAsync();
        }

        [Theory]
        [InlineData("""{"error":["EGeneral:Temporary lockout"]}""")]
        [InlineData("""{"error":[],"result":{}}""")]
        [InlineData("{}")]
        [InlineData("not json")]
        [InlineData("""{"error":[],"result":{"open":{"O1":{"vol":"2","vol_exec":"0","descr":{"type":"buy","pair":"XBTUSD","price":"0"}}}}}""")]
        [InlineData("""{"error":[],"result":{"open":{"O1":{"vol":"2","vol_exec":"0","descr":{"type":"buy","pair":"XBTCHF","price":"100"}}}}}""")]
        public async Task OpenOrdersThatCannotBeRead_AreSaidToBeUnknown_AndTheBalanceIsStillShown(string openOrders)
        {
            var account = await AccountAsync(openOrders);
            Assert.True(account.ReservedUnknown);
            Assert.Equal(1000m, account.Balance);
        }

        [Theory]
        [InlineData("""{"error":[],"result":{"open":{}}}""", 1000)]
        [InlineData("""{"error":[],"result":{"open":{"O1":{"vol":"2","vol_exec":"0","descr":{"type":"buy","pair":"XBTUSD","price":"100"}}}}}""", 800)]
        public async Task OpenOrdersThatWereRead_AreTakenOff(string openOrders, int free)
        {
            var account = await AccountAsync(openOrders);
            Assert.False(account.ReservedUnknown);
            Assert.Equal(free, account.AvailableFunds);
        }

        private static RiskDecision Decide(OrderSide side, bool reservedUnknown)
        {
            var instrument = new Instrument
            {
                Id = "crypto:BTC/USD", DisplayName = "BTC/USD", AssetClass = AssetClass.Crypto, BaseAsset = "BTC", QuoteCurrency = "USD",
                Exposure = ExposureKind.Inventory,
                Venues = { new VenueMapping { Venue = VenueId.Kraken, VenueSymbol = "XBTUSD", QuantityStep = 0.00001m, MinQuantity = 0.0001m, Tradeable = true } }
            };
            var capabilities = new VenueCapabilities
            {
                Venue = VenueId.Kraken, DisplayName = "Kraken (Spot)", Exposure = ExposureKind.Inventory,
                AssetClasses = new[] { AssetClass.Crypto }, OrderTypes = new[] { OrderType.Market }
            };
            var state = new RiskPortfolioState
            {
                Equity = 10_000m, PeakEquity = 10_000m,
                HeldQuantity = { [RiskPortfolioState.PositionKey(instrument.Id, VenueId.Kraken, TradingEnvironment.Live)] = 0.002m },
                Accounts =
                {
                    [RiskPortfolioState.AccountKey(VenueId.Kraken, TradingEnvironment.Live)] = new RiskAccountState
                    {
                        FreeInventory = { ["BTC"] = 0.002m }, AvailableFunds = 10_000m, ReservedUnknown = reservedUnknown
                    }
                }
            };
            return new RiskEngine(() => new RiskLimits()).Evaluate(new TradeProposal
            {
                Id = "p", InstrumentId = instrument.Id, Venue = VenueId.Kraken, Environment = TradingEnvironment.Live, AccountId = "kraken-live",
                Side = side, Type = OrderType.Market, Quantity = 0.001m, DecisionPrice = 100_000m, Authority = ExecutionAuthority.Automated
            }, instrument, capabilities, new DataFreshness { InstrumentId = instrument.Id, Age = TimeSpan.Zero, Stale = false, LastUpdateUtc = DateTime.UtcNow },
                state, new RiskOperationalState());
        }

        [Fact]
        public void AnOpeningIsRefused_AndAClosingOrderIsNot()
        {
            const string rule = "funds.reserved_unknown";
            var opening = Decide(OrderSide.Buy, reservedUnknown: true);
            Assert.Equal(RiskVerdict.Rejected, opening.Verdict);
            Assert.Contains(opening.Failures, f => f.Rule == rule && f.Severity == RiskSeverity.Hard);
            Assert.DoesNotContain(Decide(OrderSide.Buy, reservedUnknown: false).Rules, r => r.Rule == rule);

            var closing = Decide(OrderSide.Sell, reservedUnknown: true);
            Assert.True(closing.ReducesExposure);
            Assert.DoesNotContain(closing.Rules, r => r.Rule == rule);
            Assert.Equal(Decide(OrderSide.Sell, reservedUnknown: false).Verdict, closing.Verdict);
        }
    }

    /// <summary>The research side loads behind the start, and the pages of ideas are kept until an idea changes.</summary>
    public sealed class ResearchStartTests : TempDbTests
    {
        private readonly Trader trader = new();
        private readonly CancellationTokenSource lifetime = new();

        private void Set(string property, object value) => typeof(Trader).GetProperty(property)!.SetValue(trader, value);
        private void SetField(string field, object value)
            => typeof(Trader).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(trader, value);

        private void Build()
        {
            var registry = new StrategyRegistry();
            var jobs = new BacktestJobRepository(Db);
            var router = new MarketDataRouter(new CandleCacheRepository(Db));
            var queue = new BacktestJobQueue(jobs, router, registry, new UniverseRepository(Db), _ => { }, (_, _) => { });
            Set(nameof(Trader.Db), Db);
            Set(nameof(Trader.StrategyRegistry), registry);
            Set(nameof(Trader.BacktestJobRepo), jobs);
            Set(nameof(Trader.BacktestQueue), queue);
            Set(nameof(Trader.Studio), new StudioService(Db, registry, queue, router, _ => { }));
            SetField("engineLifetime", lifetime);
            SetField("researchStarting", true);
        }

        [Fact]
        public async Task UntilItHasLoaded_ResearchSaysItIsStarting_AndInterruptedStudiesAreClosedFirst()
        {
            Build();
            var stored = new DocumentStore<StudyRecord>(Db, "studies", s => s.Id,
                s => new DocumentKeys(K1: s.StrategyClass, K2: s.Status.ToString(), T1: s.CreatedUtc));
            var interrupted = new StudyRecord
            {
                StrategyClass = "x", Status = StudyStatus.Running,
                Request = new StudyRequest { Base = new BacktestConfig { StrategyClass = "x", Coin = "BTC", Currency = "USDT", Interval = TimeInterval.OneDay, CandleCount = 100 } }
            };
            await stored.UpsertAsync(interrupted);

            Assert.Contains("still starting", Assert.Throws<InvalidOperationException>(() => trader.StudiesOrThrow).Message);
            Assert.Contains("still starting", Assert.Throws<InvalidOperationException>(() => trader.AlphaLabOrThrow).Message);
            try
            {
                await trader.LoadResearchAsync(lifetime);
                Assert.Equal(StudyStatus.Failed, (await trader.StudiesOrThrow.GetAsync(interrupted.Id))!.Status);
                Assert.NotNull(trader.AlphaLabOrThrow);
                Assert.NotNull(trader.Evaluator);
                Assert.False(trader.ResearchStarting);
            }
            finally { lifetime.Cancel(); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ALoadFromAnEarlierStart_PublishesNothing(bool replaced)
        {
            Build();
            if (replaced) SetField("engineLifetime", new CancellationTokenSource());
            else lifetime.Cancel();
            await trader.LoadResearchAsync(lifetime);
            Assert.Null(trader.Studies);
            Assert.Null(trader.AlphaLab);
            Assert.True(trader.ResearchStarting); // the newer start's own load says when it is done
        }

        [Fact]
        public async Task APageOfIdeasIsKept_UntilAnIdeaIsWrittenOrDeleted()
        {
            Set(nameof(Trader.Db), Db);
            var routes = new TerminalRoutes(trader);
            var lab = new AlphaLab(Db, null!, null!, (_, _, _) => Task.FromResult<string?>(null), _ => Task.CompletedTask, _ => { }, (_, _) => { });
            var store = new DocumentStore<AlphaIdea>(Db, "alpha-ideas", i => i.Id,
                i => new DocumentKeys(K1: i.PaperId, K2: i.Role, N1: i.BestScore, T1: i.CreatedUtc));
            Task<object> Page(bool inMemory = true, string? text = null) => routes.IdeasPageAsync(lab, null, text, null, 500, 0, inMemory);
            static int Total(object page) => (int)JObject.FromObject(page)["Total"]!;

            var idea = new AlphaIdea { Name = "first", PaperId = "p" };
            await store.UpsertAsync(idea);
            Assert.Equal(1, Total(await Page()));
            // Tests running beside this one may write ideas of their own, which moves the shared version now and then.
            bool kept = false;
            for (int i = 0; i < 20 && !kept; i++) kept = ReferenceEquals(await Page(), await Page());
            Assert.True(kept);
            Assert.NotSame(await Page(inMemory: false), await Page(inMemory: false));

            await store.UpsertAsync(new AlphaIdea { Name = "second", PaperId = "p" });
            Assert.Equal(2, Total(await Page()));
            Assert.Equal(1, Total(await Page(text: "second")));
            Assert.True(await lab.DeleteIdeaAsync(idea.Id));
            Assert.Equal(1, Total(await Page()));
        }
    }
}
