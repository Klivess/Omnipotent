using Omnipotent.Services.OmniTrader.Data;
using Omnipotent.Services.OmniTrader.Data.Equities;
using Omnipotent.Services.OmniTrader.Data.News;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// A blank filter is no filter, on the two DataHub reads that cached "nothing" under the
    /// unfiltered request's own key. NameValueCollection answers "" for a bare '?category=' /
    /// '?form=' and null when the parameter is absent; C# string interpolation renders both as "",
    /// so the cache key was byte-identical while the filter was not:
    /// news: the blank category matched no NewsFeed (none carries ""), so an empty list was
    ///   produced - non-null, so TtlCache stored it - and every later viewer got [] for 3 min;
    /// filings: the blank form skipped every filing (none carries ""), and the empty list sat
    ///   under the unfiltered key for an hour.
    /// </summary>
    public sealed class NewsFilingsBlankFilterTests
    {
        [Fact]
        public void ABlankNewsFilter_SelectsEveryFeed_LikeTheUnfilteredRequest()
        {
            var all = NewsData.Feeds;

            // No real feed carries a blank category - which is why a blank filter matched nothing.
            Assert.Empty(all.Where(f => f.Category == ""));
            Assert.NotEmpty(all);

            // A blank filter now selects every feed, exactly as an absent one does.
            Assert.Equal(all, DataHub.SelectNewsFeeds(category: "", symbol: null, query: null));
            Assert.Equal(all, DataHub.SelectNewsFeeds(category: null, symbol: null, query: null));
            Assert.Equal(all, DataHub.SelectNewsFeeds(category: "   ", symbol: null, query: null));
            Assert.Equal(all, DataHub.SelectNewsFeeds(category: "all", symbol: null, query: null));

            // A real category still narrows, and an unknown one still answers nothing (its own page).
            var crypto = DataHub.SelectNewsFeeds("crypto", null, null);
            Assert.NotEmpty(crypto);
            Assert.All(crypto, f => Assert.Equal("crypto", f.Category));
            Assert.Empty(DataHub.SelectNewsFeeds("no-such-category", null, null));

            // A symbol or a search term is itself the feed selection, as before.
            Assert.Single(DataHub.SelectNewsFeeds(null, "AAPL", null));
            Assert.Single(DataHub.SelectNewsFeeds(null, null, "rate decision"));

            // After normalisation a blank request renders the unfiltered request's own key, so at
            // most one page is kept, and a real category keeps its own.
            Assert.Equal(DataHub.NewsCacheKey(null, null, null, 80), DataHub.NewsCacheKey("", "", "", 80));
            Assert.Equal(DataHub.NewsCacheKey(null, null, null, 80), DataHub.NewsCacheKey("   ", " ", "   ", 80));
            Assert.NotEqual(DataHub.NewsCacheKey(null, null, null, 80), DataHub.NewsCacheKey("crypto", null, null, 80));
        }

        [Fact]
        public void ABlankForm_MatchesEveryFiling_AndKeepsTheUnfilteredCacheKey()
        {
            // A blank form is no filter: every filing matches.
            Assert.True(SecEdgar.MatchesForm(null, "10-K"));
            Assert.True(SecEdgar.MatchesForm("", "10-K"));
            Assert.True(SecEdgar.MatchesForm("   ", "4"));

            // A real filter still filters, and tolerates surrounding space and case.
            Assert.True(SecEdgar.MatchesForm("10-K", "10-K"));
            Assert.True(SecEdgar.MatchesForm(" 10-k ", "10-K"));
            Assert.False(SecEdgar.MatchesForm("10-K", "4"));
            Assert.True(SecEdgar.MatchesForm("4", "4"));

            // The blank request now renders the unfiltered key exactly.
            Assert.Equal(DataHub.FilingsCacheKey("AAPL", null), DataHub.FilingsCacheKey("AAPL", ""));
            Assert.Equal("filings:AAPL:", DataHub.FilingsCacheKey("aapl", "   "));
            Assert.Equal("filings:AAPL:10-K", DataHub.FilingsCacheKey("AAPL", "10-K"));
        }
    }
}
