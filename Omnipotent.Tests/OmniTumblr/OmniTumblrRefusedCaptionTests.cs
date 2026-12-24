using Newtonsoft.Json;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniTumblr;
using Omnipotent.Services.OmniTumblr.Engine;
using Omnipotent.Services.OmniTumblr.Models;
using System.Collections.Specialized;
using System.Reflection;
using Xunit;
using KliveApi = Omnipotent.Services.KliveAPI.KliveAPI;
using OmniTumblrService = Omnipotent.Services.OmniTumblr.OmniTumblr;

namespace Omnipotent.Tests.OmniTumblr
{
    /// <summary>
    /// A caption KliveLLM refuses outright (paused, over budget, no router) was asked for three times over six seconds,
    /// after video frames were cut, for every queued post. It is now asked about first and fails once, and everything
    /// that follows a failure (the retry time, the fallback before the post is due) is as it was.
    /// </summary>
    [Collection(FolderRootsCollection.Name)]
    public class OmniTumblrRefusedCaptionTests
    {
        private static readonly DateTime Start = new(2026, 10, 7, 12, 0, 0, DateTimeKind.Utc);
        private const string Reason = "OmniTumblr is routed to 'gone', which does not exist.";

        private static CaptionRequest Request() => new() { BlogName = "memeblog" };

        private static RemoteLLMException Failure(RemoteLLMFailureKind kind) => new(kind, Reason, "KliveLLM", "");

        private static (OmniTumblrCaptioner Captioner, List<double> Waits) Captioner(FakeCaptionModel model)
        {
            var waits = new List<double>();
            return (new OmniTumblrCaptioner(model) { Wait = (wait, _) => { waits.Add(wait.TotalSeconds); return Task.CompletedTask; } }, waits);
        }

        [Theory]
        [InlineData(RemoteLLMFailureKind.Paused, 1)]
        [InlineData(RemoteLLMFailureKind.BudgetExceeded, 1)]
        [InlineData(RemoteLLMFailureKind.SpendingNotAllowed, 1)]
        [InlineData(RemoteLLMFailureKind.RouterUnavailable, 1)]
        [InlineData(RemoteLLMFailureKind.Network, 3)]
        [InlineData(RemoteLLMFailureKind.RateLimited, 3)]
        [InlineData(RemoteLLMFailureKind.Timeout, 3)]
        [InlineData(RemoteLLMFailureKind.ProviderUnavailable, 3)]
        public async Task OnlyAnOutrightRefusal_StopsAtOnce_WithTheSameMessage(RemoteLLMFailureKind kind, int calls)
        {
            var model = new FakeCaptionModel();
            for (int i = 0; i < 3; i++) model.Replies.Enqueue(() => throw Failure(kind));
            var (captioner, waits) = Captioner(model);

            var error = await Assert.ThrowsAsync<CaptionGenerationException>(() => captioner.GenerateAiAsync(Request(), CancellationToken.None));

            Assert.Equal("AI caption failed: " + Reason, error.Message);
            Assert.Equal(calls, model.Calls.Count);
            Assert.Equal(calls == 1 ? Array.Empty<double>() : new double[] { 2, 4 }, waits);
        }

        [Fact]
        public async Task ARefusalIsReadFromTheExceptionsKind_AlsoWhenWrapped_NeverFromItsText()
        {
            var wrapped = new FakeCaptionModel();
            for (int i = 0; i < 3; i++) wrapped.Replies.Enqueue(() => throw new InvalidOperationException("outer", Failure(RemoteLLMFailureKind.Paused)));
            await Assert.ThrowsAsync<CaptionGenerationException>(() => Captioner(wrapped).Captioner.GenerateAiAsync(Request(), CancellationToken.None));
            Assert.Single(wrapped.Calls);

            var worded = new FakeCaptionModel();
            for (int i = 0; i < 3; i++) worded.Replies.Enqueue(() => throw new InvalidOperationException("Model calls for OmniTumblr are paused."));
            await Assert.ThrowsAsync<CaptionGenerationException>(() => Captioner(worded).Captioner.GenerateAiAsync(Request(), CancellationToken.None));
            Assert.Equal(3, worded.Calls.Count);
        }

