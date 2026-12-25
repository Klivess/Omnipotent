using Omnipotent.Services.OmniTumblr.Api;
using Omnipotent.Services.OmniTumblr.Engine;
using Omnipotent.Services.OmniTumblr.Models;

namespace Omnipotent.Tests.OmniTumblr
{
    /// <summary>
    /// The version in a picture's address: browsers keep a versioned picture for a week, and the hourly sync of note counts
    /// used to give every published post a new one, so each visit fetched every picture again.
    /// </summary>
    public class OmniTumblrPictureVersionTests
    {
        private static readonly DateTime Start = new(2026, 10, 7, 12, 0, 0, DateTimeKind.Utc);

        private static string Version(OmniTumblrPost post) => OmniTumblrViews.Summary(post, null).MediaVersion;

        [Fact]
        public async Task ASyncOfTheNumbers_KeepsThePicturesAddress_AlsoAfterARestart()
        {
            using var h = new Harness(Start);
            string blogId = h.AddBlog(h.Connect());
            string id = h.AddReadyPost(blogId, p => { p.Status = PostStatus.Published; p.TumblrPostId = "100"; p.PublishedUtc = Start.AddDays(-2); p.UpdatedUtc = Start.AddDays(-2); });
            string reblog = h.AddReadyPost(blogId, p => { p.Status = PostStatus.Published; p.Kind = PostKind.Reblog; p.TumblrPostId = "101"; p.PublishedUtc = Start.AddDays(-2); p.UpdatedUtc = Start.AddDays(-2); });
            h.Api.PublishedPosts.Add(new TumblrPostSummary { Id = "100", PublishedUtc = Start.AddDays(-2), NoteCount = 57 });
            h.Api.PublishedPosts.Add(new TumblrPostSummary { Id = "101", PublishedUtc = Start.AddDays(-2), NoteCount = 9 });
            string before = Version(h.Post(id)), reblogBefore = Version(h.Post(reblog));

            for (int i = 0; i < 3; i++)
            {
                h.Clock.Advance(TimeSpan.FromHours(3));
                await h.Sync.SyncBlogNowAsync(blogId, CancellationToken.None);
            }
            Assert.Equal(h.Clock.Now, h.Post(id).UpdatedUtc); // it did sync
            Assert.Equal(before, Version(h.Post(id)));
            Assert.NotEqual(reblogBefore, Version(h.Post(reblog))); // its preview can be replaced in place

            await h.Store.FlushAsync();
            var again = new OmniTumblrStore(Path.Combine(h.Dir.Path, "data"), _ => { }, h.Store.Vault);
            again.Load();
            Assert.Equal(before, Version(again.Read(s => OmniTumblrStore.Clone(s.FindPost(id)!))));
        }

        [Fact]
        public void AnyOtherChange_GivesANewAddress_BeforeAndAfterASync()
        {
            using var h = new Harness(Start);
            string blogId = h.AddBlog(h.Connect());
            string id = h.AddReadyPost(blogId, p => { p.Status = PostStatus.Published; p.UpdatedUtc = Start.AddDays(-1); });
            var seen = new HashSet<string> { Version(h.Post(id)) };
            DateTime now = Start;
            for (int i = 0; i < 3; i++)
            {
                now = now.AddMinutes(1);
                h.Store.Mutate(s => s.Touch(s.FindPost(id)!, now));
                Assert.True(seen.Add(Version(h.Post(id))), "a change kept the old address");
                now = now.AddMinutes(1);
                h.Store.Mutate(s => OmniTumblrAnalyticsSync.TouchMetrics(s, s.FindPost(id)!, now));
                Assert.False(seen.Add(Version(h.Post(id))), "a sync changed the address");
            }
        }

        [Theory]
        [InlineData(PostStatus.Ready, false)]
        [InlineData(PostStatus.Removed, false)]
        [InlineData(PostStatus.Published, true)]
        public void APictureThatMayStillChange_GetsANewAddress(PostStatus status, bool ownPreview)
        {
            using var h = new Harness(Start);
            string blogId = h.AddBlog(h.Connect());
            string id = h.AddReadyPost(blogId, p =>
            {
                p.Status = status;
                p.UpdatedUtc = Start.AddDays(-1);
                if (ownPreview) p.Media[0].ThumbnailPath = p.Media[0].Path; // without ffmpeg an image is its own preview
            });
            string before = Version(h.Post(id));
            h.Store.Mutate(s => OmniTumblrAnalyticsSync.TouchMetrics(s, s.FindPost(id)!, Start));
            Assert.NotEqual(before, Version(h.Post(id)));
        }
    }
}
