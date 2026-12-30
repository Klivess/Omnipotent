using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Research.Alpha;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;
using Trader = Omnipotent.Services.OmniTrader.OmniTrader;

namespace Omnipotent.Tests.TradingSpeed
{
    /// <summary>
    /// A blank filter in the /alpha/ideas page is no filter. Klivess' review of #16 found that
    /// '?paperId=' answered 0 ideas where the unfiltered request answered all of them, and that a
    /// blank page could be kept under the same key as the unfiltered request.
    /// </summary>
    public sealed class AlphaIdeasBlankFilterTests : TempDbTests
    {
        private readonly Trader trader = new();

        private TerminalRoutes TestRoutes()
        {
            typeof(Trader).GetProperty(nameof(Trader.Db))!.SetValue(trader, Db);
            return new TerminalRoutes(trader);
        }

        private static int Total(object page) => (int)JObject.FromObject(page)["Total"]!;

        [Fact]
        public async Task ABlankPaperId_AnswersEveryIdea_AndNeverASeparateEmptyPage()
        {
            var routes = TestRoutes();
            var lab = new AlphaLab(Db, null!, null!, (_, _, _) => Task.FromResult<string?>(null), _ => Task.CompletedTask, _ => { }, (_, _) => { });
            var store = new DocumentStore<AlphaIdea>(Db, "alpha-ideas", i => i.Id,
                i => new DocumentKeys(K1: i.PaperId, K2: i.Role, N1: i.BestScore, T1: i.CreatedUtc));
            await store.UpsertAsync(new AlphaIdea { Name = "first", PaperId = "p" });

            Task<object> Page(string? text = null, string? paperId = null) =>
                routes.IdeasPageAsync(lab, null, text, paperId, 500, 0, inMemory: true);

            Assert.Equal(1, Total(await Page()));
            // The defect: '?paperId=' filtered k1 on the empty string and answered 0.
            Assert.Equal(1, Total(await Page(paperId: "")));
            Assert.Equal(1, Total(await Page(paperId: "   ")));
            Assert.Equal(1, Total(await Page(text: "   ")));
            // A real filter still filters.
            Assert.Equal(1, Total(await Page(paperId: "p")));
            Assert.Equal(0, Total(await Page(paperId: "no-such-paper")));
            Assert.Equal(1, Total(await Page(text: "first")));
            Assert.Equal(0, Total(await Page(text: "nothing-matches-this")));
            // A blank request must not leave a page for anything else to read.
            Assert.Equal(1, Total(await Page()));
        }
    }
}