        [Fact]
        public async Task ACaptionAlreadyWritten_IsKept_WhenAskingAgainForItsTagsIsRefused()
        {
            var model = new FakeCaptionModel();
            model.Replies.Enqueue(() => "{\"caption\": \"he really said no\"}");
            model.Replies.Enqueue(() => throw Failure(RemoteLLMFailureKind.BudgetExceeded));

            var result = await Captioner(model).Captioner.GenerateAiAsync(Request(), CancellationToken.None);

            Assert.Equal("he really said no", result.Caption);
            Assert.Equal(2, model.Calls.Count);
        }

        private static async Task<(string BlogId, OmniTumblrPost Post)> PlannedPost(Harness h)
        {
            string blogId = h.AddBlog(h.Connect(), b =>
            {
                b.Autopilot = true;
                b.Strategy.Source = ContentSourceKind.MemeScraper;
                b.Strategy.CaptionMode = CaptionMode.AI;
                b.Strategy.FixedCaption = "fallback caption";
                b.Strategy.Ai.Fallback = CaptionFallback.Fixed;
            });
            h.AddReel("a");
            await h.Planner.PlanBlogAsync(blogId, CancellationToken.None);
            return (blogId, Assert.Single(h.Posts(blogId)));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // the switch off: as before
        public async Task ARefusedPost_KeepsItsRetryTime_AndIsWrittenOnceTheRouteIsOpen(bool stop)
        {
            using var h = new Harness(Start);
            h.Captioner.StopWhenRefused = () => stop;
            h.Captioner.Wait = (_, _) => Task.CompletedTask;
            var (blogId, planned) = await PlannedPost(h);
            h.Model.Refusal = Reason;

            await h.Planner.PrepareDueAsync(5, CancellationToken.None);

            var post = h.Post(planned.PostId);
            Assert.True(post.CaptionPending);
            Assert.Equal(PostStatus.Planned, post.Status);
            Assert.Equal(1, post.CaptionInfo.Failures);
            Assert.Equal("AI caption failed: " + Reason, post.CaptionInfo.Error);
            Assert.Equal("Waiting for an AI caption: AI caption failed: " + Reason, post.BlockedReason);
            Assert.Equal(Start.AddMinutes(3), post.CaptionInfo.RetryAfterUtc);
            Assert.Equal(stop ? 0 : 3, h.Model.Calls.Count);
            Assert.Equal(stop ? 0 : 1, h.Media.FrameRequests);

            h.Model.Refusal = null;
            h.Clock.Now = post.CaptionInfo.RetryAfterUtc!.Value;
            await h.Planner.PrepareDueAsync(5, CancellationToken.None);

            post = Assert.Single(h.Posts(blogId));
            Assert.Equal("when the build finally passes", post.Caption);
            Assert.Equal(PostStatus.Ready, post.Status);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefusedPostTenMinutesFromItsTime_TakesTheFallback(bool stop)
        {
            using var h = new Harness(Start);
            h.Captioner.StopWhenRefused = () => stop;
            h.Captioner.Wait = (_, _) => Task.CompletedTask;
            var (_, planned) = await PlannedPost(h);
            h.Model.Refusal = Reason;
            h.Clock.Now = planned.ScheduledUtc.AddMinutes(-10);

            await h.Planner.PrepareDueAsync(5, CancellationToken.None);

            var post = h.Post(planned.PostId);
            Assert.False(post.CaptionPending);
            Assert.Equal("fallback caption", post.Caption);
            Assert.Equal(PostStatus.Ready, post.Status);
        }

        [Fact]
        public async Task ARewriteThatIsRefused_KeepsTheCaptionThePostHas()
        {
            using var h = new Harness(Start);
            var (_, planned) = await PlannedPost(h);
            await h.Planner.PrepareDueAsync(5, CancellationToken.None);
            h.Model.Refusal = Reason;

            var error = await Assert.ThrowsAsync<CaptionGenerationException>(() => h.Planner.PreparePostAsync(planned.PostId, forceRegenerate: true, extraInstruction: null, CancellationToken.None));

            Assert.Contains(Reason, error.Message);
            Assert.Equal("when the build finally passes", h.Post(planned.PostId).Caption);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // the switch off: as before
        public async Task ARefusedPreview_AnswersTheSame_ButCutsNoFramesFirst(bool stop)
        {
            using var h = new Harness(DateTime.UtcNow);
            string blogId = h.AddBlog(h.Connect(), b => b.Strategy.Source = ContentSourceKind.MemeScraper);
            h.AddReel("a");
            h.Captioner.StopWhenRefused = () => stop;
            h.Captioner.Wait = (_, _) => Task.CompletedTask;
            h.Model.Refusal = Reason;
            var service = new OmniTumblrService();
            void Set(string property, object value) =>
                typeof(OmniTumblrService).GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(service, value);
            Set(nameof(OmniTumblrService.Store), h.Store);
            Set(nameof(OmniTumblrService.ContentSources), h.Content);
            Set(nameof(OmniTumblrService.Captioner), h.Captioner);
            Set(nameof(OmniTumblrService.MediaTools), h.Media);
            Set(nameof(OmniTumblrService.Planner), h.Planner);
            var request = new KliveApi.UserRequest
            {
                userMessageContent = JsonConvert.SerializeObject(new { blogId }),
                userParameters = new NameValueCollection(),
                capture = new KliveApi.CapturedResponse(),
            };

            var error = await Assert.ThrowsAnyAsync<Exception>(() => (Task)typeof(OmniTumblrRoutes)
                .GetMethod("CaptionPreview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(new OmniTumblrRoutes(service, null), new object[] { request })!);

            Assert.Equal("AI caption failed: " + Reason, error.Message);
            Assert.Equal(System.Net.HttpStatusCode.BadGateway, error.GetType().GetProperty("Code")?.GetValue(error));
            Assert.Equal(stop ? 0 : 1, h.Media.FrameRequests);
            Assert.Equal(stop ? 0 : 3, h.Model.Calls.Count);
        }

        private static string BlogWithSomethingToReblog(Harness h, DateTime day)
        {
            string blogId = h.AddBlog(h.Connect(), b =>
            {
                b.Autopilot = true;
                b.Strategy.Source = ContentSourceKind.MemeScraper;
                b.Strategy.FixedTags = new List<string> { "memes" };
                b.Strategy.Reblogs.Enabled = true;
            });
            h.Clock.Now = OmniTumblrCurator.SlotsOn(h.Blog(blogId).Strategy.Reblogs, TimeZoneInfo.Utc, blogId, day)[0].AddHours(-1);
            h.Model.Default = "{\"verdict\": \"reblog\", \"reason\": \"A harmless relatable meme.\"}";
            h.AddCandidate("memes", "good", "funnyperson", notes: 500, ageHours: 8);
            return blogId;
        }

        private static List<string> EmptyReblogEvents(Harness h) => h.Store.Read(s => s.Events.Where(e => e.Kind == "reblog.none").Select(e => e.Message).ToList());

        [Fact]
        public async Task WithTheSwitchOff_ARefusedLaneStillSearchesAndScreens()
        {
            var day = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);
            using var h = new Harness(day);
            string blogId = BlogWithSomethingToReblog(h, day);
            h.Curator.StopWhenRefused = () => false;
            h.Model.Refusal = Reason;

            Assert.Equal(0, await h.Curator.CurateBlogAsync(blogId, CancellationToken.None));

            Assert.Contains(h.Api.Calls, c => c.StartsWith("tagged:"));
            Assert.Single(h.Model.Calls);
            Assert.Contains("found nothing to reblog", Assert.Single(EmptyReblogEvents(h)));
        }

        [Fact]
        public async Task NoReblogIsSearchedForOrScreened_WhileRefused_AndTheEventsAndASwapSayWhy()
        {
            var day = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);
            using var h = new Harness(day);
            string blogId = BlogWithSomethingToReblog(h, day);

            h.Model.Refusal = Reason;
            Assert.Equal(0, await h.Curator.CurateBlogAsync(blogId, CancellationToken.None));
            Assert.Equal(0, await h.Curator.CurateBlogAsync(blogId, CancellationToken.None));
            Assert.Empty(h.Model.Calls);
            Assert.DoesNotContain(h.Api.Calls, c => c.StartsWith("tagged:"));
            Assert.Equal("@memeblog: no reblogs are being picked. " + Reason, Assert.Single(EmptyReblogEvents(h))); // once a day

            h.Model.Refusal = null;
            Assert.Equal(1, await h.Curator.CurateBlogAsync(blogId, CancellationToken.None));

            h.Model.Refusal = Reason;
            string postId = Assert.Single(h.Posts(blogId)).PostId;
            var (ok, message) = await h.Curator.ReplaceAsync(postId, CancellationToken.None);
            Assert.False(ok);
            Assert.EndsWith(Reason, message);
            Assert.Equal("good", h.Post(postId).Reblog!.ParentPostId);
            Assert.Single(h.Model.Calls);
        }
    }
}
