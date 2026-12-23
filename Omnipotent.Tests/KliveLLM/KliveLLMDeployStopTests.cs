using Omnipotent.Klives_Management.General_Analytics;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using Llm = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>A deploy ends the process with taskkill /F: what the ledger holds must be on disk before it is told to.</summary>
    public sealed class KliveLLMDeployStopTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "klivellm-deploy-" + Guid.NewGuid().ToString("N"));

        public KliveLLMDeployStopTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dir);
            try { Directory.Delete(dir, true); } catch { }
        }

        /// <summary>A service that still makes a model call while it stops.</summary>
        private sealed class CallsWhileStopping : OmniService
        {
            private readonly Action call;
            public readonly ManualResetEventSlim Ready = new();

            public CallsWhileStopping(Action call)
            {
                name = "calls while stopping";
                this.call = call;
            }

            protected override void ServiceMain()
            {
                ServiceQuitRequest += () => { Thread.Sleep(200); call(); };
                Ready.Set();
            }
        }

        private LlmTelemetry NewLedger()
        {
            var ledger = new LlmTelemetry(new LlmTelemetryDb(Path.Combine(dir, "klivellm.db")));
            ledger.Start();
            return ledger;
        }

        private List<LlmCallRecord> Rows()
            => new LlmTelemetryDb(Path.Combine(dir, "klivellm.db")).QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue }, out _).ToList();

        private static LlmCallRecord Spent(double usd) => new()
        {
            Service = "Stratum", Lane = "engineer", Router = "paid", ModelServed = "m", Billing = "per_token", CostUsd = usd, PromptTokens = 100, CompletionTokens = 10,
            StartedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), EndedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Attempts = 1,
        };

        [Fact]
        public async Task ADeployStop_WritesEveryCall_AlsoTheLastAndTheRunning_AndNoneTwice()
        {
            var llm = new Llm { Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument()), Ledger = NewLedger() };
            var running = llm.BeginCall(LlmConsumerCatalog.Callers.StratumEngineer, "chat", null, null, false);
            var other = new CallsWhileStopping(() => llm.Book(Spent(2)));
            other.ServiceStart();
            Assert.True(other.Ready.Wait(TimeSpan.FromSeconds(10)));

            Assert.Empty(await DeployHandshake.StopForDeployAsync(new OmniService[] { llm, other }));

            // On disk now: the process may be killed at any moment.
            var rows = Rows();
            Assert.Equal(2, rows.Count);
            Assert.Single(rows, r => r.CostUsd == 2);
            Assert.Single(rows, r => r.Outcome == LlmOutcome.Cancelled);

            // The running call ends after all, and the ProcessExit handler closes the ledger again.
            running.Fail(new InvalidOperationException("late"), cancelled: false);
            await llm.Ledger!.DisposeAsync();
            Assert.Equal(2, Rows().Count);

            await using var next = NewLedger();
            Assert.Equal(2, next.Usage("Stratum").MonthCostUsd, 6);
            await next.FlushAsync();
            Assert.Equal(2, Rows().Count);
        }

        [Fact]
        public async Task WithoutALedger_ADeployStopStillEnds()
            => Assert.Empty(await DeployHandshake.StopForDeployAsync(new OmniService[] { new Llm() }));
    }
}
