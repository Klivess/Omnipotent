using System.Net;
using Omnipotent.Services.MemeScraper;
using Omnipotent.Services.MemeScraper.MemeScraper_Labs;
using Omnipotent.Services.MemeScraper.Scraping;
using MemeScraperService = Omnipotent.Services.MemeScraper.MemeScraper;

namespace Omnipotent.Tests.AuditFixes.P038_MemeScraper
{
    public class MemeScraperAuditFixTests
    {
        private sealed class FakeProvider : IReelProvider
        {
            public string Name { get; }
            private readonly Func<ReelDiscoveryRequest, ReelDiscoveryResult> behaviour;
            public FakeProvider(string name, Func<ReelDiscoveryRequest, ReelDiscoveryResult> behaviour)
            {
                Name = name;
                this.behaviour = behaviour;
            }
            public Task<ReelDiscoveryResult> DiscoverAsync(ReelDiscoveryRequest request, CancellationToken ct) => Task.FromResult(behaviour(request));
        }

        [Fact]
        public async Task EmptyInflactThatInstagramCannotCheckIsNotASuccessForever()
        {
            var primary = new FakeProvider("inflact", _ => new ReelDiscoveryResult { Provider = "inflact", PagesFetched = 1 });
            var fallback = new FakeProvider("instagram", _ => throw new ReelProviderException("instagram", "login wall"));
            var chain = new InstagramScrapeUtilities(primary, fallback);

            for (int i = 1; i < InstagramScrapeUtilities.UnconfirmedEmptiesBeforeFailure; i++)
            {
                var outcome = await chain.DiscoverReelsAsync("user" + i, _ => false, 10, CancellationToken.None);
                Assert.Equal("inflact", outcome.SucceededVia);
                Assert.Contains(outcome.Attempts, a => a.Contains("unconfirmed"));
            }
            Assert.Null(chain.GetProviderHealth().Single(h => h.Name == "inflact").LastSuccess);

            var ex = await Assert.ThrowsAsync<ReelProviderException>(() => chain.DiscoverReelsAsync("userN", _ => false, 10, CancellationToken.None));
            Assert.Contains("counted as a failure", ex.Message);
            Assert.Equal(1, chain.GetProviderHealth().Single(h => h.Name == "inflact").ConsecutiveFailures);
        }

        [Fact]
        public async Task InflactFindingReelsResetsTheUnconfirmedStreak()
        {
            int call = 0;
            var primary = new FakeProvider("inflact", _ => ++call == 2
                ? new ReelDiscoveryResult { Provider = "inflact", Reels = { new DiscoveredReel { ShortCode = "AAAAA1", PostID = "1", Provider = "inflact" } } }
                : new ReelDiscoveryResult { Provider = "inflact" });
            var fallback = new FakeProvider("instagram", _ => throw new ReelProviderException("instagram", "login wall"));
            var chain = new InstagramScrapeUtilities(primary, fallback);

            for (int i = 0; i < InstagramScrapeUtilities.UnconfirmedEmptiesBeforeFailure; i++)
            {
                var outcome = await chain.DiscoverReelsAsync("user" + i, _ => false, 10, CancellationToken.None);
                Assert.Equal("inflact", outcome.SucceededVia);
            }
        }

        [Theory]
        [InlineData("DbjOxmqpAbO", "3955069879184525006")]
        [InlineData("DbWWJ5VJ5nJ", "3951443160120924617")]
        [InlineData("DbjOxmqpAbODbjOxmqpAbO", "")]
        [InlineData("bad.code", "")]
        public void ShortCodeDecodesToTheMediaId(string code, string expected)
        {
            Assert.Equal(expected, ScrapeJson.MediaIdFromShortCode(code));
        }

        [Fact]
        public void AReelKnownOnlyThroughOgVideoStillGetsAPostId()
        {
            var reel = InstagramWebParser.ExtractReelFromPostPage(Array.Empty<string>(), "DbjOxmqpAbO", "https://scontent.cdninstagram.com/v/x.mp4");
            Assert.NotNull(reel);
            Assert.Equal("3955069879184525006", reel!.PostID);

            var listed = InstagramWebParser.ExtractProfileReels(Array.Empty<string>(), new[] { "/reel/DbWWJ5VJ5nJ/" }, "user");
            Assert.Equal("3951443160120924617", Assert.Single(listed).PostID);
        }

        [Fact]
        public void MergingAPlaceholderKeepsTheProviderName()
        {
            var reel = new DiscoveredReel { ShortCode = "AAAAA1", Provider = "instagram" };
            reel.MergeFrom(new DiscoveredReel { ShortCode = "AAAAA1" });
            Assert.Equal("instagram", reel.Provider);
        }

