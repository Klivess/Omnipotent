using Omnipotent.Services.OmniscienceV3.Knowledge.Entities;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.Knowledge
{
    /// <summary>How rare a shared link is, is asked when a pair is assessed: a scan runs for long enough for a link to spread meanwhile.</summary>
    public class IdentityScanTests
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc));

        private static async Task<KnowledgeHarness> StartAsync()
        {
            var h = await KnowledgeHarness.StartAsync(Now);
            var corpus = new CorpusBuilder(h.Stores);
            for (int i = 0; i < 5; i++) await corpus.PersonAsync("fan" + i, "Fan Number " + i);
            await corpus.ConversationAsync("discord:c", "group_dm", "fan0", "fan1", "fan2", "fan3", "fan4");
            return h;
        }

        private static async Task ShareAsync(KnowledgeHarness h, CorpusBuilder corpus, int fan, string url)
        {
            string id = await corpus.MessageAsync("fan" + fan, "discord:c", Now, "look");
            await h.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "INSERT INTO message_embeds(message_id, idx, url) VALUES($m,0,$u)", ("$m", id), ("$u", url)));
        }

        private static async Task<LinkSignal?> RareUrlsAsync(IdentityLinkEngine engine) =>
            (await engine.AssessAsync(CorpusBuilder.Identity("fan0"), CorpusBuilder.Identity("fan1"), null, judge: false, CancellationToken.None))
                .Signals.SingleOrDefault(s => s.Kind == "rare_urls");

        [Fact]
        public async Task ALinkThatSpreadsAfterTheCandidatesWereRead_IsNoLongerEvidence()
        {
            await using var h = await StartAsync();
            var corpus = new CorpusBuilder(h.Stores);
            for (int fan = 0; fan < 3; fan++) await ShareAsync(h, corpus, fan, "https://example.org/page");
            var engine = new IdentityLinkEngine(h.Kit);
            Assert.NotEmpty(engine.Candidates(null));
            Assert.NotNull(await RareUrlsAsync(engine));
            await ShareAsync(h, corpus, 3, "https://example.org/page");
            Assert.Null(await RareUrlsAsync(engine));
        }

        [Fact]
        public async Task ALinkFirstPostedAfterTheCandidatesWereRead_IsEvidenceOnlyWhileFewShareIt()
        {
            await using var h = await StartAsync();
            var corpus = new CorpusBuilder(h.Stores);
            var engine = new IdentityLinkEngine(h.Kit);
            engine.Candidates(null);
            Assert.Null(await RareUrlsAsync(engine));
            for (int fan = 0; fan < 3; fan++) await ShareAsync(h, corpus, fan, "https://example.org/new");
            Assert.NotNull(await RareUrlsAsync(engine));
            await ShareAsync(h, corpus, 3, "https://example.org/new");
            Assert.Null(await RareUrlsAsync(engine));
        }
    }
}
