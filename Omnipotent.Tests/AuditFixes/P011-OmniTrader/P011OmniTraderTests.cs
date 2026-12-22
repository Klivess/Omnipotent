using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Strategy.Momentum;
using Omnipotent.Services.OmniTrader.Studio;
using Omnipotent.Services.OmniTrader.Studio.Blueprints;
using Omnipotent.Services.OmniTrader.Technicals;
using Omnipotent.Services.OmniTrader.Technicals.Formula;
using Omnipotent.Tests.OmniTrader;

namespace Omnipotent.Tests.AuditFixes.P011OmniTrader
{
    /// <summary>Audit package P011 (OmniTrader): formulas, blueprints, momentum killswitch, studio registry, live recovery.</summary>
    public class P011OmniTraderTests : IDisposable
    {
        private readonly string dbPath;
        private readonly OmniTraderDb db;

        public P011OmniTraderTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), $"ot-p011-{Guid.NewGuid():N}.db");
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            db.Dispose();
            TestSqlitePools.ClearUnder(dbPath);
            try { File.Delete(dbPath); } catch { }
        }

        // ── I0376: hostile formulas are diagnostics, not a stack overflow ────────────

        [Theory]
        [InlineData("paren")]
        [InlineData("neg")]
        [InlineData("not")]
        [InlineData("chain")]
        [InlineData("power")]
        [InlineData("index")]
        [InlineData("long")]
        public void Hostile_formula_shapes_are_rejected(string shape)
        {
            string text = shape switch
            {
                "paren" => new string('(', 5000) + "1" + new string(')', 5000),
                "neg" => new string('-', 5000) + "1",
                "not" => string.Concat(Enumerable.Repeat("not ", 3000)) + "true",
                "chain" => string.Concat(Enumerable.Repeat("close+", 3000)) + "close",
                "power" => string.Concat(Enumerable.Repeat("1^", 3000)) + "1",
                "index" => "close" + string.Concat(Enumerable.Repeat("[1]", 2000)),
                _ => new string(' ', 30_000) + "close",
            };
            var (formula, errors) = FormulaCompiler.Check(text);
            Assert.Null(formula);
            Assert.NotEmpty(errors);
        }

        [Fact]
        public void Ordinary_formulas_still_compile()
        {
            var (formula, errors) = FormulaCompiler.Check("((close > sma(close, 20)) and not (rsi(14) > 70)) ? -(close - open) : highest(high, 50)");
            Assert.Empty(errors);
            Assert.NotNull(formula);
        }

        // ── I0406: bounded windows ───────────────────────────────────────────────────

        [Fact]
        public void A_window_over_the_cap_is_a_diagnostic()
        {
            Assert.NotEmpty(FormulaCompiler.Check("corr(close, open, 10000)").Errors);
            Assert.NotEmpty(FormulaCompiler.Check("rising(close, 6000)").Errors);
            Assert.Empty(FormulaCompiler.Check("highest(close, 5000)").Errors);
        }

        [Fact]
        public void A_window_from_an_input_is_clamped_and_matches_one_longer_than_the_series()
        {
            var bars = BarSeries.From(Candles(300));
            var f = FormulaCompiler.Compile("corr(close, open, k)", FormulaScope.With(inputs: new[] { "k" }));
            var huge = f.Evaluate(new FormulaContext { Bars = bars, Inputs = new Dictionary<string, double> { ["k"] = 1e12 } });
            Assert.All(huge, v => Assert.True(double.IsNaN(v)));
        }

        /// <summary>The O(n) rewrites give what the old per-window loops gave.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(5)]
        [InlineData(37)]
        [InlineData(299)]
        [InlineData(300)]
        [InlineData(301)]
        public void Rolling_builtins_match_the_window_by_window_definition(int n)
        {
            var rnd = new Random(n);
            var a = new double[300];
            var b = new double[300];
            for (int i = 0; i < a.Length; i++)
            {
                a[i] = i % 41 == 7 ? double.NaN : i is > 100 and < 120 ? 50 : Math.Round(100 + rnd.NextDouble() * 10, 1);
                b[i] = i % 53 == 9 ? double.NaN : i is > 200 and < 215 ? 7 : 100 + 20 * Math.Sin(i / 9.0) + rnd.NextDouble();
            }
            AssertClose(NaiveRising(a, n, true), TA.Rising(a, n));
            AssertClose(NaiveRising(a, n, false), TA.Falling(a, n));
            AssertClose(NaiveExtremeBars(a, n, true), TA.HighestBars(a, n));
            AssertClose(NaiveExtremeBars(a, n, false), TA.LowestBars(a, n));
            AssertClose(NaiveCorrelation(a, b, n), TA.Correlation(a, b, n));
            AssertClose(NaiveBeta(a, b, n), TA.Beta(a, b, n));
        }

        [Fact]
        public async Task Nested_cross_costs_one_evaluation_per_level()
        {
            string text = string.Concat(Enumerable.Repeat("cross(", 60)) + "close" + string.Concat(Enumerable.Repeat(", 1)", 60));
            var formula = FormulaCompiler.Compile(text);
            var ctx = new FormulaContext { Bars = BarSeries.From(Candles(300)) };
            var values = await Task.Run(() => formula.Evaluate(ctx)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(300, values.Length);
        }

        // ── I0418: valuewhen occurrence ─────────────────────────────────────────────

        [Fact]
        public void Valuewhen_rejects_a_negative_occurrence()
        {
            Assert.NotEmpty(FormulaCompiler.Check("valuewhen(close > open, close, -1)").Errors);
            var f = FormulaCompiler.Compile("valuewhen(close > open, close, k)", FormulaScope.With(inputs: new[] { "k" }));
            var ctx = new FormulaContext { Bars = BarSeries.From(Candles(50)), Inputs = new Dictionary<string, double> { ["k"] = -1 } };
            Assert.Throws<FormulaException>(() => f.Evaluate(ctx));
            Assert.All(TA.ValueWhen(new double[] { 1, 0, 1 }, new double[] { 5, 6, 7 }, -1), v => Assert.False(double.IsInfinity(v)));
        }

        // ── I0402: the momentum killswitch can reset while flat ─────────────────────

        [Fact]
        public void Killswitch_resumes_after_its_cooldown_while_flat()
        {
            var cfg = new MomentumConfig { DdKillswitch = 0.30, KillswitchCooldownDays = 28 };
            var ks = new KillswitchState();
            var t0 = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Assert.False(ks.Update(100m, cfg, t0));
            Assert.True(ks.Update(65m, cfg, t0.AddDays(1)));       // tripped, book goes to cash
            Assert.True(ks.Update(65m, cfg, t0.AddDays(20)));      // flat: equity cannot reach the 85 reset
            Assert.False(ks.Update(65m, cfg, t0.AddDays(29)));     // cooldown over: resumes
            Assert.Equal(65m, ks.Peak);                            // re-based, so it does not trip again at once
            Assert.False(ks.Update(60m, cfg, t0.AddDays(30)));
        }

        // ── I0416: display names survive quick tests and clashes ────────────────────

        [Fact]
        public void Display_names_are_not_clobbered()
        {
            var registry = new StrategyRegistry();
            registry.DiscoverFrom(typeof(StrategyRegistry).Assembly);
            var builtin = registry.All.First(d => d.Source == "builtin");

            registry.RegisterDynamic(Dynamic("studio:saved", "My strategy"));
            registry.RegisterDynamic(Dynamic("studio:quick1", "My strategy"), indexName: false);
            registry.Unregister("studio:quick1");
            Assert.Equal("studio:saved", registry.Resolve("My strategy")?.ClassName);

            registry.RegisterDynamic(Dynamic("studio:hijack", builtin.Name));
            Assert.Equal(builtin.ClassName, registry.Resolve(builtin.Name)?.ClassName);
            registry.Unregister("studio:hijack");
            Assert.Equal(builtin.ClassName, registry.Resolve(builtin.Name)?.ClassName);

            registry.RegisterDynamic(Dynamic("studio:other", "My strategy"));
            Assert.Equal("studio:other", registry.Resolve("My strategy")?.ClassName);
            registry.Unregister("studio:other");
            Assert.Equal("studio:saved", registry.Resolve("My strategy")?.ClassName);
        }

        // ── I0405 / I0404: pinned versions are dropped, records written under the gate ──

        [Fact]
        public async Task Pinned_versions_are_dropped_when_the_strategy_changes_or_goes()
        {
            var registry = new StrategyRegistry();
            var router = new MarketDataRouter(new CandleCacheRepository(db));
            var queue = new BacktestJobQueue(new BacktestJobRepository(db), router, registry, new UniverseRepository(db), _ => { }, (_, _) => { });
            var studio = new StudioService(db, registry, queue, router, _ => { });
            var bp = StudioTemplates.All.First(t => t.Id == "ema-cross").Blueprint!;
            var s = await studio.CreateAsync(new StudioDraft { Kind = StudioKind.Blueprint, Blueprint = StudioService.Clone(bp), Name = "pin test" }, "test");

            Assert.NotNull(registry.Resolve($"{s.ClassName}@v1"));
            Assert.Contains($"{s.ClassName}@v1", registry.ClassNamesWhere(k => k.Contains('@')));

            var changed = StudioService.Clone(bp);
            changed.Risk.MaxBarsInTrade = 7;
            var updated = await studio.UpdateAsync(s.Id, new StudioDraft { Blueprint = changed }, "test");
            Assert.Equal(2, updated!.Version);
            Assert.DoesNotContain($"{s.ClassName}@v1", registry.ClassNamesWhere(k => k.Contains('@')));
            Assert.NotNull(registry.Resolve($"{s.ClassName}@v1"));   // still compiles again on demand

            await studio.RecordRunAsync(s.Id, "job1", null);
            var after = await studio.GetAsync(s.Id);
            Assert.Equal(2, after!.Version);
            Assert.Equal(7, after.Blueprint!.Risk.MaxBarsInTrade);
            Assert.Equal("job1", after.LastBacktestJobId);

            var (deleted, _) = await studio.DeleteAsync(s.Id, _ => false);
            Assert.True(deleted);
            Assert.Empty(registry.ClassNamesWhere(k => k.StartsWith(s.ClassName, StringComparison.OrdinalIgnoreCase)));
            Assert.Null(registry.Resolve($"{s.ClassName}@v1"));
        }

        // ── I0378: blueprint time exits keep counting past the 5,000-bar history cap ──

        [Fact]
        public async Task A_paper_blueprint_time_exit_fires_after_the_history_cap()
        {
            var interval = TimeInterval.OneHour;
            var candles = Candles(5010, interval);
            var bp = new Blueprint
            {
                Universe = new() { Mode = "single", Symbol = "AAAUSDT" },
                Rules = new()
                {
                    EntryLong = new ConditionGroup { Conditions = { new ConditionNode { Left = new Operand { Kind = "price" }, Op = ">", Right = new Operand { Kind = "value", Value = 0 } } } },
                },
                Risk = new() { MaxBarsInTrade = 3 },
            };
            var compiled = BlueprintCompiler.Compile(bp);
            Assert.True(compiled.Ok, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
            var orders = new OrderRepository(db);
            var deployments = new DeploymentRepository(db);
            var config = new DeploymentConfig { StrategyClass = "bp", Symbol = "AAAUSDT", Interval = interval, Mode = SessionMode.Paper };
            var row = new DeploymentRow
            {
                Id = Guid.NewGuid().ToString("N"), StrategyClass = "bp", Config = config, Mode = SessionMode.Paper,
                Status = DeploymentStatus.Running, CreatedUtc = DateTime.UtcNow, EquityInitial = 10_000m, EquityCurrent = 10_000m,
            };
            await deployments.InsertAsync(row);
            var session = new PaperSession(row.Id, config, new BlueprintStrategy(compiled), new MarketDataRouter(new CandleCacheRepository(db)),
                orders, new FillRepository(db), new EquityRepository(db), deployments, _ => { }, (_, _) => { });
            session.Seed(candles.Take(5000).ToList());
            for (int i = 5000; i < candles.Count; i++) await session.ProcessClosedCandleAsync(candles[i], CancellationToken.None);

            var placed = await orders.ListByDeploymentAsync(row.Id);
            // Before the fix the held count stayed at 0 once the history was full, so the entry was never sold.
            Assert.Contains(placed, o => o.Side == "sell");
            Assert.True(placed.Count(o => o.Side == "buy") >= 2, "re-entered after the time exit");
        }

        // ── I0372: recovered live deployments that hold coins are held from arming ──

        [Fact]
        public async Task A_recovered_live_holding_is_detected()
        {
            var orders = new OrderRepository(db);
            var equity = new EquityRepository(db);
            var deployments = new DeploymentRepository(db);
            var manager = new SessionManager(new MarketDataRouter(new CandleCacheRepository(db)), new StrategyRegistry(), deployments, orders,
                new FillRepository(db), equity, () => null, _ => { }, (_, _) => { });
            var config = new DeploymentConfig { StrategyClass = "x", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live };
            var row = new DeploymentRow
            {
                Id = Guid.NewGuid().ToString("N"), StrategyClass = "x", Config = config, Mode = SessionMode.Live,
                Status = DeploymentStatus.Paused, CreatedUtc = DateTime.UtcNow, EquityInitial = 1000m, EquityCurrent = 1000m,
            };
            await deployments.InsertAsync(row);
            var flat = new EquityPoint { Ts = DateTime.UtcNow, MarkPrice = 50_000m, QuoteBalance = 1000m, BaseBalance = 0m, Equity = 1000m };
            Assert.Null(await manager.SingleAssetHoldingAsync(row, flat, CancellationToken.None));

            await equity.InsertAsync(row.Id, new EquityPoint { Ts = DateTime.UtcNow, MarkPrice = 50_000m, QuoteBalance = 500m, BaseBalance = 0.01m, Equity = 1000m });
            var last = await equity.GetLatestAsync(row.Id);
            Assert.Equal(0.01m, last!.BaseBalance);
            Assert.Contains("held", await manager.SingleAssetHoldingAsync(row, last, CancellationToken.None));

            await orders.InsertAsync(new OrderIntent
            {
                Id = "o1", IntentId = "i1", DeploymentId = row.Id, Status = OrderStatus.Open, PlacedUtc = DateTime.UtcNow,
                Request = new OrderRequest { IntentId = "i1", Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "ETHUSDT", Qty = 2m },
            });
            Assert.Contains("ETHUSDT", await manager.MultiAssetHoldingAsync(row.Id, CancellationToken.None, Price(3000m)));
            Assert.Contains("not yet reconciled", await manager.SingleAssetHoldingAsync(row, flat, CancellationToken.None));
        }

        [Fact]
        public async Task Rounding_residue_and_dust_are_not_a_multi_asset_holding()
        {
            var orders = new OrderRepository(db);
            var manager = new SessionManager(new MarketDataRouter(new CandleCacheRepository(db)), new StrategyRegistry(), new DeploymentRepository(db), orders,
                new FillRepository(db), new EquityRepository(db), () => null, _ => { }, (_, _) => { });
            string id = await InsertDeploymentAsync(new DeploymentConfig { StrategyClass = "x", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live });
            async Task Order(OrderSide side, string symbol, decimal qty)
            {
                string intent = Guid.NewGuid().ToString("N");
                await orders.InsertAsync(new OrderIntent
                {
                    Id = intent, IntentId = intent, DeploymentId = id, Status = OrderStatus.Filled, PlacedUtc = DateTime.UtcNow,
                    Request = new OrderRequest { IntentId = intent, Side = side, Type = OrderType.Market, Symbol = symbol, Qty = qty },
                });
            }

            decimal buy = 10m / 3m;
            await Order(OrderSide.Buy, "BTCUSDT", buy);
            await Order(OrderSide.Buy, "BTCUSDT", buy);
            await Order(OrderSide.Sell, "BTCUSDT", buy + buy);
            var stored = await orders.ListByDeploymentAsync(id);
            Assert.NotEqual(0m, stored.Sum(o => o.Side == "buy" ? o.Qty : -o.Qty));   // what used to hold a flat book
            Assert.Null(await manager.MultiAssetHoldingAsync(id, CancellationToken.None, Price(0m)));

            // A rebalance leaves positions under one quote unit alone; without a price they are still reported.
            await Order(OrderSide.Buy, "ADAUSDT", 1m);
            Assert.Null(await manager.MultiAssetHoldingAsync(id, CancellationToken.None, Price(0.5m)));
            Assert.Contains("1 ADAUSDT", await manager.MultiAssetHoldingAsync(id, CancellationToken.None, Price(0m)));
            Assert.Contains("1 ADAUSDT", await manager.MultiAssetHoldingAsync(id, CancellationToken.None, (_, _) => throw new HttpRequestException("down")));

            await Order(OrderSide.Buy, "BTCUSDT", 0.001m);
            string? held = await manager.MultiAssetHoldingAsync(id, CancellationToken.None, Price(50_000m));
            Assert.Contains("0.001 BTCUSDT", held);

            // Half a BTC of an ETHBTC position is no dust.
            await Order(OrderSide.Buy, "ETHBTC", 10m);
            Assert.Contains("10 ETHBTC", await manager.MultiAssetHoldingAsync(id, CancellationToken.None, Price(0.05m)));
        }

        [Fact]
        public async Task A_recovering_multi_asset_deployment_cannot_be_armed_while_its_holdings_are_checked()
        {
            var manager = await RecoveryManagerAsync(() => new TestBasketStrategy());
            string id = await InsertHeldBasketAsync();
            var (asked, answer) = GatePrice(manager);

            var recovery = manager.RecoverAsync();
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(await manager.ArmLiveAsync(id));
            Assert.False(manager.TryGetMulti(id, out _));

            answer.SetResult(100m);
            await recovery.WaitAsync(TimeSpan.FromSeconds(60));
            try
            {
                Assert.True(manager.TryGetMulti(id, out var session));
                Assert.Contains("1 AAAUSDT held", manager.RecoveryHoldOf(id));
                Assert.False(await manager.ArmLiveAsync(id));
                Assert.False(session!.IsArmed);
                Assert.Equal(DeploymentStatus.Paused, (await new DeploymentRepository(db).GetAsync(id))!.Status);
            }
            finally { await manager.KillAsync(id); }
        }

        [Fact]
        public async Task A_deployment_stopped_while_its_holdings_are_checked_stays_stopped()
        {
            var manager = await RecoveryManagerAsync(() => new TestBasketStrategy());
            string id = await InsertHeldBasketAsync();
            var (asked, answer) = GatePrice(manager);

            var recovery = manager.RecoverAsync();
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(await manager.KillAsync(id));
            answer.SetResult(100m);
            await recovery.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.False(manager.TryGetMulti(id, out _));
            Assert.Null(manager.RecoveryHoldOf(id));
            Assert.Equal(DeploymentStatus.Stopped, (await new DeploymentRepository(db).GetAsync(id))!.Status);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_single_symbol_recovery_decides_the_hold_before_the_session_can_be_armed(bool holding)
        {
            SessionManager manager = null!;
            string id = "";
            bool? reachableWhenHeld = null, armedDuringStart = null;
            manager = await RecoveryManagerAsync(
                () => new ArmOnStartStrategy { Starting = async () => armedDuringStart = await manager.ArmLiveAsync(id) },
                message => { if (message.Contains("held from arming")) reachableWhenHeld = manager.TryGetLive(id, out _); });
            id = await InsertDeploymentAsync(new DeploymentConfig { StrategyClass = "test:recover", Symbol = "AAAUSDT", Interval = TimeInterval.OneDay, Mode = SessionMode.Live });
            await new EquityRepository(db).InsertAsync(id, new EquityPoint
            {
                Ts = DateTime.UtcNow, MarkPrice = 100m, QuoteBalance = 500m, BaseBalance = holding ? 5m : 0m, Equity = holding ? 1000m : 500m,
            });

            await manager.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(60));
            try
            {
                Assert.Equal(holding ? false : null, reachableWhenHeld);
                Assert.Equal(!holding, armedDuringStart);
                Assert.Equal(!holding, manager.IsDeploymentArmed(id));
                // A flat one armed while it was starting is listed as running, not as paused.
                Assert.Equal(holding ? DeploymentStatus.Paused : DeploymentStatus.Running, (await new DeploymentRepository(db).GetAsync(id))!.Status);
            }
            finally { await manager.KillAsync(id); }
        }

        private sealed class ArmOnStartStrategy : TradingStrategy
        {
            public Func<Task> Starting = () => Task.CompletedTask;
            public override StrategySymbols DeclareSymbols() => StrategySymbols.Of("AAAUSDT");
            public override Task OnStart(CancellationToken ct) => Starting();
        }

        private sealed class RefusingExchange : IOrderRouter
        {
            public Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
                => throw new InvalidOperationException("no orders in this test");
            public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default) => Task.CompletedTask;
        }

        /// <summary>A manager with "test:recover" registered and AAAUSDT/BBBUSDT daily bars cached, so recovery needs no network.</summary>
        private async Task<SessionManager> RecoveryManagerAsync(Func<TradingStrategy> factory, Action<string>? onError = null)
        {
            var cache = new CandleCacheRepository(db);
            var last = CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneDay);
            var bars = Enumerable.Range(0, 600).Select(i => new OHLCCandle(last.AddDays(i - 599), 100m, 101m, 99m, 100m, 1000)).ToList();
            foreach (string symbol in new[] { "AAAUSDT", "BBBUSDT" }) await cache.UpsertManyAsync(symbol, TimeInterval.OneDay, bars);
            var registry = new StrategyRegistry();
            registry.RegisterDynamic(new StrategyDescriptor
            {
                Name = "Recover", Description = "", ClassName = "test:recover", Type = factory().GetType(), Source = "script", Factory = factory,
            });
            return new SessionManager(new MarketDataRouter(cache), registry, new DeploymentRepository(db), new OrderRepository(db),
                new FillRepository(db), new EquityRepository(db), () => new RefusingExchange(), _ => { }, (m, _) => onError?.Invoke(m));
        }

        private async Task<string> InsertHeldBasketAsync()
        {
            string id = await InsertDeploymentAsync(new DeploymentConfig
            {
                StrategyClass = "test:recover", Symbol = "AAAUSDT", Interval = TimeInterval.OneDay, Mode = SessionMode.Live,
                Parameters = new() { ["RegimeSymbol"] = "AAAUSDT" },
            });
            await new OrderRepository(db).InsertAsync(new OrderIntent
            {
                Id = "held", IntentId = "held", DeploymentId = id, Status = OrderStatus.Filled, PlacedUtc = DateTime.UtcNow,
                Request = new OrderRequest { IntentId = "held", Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "AAAUSDT", Qty = 1m },
            });
            return id;
        }

        private static (TaskCompletionSource Asked, TaskCompletionSource<decimal> Answer) GatePrice(SessionManager manager)
        {
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<decimal>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.HoldingPriceSource = (_, ct) => { asked.TrySetResult(); return answer.Task.WaitAsync(ct); };
            return (asked, answer);
        }

        // ── I0403: orders placed from OnOrderFilled of an order placed outside a bar ──

        [Fact]
        public async Task Orders_placed_from_a_fill_outside_a_bar_do_not_deadlock()
        {
            var orders = new OrderRepository(db);
            var config = new DeploymentConfig { StrategyClass = "x", Symbol = "AAAUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Paper };
            string id = await InsertDeploymentAsync(config);
            var strategy = new StopAfterEntryStrategy();
            var session = new PaperSession(id, config, strategy, new MarketDataRouter(new CandleCacheRepository(db)),
                orders, new FillRepository(db), new EquityRepository(db), new DeploymentRepository(db), _ => { }, (_, _) => { });
            var candles = Candles(60, TimeInterval.OneHour);
            session.Seed(candles.Take(59).ToList());

            await strategy.OnStart(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            await session.ProcessClosedCandleAsync(candles[59], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(1, strategy.Bars);
            var placed = await orders.ListByDeploymentAsync(id);
            Assert.Equal(nameof(OrderStatus.Filled), placed.Single(o => o.IntentId == "entry").Status);
            Assert.Equal(nameof(OrderStatus.Open), placed.Single(o => o.IntentId == "stop").Status);
            Assert.Equal(nameof(OrderStatus.Cancelled), placed.Single(o => o.IntentId == "dropped").Status);
        }

        private sealed class StopAfterEntryStrategy : TradingStrategy
        {
            public int Bars;

            public override Task OnStart(CancellationToken ct) => SubmitOrder(new OrderRequest
            {
                IntentId = "entry", Side = OrderSide.Buy, Type = OrderType.Market, Symbol = Symbol, Qty = 1m,
            }, ct);

            public override async Task OnOrderFilled(FillEvent fill, CancellationToken ct)
            {
                if (fill.IntentId != "entry") return;
                foreach (string intent in new[] { "stop", "dropped" })
                    await SubmitOrder(new OrderRequest
                    {
                        IntentId = intent, Side = OrderSide.Sell, Type = OrderType.StopLoss, Symbol = Symbol, Qty = 1m, StopPrice = 1m,
                    }, ct);
                await CancelOrder("dropped", ct);
            }

            public override Task OnCandleClose(OHLCCandle candle, CancellationToken ct) { Bars++; return Task.CompletedTask; }
        }

        // ── helpers ─────────────────────────────────────────────────────────────────

        private static Func<string, CancellationToken, Task<decimal>> Price(decimal price) => (_, _) => Task.FromResult(price);

        private async Task<string> InsertDeploymentAsync(DeploymentConfig config)
        {
            var row = new DeploymentRow
            {
                Id = Guid.NewGuid().ToString("N"), StrategyClass = config.StrategyClass, Config = config, Mode = config.Mode,
                Status = DeploymentStatus.Running, CreatedUtc = DateTime.UtcNow, EquityInitial = 10_000m, EquityCurrent = 10_000m,
            };
            await new DeploymentRepository(db).InsertAsync(row);
            return row.Id;
        }

        private static StrategyDescriptor Dynamic(string className, string name) => new()
        {
            Name = name, Description = "", ClassName = className, Type = typeof(BlueprintStrategy), Source = "blueprint",
            Factory = () => throw new NotSupportedException(),
        };

        private static List<OHLCCandle> Candles(int n, TimeInterval interval = TimeInterval.OneDay)
        {
            var t0 = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var list = new List<OHLCCandle>(n);
            for (int i = 0; i < n; i++)
            {
                decimal c = 100m + (decimal)Math.Sin(i / 7.0) * 5m + i * 0.01m;
                decimal o = c - (decimal)Math.Cos(i / 3.0);
                list.Add(new OHLCCandle(t0.AddMinutes((int)interval * i), o, Math.Max(o, c) + 1, Math.Min(o, c) - 1, c, 1000));
            }
            return list;
        }

        private static void AssertClose(double[] expected, double[] actual)
        {
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                if (double.IsNaN(expected[i])) { Assert.True(double.IsNaN(actual[i]), $"index {i}: expected NaN, got {actual[i]}"); continue; }
                Assert.True(Math.Abs(expected[i] - actual[i]) <= 1e-7 * Math.Max(1, Math.Abs(expected[i])), $"index {i}: expected {expected[i]}, got {actual[i]}");
            }
        }

        private static double[] NaNs(int n) { var r = new double[n]; Array.Fill(r, double.NaN); return r; }

        private static double[] NaiveRising(double[] src, int n, bool rising)
        {
            var r = NaNs(src.Length);
            for (int i = n; i < src.Length; i++)
            {
                bool ok = true, all = true;
                for (int j = i - n + 1; j <= i; j++)
                {
                    if (double.IsNaN(src[j]) || double.IsNaN(src[j - 1])) { ok = false; break; }
                    if (rising ? src[j] <= src[j - 1] : src[j] >= src[j - 1]) all = false;
                }
                if (ok) r[i] = all ? 1 : 0;
            }
            return r;
        }

        private static double[] NaiveExtremeBars(double[] src, int n, bool max)
        {
            var r = NaNs(src.Length);
            for (int i = n - 1; i < src.Length; i++)
            {
                int best = i;
                bool ok = true;
                for (int j = i - n + 1; j <= i; j++)
                {
                    if (double.IsNaN(src[j])) { ok = false; break; }
                    if (max ? src[j] >= src[best] : src[j] <= src[best]) best = j;
                }
                if (ok) r[i] = i - best;
            }
            return r;
        }

        private static bool Constant(double[] s, int from, int to) { for (int j = from + 1; j <= to; j++) if (s[j] != s[from]) return false; return true; }

        private static double[] NaiveCorrelation(double[] a, double[] b, int n)
        {
            var r = NaNs(Math.Min(a.Length, b.Length));
            for (int i = n - 1; i < r.Length; i++)
            {
                double sa = 0, sb = 0;
                bool ok = true;
                for (int j = i - n + 1; j <= i; j++)
                {
                    if (double.IsNaN(a[j]) || double.IsNaN(b[j])) { ok = false; break; }
                    sa += a[j]; sb += b[j];
                }
                if (!ok) continue;
                if (Constant(a, i - n + 1, i) || Constant(b, i - n + 1, i)) { r[i] = 0; continue; }
                double ma = sa / n, mb = sb / n, cov = 0, va = 0, vb = 0;
                for (int j = i - n + 1; j <= i; j++)
                {
                    cov += (a[j] - ma) * (b[j] - mb);
                    va += (a[j] - ma) * (a[j] - ma);
                    vb += (b[j] - mb) * (b[j] - mb);
                }
                r[i] = cov / Math.Sqrt(va * vb);
            }
            return r;
        }

        private static double[] NaiveBeta(double[] a, double[] b, int n)
        {
            var ra = TA.Roc(a, 1);
            var rb = TA.Roc(b, 1);
            var r = NaNs(Math.Min(a.Length, b.Length));
            for (int i = n; i < r.Length; i++)
            {
                double sa = 0, sb = 0;
                bool ok = true;
                for (int j = i - n + 1; j <= i; j++)
                {
                    if (double.IsNaN(ra[j]) || double.IsNaN(rb[j])) { ok = false; break; }
                    sa += ra[j]; sb += rb[j];
                }
                if (!ok) continue;
                if (Constant(rb, i - n + 1, i)) { r[i] = 0; continue; }
                double ma = sa / n, mb = sb / n, cov = 0, vb = 0;
                for (int j = i - n + 1; j <= i; j++)
                {
                    cov += (ra[j] - ma) * (rb[j] - mb);
                    vb += (rb[j] - mb) * (rb[j] - mb);
                }
                r[i] = cov / vb;
            }
            return r;
        }
    }
}
