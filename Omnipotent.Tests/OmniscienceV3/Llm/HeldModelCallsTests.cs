using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.Llm
{
    /// <summary>
    /// Model calls KliveLLM refuses by its own policy (Klives paused the lane from the KliveLLM page) make background work
    /// wait, not fail. From 29 Nov to 1 Dec 2026 a pause failed every call as an ordinary error, each job was retried five
    /// times and died: 25,937 dead background jobs (25,457 of them deductions), and none would have resumed when the pause
    /// was lifted.
    /// </summary>
    public class HeldModelCallsTests : IAsyncLifetime
    {
        private const string Paused = "Model calls for OmniscienceV3 › Background are paused: Paused from the KliveLLM page.";
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_held_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)));
        private OmniscienceStores stores = null!;

        public async Task InitializeAsync() => stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock);

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* unique temp dir */ }
        }

        /// <summary>KliveLLM as it answers while a lane is paused: refused before sending (no tokens), as an ordinary error.</summary>
        private sealed class PausableClient : ILlmClient
        {
            public string? Refusal { get; set; } = Paused;
            public int Calls;

            public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct)
            {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(Refusal != null
                    ? new LlmResult(false, null, null, LlmErrorKind.Other, Refusal, null, "", "", 0, 0, 0, 0, 1)
                    : new LlmResult(true, "fine", null, LlmErrorKind.None, null, "stop", "Qwen3.8", "AIRouter", 100, 0, 5, 400, 10));
            }

            public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) =>
                Task.FromResult(new ModelContextInfo("AIRouter", "Qwen3.8", 260_000, 16_384, "operator-stated", null, 0, null));

            public void EndSession(string sessionKey) { }

            public Task<string?> RefusalAsync(AIRouterWorkClass workClass, CancellationToken ct) => Task.FromResult(Refusal);
        }

        private static LlmCall Call(AIRouterWorkClass workClass) => new()
        {
            ModuleId = "knowledge.deduction", Purpose = "deduction.extract",
            Request = new LlmRequest { Purpose = "deduction.extract", SessionKey = "omniscience-bg-held", Turns = new[] { new LlmTurn("user", "read this") }, WorkClass = workClass },
        };

        [Fact]
        public async Task APausedLane_PutsBackgroundJobsBackToWait_AndTheLaneHoldsUntilItIsLifted()
        {
            var client = new PausableClient();
            var llm = new OmniLlm(client, stores.Intel, clock, new TokenEstimator());
            var gate = new LlmBackgroundGate(llm, pause: TimeSpan.FromMilliseconds(5));

            // The call is refused: the job is to be put back for a while, not failed (the attempt is not counted).
            var refused = await Assert.ThrowsAsync<JobFailureException>(() => llm.CallAsync(Call(AIRouterWorkClass.Background), CancellationToken.None));
            Assert.Equal(OmniLlm.HeldRetry, refused.DeferFor);
            Assert.Contains("paused", refused.Message);
            Assert.Equal(Paused, llm.HeldReason);
            Assert.Equal(clock.NowMs, llm.HeldSinceMs);

            // The background lane takes nothing while it is held, and nothing else is sent.
            Assert.True(gate.ShouldPause());
            var waiting = gate.WaitAsync(Lane.LlmBackground, CancellationToken.None);
            await Task.Delay(50);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(1, client.Calls);
            // Other lanes are not held by it.
            Assert.True(gate.WaitAsync(Lane.Cpu, CancellationToken.None).IsCompleted);

            // Lifted: the next look (once a minute) opens the lane, and the call goes through.
            client.Refusal = null;
            clock.Advance(LlmBackgroundGate.HoldCheckEvery + TimeSpan.FromSeconds(1));
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(llm.HeldReason);
            Assert.Equal(0, llm.HeldSinceMs);
            Assert.True((await llm.CallAsync(Call(AIRouterWorkClass.Background), CancellationToken.None)).Success);
        }

        [Fact]
        public async Task SomeoneWaitingForAnAnswer_IsToldAtOnce_NotPutBack()
        {
            var llm = new OmniLlm(new PausableClient(), stores.Intel, clock, new TokenEstimator());
            var refused = await Assert.ThrowsAsync<JobFailureException>(() => llm.CallAsync(Call(AIRouterWorkClass.Interactive), CancellationToken.None));
            Assert.Null(refused.DeferFor);
            Assert.Equal(ErrorClass.Transient, refused.Class);
            Assert.Contains("paused", refused.Message);
        }

        [Fact]
        public async Task AnOrdinaryProviderError_IsStillRetriedAsBefore()
        {
            var failing = new OmniLlm(new FailingThenAllowed(), stores.Intel, clock, new TokenEstimator());
            var error = await Assert.ThrowsAsync<JobFailureException>(() => failing.CallAsync(Call(AIRouterWorkClass.Background), CancellationToken.None));
            Assert.Null(error.DeferFor);
            Assert.Null(failing.HeldReason);
        }

        /// <summary>A provider that fails (a 502 before any token) while KliveLLM's policy allows the call.</summary>
        private sealed class FailingThenAllowed : ILlmClient
        {
            public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) =>
                Task.FromResult(new LlmResult(false, null, null, LlmErrorKind.Other, "AIRouter answered 502 Bad Gateway", null, "Qwen3.8", "AIRouter", 0, 0, 0, 0, 1));

            public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) =>
                Task.FromResult(new ModelContextInfo("AIRouter", "Qwen3.8", 260_000, 16_384, "operator-stated", null, 0, null));

            public void EndSession(string sessionKey) { }

            public Task<string?> RefusalAsync(AIRouterWorkClass workClass, CancellationToken ct) => Task.FromResult<string?>(null);
        }
    }
}
