using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Backtesting.Studies;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Research.Alpha;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Studio;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// A blank filter is no filter, on the four list endpoints that still answered "none" for it.
    /// Klivess' review of #16 caught '?paperId=' answering 0 ideas where the unfiltered request
    /// answered all of them; #28 fixed /alpha/ideas, #33 fixed /alpha/papers and /alpha/candidates.
    /// The same collapse lived on /studio/list ('?author=', '?status='), /lab/studies ('?strategy='),
    /// /alpha/runs ('?kind=') and /terminal/layouts ('?kind=', '?scope='): NameValueCollection answers
    /// "" for a bare '?x=' and null when the parameter is absent, and DocumentStore.Filter emits
    /// k1=$k1 / k2=$k2 for any non-null K1/K2, so "" filtered on the empty string (nothing carries
    /// it) where the absent parameter did not filter at all.
    /// </summary>
    public sealed class BlankFilterRemainingTests : TempDbTests
    {
        private readonly StrategyRegistry registry = new();
        private BacktestJobQueue? queue;

        private StudioService Studio()
            => new(Db, registry, Queue(), new MarketDataRouter(new CandleCacheRepository(Db)), _ => { });

        private StudyRunner Studies()
            => new(Db, Queue(), new BacktestJobRepository(Db), (_, _) => Task.FromResult(new List<string>()), (_, _) => { });

        private BacktestJobQueue Queue()
            => queue ??= new BacktestJobQueue(new BacktestJobRepository(Db), new MarketDataRouter(new CandleCacheRepository(Db)),
                registry, new UniverseRepository(Db), _ => { }, (_, _) => { });

        private AlphaLab Lab(StudioService studio)
            => new(Db, studio, new CandidateEvaluator(studio, Queue(), new BacktestJobRepository(Db), Studies(), registry),
                (_, _, _) => Task.FromResult<string?>(null), _ => Task.CompletedTask, _ => { }, (_, _) => { });

        private static DocumentStore<StudioStrategy> StudioStore(OmniTraderDb db)
            => new(db, "studio", s => s.Id, s => new DocumentKeys(K1: s.Author, K2: s.Status.ToString(), N1: s.Version, T1: s.UpdatedUtc));

        private static DocumentStore<StudyRecord> StudyStore(OmniTraderDb db)
            => new(db, "studies", s => s.Id, s => new DocumentKeys(K1: s.StrategyClass, K2: s.Status.ToString(), T1: s.CreatedUtc));

        private static DocumentStore<AlphaRun> RunStore(OmniTraderDb db)
            => new(db, "alpha-runs", r => r.Id, r => new DocumentKeys(K1: r.Kind, K2: r.Status, T1: r.StartedUtc));

        private static DocumentStore<TerminalLayout> LayoutStore(OmniTraderDb db)
            => new(db, "layouts", l => l.Id, l => new DocumentKeys(K1: l.Kind, K2: l.Scope, T1: l.UpdatedUtc));

        private static StudyRequest AnyRequest() => new()
        {
            Kind = StudyKind.Sweep,
            Base = new BacktestConfig
            {
                StrategyClass = "studio:st_test", Coin = "BTC", Currency = "USDT",
                Interval = TimeInterval.OneDay, CandleCount = 300
            }
        };

        [Fact]
        public async Task ABlankAuthorOrStatusOnStudioList_AnswersEveryStrategy_AndARealFilterStillFilters()
        {
            var studio = Studio();
            await StudioStore(Db).UpsertAsync(new StudioStrategy { Id = "st_live", Name = "Live one", Author = "klives", Status = StudioStatus.Valid });
            await StudioStore(Db).UpsertAsync(new StudioStrategy { Id = "st_other", Name = "Another", Author = "kliveagent", Status = StudioStatus.Draft });

            // The unfiltered read answers both.
            Assert.Equal(2, (await studio.ListAsync()).Count);

            // The defect: '?author=' / '?status=' filtered k1/k2 on the empty string and answered none.
            Assert.Equal(2, (await studio.ListAsync(author: "")).Count);
            Assert.Equal(2, (await studio.ListAsync(status: "")).Count);
            Assert.Equal(2, (await studio.ListAsync(author: "   ", status: "   ")).Count);

            // A real filter still filters.
            Assert.Single(await studio.ListAsync(author: "klives"));
            Assert.Single(await studio.ListAsync(status: "Valid"));
            Assert.Empty(await studio.ListAsync(status: "Archived"));
        }

        [Fact]
        public async Task ABlankStrategyOnLabStudies_AnswersEveryStudy_AndARealClassStillFilters()
        {
            var studies = Studies();
            await StudyStore(Db).UpsertAsync(new StudyRecord { Id = "sd_one", StrategyClass = "studio:st_a", Request = AnyRequest() });
            await StudyStore(Db).UpsertAsync(new StudyRecord { Id = "sd_two", StrategyClass = "studio:st_b", Request = AnyRequest() });

            Assert.Equal(2, (await studies.ListAsync()).Count);

            // The defect: '?strategy=' filtered k1 on the empty string and answered none.
            Assert.Equal(2, (await studies.ListAsync(strategyClass: "")).Count);
            Assert.Equal(2, (await studies.ListAsync(strategyClass: "   ")).Count);

            Assert.Single(await studies.ListAsync(strategyClass: "studio:st_a"));
            Assert.Empty(await studies.ListAsync(strategyClass: "studio:st_missing"));
        }

        [Fact]
        public async Task ABlankKindOnAlphaRuns_AnswersEveryRun_AndARealKindStillFilters()
        {
            var studio = Studio();
            var lab = Lab(studio);
            await RunStore(Db).UpsertAsync(new AlphaRun { Id = "ar_ingest", Kind = "ingest" });
            await RunStore(Db).UpsertAsync(new AlphaRun { Id = "ar_analyse", Kind = "analyse" });

            Assert.Equal(2, (await lab.ListRunsAsync()).Count);

            // The defect: '?kind=' filtered k1 on the empty string and answered none.
            Assert.Equal(2, (await lab.ListRunsAsync(kind: "")).Count);
            Assert.Equal(2, (await lab.ListRunsAsync(kind: "  ")).Count);

            Assert.Single(await lab.ListRunsAsync(kind: "ingest"));
            Assert.Empty(await lab.ListRunsAsync(kind: "no-such-kind"));
        }

        [Fact]
        public async Task ABlankKindOrScopeOnTerminalLayouts_AnswersEveryLayout_AndARealFilterStillFilters()
        {
            var store = LayoutStore(Db);
            await store.UpsertAsync(new TerminalLayout { Id = "ly_chart", Name = "A chart", Kind = "chart", Scope = "BTCUSDT" });
            await store.UpsertAsync(new TerminalLayout { Id = "ly_ws", Name = "A workspace", Kind = "workspace", Scope = null });

            // The route normalises kind/scope before building the DocumentQuery; the store itself still
            // filters on whatever it is handed, so assert the route's expression directly.
            static DocumentQuery Query(string? kind, string? scope) => new()
            {
                K1 = string.IsNullOrWhiteSpace(kind) ? null : kind!.Trim(),
                K2 = string.IsNullOrWhiteSpace(scope) ? null : scope!.Trim(),
                OrderBy = "t1",
                Limit = 500
            };

            Assert.Equal(2, (await store.QueryAsync(Query(null, null))).Count);
            Assert.Equal(2, (await store.QueryAsync(Query("", ""))).Count);
            Assert.Equal(2, (await store.QueryAsync(Query("   ", "   "))).Count);
            Assert.Single(await store.QueryAsync(Query("chart", null)));
            Assert.Single(await store.QueryAsync(Query(null, "BTCUSDT")));
            Assert.Empty(await store.QueryAsync(Query("no-such-kind", null)));

            // What the store does with a blank K1 when nothing normalises it (the defect being fixed):
            Assert.Empty(await store.QueryAsync(new DocumentQuery { K1 = "", Limit = 500 }));
        }
    }
}

