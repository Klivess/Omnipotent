using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// A buffered AIRouter call that is refused with a 429 pauses everyone. It used to hand its slot on first and set the
    /// pause after, so whoever stood next in the queue left as well, to be refused too.
    /// </summary>
    public class PauseBeforeReleaseTests
    {
        private static HFWrapper.HFLLMInferenceRequest Payload(string text) => new()
        {
            model = "Qwen3.8", stream = false, max_tokens = 50, messages = new[] { new HFWrapper.HFMessage { role = "user", content = text } },
        };

        private static async Task Until(Func<bool> met)
        {
            for (int i = 0; i < 2_000 && !met(); i++) await Task.Delay(5);
            Assert.True(met());
        }

        [Theory]
        [InlineData(true, 1)]
        [InlineData(false, 2)] // the order before: one of the two waiting goes out into the pause
        public async Task WithTwoWaiting_OneRefusal_LetsNobodyElseOut(bool on, int sentBeforeThePauseEnds)
        {
            long ticks = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc).Ticks;
            DateTime Now() => new(Interlocked.Read(ref ticks), DateTimeKind.Utc);
            var refuse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new FakeProvider(async (_, n, _) =>
            {
                if (n > 1) return LlmSendingKit.Ok();
                await refuse.Task;
                return LlmSendingKit.RateLimited(retryAfterSeconds: 60);
            });
            var service = LlmSendingKit.Service(provider, switches: _ => on);
            // One slot, a clock that only the test moves, and waits that look at it again every few milliseconds.
            service.FairUse = new AIRouterFairUseLimiter(1, 1_000, 10_000_000, Now, (_, ct) => Task.Delay(5, ct), new PrefixSurvivalMeter());
            var router = new LlmService.RemoteLLMProviderConfiguration(LlmService.LLMProvider.AIRouter, "AIRouter", "https://airouter.test/v1/chat/completions", "key", "Qwen3.8");

            var first = service.SendPayloadWithRetryAsync(router, Payload("one"));
            await Until(() => provider.Count == 1);
            var waiting = new[] { service.SendPayloadWithRetryAsync(router, Payload("two")), service.SendPayloadWithRetryAsync(router, Payload("three")) };
            refuse.SetResult();

            await Until(() => service.FairUse.Describe().TotalPenalties == 1 && provider.Count >= sentBeforeThePauseEnds);
            await Task.Delay(150);
            Assert.Equal(sentBeforeThePauseEnds, provider.Count);
            Assert.InRange(service.FairUse.Describe().PenaltyRemaining, TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(60));

            Interlocked.Add(ref ticks, TimeSpan.FromSeconds(61).Ticks);
            await Task.WhenAll(waiting.Append(first)).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(4, provider.Count); // the refused call goes out once more, the other two once each
            Assert.Equal(1, service.FairUse.Describe().TotalPenalties);
        }
    }
}
