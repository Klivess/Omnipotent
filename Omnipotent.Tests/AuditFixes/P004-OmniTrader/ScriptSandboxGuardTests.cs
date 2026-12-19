using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Scripting;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Strategy.Params;

namespace Omnipotent.Tests.AuditFixes.P004OmniTrader
{
    /// <summary>
    /// I0377: recursion through a property, lambda, constructor, operator or field initializer used to
    /// overflow the stack and end the whole process. I0381: System.Linq.Expressions passed the sandbox's
    /// prefix match and reached reflection by name.
    /// </summary>
    public class ScriptSandboxGuardTests
    {
        private static List<OHLCCandle> Series(int n = 40)
        {
            var t0 = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return Enumerable.Range(0, n).Select(i => new OHLCCandle(t0.AddDays(i), 100, 101, 99, 100 + i % 3, 1000)).ToList();
        }

        private static BacktestConfig Config(string name) => new()
        {
            StrategyClass = name, Coin = "TESTUSDT", Currency = "", Interval = TimeInterval.OneDay, CandleCount = 40,
            FeeFraction = 0, SlippageFraction = 0, InitialQuoteBalance = 10_000, Parameters = new() { ["TradeSymbol"] = "TESTUSDT" }
        };

        private static async Task AssertRecursionStopped(string onBarBody, string members = "", string extraTypes = "")
        {
            string source = $$"""
                public class Deep : ScriptStrategy
                {
                    {{members}}
                    public override void OnBar() { {{onBarBody}} }
                }
                {{extraTypes}}
                """;
            var result = ScriptCompiler.Compile(source, "t_deep_" + Guid.NewGuid().ToString("N"));
            Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            var strategy = (TradingStrategy)Activator.CreateInstance(result.StrategyType!)!;
            StrategyParams.Apply(strategy, new Dictionary<string, object?> { ["TradeSymbol"] = "TESTUSDT" });
            var ex = await Assert.ThrowsAsync<StrategyRuntimeException>(() => new BacktestSession(strategy, Series(), Config("deep")).RunAsync());
            Assert.Contains("recursion", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public Task A_self_referencing_expression_property_is_stopped()
            => AssertRecursionStopped("var x = Edge;", "double Edge => Edge * 0.5;");

        [Fact]
        public Task A_self_calling_lambda_is_stopped()
            => AssertRecursionStopped("Func<int, int> f = null; f = x => f(x + 1); f(0);");

        [Fact]
        public Task A_self_calling_anonymous_method_is_stopped()
            => AssertRecursionStopped("Action<int> f = null; f = delegate (int x) { f(x + 1); }; f(0);");

        [Fact]
        public Task A_recursive_getter_with_a_body_is_stopped()
            => AssertRecursionStopped("var x = Edge;", "double Edge { get { return Edge + 1; } }");

        [Fact]
        public Task A_recursive_indexer_is_stopped()
            => AssertRecursionStopped("var x = this[1];", "public int this[int i] => this[i + 1];");

        [Fact]
        public Task A_recursive_constructor_is_stopped()
            => AssertRecursionStopped("var n = new Node();", extraTypes: "public class Node { public Node Next; public Node() { Next = new Node(); } }");

        [Fact]
        public Task Recursion_through_field_initializers_is_stopped()
            => AssertRecursionStopped("var a = new A();", extraTypes: "public class A { public B Other = new B(); } public class B { public A Other = new A(); }");

        [Fact]
        public Task A_recursive_operator_is_stopped()
            => AssertRecursionStopped("var v = new V() + new V();", extraTypes: "public class V { public static V operator +(V a, V b) => a + b; }");

        [Fact]
        public Task A_recursive_expression_bodied_local_function_is_stopped()
            => AssertRecursionStopped("int F(int x) => F(x + 1); F(0);");

        [Fact]
        public async Task Ordinary_lambdas_properties_and_nested_functions_still_run()
        {
            string source = """
                public class Fine : ScriptStrategy
                {
                    double Half => Close * 0.5;
                    int Count { get; set; } = 3;
                    static int Twice(int x) => x * 2;
                    public override void OnBar()
                    {
                        Func<double, double> add = x => x + Half;
                        Action log = () => { int y = Twice(Count); };
                        log();
                        var items = new List<int> { 1, 2, 3 }.Where(i => i > 1).Select(i => { int Local(int v) => v + 1; return Local(i); }).ToList();
                        Func<Task<int>> later = async () => await Task.FromResult(items.Count);
                        if (add(1) > 0 && IsFlat) BuyPercent(10);
                    }
                }
                """;
            var result = ScriptCompiler.Compile(source, "t_fine_" + Guid.NewGuid().ToString("N"));
            Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            var strategy = (TradingStrategy)Activator.CreateInstance(result.StrategyType!)!;
            StrategyParams.Apply(strategy, new Dictionary<string, object?> { ["TradeSymbol"] = "TESTUSDT" });
            var bt = await new BacktestSession(strategy, Series(), Config("fine")).RunAsync();
            Assert.True(bt.TotalTrades >= 1);
        }

        [Theory]
        [InlineData("var p = System.Linq.Expressions.Expression.Parameter(typeof(int));")]
        [InlineData("try { } catch (Exception ex) { var m = ex.TargetSite; }")]
        [InlineData("var q = new List<int>().AsParallel();")]
        [InlineData("var t = new[] { typeof(int) }.First();")]
        public void The_sandbox_refuses_routes_to_reflection(string statement)
        {
            string source = "public class Bad : ScriptStrategy { public override void OnBar() { " + statement + " } }";
            var result = ScriptCompiler.Compile(source, "t_bad_" + Guid.NewGuid().ToString("N"));
            Assert.False(result.Success);
            Assert.Contains(result.Diagnostics, d => d.Code == "SANDBOX");
        }

        [Fact]
        public void A_using_of_System_Linq_Expressions_is_refused()
        {
            string source = "using System.Linq.Expressions;\npublic class Bad : ScriptStrategy { public override void OnBar() { } }";
            var result = ScriptCompiler.Compile(source, "t_bad_using_expr");
            Assert.False(result.Success);
        }
    }
}
