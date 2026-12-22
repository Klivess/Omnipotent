using System.Diagnostics;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Tests.KliveAgent
{
    /// <summary>
    /// The first script of a run. On the server it compiled in 4.5 s at the median (22 s at p90, and nine
    /// times over 40 s) against 132 ms for the scripts after it, because every run began a new compilation
    /// against the whole reference set with nothing kept alive from the last one. These tests hold the
    /// shape of the fix: a new session continues a root that outlives a full collection, so its first
    /// compile costs what any other compile costs.
    /// </summary>
    public class KliveAgentScriptColdStartTests
    {
        private const string Typical =
            "var items = new List<int> { 1, 2, 3 };\n"
            + "var text = string.Join(\",\", items.Select(x => x * 2));\n"
            + "var flags = BindingFlags.Public | BindingFlags.Instance;\n"
            + "Log(text + flags + Path.GetFileName(\"a/b.txt\"));";

        /// <summary>As much work for the compiler as <see cref="Typical"/>, for a session that already ran it.</summary>
        private const string LaterScript =
            "var others = new List<int> { 4, 5, 6 };\n"
            + "var joined = string.Join(\",\", others.Select(x => x * 3));\n"
            + "var wanted = BindingFlags.NonPublic | BindingFlags.Static;\n"
            + "Log(joined + wanted + Path.GetFileName(\"c/d.txt\"));";

        private static KliveAgentScriptEngine.ScriptExecutionSession NewSession() =>
            new KliveAgentScriptEngine(null!).CreateSession(new ScriptGlobals(null!));

        private static void CollectEverything()
        {
            for (int i = 0; i < 2; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
        }

        [Fact]
        public async Task FirstScriptOfANewSession_AfterAFullCollection_CompilesLikeAnyOther()
        {
            // Pay the one-time cost (reading the references, JIT of the compiler) outside the measurement.
            var warm = NewSession();
            Assert.True((await warm.ExecuteAsync(Typical, TimeSpan.FromMinutes(2))).Success);
            var continued = await warm.ExecuteAsync("Log(items.Count.ToString()); // continuation");
            Assert.True(continued.Success, continued.ErrorMessage);
            Assert.False(continued.ColdStart);

            var firstCompiles = new List<long>();
            var laterCompiles = new List<long>(); // the next script of each session: what a compile costs on this machine right now
            for (int i = 0; i < 4; i++)
            {
                warm = null!;
                CollectEverything();
                var session = NewSession();
                var first = await session.ExecuteAsync(Typical + " // run " + i, TimeSpan.FromMinutes(2));
                Assert.True(first.Success, first.ErrorMessage);
                Assert.True(first.ColdStart);
                firstCompiles.Add(first.CompileMs!.Value);
                var later = await session.ExecuteAsync(LaterScript + " // run " + i, TimeSpan.FromMinutes(2));
                Assert.True(later.Success, later.ErrorMessage);
                Assert.False(later.ColdStart);
                laterCompiles.Add(later.CompileMs!.Value);
            }

            long median = firstCompiles.OrderBy(x => x).ElementAt(firstCompiles.Count / 2);
            long laterMedian = laterCompiles.OrderBy(x => x).ElementAt(laterCompiles.Count / 2);
            // On the server the old medians were 4,505 ms for the first script and 132 ms for the ones after it, 34
            // times as long. A busy machine or a debugger slows both alike, so a slow first script only counts
            // against the engine when it is also slow beside the script that follows it.
            Assert.True(median < 1500 || median < laterMedian * 10,
                $"first-script compiles after a full GC: {string.Join(", ", firstCompiles)} ms; the scripts after them: {string.Join(", ", laterCompiles)} ms");
        }

        [Fact]
        public async Task AScriptArrivingWhileTheEngineStarts_WaitsOutsideItsCompileBudget()
        {
            // 13 Nov 2026: the first scripts after a restart built the shared host inside their 120 s compile
            // budget, under start-up load, and timed out. Here the host "takes" 4 s against a 3 s budget.
            Assert.True((await NewSession().ExecuteAsync("var ready = 1;", TimeSpan.FromMinutes(2))).Success); // the real host, built
            var engine = new KliveAgentScriptEngine(null!)
            {
                HostReadyOverride = () => false,
                WaitForHostOverride = ct => Task.Delay(4000, ct),
            };
            var session = engine.CreateSession(new ScriptGlobals(null!), new ScriptSessionOptions { CompileBudget = TimeSpan.FromSeconds(3) });

            var result = await session.ExecuteAsync(Typical, TimeSpan.FromMinutes(1));

            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(result.HostWaitMs >= 3900, $"host wait {result.HostWaitMs} ms");
            Assert.True(result.CompileMs < result.HostWaitMs, $"compile {result.CompileMs} ms must not include the {result.HostWaitMs} ms wait");
        }

        [Fact]
        public async Task OnceTheEngineIsUp_NoHostWaitIsRecorded()
        {
            var session = NewSession();
            var first = await session.ExecuteAsync(Typical, TimeSpan.FromMinutes(2));
            Assert.True(first.Success, first.ErrorMessage);
            var second = await NewSession().ExecuteAsync(Typical + " // again", TimeSpan.FromMinutes(2));
            Assert.Null(second.HostWaitMs);
        }

        [Fact]
        public void TheWarmupIsNotHeldToAScriptsCompileBudget()
        {
            // Its compile timed out at 120 s on 13 Nov and it logged "failed" for a server that was only busy.
            Assert.True(KliveAgentScriptEngine.WarmupOptions.CompileBudget >= TimeSpan.FromMinutes(10));
            Assert.True(KliveAgentScriptEngine.WarmupOptions.CompileBudget > ScriptSessionOptions.Default.CompileBudget);
        }

        [Fact]
        public async Task CompileHasItsOwnBudget_SoASlowCompileIsNotARunTimeout()
        {
            // A run budget far smaller than any compile: the old engine counted the compile against it and
            // reported "compiling took longer than 30s" for what was a busy server.
            var result = await NewSession().ExecuteAsync(Typical, TimeSpan.FromMilliseconds(400));
            Assert.True(result.Success, result.ErrorMessage);
        }

        [Fact]
        public async Task ConversationSession_IsKeptBetweenRuns_AndForgottenAfterItsIdleLimit()
        {
            var engine = new KliveAgentScriptEngine(null!);
            var options = ScriptSessionOptions.Default;

            var (first, firstGlobals, reused) = engine.AcquireConversationSession("conv-a", () => new ScriptGlobals(null!), options, TimeSpan.FromMinutes(20));
            Assert.False(reused);
            Assert.True((await first.ExecuteAsync("var remembered = 41;", TimeSpan.FromMinutes(2))).Success);

            // The next run in the same conversation continues it, on the same globals.
            var (second, secondGlobals, reusedAgain) = engine.AcquireConversationSession("conv-a", () => new ScriptGlobals(null!), options, TimeSpan.FromMinutes(20));
            Assert.True(reusedAgain);
            Assert.Same(first, second);
            Assert.Same(firstGlobals, secondGlobals);
            var next = await second.ExecuteAsync("Log((remembered + 1).ToString());");
            Assert.True(next.Success, next.ErrorMessage);
            Assert.Contains("42", next.Output);
            Assert.False(next.ColdStart);
            Assert.Contains("remembered (int)", second.DescribeVariables());

            // Another conversation never sees it.
            var (other, _, otherReused) = engine.AcquireConversationSession("conv-b", () => new ScriptGlobals(null!), options, TimeSpan.FromMinutes(20));
            Assert.False(otherReused);
            Assert.False((await other.ExecuteAsync("Log(remembered.ToString());")).Success);

            // Keeping switched off (0) gives every run a new session, as before.
            var (fresh, _, freshReused) = engine.AcquireConversationSession("conv-a", () => new ScriptGlobals(null!), options, TimeSpan.Zero);
            Assert.False(freshReused);
            Assert.NotSame(first, fresh);
            Assert.Equal(0, engine.KeptSessionCount);
        }

        [Fact]
        public void KeptSessions_AreBounded()
        {
            var engine = new KliveAgentScriptEngine(null!);
            for (int i = 0; i < KliveAgentScriptEngine.MaxKeptSessions + 5; i++)
                engine.AcquireConversationSession("conv-" + i, () => new ScriptGlobals(null!), ScriptSessionOptions.Default, TimeSpan.FromMinutes(20));
            Assert.True(engine.KeptSessionCount <= KliveAgentScriptEngine.MaxKeptSessions);
        }

        [Fact]
        public async Task WarmupScript_Compiles()
        {
            var result = await NewSession().ExecuteAsync(KliveAgentScriptEngine.WarmupScript, TimeSpan.FromMinutes(2));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Null(result.Repairs);
        }
    }
}
