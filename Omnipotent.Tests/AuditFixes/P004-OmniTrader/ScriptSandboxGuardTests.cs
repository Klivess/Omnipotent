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

        [Theory]
        [InlineData("public class Node { public Node(Node n) { } public Node() : this(new Node()) { } }")]
        [InlineData("public class Node { public Node(Node n) { } public Node() : this(new()) { } }")]
        [InlineData("public class Base { public Base(Node n) { } } public class Node : Base { public Node() : base(new Node()) { } }")]
        [InlineData("public class Base(Node n) { public Node N => n; } public class Node() : Base(new Node());")]
        [InlineData("public class Node { public int F; public Node(ref int f, int b) { } public Node() : this(ref new Node().F, 1) { } }")]
        [InlineData("public class Node { public Node(int a, long b) { } public Node() : this(1, new Node().GetHashCode()) { } }")]
        public Task Recursion_through_constructor_initializer_arguments_is_stopped(string types)
            => AssertRecursionStopped("var n = new Node();", extraTypes: types);

        [Theory]
        [InlineData("public class Node : List<int> { public Node(Node n) { } public Node() : this([]) { } }")]
        [InlineData("public record Root(int A); public record Node(int A) : Root(A) { protected Node(Node n) : base(n with { A = 1 }) { } }")]
        [InlineData("public class Node : List<int> { public Node() { } public Node(params Node n) { } }")]
        public void A_constructor_initializer_cannot_build_script_objects_without_new(string types)
        {
            var result = ScriptCompiler.Compile("public class Bad : ScriptStrategy { public override void OnBar() { } }\n" + types, "t_ctor_" + Guid.NewGuid().ToString("N"));
            Assert.False(result.Success);
            Assert.Contains(result.Diagnostics, d => d.Code == "SANDBOX");
        }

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
                public class Range
                {
                    public readonly double Low; public readonly List<double> Seen; public readonly Func<List<double>> Make;
                    public Range(byte low, List<double> seen, Func<List<double>> make, Action touch, string label) { Low = low; Seen = seen; Make = make; touch(); }
                    public Range() : this(5, new() { 1, 2 }, () => new List<double>(), () => new List<double>(), $"r{1}") { }
                }
                public class Wide(List<double> seen) : Range(7, new List<double>(seen) { 3 }, () => new(), delegate { }, null);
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
                        if (new Range().Seen.Count != 2 || new Wide([1, 2]).Seen.Count != 3 || new Range().Low != 5) return;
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
