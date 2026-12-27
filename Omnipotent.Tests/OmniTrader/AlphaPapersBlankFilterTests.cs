using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Research.Alpha;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;
using Trader = Omnipotent.Services.OmniTrader.OmniTrader;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// A blank filter is no filter, on the two /alpha pages beside /alpha/ideas. Klivess' review of
    /// #16 caught '?paperId=' answering 0 ideas where the unfiltered request answered all of them;
    /// #28 fixed that page only. NameValueCollection answers "" for '?status=' and null when the
    /// parameter is absent, and on /alpha/papers ('status', 'q') and /alpha/candidates ('status',
    /// 'paperId') both rendered the same cache key while one filtered k2 on '' (no document carries
    /// that status) and the other did not - so the empty page was then kept under the unfiltered key.
    /// </summary>
    public sealed class AlphaPapersBlankFilterTests : TempDbTests
    {
        private readonly Trader trader = new();

        private TerminalRoutes TestRoutes()
        {
            typeof(Trader).GetProperty(nameof(Trader.Db))!.SetValue(trader, Db);
            return new TerminalRoutes(trader);
        }

        private AlphaLab Lab() => new(Db, null!, null!,
            (_, _, _) => Task.FromResult<string?>(null), _ => Task.CompletedTask, _ => { }, (_, _) => { });

        private static int Total(object page) => (int)JObject.FromObject(page)["Total"]!;
        private static int Rows(object page) => ((JArray)JObject.FromObject(page)["Rows"]!).Count;

        private DocumentStore<ResearchPaper> Papers() => new(Db, "papers", p => p.Id,
            p => new DocumentKeys(K1: p.Source, K2: p.Status.ToString(), N1: p.Relevance, T1: p.PublishedUtc ?? p.DiscoveredUtc));

        private DocumentStore<AlphaCandidate> Candidates() => new(Db, "alpha-candidates", c => c.Id,
            c => new DocumentKeys(K1: c.PaperId, K2: c.Status.ToString(), N1: c.Score, T1: c.CreatedUtc));

        [Fact]
        public async Task ABlankStatusOrQueryOnPapers_AnswersEveryPaper_AndNeverASeparateEmptyPage()
        {
            var routes = TestRoutes();
            var lab = Lab();
            await Papers().UpsertAsync(new ResearchPaper
            {
                Id = "p1", Source = "arxiv", Title = "Time-series momentum in crypto", Abstract = "trend following",
                Status = PaperStatus.Analysed
            });

            Task<object> Page(string? status = null, string? text = null) =>
                routes.PapersPageAsync(lab, status, text, null, "n1", 100, 0);

            Assert.Equal(1, Total(await Page()));
            Assert.Equal(1, Rows(await Page()));

            // The defect: '?status=' filtered k2 on the empty string and answered 0 papers.
            Assert.Equal(1, Total(await Page(status: "")));
            Assert.Equal(1, Total(await Page(status: "   ")));
            // '?q=' was worse: DocumentStore.Filter ignores a blank text, so the query did not filter
            // while the cache key differed from the unfiltered page's.
            Assert.Equal(1, Total(await Page(text: "")));
            Assert.Equal(1, Total(await Page(text: "   ")));

            // A real filter still filters.
            Assert.Equal(1, Total(await Page(status: "Analysed")));
            Assert.Equal(0, Total(await Page(status: "Rejected")));
            Assert.Equal(1, Total(await Page(text: "momentum")));
            Assert.Equal(0, Total(await Page(text: "nothing-matches-this")));

            // A blank request must not leave an empty page behind for anything else to read: the
            // unfiltered read is still the full page after every blank call above.
            Assert.Equal(1, Total(await Page()));
            Assert.Equal(1, Rows(await Page()));
        }

        [Fact]
        public async Task ABlankStatusOrPaperIdOnCandidates_AnswersEveryCandidate_AndNeverASeparateEmptyPage()
        {
            var routes = TestRoutes();
            var lab = Lab();
            await Candidates().UpsertAsync(new AlphaCandidate
            {
                Id = "c1", PaperId = "p1", StrategyId = "ema-cross", StrategyName = "EMA cross",
                Status = CandidateStatus.Proposed, Score = 1.5
            });

            async Task<List<object>> Page(string? status = null, string? paperId = null) =>
                (List<object>)await routes.CandidatesPageAsync(lab, status, paperId, 200);

            Assert.Single(await Page());

            Assert.Single(await Page(status: ""));
            Assert.Single(await Page(status: "  "));
            Assert.Single(await Page(paperId: ""));
            Assert.Single(await Page(paperId: "   "));

            Assert.Single(await Page(status: "Proposed"));
            Assert.Empty(await Page(status: "Rejected"));
            Assert.Single(await Page(paperId: "p1"));
            Assert.Empty(await Page(paperId: "no-such-paper"));

            Assert.Single(await Page());
        }

        [Fact]
        public async Task TheLabFiltersAreBlankSafeToo_ForEveryOtherCaller()
        {
            var lab = Lab();
            await Papers().UpsertAsync(new ResearchPaper
            {
                Id = "p1", Source = "arxiv", Title = "Momentum", Abstract = "trend", Status = PaperStatus.Analysed
            });
            await Candidates().UpsertAsync(new AlphaCandidate
            {
                Id = "c1", PaperId = "p1", StrategyId = "ema-cross", Status = CandidateStatus.Proposed, Score = 1.0
            });

            // The agent tools and the deploy catalog call the lab directly, so the normalisation lives
            // there as well as in the page key.
            Assert.Single(await lab.ListPapersAsync(status: ""));
            Assert.Equal(1, await lab.CountPapersAsync(status: ""));
            Assert.Single(await lab.ListCandidatesAsync(status: ""));
            Assert.Single(await lab.ListCandidatesAsync(status: "  ", paperId: "   "));
            Assert.Empty(await lab.ListPapersAsync(status: "NoSuchStatus"));
            Assert.Empty(await lab.ListCandidatesAsync(paperId: "no-such-paper"));
        }
    }
}