        [Fact]
        public async Task AReportAppendedAfterATornLineIsKept()
        {
            string dir = Path.Combine(Path.GetTempPath(), "memescraper-torn-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "ScrapeHistory.jsonl");
                var log = new MemeScraperScrapeLog(path);
                await log.AppendAsync(new MemeScraperService.ScrapeReport { Username = "before", StartedUtc = DateTime.UtcNow.AddMinutes(-2) });
                await File.AppendAllTextAsync(path, "{\"Username\":\"torn");
                var restarted = new MemeScraperScrapeLog(path);
                await restarted.LoadAsync();
                await restarted.AppendAsync(new MemeScraperService.ScrapeReport { Username = "after", StartedUtc = DateTime.UtcNow });

                var reloaded = new MemeScraperScrapeLog(path);
                Assert.Equal(1, await reloaded.LoadAsync());
                Assert.Equal(new[] { "after", "before" }, reloaded.Latest(10).Select(r => r.Username));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Theory]
        [InlineData("127.0.0.1", false)]
        [InlineData("10.1.2.3", false)]
        [InlineData("172.20.0.1", false)]
        [InlineData("192.168.1.10", false)]
        [InlineData("169.254.169.254", false)]
        [InlineData("100.64.0.1", false)]
        [InlineData("0.0.0.0", false)]
        [InlineData("::1", false)]
        [InlineData("fe80::1", false)]
        [InlineData("fd00::1", false)]
        [InlineData("::ffff:192.168.1.1", false)]
        [InlineData("157.240.1.174", true)]
        [InlineData("2a03:2880:f12f:83:face:b00c:0:25de", true)]
        public void OnlyPublicAddressesAreDownloadedFrom(string ip, bool allowed)
        {
            Assert.Equal(allowed, ReelDownloader.IsPublicAddress(IPAddress.Parse(ip)));
        }

        [Theory]
        [InlineData("/../../../Profiles/SomeFile")]
        [InlineData("..\\..\\x")]
        [InlineData("memes/funny")]
        [InlineData("  ")]
        public async Task NicheNamesCannotLeaveTheNichesFolder(string name)
        {
            var sources = new MemeScraperSources(new MemeScraperService());
            await Assert.ThrowsAsync<ArgumentException>(() => sources.SaveNiche(new MemeScraperSources.Niche { NicheTagName = name }));
        }

        [Fact]
        public void ASourcesReelsAreMatchedByAccountThroughARename()
        {
            var source = new MemeScraperSources.InstagramSource { Username = "newname", AccountID = "42" };
            Assert.True(MemeScraperSources.IsReelOf(source, new InstagramScrapeUtilities.InstagramReel { OwnerUsername = "oldname", OwnerID = "42" }));
            Assert.True(MemeScraperSources.IsReelOf(source, new InstagramScrapeUtilities.InstagramReel { OwnerUsername = "NewName", OwnerID = "" }));
            Assert.False(MemeScraperSources.IsReelOf(source, new InstagramScrapeUtilities.InstagramReel { OwnerUsername = "other", OwnerID = "7" }));
        }

        [Fact]
        public void LegacyAnalyticsCountsPerDayAndPerSourceWithoutReelLists()
        {
            var day = new DateTime(2026, 11, 1, 12, 0, 0);
            var sources = new List<MemeScraperSources.InstagramSource>
            {
                new() { Username = "a", AccountID = "1" },
                new() { Username = "b", AccountID = "2" },
            };
            var reels = new List<InstagramScrapeUtilities.InstagramReel>
            {
                new() { OwnerUsername = "a", ViewCount = 10, DateTimeReelDownloaded = day },
                new() { OwnerUsername = "a", ViewCount = 0, DateTimeReelDownloaded = day.AddDays(2) },
                new() { OwnerUsername = "a", ViewCount = 5, DateTimeReelDownloaded = default },
            };

            var analytics = new MemeScraperLabs.MemeScraperAnalytics(sources, reels);

            Assert.Equal(3, analytics.MemesDownloadedPerDay.Count); // 1, 2, 3 Nov; the year-1 date is left out
            Assert.Equal(1, analytics.MemesDownloadedPerDay[day.Date]);
            Assert.Equal(0, analytics.MemesDownloadedPerDay[day.Date.AddDays(1)]);
            Assert.Equal(3, analytics.ReelsDownloadedPerSource["a"]);
            Assert.Equal(0, analytics.ReelsDownloadedPerSource["b"]);
            Assert.Equal("a", analytics.MostActiveSource!.Username);
            Assert.Equal("b", Assert.Single(analytics.InactiveSources).Username);
            Assert.Equal(1, analytics.ReelsWithNoViewsCount);
            Assert.Equal(1, analytics.DownloadGaps);
        }
    }
}
