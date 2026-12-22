using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.KliveRAG.Connectors;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.Knowledge;

namespace Omnipotent.Tests.AuditFixes.P037KliveRAG
{
    /// <summary>KliveAgent's own records that name someone forgotten in Omniscience v3. All people are synthetic.</summary>
    public class ForgottenInOwnRecordsTests : IDisposable
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc));
        private const string Ana = "p-ana";

        private readonly string dbPath = Path.Combine(Path.GetTempPath(), "kliverag_forgotten_" + Guid.NewGuid().ToString("N") + ".db");
        private readonly RagIndexWriter writer;

        public ForgottenInOwnRecordsTests()
        {
            var db = new KliveRAGDb(dbPath);
            db.Migrate();
            writer = new RagIndexWriter(db);
        }

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dbPath);
            try { File.Delete(dbPath); } catch { }
        }

        private Task MemoryAsync(string id, string text) => writer.UpsertAsync(new RagDocument
        {
            DocId = "agentmem:" + id, Source = RagSource.AgentMemories, Title = "Memory", Content = text, ContentHash = RagChunker.Hash(text), CreatedAtUnixMs = Now, SingleChunk = true,
        });

        private List<string> Withheld() => writer.WithheldChunks(new[] { "agentmem:old#0", "agentmem:late#0", "agentmem:other#0" }).OrderBy(x => x).ToList();

        private static async Task<KnowledgeHarness> StartAsync()
        {
            var h = await KnowledgeHarness.StartAsync(Now);
            await new CorpusBuilder(h.Stores).PersonAsync(Ana, "Ana Testwell"); // no profile, so no document names her
            return h;
        }

        private OmniscienceV3Connector Connector(KnowledgeHarness h, Func<CancellationToken, Task<bool>>? catchUp = null) =>
            new(writer, _ => { }, () => Task.FromResult<V3Runtime?>(h.Runtime), () => Task.FromResult(true), catchUp);

        [Fact]
        public async Task AnalysisSwitchedOff_WithholdsWhatNamesThem_AndSwitchedBackOn_ServesItAgain()
        {
            await using var h = await StartAsync();
            await MemoryAsync("old", "Ana Testwell lives in Leeds.");
            await MemoryAsync("other", "The scheduler runs at four.");
            // Written just before the switch, and not indexed until the pass asks for it.
            var connector = Connector(h, async _ => { await MemoryAsync("late", "Klives asked about Ana Testwell."); return true; });
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Empty(Withheld());

            await h.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { Ana }, h.Clock.NowMs));
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Equal(new[] { "agentmem:late#0", "agentmem:old#0" }, Withheld());

            await h.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Clear(c, tx, new[] { Ana }));
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Empty(Withheld());
            Assert.Null(writer.TextWithoutWithheld("agentmem:old"));
        }

        [Fact]
        public async Task Erased_IsWithheldForGood_ByTheNameReadBeforeTheRemoval()
        {
            await using var h = await StartAsync();
            await MemoryAsync("old", "Ana Testwell lives in Leeds.");
            bool readAll = false;
            var connector = Connector(h, _ => Task.FromResult(readAll));

            await h.Stores.Operator.WriteAsync((c, tx) => Forgotten.Add(c, tx, Array.Empty<string>(), new[] { Ana }, Array.Empty<string>(), h.Clock.NowMs));
            connector.NoteForgotten(h.Runtime); // as v3 confirms the forget
            await h.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM persons WHERE person_id=$p", ("$p", Ana)));

            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Equal(new[] { "agentmem:old#0" }, Withheld());
            Assert.Empty(writer.WithheldPeople()); // her id is not kept

            // A file was locked in that pass: what it held is withheld once it can be read.
            await MemoryAsync("late", "Klives asked about Ana Testwell.");
            readAll = true;
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Equal(new[] { "agentmem:late#0", "agentmem:old#0" }, Withheld());

            // Dealt with: a later pass looks for nobody.
            await MemoryAsync("other", "Ana Testwell came up again.");
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Equal(new[] { "agentmem:late#0", "agentmem:old#0" }, Withheld());
        }

        [Fact]
        public async Task ErasedAfterAnalysisWasSwitchedOff_KeepsWhatWasWithheld_WithoutTheirId()
        {
            await using var h = await StartAsync();
            await MemoryAsync("old", "Ana Testwell lives in Leeds.");
            var connector = Connector(h);
            await h.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { Ana }, h.Clock.NowMs));
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Equal(new[] { Ana }, writer.WithheldPeople());

            await h.Stores.Operator.WriteAsync((c, tx) =>
            {
                Forgotten.Add(c, tx, Array.Empty<string>(), new[] { Ana }, Array.Empty<string>(), h.Clock.NowMs);
                AnalysisOff.Clear(c, tx, new[] { Ana });
            });
            await h.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM persons WHERE person_id=$p", ("$p", Ana)));
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Equal(new[] { "agentmem:old#0" }, Withheld());
            Assert.Empty(writer.WithheldPeople());
        }
    }
}
