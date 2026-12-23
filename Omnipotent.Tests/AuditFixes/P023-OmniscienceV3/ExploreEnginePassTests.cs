using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Explore;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Ml.Encoders;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Explore;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P023_OmniscienceV3
{
    /// <summary>The Explore mirror's engine pass: what it copies, what it leaves out, and what a failure leaves behind.</summary>
    public class ExploreEnginePassTests : IAsyncLifetime
    {
        /// <summary>A module whose dataset has no change column, under any dataset id.</summary>
        private sealed class NotesModule : IntelModuleBase, IExploreSourceProvider
        {
            public NotesModule(string datasetId)
            {
                Manifest = new ModuleManifest
                {
                    Id = "test_notes", Version = 1, Title = "Test notes",
                    Datasets = new[]
                    {
                        new DatasetDescriptor(datasetId, "Notes",
                            new DimensionBinding[] { new("time.occurred", "at_ms"), new("person.subject", "person_id"), new("content.attribute", "attribute"), new("prov.confidence", "score"), new("content.is_edited", "flagged") },
                            new MeasureDescriptor[] { new("count", "Notes", "count", null) }, "note", "omniscience.persons.read", MinorFiltered: true),
                    },
                };
                ExploreSources = new[] { new ExploreSource(datasetId, "test_notes", "note_id", "at_ms") };
            }

            public override ModuleManifest Manifest { get; }
            public IReadOnlyList<ExploreSource> ExploreSources { get; }

            public override IReadOnlyList<Migration> IntelMigrations { get; } = new[]
            {
                new Migration("test_notes", 1, "notes", "CREATE TABLE test_notes(note_id TEXT, at_ms INTEGER, person_id TEXT, attribute TEXT, score REAL, flagged INTEGER);"),
            };

            public override Task<string?> ExecuteAsync(JobContext job) => Task.FromResult<string?>(null);
        }

        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_enginepass_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(1_750_000_000_000);
        private V3Runtime rt = null!;
        private ExploreModule explore = null!;

        public Task InitializeAsync() => StartAsync("test.notes");

        private async Task StartAsync(string notesDataset)
        {
            var modules = new List<IIntelModule> { new ClassificationModule(), new RollupModule(), new NotesModule(notesDataset) };
            explore = new ExploreModule(() => modules);
            modules.Add(explore);
            rt = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(root), Clock = clock, LlmClient = new FakeLlm(), Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false },
                Modules = modules,
                Encoder = new HashingTextEncoder(64),
            });
        }

        private async Task RestartAsync(string notesDataset = "test.notes")
        {
            await rt.DisposeAsync();
            await StartAsync(notesDataset);
        }

        public async Task DisposeAsync()
        {
            await rt.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        private async Task PassAsync(string kind = "engine")
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            var job = new JobRecord(1, ExploreModule.ModuleId, kind, null, null, null, 60, Lane.Cpu, "leased", 1, 5, 0, null, null, null, null, null, null, null, clock.NowMs, clock.NowMs, null, null, null);
            await explore.ExecuteAsync(new JobContext(job, clock, CancellationToken.None, _ => Task.FromResult(true)));
        }

        private Task Intel(string sql, params (string, object?)[] args) => rt.Stores.Intel.WriteAsync((c, tx) => { c.Exec(tx, sql, args); });

        /// <summary>The rows of a mirror query, each as its values joined by commas ("null" for none), in order.</summary>
        private List<string> Mirror(string sql)
        {
            using var c = explore.OpenReader();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            var rows = new List<string>();
            while (r.Read())
                rows.Add(string.Join(",", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            return rows;
        }

        private Task Fact(string id, string person) => Intel("""
            INSERT INTO assertions(assertion_id, natural_key, subject_kind, subject_id, attribute, attr_class, value_json, value_text, recorded_at_ms, status, module_id, module_version, source_seq, probability)
            VALUES($i,$i,'person',$p,'city','plain','{}','Leeds',100,'stated','test',1,0,0.9)
            """, ("$i", id), ("$p", person));

        [Fact]
        public async Task AJobsCopyThatFailsHalfWay_LeavesThePreviousCopyWhole()
        {
            // More rows than the appender holds back, so the failed copy has written some of them when it stops.
            await Intel("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5000)
                INSERT INTO jobs(job_id, module_id, kind, priority, lane, state, attempts, max_attempts, not_before_ms, created_at_ms) SELECT 1000 + i, 'before', 'k', 100, 'cpu', 'succeeded', 1, 5, 0, i FROM n
                """);
            await PassAsync();
            const string all = "SELECT job_id, created, module, kind, state, attempts, duration_ms, error_class FROM jobs ORDER BY job_id";
            var copy = Mirror(all);
            Assert.Equal(5000, copy.Count(row => row.Contains(",before,")));
            long? copiedAt = explore.ReadState("jobs.copied_at");

            // The last row read has a number of attempts that no int holds.
            await Intel("UPDATE jobs SET module_id='after' WHERE module_id='before'");
            await Intel("UPDATE jobs SET attempts=5000000000 WHERE job_id=(SELECT MAX(job_id) FROM jobs)");
            await Assert.ThrowsAsync<OverflowException>(() => PassAsync());
            Assert.Equal(copy, Mirror(all));
            Assert.Equal(copiedAt, explore.ReadState("jobs.copied_at"));

            await Intel("UPDATE jobs SET attempts=1 WHERE attempts > 1000");
            await PassAsync();
            Assert.Equal(5000, Mirror(all).Count(row => row.Contains(",after,")));
            Assert.Equal(copy.Count, Mirror(all).Count);
        }

        /// <param name="notesDataset">"knowledge.assertions" is production's case: the mirror's own facts are not served.</param>
        [Theory]
        [InlineData("test.notes", "x_test_notes")]
        [InlineData("knowledge.assertions", "x_knowledge_assertions")]
        public async Task AnErasedPersonsRows_AreGoneAfterTheErase_AndStayGoneAfterTheNextEnginePass(string notesDataset, string notesTable)
        {
            // The copy of the facts is made while they are served; then the module's dataset takes the wanted id.
            foreach (string who in new[] { "gone", "stays" })
            {
                await rt.Stores.Corpus.WriteAsync((c, tx) =>
                {
                    c.Exec(tx, "INSERT INTO persons(person_id, created_at_ms, display_name, is_self) VALUES($p,0,$p,0)", ("$p", "p-" + who));
                    c.Exec(tx, "INSERT INTO identities(identity_id, platform, platform_user_id, person_id, kind, first_seen_ms, last_seen_ms) VALUES($i,'discord',$i,$p,'user',0,0)", ("$i", "i-" + who), ("$p", "p-" + who));
                    long seq = ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.MessageInsert, "m-" + who, "p-" + who, "c1", SourceKinds.Live);
                    c.Exec(tx, """
                        INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                            first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq) VALUES($m,'discord',$m,'c1',$i,5000,0,5000,1,'text',$s,'test',0,5000,$q)
                        """, ("$m", "m-" + who), ("$i", "i-" + who), ("$s", SourceKinds.Live), ("$q", seq));
                });
                await Intel("INSERT INTO labels(item_kind, item_id, item_version, task, label, probability, model, model_version, as_of_ms, source_seq) VALUES('message',$m,1,'concept:k1','yes',0.5,'x','1',0,0)", ("$m", "m-" + who));
                await Fact("a-" + who, "p-" + who);
                await Intel("INSERT INTO test_notes VALUES($n,10,$p,'city',0.5,1)", ("$n", "n-" + who), ("$p", "p-" + who));
            }
            await Intel("INSERT INTO classify_concepts(concept_id, name, examples_json, state, created_by, created_at_ms, updated_at_ms) VALUES('k1','Football','[]','active','test',0,0)");
            await PassAsync("mirror");
            await PassAsync();
            Assert.Equal(new[] { "p-gone", "p-stays" }, Mirror("SELECT subject FROM assertions ORDER BY 1"));
            if (notesDataset != "test.notes") await RestartAsync(notesDataset);
            await PassAsync();
            bool factsServed = explore.ServedDatasets.Any(d => d.Id == ExploreDatasets.Assertions);
            Assert.Equal(notesDataset == "test.notes", factsServed);

            void Holds(params string[] people)
            {
                Assert.Equal(people, Mirror("SELECT author FROM messages ORDER BY 1"));
                Assert.Equal(people, Mirror("SELECT author FROM concepts ORDER BY 1"));
                Assert.Equal(people, Mirror($"SELECT person_id FROM {notesTable} ORDER BY 1"));
                Assert.Equal(factsServed ? people : Array.Empty<string>(), Mirror("SELECT subject FROM assertions ORDER BY 1"));
            }
            Holds("p-gone", "p-stays");

            // As forgetting does: what is derived from them goes, then they and their messages, with the erase in the change log.
            await rt.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "DELETE FROM labels WHERE item_id='m-gone'");
                c.Exec(tx, "DELETE FROM assertions WHERE subject_id='p-gone'");
                c.Exec(tx, "DELETE FROM test_notes WHERE person_id='p-gone'");
            });
            await rt.Stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "DELETE FROM messages WHERE message_id='m-gone'");
                c.Exec(tx, "DELETE FROM identities WHERE person_id='p-gone'");
                c.Exec(tx, "DELETE FROM persons WHERE person_id='p-gone'");
                ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.PersonErase, "p-gone", "p-gone", null, SourceKinds.Operator);
            });
            await PassAsync("mirror");
            Holds("p-stays");
            await PassAsync();
            Holds("p-stays");
        }

        [Fact]
        public async Task TheMirrorsOwnFacts_AreCopiedOnlyWhereTheyAreServed()
        {
            await Fact("a1", "p-one");
            const string all = "SELECT assertion_id, recorded, subject, attribute, value, status, probability FROM assertions";
            await PassAsync();
            Assert.Equal(new[] { "a1,100,p-one,city,Leeds,stated,0.9" }, Mirror(all));

            // The knowledge layer offers its own: nobody can ask for this one any more, and its copy goes.
            await RestartAsync("knowledge.assertions");
            Assert.DoesNotContain(explore.ServedDatasets, d => d.Id == ExploreDatasets.Assertions);
            await PassAsync();
            Assert.Empty(Mirror(all));

            // And back, with nothing changed at the source in between.
            await RestartAsync();
            await PassAsync();
            Assert.Equal(new[] { "a1,100,p-one,city,Leeds,stated,0.9" }, Mirror(all));
        }
    }
}
