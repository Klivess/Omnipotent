using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Omnipotent.Services.OmniTumblr.Api;
using Omnipotent.Services.OmniTumblr.Engine;
using Omnipotent.Services.OmniTumblr.Models;

namespace Omnipotent.Tests.OmniTumblr
{
    [Collection(FolderRootsCollection.Name)]
    public class OmniTumblrAuditFixTests
    {
        private static readonly DateTime Start = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

        private static (Harness H, string Conn, string Blog) Setup(Action<OmniTumblrBlog>? configure = null)
        {
            var h = new Harness(Start);
            string conn = h.Connect();
            return (h, conn, h.AddBlog(conn, configure));
        }

        private static TumblrApiException Timeout() => new(TumblrErrorKind.Timeout, 0, null, "timed out") { Ambiguous = true };

        private static int Listings(Harness h) => h.Api.Calls.Count(c => c.StartsWith("blog/posts:t:"));

        // ── the publish loop's sleep ──

        [Fact]
        public async Task APostHeldUntilSomethingChanges_DoesNotKeepTheLoopAwake()
        {
            var (h, conn, blogId) = Setup(b => b.Paused = true);
            using var _h = h;
            h.AddReadyPost(blogId);
            await h.Publisher.PublishDueAsync(CancellationToken.None);
            Assert.Null(h.Publisher.NextDueUtc());

            h.Store.Mutate(s => { s.Blog(blogId)!.Paused = false; });
            Assert.Equal(Start.AddMinutes(-1), h.Publisher.NextDueUtc()); // due again as soon as it is resumed

            h.Publisher.PublishingEnabled = () => false;
            Assert.Null(h.Publisher.NextDueUtc());
            h.Publisher.PublishingEnabled = () => true;

            h.Store.Mutate(s => { s.Connection(conn)!.Health = ConnectionHealth.NeedsReauth; });
            Assert.Null(h.Publisher.NextDueUtc());
        }

        [Fact]
        public async Task UnreadableTokens_AreNotRetriedAtOnce()
        {
            var (h, conn, blogId) = Setup();
            using var _h = h;
            h.Store.Mutate(s => { s.Connection(conn)!.TokenCipher = null; }); // unreadable, but not marked as needing reauthorization
            string postId = h.AddReadyPost(blogId);

            await h.Publisher.PublishDueAsync(CancellationToken.None);

            Assert.Equal(PostStatus.Ready, h.Post(postId).Status);
            Assert.Equal(Start.AddMinutes(1), h.Publisher.NextDueUtc());
        }

        [Fact]
        public async Task AConfirmationWaitingOutAnEdgeBlock_IsNotDueUntilItCanBeChecked()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            h.AddReadyPost(blogId);
            await h.Publisher.PublishDueAsync(CancellationToken.None);
            h.Clock.Advance(TimeSpan.FromMinutes(5));
            h.Gate.RecordRefused("blog/posts");

            Assert.Equal(0, await h.Publisher.ConfirmProvisionalIdsAsync(CancellationToken.None));
            Assert.Equal(h.Gate.RetryAtUtc, h.Publisher.NextConfirmUtc());

            // Still blocked past the probe time (sync does the probing): never in the past.
            h.Clock.Advance(TimeSpan.FromHours(1));
            Assert.True(h.Publisher.NextConfirmUtc() > h.Clock.Now);
        }

        // ── uncertain uploads ──

        [Fact]
        public async Task AFailedLookup_NeverSendsThePostAgain()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            string? slug = null;
            h.Api.OnCreate = (_, request) => { slug = request.Slug; throw Timeout(); }; // Tumblr took it, the answer was lost
            h.Api.OnGetPosts = _ => throw new TumblrApiException(TumblrErrorKind.ServerError, 502, null, "bad gateway");
            string postId = h.AddReadyPost(blogId);
            await h.Publisher.PublishDueAsync(CancellationToken.None);
            Assert.True(h.Post(postId).NeedsReconcile);

