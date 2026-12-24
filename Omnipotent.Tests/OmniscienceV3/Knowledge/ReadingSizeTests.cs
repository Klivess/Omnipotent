using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Temporal;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.OmniscienceV3.Knowledge
{
    /// <summary>
    /// Readings fill the model's window, so a text denser than estimated is refused as too long. On AIRouter (17 to 23 Dec 2026)
    /// one reading in ten was, several of them within an hour of each other: nothing was learned from a refusal.
    /// </summary>
    [Collection(nameof(EngineKnobsCollection))]
    public class ReadingSizeTests
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
        private const long Minute = 60_000L;
        /// <summary>The estimate begins at 1.15 of its raw figure; the provider counts 1.4 times that.</summary>
        private const double Dense = 1.15 * 1.4;

        private static async Task SeedAsync(KnowledgeHarness h, int messages)
        {
            var corpus = new CorpusBuilder(h.Stores);
            await corpus.PersonAsync("me", "Klives", self: true);
            await corpus.PersonAsync("dee", "Dee Marsh", tier: "tracked");
            await corpus.ConversationAsync("discord:c-dee", "dm", "me", "dee");
            string filler = string.Join(" and ", Enumerable.Repeat("the weather has been all over the place again this week and nobody on the street can agree what to wear in the morning", 4));
            for (int i = 0; i < messages; i++)
                await corpus.MessageAsync(i % 3 == 0 ? "me" : "dee", "discord:c-dee", Now - 400L * 86_400_000 + i * 20 * Minute, $"{filler} ({i})");
        }

        private static int Count(LlmRequest request, double density) => (int)(TokenEstimator.Raw(OmniLlm.PromptText(request)) * density);

        /// <summary>A provider that counts <paramref name="density"/> tokens where the estimate has a raw one, and refuses what does
        /// not fit its window with the answer it is asked for. Returns the requests it refused.</summary>
        private static List<LlmRequest> Provider(KnowledgeHarness h, double density, bool learns = true)
        {
            var refused = new List<LlmRequest>();
            h.Llm.On("deduction.extract", _ => """{"claims":[]}""");
            h.Llm.On("briefs.digest", _ => """{}""");
            h.Llm.Switches = name => learns || name != LlmService.LearnFromRefusalsSwitch;
            // Everyone else's prompts are light, and there are many of them.
            h.Llm.CountTokens = r => Count(r, r.Purpose == "deduction.extract" ? density : 0.7);
            h.Llm.Intercept = r =>
            {
                int prompt = h.Llm.CountTokens(r);
                if (prompt + r.MaxOutputTokens <= h.Llm.ContextWindow) return null;
                refused.Add(r);
                // KliveLLM passes the count on when the switch is on.
                return new LlmResult(false, null, null, LlmErrorKind.ContextOverflow, "Input length exceeds model's maximum context length.", null, "fake-model", "fake", 0, 0, 0, 0, 1)
                    { StatedPromptTokens = learns ? prompt : null };
            };
            return refused;
        }

        private static async Task<JobContext> JobAsync(KnowledgeHarness h, Action<string>? progress = null)
        {
            await h.Runtime.Host.Jobs.EnqueueAsync(new JobRequest { ModuleId = "knowledge.deduction", Kind = "extract-under-test", Lane = Lane.Coordinator, Priority = 999 });
            var job = await h.Runtime.Host.Jobs.LeaseNextAsync(Lane.Coordinator, "test", TimeSpan.FromMinutes(10));
            return new JobContext(job!, h.Clock, CancellationToken.None, p => { progress?.Invoke(p); return Task.FromResult(true); });
        }

        private static ExtractionPipeline Pipeline(KnowledgeHarness h) => new(h.Kit, new ClaimStore(h.Stores, h.Clock), new ExtractionOptions());

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FiveJobsOverDenseText_AreRefusedOnceBetweenThem_WithTheAnswersRoomUnchanged(bool learns)
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            (h.Llm.ContextWindow, h.Llm.MaxOutput) = (100_000, 8_000);
            await SeedAsync(h, 3_200);
            var refused = Provider(h, Dense, learns);
            string light = string.Concat(Enumerable.Repeat("a line of a digest that has nothing dense about it. ", 40));

            for (int job = 0; job < 5; job++)
            {
                var stats = await Pipeline(h).RunAsync("dee", await JobAsync(h));
                Assert.True(stats.Messages > 0, $"job {job} read nothing");
                Assert.True(stats.Pending, $"job {job} read all there was");
                for (int i = 0; i < 20; i++)
                    await h.Runtime.Llm.CallAsync(new LlmCall
                    {
                        ModuleId = "briefs", Purpose = "briefs.digest",
                        Request = new LlmRequest { Purpose = "briefs.digest", SessionKey = "omniscience-bg-digest", Turns = new[] { new LlmTurn("user", light) }, MaxOutputTokens = 500 },
                    }, CancellationToken.None);
            }

            if (learns) Assert.Single(refused);
            else Assert.True(refused.Count >= 5, $"{refused.Count} refusals");
            var readings = h.Llm.Requests.Where(r => r.Purpose == "deduction.extract").ToList();
            Assert.All(readings, r => Assert.Equal(8_000 + 1_500, r.MaxOutputTokens));
            // Still as much as fits, not a fraction of it.
            if (learns) Assert.True(Count(readings[^1], Dense) > 60_000, $"{Count(readings[^1], Dense)} tokens");
        }

        [Fact]
        public async Task ARouteChangedWhileAJobPlans_IsReadForTheWindowItHasNow()
        {
            foreach (bool learns in new[] { true, false })
            {
                await using var h = await KnowledgeHarness.StartAsync(Now);
                (h.Llm.ContextWindow, h.Llm.MaxOutput) = (200_000, 8_000);
                await SeedAsync(h, 900);
                var refused = Provider(h, 1.0, learns);

                var stats = await Pipeline(h).RunAsync("dee", await JobAsync(h, progress =>
                {
                    if (progress.Contains("preparing")) h.Llm.ContextWindow = 60_000;
                }));

                Assert.True(stats.Pending);
                if (learns) { Assert.Empty(refused); Assert.True(stats.Messages > 0); }
                else Assert.NotEmpty(refused);
            }
        }

        [Fact]
        public async Task WhereNothingIsRefused_TheModelIsSentWhatItWasSentBefore()
        {
            async Task<List<(string? System, string Text, int? Room, string? Effort)>> SentAsync(bool learns)
            {
                await using var h = await KnowledgeHarness.StartAsync(Now);
                (h.Llm.ContextWindow, h.Llm.MaxOutput) = (60_000, 8_000);
                await SeedAsync(h, 700);
                var refused = Provider(h, 1.0, learns);
                for (int job = 0; job < 2; job++) await Pipeline(h).RunAsync("dee", await JobAsync(h));
                Assert.Empty(refused);
                return h.Llm.Requests.Select(r => (r.SystemPrompt, r.Turns[^1].Content, r.MaxOutputTokens, r.ReasoningEffort)).ToList();
            }

            var before = await SentAsync(learns: false);
            Assert.NotEmpty(before);
            Assert.Equal(before, await SentAsync(learns: true));
        }

        [Fact]
        public void ARefusalsCount_IsTakenAtOnce_AndALowerOneOnlySlowly()
        {
            string text = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 100));
            var estimator = new TokenEstimator();
            int counted = (int)(TokenEstimator.Raw(text) * Dense);
            estimator.CalibrateRefused(text, counted);
            Assert.InRange(estimator.Estimate(text), counted, counted + 10);
            estimator.CalibrateRefused(text, counted / 2);
            Assert.InRange(estimator.Factor, Dense * 0.9, Dense);
            double factor = estimator.Factor;
            estimator.CalibrateRefused("short", 9_000);
            estimator.CalibrateRefused(text, 0);
            Assert.Equal(factor, estimator.Factor);
        }
    }
}
