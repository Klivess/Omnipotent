using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniTumblr.Engine;
using Omnipotent.Services.OmniTumblr.Models;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.OmniTumblr
{
    /// <summary>
    /// A thinking model's reasoning counts toward the output ceiling. In December 2026 two thirds of OmniTumblr's
    /// calls were cut off by it and then asked again unchanged, three times over, for nothing.
    /// </summary>
    public class OmniTumblrCutOffReplyTests
    {
        private static CaptionRequest Request() => new() { Settings = new AiCaptionSettings { MaxLength = 100 }, BlogName = "memeblog" };

        [Theory]
        [InlineData("")]                                                     // thinking used all of it
        [InlineData("<think>maybe {\"caption\": \"a draft\"} or")]           // thinking leaked, and never closed
        [InlineData("Let me look at the")]                                   // a fragment, not a caption
        public async Task ACutOffReply_IsAskedAgainWithMoreRoomAndNoThinking(string fragment)
        {
            var model = new FakeCaptionModel { CutsOff = call => call == 1 };
            model.Replies.Enqueue(() => fragment);

            var result = await new OmniTumblrCaptioner(model).GenerateAiAsync(Request(), CancellationToken.None);

            Assert.Equal("when the build finally passes", result.Caption);
            Assert.Equal(new[] { ReplyBudget.Caption, ReplyBudget.Caption.AfterCutOff() }, model.Budgets);
            Assert.Equal("low", model.Budgets[0].Thinking);
            Assert.Equal("off", model.Budgets[1].Thinking);
            Assert.True(model.Budgets[1].MaxTokens > model.Budgets[0].MaxTokens);
        }

        [Fact]
        public async Task ASecondCutOff_EndsIt_AndTheErrorSaysWhy()
        {
            var model = new FakeCaptionModel { Default = "", CutsOff = _ => true };

            var error = await Assert.ThrowsAsync<CaptionGenerationException>(() => new OmniTumblrCaptioner(model).GenerateAiAsync(Request(), CancellationToken.None));

            Assert.Contains("cut off", error.Message);
            Assert.Equal(2, model.Budgets.Count);
            Assert.Equal(2, model.Budgets.Distinct().Count());
        }

        [Fact]
        public async Task ACaptionCutOffBeforeItsTags_IsAskedAgainWithMoreRoom_AndKeptIfThatFails()
        {
            var model = new FakeCaptionModel { Default = "{\"caption\": \"he really said no\", \"ta", CutsOff = _ => true };

            var result = await new OmniTumblrCaptioner(model).GenerateAiAsync(Request(), CancellationToken.None);

            Assert.Equal("he really said no", result.Caption);
            Assert.Equal(new[] { ReplyBudget.Caption, ReplyBudget.Caption.AfterCutOff() }, model.Budgets);
        }

        [Fact]
        public async Task AModelThatWillNotStopThinking_IsAskedToThinkALittleInstead()
        {
            var model = new FakeCaptionModel { CutsOff = call => call == 1 };
            model.Replies.Enqueue(() => "");
            model.Replies.Enqueue(() => throw new InvalidOperationException("Reasoning is mandatory for this endpoint."));

            var result = await new OmniTumblrCaptioner(model).GenerateAiAsync(Request(), CancellationToken.None);

            Assert.Equal("when the build finally passes", result.Caption);
            Assert.Equal(ReplyBudget.Caption.AfterCutOff() with { Thinking = "low" }, model.Budgets[2]);
        }

        [Theory]
        [InlineData(1, 2, true)]    // the first answer is cut off, the second is whole
        [InlineData(2, 2, false)]   // both are: no verdict, and no third call
        public async Task ACutOffScreening_IsAskedOnceMore_Differently(int cutOffs, int calls, bool answered)
        {
            using var h = new Harness();
            var post = h.AddCandidate("memes", "p1", "someone", notes: 100, ageHours: 8);
            h.Model.CutsOff = call => call <= cutOffs;
            for (int i = 0; i < cutOffs; i++) h.Model.Replies.Enqueue(() => "<think>could be {\"verdict\": \"reblog\", \"reason\": \"x\"} but");
            h.Model.Default = "{\"verdict\": \"skip\", \"reason\": \"Spam.\"}";
            var view = new OmniTumblrCurator.BlogView { Name = "memeblog" };

            var verdict = await h.Curator.ScreenAsync(view, post, "memes", CancellationToken.None);

            Assert.Equal(answered, verdict != null);
            if (verdict != null) Assert.False(verdict.Ok);
            Assert.Equal(calls, h.Model.Budgets.Count);
            Assert.Equal(new[] { ReplyBudget.Screening, ReplyBudget.Screening.AfterCutOff() }, h.Model.Budgets);
        }

        /// <summary>The level was always asked for, and dropped on the way to AIRouter.</summary>
        [Theory]
        [InlineData("low", "low", "length", true)]
        [InlineData("off", "none", "stop", false)]
        public async Task TheThinkingLevel_ReachesAIRouter_AndACutOffIsReportedBack(string thinking, string sent, string finish, bool cutOff)
        {
            string body = "";
            var service = new LlmService(new HttpClient(new Handler(request =>
            {
                body = request;
                return "{\"id\":\"g\",\"model\":\"Qwen3.8\",\"choices\":[{\"index\":0,\"finish_reason\":\"" + finish + "\",\"message\":{\"role\":\"assistant\",\"content\":\"\"}}],"
                    + "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}";
            })))
            {
                Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument()),
                ActiveProviderOverride = LlmService.LLMProvider.AIRouter,
                RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                    LlmService.LLMProvider.AIRouter, router.Name, "https://airouter.test/v1/chat/completions", "key", "Qwen3.8"),
            };

            var reply = await new KliveLlmCaptionModel(() => service).CompleteAsync("system", "user", Array.Empty<byte[]>(), null, new ReplyBudget(1234, thinking), CancellationToken.None);

            var json = JObject.Parse(body);
            Assert.Equal(sent, (string?)json["reasoning_effort"]);
            Assert.Equal(1234, (int?)json["max_tokens"]);
            Assert.Equal(cutOff, reply.CutOff);
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<string, string> answer;
            public Handler(Func<string, string> answer) => this.answer = answer;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                new(HttpStatusCode.OK) { Content = new StringContent(answer(await request.Content!.ReadAsStringAsync(cancellationToken)), Encoding.UTF8, "application/json") };
        }
    }
}
