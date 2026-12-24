using Newtonsoft.Json;
using Omnipotent.Services.OmniGram;
using Omnipotent.Services.OmniGram.Engine;
using Omnipotent.Services.OmniGram.Models;
using Omnipotent.Tests.OmniGram;
using System.Collections.Specialized;
using System.Reflection;
using System.Text;
using Xunit;
using KliveApi = Omnipotent.Services.KliveAPI.KliveAPI;
using OmniGramService = Omnipotent.Services.OmniGram.OmniGram;

namespace Omnipotent.Tests.AuditFixes.P046_OmniGram
{
    /// <summary>OmniGram route handlers called directly against the real engine parts on a temp directory.</summary>
    public sealed class OmniGramRouteFixesTests : IDisposable
    {
        private readonly Harness h = new();
        private readonly OmniGramRoutes routes;

        public OmniGramRouteFixesTests()
        {
            var service = new OmniGramService();
            Set(service, nameof(OmniGramService.Store), h.Store);
            Set(service, nameof(OmniGramService.ContentSources), h.Content);
            Set(service, nameof(OmniGramService.Captioner), h.Captioner);
            Set(service, nameof(OmniGramService.MediaTools), h.Media);
            routes = new OmniGramRoutes(service, null);
        }

        public void Dispose() => h.Dispose();

        private static void Set(object target, string property, object value) =>
            target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(target, value);

        /// <summary>Runs a handler; a RouteException becomes its status code, as Guard would answer.</summary>
        private async Task<(int Status, string Body)> Call(string handler, object body)
        {
            var capture = new KliveApi.CapturedResponse();
            var req = new KliveApi.UserRequest
            {
                userMessageContent = JsonConvert.SerializeObject(body),
                userParameters = new NameValueCollection(),
                capture = capture,
            };
            var method = typeof(OmniGramRoutes).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                await (Task)method.Invoke(routes, new object[] { req })!;
                return (capture.StatusCode, Encoding.UTF8.GetString(capture.Body));
            }
            catch (Exception ex) when (ex.GetType().Name == "RouteException")
            {
                int code = (int)(System.Net.HttpStatusCode)ex.GetType().GetProperty("Code")!.GetValue(ex)!;
                return (code, ex.Message);
            }
        }

        private OmniGramPost AddPost(string accountId, PostStatus status, string? contentKey, PostOrigin origin = PostOrigin.Autopilot)
        {
            return h.Store.Mutate(s =>
            {
                var post = new OmniGramPost
                {
                    AccountId = accountId,
                    Origin = origin,
                    Format = PostFormat.Reel,
                    Status = status,
                    Caption = "old caption",
                    ScheduledUtc = DateTime.UtcNow.AddHours(1),
                    Content = contentKey == null ? null : new ContentRef { Kind = ContentSourceKind.MemeScraper, Key = contentKey, Origin = "src" },
                };
                s.PostsOf(accountId).Add(post);
                return post;
            });
        }

        [Fact]
        public async Task LibraryDelete_RootedOrRelativeAccountId_CannotDeleteOutsideTheLibrary()
        {
            h.ConnectAccount();
            string victim = h.Dir.File("victim.db");

            var rooted = await Call("LibraryDelete", new { accountId = h.Dir.Path, fileName = "victim.db" });
            var relative = await Call("LibraryDelete", new { accountId = @"..\..", fileName = "victim.db" });

            Assert.Equal(404, rooted.Status);
            Assert.Equal(404, relative.Status);
            Assert.True(File.Exists(victim));
        }

        [Fact]
        public async Task LibraryDelete_FileInAccountsLibrary_IsDeleted()
        {
            string accountId = h.ConnectAccount();
            string dir = h.Content.LibraryDirectoryFor(accountId);
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "clip.mp4");
            File.WriteAllBytes(file, new byte[16]);

            var result = await Call("LibraryDelete", new { accountId, fileName = "clip.mp4" });

