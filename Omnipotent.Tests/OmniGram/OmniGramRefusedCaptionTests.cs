using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniGram.Engine;
using Omnipotent.Services.OmniGram.Models;
using Xunit;

namespace Omnipotent.Tests.OmniGram
{
    /// <summary>As OmniTumblr's: a caption KliveLLM refuses outright fails once, before frames are cut, and the retry time and fallback still apply.</summary>
    public class OmniGramRefusedCaptionTests
    {
        private const string Reason = "Model calls for OmniGram are paused: maintenance.";

        [Theory]
        [InlineData(RemoteLLMFailureKind.Paused, true, 1)]
        [InlineData(RemoteLLMFailureKind.RouterUnavailable, true, 1)]
        [InlineData(RemoteLLMFailureKind.Paused, false, 3)] // the switch off: as before
        [InlineData(RemoteLLMFailureKind.Network, true, 3)]
        public async Task OnlyAnOutrightRefusal_StopsAtOnce_WithTheSameMessage(RemoteLLMFailureKind kind, bool stop, int calls)
        {
            var model = new FakeCaptionModel();
            for (int i = 0; i < 3; i++) model.Replies.Enqueue(() => throw new RemoteLLMException(kind, Reason, "KliveLLM", ""));
            var captioner = new OmniGramCaptioner(model) { StopWhenRefused = () => stop, Wait = (_, _) => Task.CompletedTask };

            var error = await Assert.ThrowsAsync<CaptionGenerationException>(() => captioner.GenerateAiAsync(new CaptionRequest(), CancellationToken.None));

            Assert.Equal("AI caption failed: " + Reason, error.Message);
            Assert.Equal(calls, model.Calls.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefusedPost_KeepsItsRetryTime_ThenTakesTheFallbackNearItsTime(bool stop)
        {
            using var h = new Harness();
            h.Captioner.StopWhenRefused = () => stop;
            h.Captioner.Wait = (_, _) => Task.CompletedTask;
            h.AddReel("r1");
            string acct = h.ConnectAccount(configure: a =>
            {
                a.Autopilot = true;
                a.Strategy.TimeZone = "UTC";
                a.Strategy.PlanAheadDays = 7;
                a.Strategy.Slots = new() { new(DayOfWeek.Friday, 18 * 60) };
                a.Strategy.Ai.Fallback = CaptionFallback.Fixed;
                a.Strategy.FixedCaption = "fallback caption";
            });
            await h.Planner.PlanAccountAsync(acct, CancellationToken.None);
            h.Model.Refusal = Reason;

            await h.Planner.PrepareDueAsync(4, CancellationToken.None);
            var first = h.Posts(acct).Single();
            Assert.True(first.CaptionPending);
            Assert.Equal(1, first.CaptionInfo.Failures);
            Assert.Equal("AI caption failed: " + Reason, first.CaptionInfo.Error);
            Assert.Equal(h.Clock.Now.AddMinutes(3), first.CaptionInfo.RetryAfterUtc);
            Assert.Equal(stop ? 0 : 3, h.Model.Calls.Count);
            Assert.Equal(stop ? 0 : 1, h.Media.FrameRequests);

            h.Clock.Now = first.ScheduledUtc.AddMinutes(-10);
            await h.Planner.PrepareDueAsync(4, CancellationToken.None);
            var post = h.Posts(acct).Single();
            Assert.False(post.CaptionPending);
            Assert.Equal("fallback caption", post.Caption);
            Assert.Equal(PostStatus.Ready, post.Status);
        }
    }
}
