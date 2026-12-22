using System.Text.Json;
using System.Text.Json.Nodes;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Ml.Classification;
using Omnipotent.Services.OmniscienceV3.Ml.Encoders;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Storage.Synthetic;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P089OmniscienceV3
{
    /// <summary>What building and activating a label set tells the rest of the engine, and how much one training run reads.</summary>
    public class LabelsetTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p089_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc)));
        private readonly ClassificationModule module = new();
        private V3Runtime rt = null!;
        private JobDriver driver = null!;

        public async Task InitializeAsync()
        {
            rt = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(root), Clock = clock, LlmClient = new FakeLlm(), Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false }, Modules = new IIntelModule[] { module }, Encoder = new HashingTextEncoder(256),
            });
            driver = new JobDriver(rt, clock);
            await SyntheticCorpus.GenerateAsync(rt.Stores, clock, new SyntheticCorpusOptions
            {
                Seed = 3, Messages = 2_500, People = 40, Guilds = 2, ChannelsPerGuild = 3, DirectChats = 10, WhatsAppGroups = 1, Span = TimeSpan.FromDays(120),
            });
            await rt.Host.Settings.SetAsync(ClassificationModule.TeacherTargetSetting, 700, "test");
            await rt.Host.Settings.SetAsync(ClassificationModule.TeacherBatchSetting, 150, "test");
        }

        public async Task DisposeAsync()
        {
            await rt.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        private long Count(string sql, params (string, object?)[] args)
        {
            using var c = rt.Stores.Intel.OpenRead();
            return c.Scalar<long>(null, sql, args);
        }

        private Dictionary<string, string> Codes(int labelset)
        {
            using var c = rt.Stores.Intel.OpenRead();
            return c.Query(null, "SELECT message_id, codes FROM classify_message WHERE labelset=$l", r => (r.GetString(0), r.GetString(1)), ("$l", labelset)).ToDictionary(x => x.Item1, x => x.Item2);
        }

        private Dictionary<(string, string), long> Languages()
        {
            using var c = rt.Stores.Intel.OpenRead();
            return c.Query(null, "SELECT author_identity_id, lang, n FROM classify_author_lang WHERE n > 0", r => ((r.GetString(0), r.GetString(1)), r.GetInt64(2))).ToDictionary(x => x.Item1, x => x.Item2);
        }

        private Dictionary<(string, string), long> LanguagesOf(int labelset)
        {
            var codes = Codes(labelset);
            Dictionary<string, string> authors;
            using (var c = rt.Stores.Corpus.OpenRead())
                authors = c.Query(null, "SELECT message_id, author_identity_id FROM messages", r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2);
            return codes.Select(kv => (Author: authors[kv.Key], Lang: LabelCodec.Answer(kv.Value, "language"))).Where(x => x.Lang != null)
                .GroupBy(x => (x.Author, x.Lang!)).ToDictionary(g => g.Key, g => (long)g.Count());
        }

        private async Task ToActiveLabelsetAsync()
        {
            await driver.RunUntilIdleAsync();
            for (int i = 0; i < 6; i++)
            {
                clock.Advance(TimeSpan.FromMinutes(11));
                await driver.RunUntilIdleAsync();
            }
            clock.Advance(TimeSpan.FromMinutes(31));
            await driver.RunUntilIdleAsync();
            driver.AssertNoFailures();
            Assert.Equal(1, module.ActiveLabelset());
        }

        /// <summary>A second label set like the active one, except that it abstains on sentiment unless it is almost certain.</summary>
        private Task BuildSecondAsync() => rt.Stores.Intel.WriteAsync((c, tx) =>
        {
            var (encoder, heads, fusion) = c.Query(tx, "SELECT encoder, heads_json, fusion_json FROM classify_labelsets WHERE labelset=1", r => (r.GetString(0), r.GetString(1), r.GetString(2))).Single();
            var node = JsonNode.Parse(fusion)!;
            node["tasks"]!["sentiment"]!["abstainBelow"] = 2.0;
            c.Exec(tx, "INSERT INTO classify_labelsets(labelset, state, encoder, heads_json, fusion_json, created_at_ms) VALUES(2,'building',$e,$h,$f,$t)",
                ("$e", encoder), ("$h", heads), ("$f", node.ToJsonString()), ("$t", clock.NowMs));
        });

        [Fact]
        public async Task ALabelSetBeingBuilt_IsNotAnnounced_AndItsActivationAnnouncesOnlyWhatItAnswersDifferently()
        {
            await ToActiveLabelsetAsync();
            // The first set replaced nothing: everything it labelled was announced, once it was active.
            Assert.Equal(Codes(1).Count, Count("SELECT COUNT(DISTINCT message_id) FROM classify_outbox WHERE labelset=1"));
            Assert.Equal(LanguagesOf(1), Languages());

            await rt.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM classify_outbox"));
            long adjudications = Count("SELECT COUNT(*) FROM classify_teacher_queue WHERE reason='adjudicate'");
            var languages = Languages();
            await BuildSecondAsync();
            Dictionary<string, string> firstCodes = Codes(1);
            // Filling: labelled under the new set alone, as the relabel does it.
            var ids = firstCodes.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            ClassificationModule.DrainContext dc;
            using (var corpus = rt.Stores.Corpus.OpenRead()) dc = module.NewDrainContext(corpus);
            Assert.True(await module.LabelAsync(ids, new[] { module.LoadLabelset(2)! }, dc, CancellationToken.None) > 0);
            Assert.Equal(0, Count("SELECT COUNT(*) FROM classify_outbox"));
            Assert.Equal(adjudications, Count("SELECT COUNT(*) FROM classify_teacher_queue WHERE reason='adjudicate'"));
            Assert.Equal(languages, Languages());

            clock.Advance(TimeSpan.FromMinutes(1));
            await driver.RunUntilIdleAsync();
            driver.AssertNoFailures();
            Assert.Equal(2, module.ActiveLabelset());
            var second = Codes(2);
            var differs = second.Where(kv => !firstCodes.TryGetValue(kv.Key, out var old) || !ClassificationModule.SameAnswers(old, kv.Value)).Select(kv => kv.Key).ToHashSet();
            Assert.Contains(second.Keys, id => !differs.Contains(id));
            Assert.True(second.Values.Count(v => LabelCodec.Answer(v, "sentiment") != null) < firstCodes.Values.Count(v => LabelCodec.Answer(v, "sentiment") != null));
            HashSet<string> announced;
            using (var c = rt.Stores.Intel.OpenRead()) announced = c.Query(null, "SELECT message_id FROM classify_outbox WHERE labelset=2", r => r.GetString(0)).ToHashSet();
            Assert.NotEmpty(announced);
            Assert.Equal(differs.OrderBy(x => x, StringComparer.Ordinal), announced.OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(LanguagesOf(2), Languages());
            Assert.Null(module.State<ClassificationModule.PendingActivation>("activation.pending"));
        }

        [Fact]
        public async Task AnActivationThatWasCutShort_IsFinishedLater()
        {
            await ToActiveLabelsetAsync();
            // As a crash between the activation and what follows it leaves it.
            await rt.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "DELETE FROM classify_outbox");
                c.Exec(tx, "DELETE FROM classify_author_lang");
            });
            await module.SetStateAsync("activation.pending", new ClassificationModule.PendingActivation(1, null, clock.NowMs), CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(1));
            await driver.RunUntilIdleAsync();
            driver.AssertNoFailures();
            Assert.Equal(Codes(1).Count, Count("SELECT COUNT(DISTINCT message_id) FROM classify_outbox WHERE labelset=1"));
            Assert.Equal(LanguagesOf(1), Languages());
            Assert.Null(module.State<ClassificationModule.PendingActivation>("activation.pending"));
        }

        [Fact]
        public async Task OneTrainingRun_ReadsAtMostTheSettingsWorthOfMessages_TheTeachersSampleFirst()
        {
            await driver.RunUntilIdleAsync();
            await rt.Host.Settings.SetAsync(ClassificationModule.TeacherCallsPerDaySetting, 0, "test");
            await rt.Host.Settings.SetAsync(ClassificationModule.TrainMessagesSetting, 1000, "test");
            List<(string Id, int Version, string Text)> messages;
            using (var c = rt.Stores.Corpus.OpenRead())
                messages = c.Query(null, "SELECT message_id, current_version, content FROM messages WHERE content IS NOT NULL AND is_bot=0 ORDER BY message_id", r => (r.GetString(0), r.GetInt32(1), r.GetString(2)));
            var embedded = rt.Vectors.Get(Omnipotent.Services.OmniscienceV3.Ml.Vectors.VectorSpaces.Message, rt.Encoder!.ModelVersion, messages.Select(m => m.Id).ToList());
            messages = messages.Where(m => embedded.ContainsKey(m.Id)).ToList();
            Assert.True(messages.Count > 1_500, messages.Count + " messages");
            await rt.Stores.Intel.WriteAsync((c, tx) =>
            {
                // The oldest 300 are the teacher's, everything after them was adjudicated later.
                for (int i = 0; i < messages.Count; i++)
                    c.Exec(tx, """
                        INSERT INTO labels(item_kind, item_id, item_version, task, label, probability, abstained, model, model_version, as_of_ms, source_seq)
                        VALUES('message',$i,$v,'sentiment',$l,1.0,0,'llm',$mv,$t,0)
                        """, ("$i", messages[i].Id), ("$v", messages[i].Version), ("$l", FakeLlm.OracleSentiment(messages[i].Text)),
                        ("$mv", i < 300 ? ClassificationModule.TeacherVersion : ClassificationModule.AdjudicationVersion), ("$t", 1_000L + i));
            });
            await rt.Host.Jobs.EnqueueAsync(new JobRequest { ModuleId = ClassificationModule.ModuleId, Kind = "train", SubjectKind = "stream", SubjectId = "heads", Lane = Lane.Cpu });
            await driver.RunUntilIdleAsync();
            driver.AssertNoFailures();
            using var result = JsonDocument.Parse(driver.Ran.First(r => r.Kind == "train").Result!);
            Assert.Equal(1000, result.RootElement.GetProperty("labelled").GetInt32());
            // What the next cold-start check compares with is still how many there are, not how many were read.
            Assert.Equal(messages.Count, module.State<ClassificationModule.TrainMarker>("train.last")!.TeacherLabels);
        }
    }
}
