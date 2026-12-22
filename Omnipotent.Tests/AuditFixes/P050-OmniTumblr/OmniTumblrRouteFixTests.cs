using Omnipotent.Services.OmniTumblr;
using Omnipotent.Services.OmniTumblr.Engine;
using Omnipotent.Tests.OmniTumblr;

namespace Omnipotent.Tests.AuditFixes.P050_OmniTumblr
{
    public class OmniTumblrRouteFixTests
    {
        [Fact]
        public void LibraryFilePath_StaysInsideTheBlogsOwnLibraryFolder()
        {
            string root = Path.Combine(Path.GetTempPath(), "omnitumblr-lib-" + Guid.NewGuid().ToString("N"), "library");
            string blogDir = Path.Combine(root, "abc123");

            Assert.Equal(Path.Combine(Path.GetFullPath(blogDir), "clip.mp4"), OmniTumblrRoutes.LibraryFilePath(root, blogDir, "clip.mp4"));
            Assert.Equal(Path.Combine(Path.GetFullPath(blogDir), "clip.mp4"), OmniTumblrRoutes.LibraryFilePath(root, blogDir, @"..\..\clip.mp4"));

            // A blog id that is rooted or climbs out of the library root.
            Assert.Null(OmniTumblrRoutes.LibraryFilePath(root, Path.Combine(root, @"C:\Windows"), "clip.mp4"));
            Assert.Null(OmniTumblrRoutes.LibraryFilePath(root, Path.Combine(root, ".."), "clip.mp4"));
            Assert.Null(OmniTumblrRoutes.LibraryFilePath(root, Path.Combine(root, @"..\.."), "clip.mp4"));
            Assert.Null(OmniTumblrRoutes.LibraryFilePath(root, Path.Combine(root, @"abc123\deeper"), "clip.mp4"));
            Assert.Null(OmniTumblrRoutes.LibraryFilePath(root, root, "clip.mp4"));

            // Only media files.
            Assert.Null(OmniTumblrRoutes.LibraryFilePath(root, blogDir, "connections.json"));
            Assert.Null(OmniTumblrRoutes.LibraryFilePath(root, blogDir, ""));
        }

        [Fact]
        public void CallbackPage_QueryTextCannotEndTheScript()
        {
            string html = OmniTumblrRoutes.CallbackPage(new AuthCallbackResult
            {
                Ok = false,
                Title = "Authorization failed",
                Message = "Tumblr reported an error: </script><script>alert(1)</script>" + new string('x', 5000),
            });
            int script = html.IndexOf("<script>", StringComparison.Ordinal);
            Assert.True(script > 0);
            string tail = html[(script + "<script>".Length)..];
            Assert.Equal(tail.IndexOf("</script>", StringComparison.Ordinal), tail.LastIndexOf("</script>", StringComparison.Ordinal));
            Assert.DoesNotContain("<script>alert", html);
            Assert.True(html.Length < 6000, "the message from the query is capped");
        }

        [Fact]
        public async Task RefreshNow_DuringAnEdgeBlock_SendsNothingIntoTheBlock()
        {
            using var h = new Harness();
            string conn = h.Connect();
            string blogId = h.AddBlog(conn);
            h.Gate.RecordRefused("edge 403");

            await h.Sync.SyncBlogNowAsync(blogId, CancellationToken.None);

            Assert.Empty(h.Api.Calls);
            Assert.Contains(h.Sync.LastErrors.Keys, k => k.EndsWith(":" + blogId, StringComparison.Ordinal));
        }

        [Fact]
        public async Task RefreshNow_WhenTumblrAnswers_RunsEveryJob()
        {
            using var h = new Harness();
            string conn = h.Connect();
            string blogId = h.AddBlog(conn);

            await h.Sync.SyncBlogNowAsync(blogId, CancellationToken.None);

            Assert.Contains("user/info", h.Api.Calls);
            Assert.True(h.Api.Calls.Count >= 4, $"expected every refresh job to call Tumblr, saw {string.Join(", ", h.Api.Calls)}");
        }
    }
}