            for (int i = 0; i < 12; i++) // hours of failing listings, long past the time a video needs to appear
            {
                h.Clock.Advance(TimeSpan.FromMinutes(30));
                await h.Publisher.PublishDueAsync(CancellationToken.None);
                var held = h.Post(postId);
                Assert.Equal(PostStatus.Ready, held.Status);
                Assert.True(held.NeedsReconcile);
                Assert.Equal(1, held.Attempts);
                Assert.Equal(h.Clock.Now.AddMinutes(5), held.NextAttemptUtc);
            }
            Assert.Equal(1, h.Api.CreateCalls);

            h.Api.OnGetPosts = null;
            h.Api.PublishedPosts.Add(new TumblrPostSummary { Id = "777", Slug = slug, PublishedUtc = Start });
            h.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(1, await h.Publisher.PublishDueAsync(CancellationToken.None));
            Assert.Equal("777", h.Post(postId).TumblrPostId);
            Assert.Equal(1, h.Api.CreateCalls);
        }

        [Fact]
        public async Task AnUncertainPostOnAMissingBlog_IsLookedUpHourly_AndAlertsOnce()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            h.Api.OnCreate = (_, _) => throw Timeout();
            h.Api.OnGetPosts = _ => throw new TumblrApiException(TumblrErrorKind.NotFound, 404, null, "Not Found");
            string postId = h.AddReadyPost(blogId);
            await h.Publisher.PublishDueAsync(CancellationToken.None);
            Assert.True(h.Post(postId).NeedsReconcile);
            Assert.Empty(h.Alerts);

            for (int i = 0; i < 3; i++)
            {
                h.Clock.Now = h.Publisher.NextDueUtc()!.Value;
                await h.Publisher.PublishDueAsync(CancellationToken.None);
                var held = h.Post(postId);
                Assert.Equal(PostStatus.Ready, held.Status);
                Assert.True(held.NeedsReconcile);
                Assert.Equal(1, held.Attempts);
                Assert.Equal(h.Clock.Now.AddHours(1), held.NextAttemptUtc);
            }
            Assert.Equal(1, h.Api.CreateCalls);
            Assert.Contains("not found", Assert.Single(h.Alerts));
            Assert.Contains(h.Store.Read(s => s.Events.Select(e => e.Kind).ToList()), k => k == "publish.blog-missing");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AMissingVideo_IsLookedForWhileItMayBeProcessing_BeforeItIsSentAgain(bool video)
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            h.Api.OnCreate = (_, _) => h.Api.CreateCalls == 1 ? throw Timeout() : Task.FromResult(new TumblrCreatedPost { Id = "2" });
            string postId = h.AddReadyPost(blogId, p => { if (!video) { p.Kind = PostKind.Photo; p.Media[0].MimeType = "image/jpeg"; } });
            await h.Publisher.PublishDueAsync(CancellationToken.None);

            while (h.Clock.Now < Start + OmniTumblrPublisher.VideoListedWithin - TimeSpan.FromMinutes(1))
            {
                h.Clock.Now = h.Publisher.NextDueUtc()!.Value;
                if (h.Clock.Now >= Start + OmniTumblrPublisher.VideoListedWithin) break;
                await h.Publisher.PublishDueAsync(CancellationToken.None);
                if (!video) break;
                Assert.Equal(1, h.Api.CreateCalls);
                Assert.Equal(PostStatus.Ready, h.Post(postId).Status);
            }
            if (video)
            {
                Assert.InRange(Listings(h), 3, 6);
                Assert.Equal(Start + OmniTumblrPublisher.VideoListedWithin, h.Clock.Now);
                await h.Publisher.PublishDueAsync(CancellationToken.None);
            }
            Assert.Equal(2, h.Api.CreateCalls);
            Assert.Equal(PostStatus.Published, h.Post(postId).Status);
        }

        [Fact]
        public async Task ReconcilingByCaptionAndTags_NeverTakesAnotherRecordsPost_OrAnOlderOne()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            h.Api.OnCreate = (_, _) => throw Timeout();
            void Photo(OmniTumblrPost p) { p.Kind = PostKind.Photo; p.Media[0].MimeType = "image/jpeg"; p.Caption = "same"; }
            string lost = h.AddReadyPost(blogId, Photo);
            // Alike, but from before this post was ever sent.
            h.Api.PublishedPosts.Add(new TumblrPostSummary { Id = "old", PublishedUtc = Start.AddMinutes(-2), Tags = new() { "memes" }, Summary = "same" });
            await h.Publisher.PublishDueAsync(CancellationToken.None);
            Assert.Equal(PostStatus.Ready, h.Post(lost).Status);

            // The next slot's post, alike in everything but its record: one known by id, one (a video) still under its placeholder.
            h.AddReadyPost(blogId, p => { Photo(p); p.Status = PostStatus.Published; p.TumblrPostId = "500"; });
            h.AddReadyPost(blogId, p => { Photo(p); p.Status = PostStatus.Published; p.TumblrPostId = "placeholder"; p.Slug = "same-abc"; });
            h.Api.PublishedPosts.Add(new TumblrPostSummary { Id = "500", PublishedUtc = Start.AddMinutes(1), Tags = new() { "memes" }, Summary = "same" });
            h.Api.PublishedPosts.Add(new TumblrPostSummary { Id = "600", Slug = "same-abc", PublishedUtc = Start.AddMinutes(1), Tags = new() { "memes" }, Summary = "same" });
            h.Api.OnCreate = (_, _) => Task.FromResult(new TumblrCreatedPost { Id = "700" });
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            await h.Publisher.PublishDueAsync(CancellationToken.None);

            Assert.Equal("700", h.Post(lost).TumblrPostId); // sent, not marked as someone else's
            Assert.Equal(2, h.Api.CreateCalls);
        }

        [Fact]
        public async Task AnAlikePostOfNoOtherRecord_IsStillAdopted()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            h.Api.OnCreate = (_, _) =>
            {
                h.Api.PublishedPosts.Add(new TumblrPostSummary { Id = "900", PublishedUtc = Start, Tags = new() { "memes" }, Summary = "a caption" });
                throw Timeout();
            };
            string postId = h.AddReadyPost(blogId);
            await h.Publisher.PublishDueAsync(CancellationToken.None);
            Assert.Equal("900", h.Post(postId).TumblrPostId);
        }

        [Theory]
        [InlineData(TumblrPostState.Draft)]
        [InlineData(TumblrPostState.Private)]
        public async Task AnUncertainDraftOrPrivatePost_FailsForACheck_InsteadOfBeingSentAgain(TumblrPostState state)
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            h.Api.OnCreate = (_, _) => throw Timeout();
            string postId = h.AddReadyPost(blogId, p => p.TumblrState = state);
            string interrupted = h.AddReadyPost(blogId, p => { p.TumblrState = state; p.Status = PostStatus.Publishing; p.Attempts = 1; });
            Assert.Equal(1, h.Publisher.RecoverInterrupted());

            for (int i = 0; i < 4; i++)
            {
                await h.Publisher.PublishDueAsync(CancellationToken.None);
                h.Clock.Advance(TimeSpan.FromHours(2));
            }

            Assert.Equal(1, h.Api.CreateCalls);
            foreach (string id in new[] { postId, interrupted })
            {
                Assert.Equal(PostStatus.Failed, h.Post(id).Status);
                Assert.Contains("may already have this", h.Post(id).LastError);
                Assert.False(h.Post(id).NeedsReconcile); // so that a retry by hand sends it
            }
            Assert.Contains("check the blog", Assert.Single(h.Alerts));
        }

        // ── failures ──

        [Fact]
        public async Task ErrorsNameAMissingFile_WithoutItsFolder()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            var logged = new List<string>();
            h.Publisher.Log = logged.Add;
            string gone = Path.Combine(h.Dir.Path, "gone.mp4");
            string first = h.AddReadyPost(blogId, p => p.Media[0].Path = gone);
            string second = h.AddReadyPost(blogId); // vanishes between the check and the upload
            string vanished = h.Post(second).Media[0].Path;
            h.Api.OnCreate = (_, _) => throw new TumblrApiException(TumblrErrorKind.InvalidMedia, 0, null, "Media file is missing: " + vanished);

            await h.Publisher.PublishDueAsync(CancellationToken.None);

            Assert.Contains("gone.mp4", h.Post(first).LastError);
            Assert.Contains(Path.GetFileName(vanished), h.Post(second).LastError);
            string shown = JsonConvert.SerializeObject(h.Store.Read(s => s.Events.Select(e => e.Message).ToList()))
                + h.Post(first).LastError + h.Post(second).LastError + h.Post(second).AttemptLog.Single().Message + h.Blog(blogId).Health.LastError;
            Assert.DoesNotContain(Path.GetFileName(h.Dir.Path), shown);
            Assert.Contains(logged, l => l.Contains(gone));
            Assert.Contains(logged, l => l.Contains(vanished));
        }

        [Fact]
        public async Task ASlowSlotRefill_DoesNotHoldUpTheOtherPosts()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            var refill = new TaskCompletionSource();
            h.Publisher.OnContentFailure = _ => refill.Task;
            h.Api.OnCreate = (_, _) => h.Api.CreateCalls == 1
                ? throw new TumblrApiException(TumblrErrorKind.InvalidMedia, 400, 8005, "bad media")
                : Task.FromResult(new TumblrCreatedPost { Id = "2" });
            h.AddReadyPost(blogId, p => { p.Origin = PostOrigin.Autopilot; p.SlotUtc = p.ScheduledUtc = Start.AddMinutes(-2); });
            string other = h.AddReadyPost(blogId);

            Assert.Equal(1, await h.Publisher.PublishDueAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal(PostStatus.Published, h.Post(other).Status);
            refill.SetResult();
        }

        // ── store ──

        [Fact]
        public void ReadingAnUnknownBlog_LeavesNothingBehind()
        {
            var (h, _, blogId) = Setup();
            using var _h = h;
            h.Store.Read(s =>
            {
                Assert.Empty(s.PostsOf("nobody"));
                Assert.Empty(s.InsightsOf("nobody").Index);
                Assert.Equal(new[] { blogId }, s.Posts.Keys);
                Assert.Equal(new[] { blogId }, s.Insights.Keys);
                Assert.Same(s.PostsOf(blogId), s.PostsOf(blogId));
                return 0;
            });
        }

        /// <summary>
        /// The save serialises copies while the originals keep changing: a list or object both share would be read
        /// mid-change. A property added to these models without being copied fails here.
        /// </summary>
        [Fact]
        public void SavedCopies_ShareNothingThatChanges()
        {
            var post = new OmniTumblrPost
            {
                Media = { new PostMedia { Path = "a.mp4" } }, Tags = { "memes" }, Content = new ContentRef { Key = "ig:1" },
                Reblog = new ReblogRef { ParentTags = { "x" } }, CaptionInfo = { SuggestedTags = { "s" }, DroppedTags = { "d" } },
                AttemptLog = { new PublishAttempt { Code = "201" } }, Metrics = { History = { new MetricPoint { Notes = 3 } } },
            };
            AssertDetached(post, post.Copy());

            var insights = new BlogInsights
            {
                Snapshots = { new BlogSnapshot { Followers = 1 } },
                Index = { new IndexedPost { Id = "1", Tags = { "memes" } } },
                Activity = { Recent = { new ActivityItem { Id = "a" } }, SeenIds = { "a" } },
            };
            insights.Activity.Daily["2026-12-07"] = new Dictionary<string, int> { ["like"] = 2 };
            AssertDetached(insights, insights.Copy());
        }

        /// <summary>Replaced or appended to, never changed once stored.</summary>
        private static readonly HashSet<string> Shareable = new() { "PublishAttempt", "MetricPoint", "ActivityItem", "IndexedPost.Tags" };

        private static void AssertDetached(object original, object copy)
        {
            Assert.Equal(JsonConvert.SerializeObject(original), JsonConvert.SerializeObject(copy));
            foreach (var property in original.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0 || property.PropertyType.IsValueType || property.PropertyType == typeof(string)) continue;
                string name = original.GetType().Name + "." + property.Name;
                object? a = property.GetValue(original), b = property.GetValue(copy);
                Assert.True(a != null && b != null, name + " is not filled in by this test");
                if (Shareable.Contains(name)) continue;
                Assert.False(ReferenceEquals(a, b), name + " is shared with the saved copy");
                if (a is IDictionary x && b is IDictionary y)
                    foreach (object key in x.Keys) Compare(x[key]!, y[key]!);
                else if (a is IEnumerable list && b is IEnumerable copied)
                    foreach (var (first, second) in list.Cast<object>().Zip(copied.Cast<object>())) Compare(first, second);
                else AssertDetached(a!, b!);

                void Compare(object first, object second)
                {
                    if (first is string || first.GetType().IsValueType || Shareable.Contains(first.GetType().Name)) return;
                    Assert.False(ReferenceEquals(first, second), name + "'s items are shared with the saved copy");
                    if (first is not IEnumerable) AssertDetached(first, second);
                }
            }
        }

        [Fact]
        public async Task ALongPostHistory_IsSavedWithoutHoldingTheLockForIt_AndLosesNothing()
        {
            using var dir = new TempDir();
            string root = Path.Combine(dir.Path, "data");
            var vault = new OmniTumblrVault(RandomNumberGenerator.GetBytes(32));
            var store = new OmniTumblrStore(root, m => Assert.Fail(m), vault);
            store.Load();
            string blogId = store.Mutate(s =>
            {
                var blog = new OmniTumblrBlog { Name = "memeblog" };
                s.Blogs[blog.BlogId] = blog;
                for (int i = 0; i < 4000; i++)
                    s.PostsOf(blog.BlogId).Add(new OmniTumblrPost
                    {
                        BlogId = blog.BlogId, Caption = "caption " + i, ScheduledUtc = Start, Tags = Enumerable.Range(0, 10).Select(t => "tag" + t).ToList(),
                        Metrics = { History = Enumerable.Range(0, 60).Select(n => new MetricPoint { Utc = Start, Notes = n }).ToList() },
                    });
                s.MarkBlog(blog.BlogId);
                s.MarkPosts(blog.BlogId);
                return blog.BlogId;
            });
            await store.FlushAsync();
            var stats = store.Stats;
            Assert.True(stats.LastSaveLockMs < stats.LastSaveMs / 2, $"lock {stats.LastSaveLockMs} ms of a {stats.LastSaveMs} ms save");

            // Posts keep changing while a save runs, and the last save has every change.
            using var stop = new CancellationTokenSource();
            var writer = Task.Run(() =>
            {
                for (int i = 0; !stop.IsCancellationRequested; i++)
                    store.Mutate(s =>
                    {
                        var post = s.PostsOf(blogId)[i % 4000];
                        post.Tags.Add("late" + i);
                        post.Metrics.History.Add(new MetricPoint { Utc = Start, Notes = i });
                        s.Touch(post, Start);
                    });
            });
            for (int i = 0; i < 3; i++) await store.FlushAsync();
            stop.Cancel();
            await writer;
            await store.FlushAsync();

            var reloaded = new OmniTumblrStore(root, _ => { }, vault);
            reloaded.Load();
            var kept = store.Read(s => s.PostsOf(blogId).Select(JsonConvert.SerializeObject).ToList());
            var saved = reloaded.Read(s => s.PostsOf(blogId).Select(JsonConvert.SerializeObject).ToList());
            Assert.Equal(kept.Count, saved.Count);
            for (int i = 0; i < kept.Count; i++) Assert.True(kept[i] == saved[i], $"Assert.Equal at {i}: {kept[i]} | {saved[i]}");
        }

        // ── strategy folder ──

        [Fact]
        public void AFolderSource_MustBeInsideAnAllowedRoot()
        {
            using var dir = new TempDir();
            string allowed = Path.Combine(dir.Path, "content"), memes = Path.Combine(allowed, "memes"), secret = Path.Combine(dir.Path, "content-private");
            Directory.CreateDirectory(memes);
            Directory.CreateDirectory(secret);

            OmniTumblrStrategy Normalized(string path) =>
                OmniTumblrStrategyRules.Normalize(new OmniTumblrStrategy { Source = ContentSourceKind.Folder, Folder = { Path = path } });
            List<string> Errors(OmniTumblrStrategy s) => OmniTumblrStrategyRules.Validate(s, false);
            var before = OmniTumblrStrategyRules.FolderRoots;
            try
            {
                OmniTumblrStrategyRules.FolderRoots = Array.Empty<string>();
                Assert.Contains("OmniTumblr_ContentRoots", Assert.Single(Errors(Normalized(memes))));

                OmniTumblrStrategyRules.FolderRoots = new[] { allowed + Path.DirectorySeparatorChar };
                Assert.Empty(Errors(Normalized(allowed)));
                Assert.Equal(memes, Normalized($"\"{memes}\"").Folder.Path);
                Assert.Empty(Errors(Normalized(memes)));
                Assert.Contains("does not exist", Assert.Single(Errors(Normalized(Path.Combine(allowed, "nope")))));

                foreach (string path in new[] { secret, dir.Path, Path.Combine(memes, "..", "..", "content-private"), Path.Combine(dir.Path, "not-there"), "content", @"\\host\share" })
                {
                    var strategy = Normalized(path);
                    Assert.Equal("", strategy.Folder.Path); // the caption preview uses the strategy without validating it
                    string error = Assert.Single(Errors(strategy));
                    Assert.Contains("OmniTumblr_ContentRoots", error);
                    Assert.DoesNotContain("exist", error); // says nothing about whether it is there
                }
            }
            finally
            {
                OmniTumblrStrategyRules.FolderRoots = before;
            }
        }

        // ── tag research ──

        /// <summary>A <see cref="FakeTumblrApi"/> whose tag listings answer when the test says so.</summary>
        public class SlowTags : DispatchProxy
        {
            internal FakeTumblrApi Inner = new(() => DateTime.UtcNow);
            internal readonly TaskCompletionSource<List<TumblrPostSummary>> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Lookups;

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                if (method!.Name != nameof(ITumblrApi.GetTaggedAsync)) return method.Invoke(Inner, args);
                Interlocked.Increment(ref Lookups);
                return Answer.Task.WaitAsync((CancellationToken)args![3]!);
            }
        }

        [Fact]
        public async Task ACallerGivingUpOnATag_DoesNotCancelItForTheOthers()
        {
            var (h, _, _) = Setup();
            using var _h = h;
            var api = DispatchProxy.Create<ITumblrApi, SlowTags>();
            var slow = (SlowTags)(object)api;
            var research = new OmniTumblrTagResearch(h.Store, api, h.Auth, h.Clock.Func);

            using var hurried = new CancellationTokenSource();
            var first = research.GetAsync("football", hurried.Token);
            var second = research.GetAsync("football", CancellationToken.None);
            hurried.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            var third = research.GetAsync("football", CancellationToken.None); // joins the same lookup

            slow.Answer.SetResult(new List<TumblrPostSummary>());
            Assert.Equal(TagVerdict.Dead, (await second)!.Verdict);
            Assert.Equal(TagVerdict.Dead, (await third)!.Verdict);
            Assert.Equal(1, slow.Lookups);

            // Finished lookups are forgotten: asking again on purpose looks again.
            await research.GetAsync("football", CancellationToken.None, force: true);
            Assert.Equal(2, slow.Lookups);
        }

        [Fact]
        public async Task ATagsSecondPageRunningOutOfTime_KeepsTheFirst()
        {
            // Two calls at the widest spacing the setting allows (300 s) must fit in the shared limit.
            var client = new TumblrApiClient();
            Assert.True(OmniTumblrTagResearch.LookUpTimeout > 2 * (TimeSpan.FromSeconds(300) + client.RequestTimeout));

            var (h, _, _) = Setup();
            using var _h = h;
            h.SeedTag("memes", 20, TimeSpan.FromMinutes(2), notes: 3);
            h.Api.OnTagged = (tag, before) => before == null ? h.Api.Tagged[tag] : throw new OperationCanceledException();

            var found = await h.TagResearch.GetAsync("memes", CancellationToken.None);

            Assert.Equal(2, h.Api.Calls.Count(c => c.StartsWith("tagged:memes")));
            Assert.Equal(TagVerdict.Crowded, found!.Verdict);
            Assert.Null(h.TagResearch.Known("memes")!.Error);
        }
    }
}