            Assert.Equal(200, result.Status);
            Assert.False(File.Exists(file));
        }

        [Fact]
        public async Task PostsCreate_LibraryFileFromUnknownAccount_IsRefused()
        {
            string accountId = h.ConnectAccount();
            h.Dir.File("outside.mp4");

            var result = await Call("PostsCreate", new { accountIds = new[] { accountId }, format = "Reel", media = new[] { new { libraryFile = @"..\..\outside.mp4" } } });

            Assert.Equal(400, result.Status);
            Assert.Empty(h.Store.Read(s => s.PostsOf(accountId).ToList()));
        }

        [Fact]
        public async Task PostsCreate_LaterAccountMissing_CreatesNoPostForEarlierAccounts()
        {
            string accountId = h.ConnectAccount();
            Directory.CreateDirectory(h.Store.UploadsDirectory);
            File.WriteAllBytes(Path.Combine(h.Store.UploadsDirectory, "abcdef012345.mp4"), new byte[64]);

            var result = await Call("PostsCreate", new
            {
                accountIds = new[] { accountId, "no-such-account" },
                format = "Reel",
                media = new[] { new { mediaId = "abcdef012345" } },
                captionMode = "Manual",
                caption = "hello",
            });

            Assert.Equal(404, result.Status);
            Assert.Empty(h.Store.Read(s => s.PostsOf(accountId).ToList()));
        }

        [Fact]
        public async Task PostsRetry_SkippedPostWhoseContentWasReplanned_IsRefused()
        {
            string accountId = h.ConnectAccount();
            var skipped = AddPost(accountId, PostStatus.Skipped, "ig:42");
            AddPost(accountId, PostStatus.Planned, "ig:42");

            var result = await Call("PostsRetry", new { postId = skipped.PostId });

            Assert.Equal(409, result.Status);
            Assert.Equal(PostStatus.Skipped, h.Store.Read(s => s.FindPost(skipped.PostId)!.Status));
        }

        [Fact]
        public async Task PostsRetry_SkippedPost_ReservesItsContentAgain()
        {
            string accountId = h.ConnectAccount();
            var skipped = AddPost(accountId, PostStatus.Skipped, "ig:42");

            var result = await Call("PostsRetry", new { postId = skipped.PostId });

            Assert.Equal(200, result.Status);
            Assert.True(h.Store.Read(s => s.Account(accountId)!.UsedContentKeys.Contains("ig:42")));
            Assert.Equal(PostStatus.Planned, h.Store.Read(s => s.FindPost(skipped.PostId)!.Status));
        }

        [Fact]
        public async Task PostsRetry_FailedCompanionStoryOfAPublishedReel_IsQueuedAgain()
        {
            string accountId = h.ConnectAccount();
            var reel = AddPost(accountId, PostStatus.Published, "ig:42");
            h.Store.Mutate(s =>
            {
                reel.Reel.AlsoPostStory = true;
                reel.Media.Add(new PostMedia { Path = h.Dir.File("reel.mp4"), MimeType = "video/mp4" });
            });
            string storyId = h.Planner.CreateCompanionStory(reel.PostId)!;
            h.Store.Mutate(s => { s.FindPost(storyId)!.Status = PostStatus.Failed; });

            var result = await Call("PostsRetry", new { postId = storyId });

            Assert.Equal(200, result.Status);
            Assert.Equal("ig:42", h.Store.Read(s => s.FindPost(storyId)!.Content!.Key));
            Assert.Equal(PostStatus.Planned, h.Store.Read(s => s.FindPost(storyId)!.Status));
        }

        [Fact]
        public async Task PostsRetry_FailedPostWhoseContentAnotherAccountPublished_IsQueuedAgain()
        {
            string accountId = h.ConnectAccount();
            string otherId = h.Store.Mutate(s =>
            {
                var other = new OmniGramAccount { AccountId = "other-account", Username = "other" };
                s.Accounts[other.AccountId] = other;
                return other.AccountId;
            });
            var failed = AddPost(accountId, PostStatus.Failed, "ig:42");
            AddPost(otherId, PostStatus.Published, "ig:42");

            var result = await Call("PostsRetry", new { postId = failed.PostId });

            Assert.Equal(200, result.Status);
            Assert.Equal(PostStatus.Planned, h.Store.Read(s => s.FindPost(failed.PostId)!.Status));
        }

        [Fact]
        public async Task PostsUpdate_InvalidField_LeavesThePostUnchanged()
        {
            string accountId = h.ConnectAccount();
            var post = AddPost(accountId, PostStatus.Ready, null, PostOrigin.Manual);

            var badTrial = await Call("PostsUpdate", new { postId = post.PostId, caption = "new caption", hashtags = new[] { "x" }, trial = "bogus" });
            var pastTime = await Call("PostsUpdate", new { postId = post.PostId, caption = "new caption", scheduledUtc = DateTime.UtcNow.AddDays(-1) });

            Assert.Equal(400, badTrial.Status);
            Assert.Equal(400, pastTime.Status);
            Assert.Equal("old caption", h.Store.Read(s => s.FindPost(post.PostId)!.Caption));
        }

        [Fact]
        public async Task CaptionPreview_WithoutManageAccounts_IgnoresTheBodysContentFolder()
        {
            string accountId = h.ConnectAccount(configure: a => a.Strategy.Source = ContentSourceKind.None);
            string folder = Path.Combine(h.Dir.Path, "private");
            h.Dir.File(Path.Combine("private", "secret-photo.jpg"));

            var result = await Call("CaptionPreview", new
            {
                accountId,
                strategy = new
                {
                    Source = "Folder",
                    Folder = new { Path = folder, Images = true, Videos = true, IncludeSubfolders = true },
                    Ai = new { UseVision = false, Model = "some-expensive-model" },
                },
            });

            Assert.Equal(409, result.Status);
            Assert.DoesNotContain("secret-photo", result.Body);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // the switch off: as before
        public async Task CaptionPreview_WhileKliveLlmRefuses_AnswersTheSame_ButCutsNoFramesFirst(bool stop)
        {
            const string reason = "Model calls for OmniGram are paused: maintenance.";
            h.Clock.Now = DateTime.UtcNow;
            h.AddReel("r1");
            string accountId = h.ConnectAccount(configure: a => a.Strategy.Source = ContentSourceKind.MemeScraper);
            h.Captioner.StopWhenRefused = () => stop;
            h.Captioner.Wait = (_, _) => Task.CompletedTask;
            h.Model.Refusal = reason;

            var result = await Call("CaptionPreview", new { accountId });

            Assert.Equal((502, "AI caption failed: " + reason), result);
            Assert.Equal(stop ? 0 : 1, h.Media.FrameRequests);
            Assert.Equal(stop ? 0 : 3, h.Model.Calls.Count);
        }

        [Fact]
        public void OAuthCallbackPage_ErrorDescription_CannotCloseTheScriptBlock()
        {
            var page = (string)typeof(OmniGramRoutes).GetMethod("CallbackPage", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { new AuthCallbackResult { Ok = false, Title = "Authorization failed", Message = "Instagram reported an error: </script><script>alert(1)</script>" } })!;

            Assert.Equal(1, CountOf(page, "</script>"));
            Assert.DoesNotContain("<script>alert", page);
        }

        private static int CountOf(string text, string part)
        {
            int count = 0;
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) count++;
            return count;
        }
    }
}
