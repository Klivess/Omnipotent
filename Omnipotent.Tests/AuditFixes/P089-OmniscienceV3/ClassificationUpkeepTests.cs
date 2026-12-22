using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Ml.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P089OmniscienceV3
{
    /// <summary>The classifier's housekeeping: pruning, the health model, the cold start.</summary>
    public class ClassificationUpkeepTests
    {
        private static void Label(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string item, string version, string task = "sentiment", string kind = "message") =>
            c.Exec(tx, """
                INSERT INTO labels(item_kind, item_id, item_version, task, label, probability, abstained, model, model_version, as_of_ms, source_seq)
                VALUES($k,$i,1,$t,'neutral',1.0,0,'x',$v,0,0)
                """, ("$k", kind), ("$i", item), ("$t", task), ("$v", version));

        private static Task SetAsync(SignalsHarness h, int labelset, string state) => h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx,
            "INSERT INTO classify_labelsets(labelset, state, encoder, heads_json, fusion_json, created_at_ms) VALUES($l,$s,'test','{\"single\":{},\"context\":{}}','{\"tasks\":{},\"llmReliability\":{}}',0)",
            ("$l", labelset), ("$s", state)));

        [Fact]
        public async Task Prune_RemovesTheDetailRowsOfPrunedLabelSets_AndNothingElse()
        {
            await using var h = await SignalsHarness.StartAsync(classification: true);
            foreach (var (id, state) in new[] { (1, "pruned"), (2, "superseded"), (3, "retired"), (11, "retired"), (12, "active") }) await SetAsync(h, id, state);
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (int ls in new[] { 1, 2, 3, 11, 12 })
                    for (int i = 0; i < 3; i++) Label(c, tx, "m" + i, "a2.ls" + ls);
                Label(c, tx, "m0", ClassificationModule.TeacherVersion);
                Label(c, tx, "m0", ClassificationModule.AdjudicationVersion);
                Label(c, tx, "m0", "a2.ls1", kind: "other");
            });
            await h.Runtime.Host.Jobs.EnqueueAsync(new JobRequest { ModuleId = ClassificationModule.ModuleId, Kind = "prune", SubjectKind = "stream", SubjectId = "labelsets", Lane = Lane.Cpu });
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            // 11 was retired last and stays beside 12, the active one; 1 was pruned before its rows were looked after.
            Assert.Equal("a2.ls11:3,a2.ls12:3", h.IntelText("SELECT group_concat(v) FROM (SELECT model_version || ':' || COUNT(*) AS v FROM labels WHERE item_kind='message' AND model_version LIKE 'a2.ls%' GROUP BY model_version ORDER BY model_version)"));
            Assert.Equal(3, h.Intel("SELECT COUNT(*) FROM labels WHERE item_kind='other' OR model_version NOT LIKE 'a2.ls%'"));
            Assert.Contains("\"details\":9", h.Driver.LastResult("prune")!.Value.GetRawText());
        }

        [Fact]
        public async Task TheDrain_RefreshesTheHealthModelOnlyWhenItIsOld()
        {
            await using var h = await SignalsHarness.StartAsync(classification: true);
            await h.PostAsync(SignalsHarness.General, SignalsHarness.Ana, "hello there");
            await h.Driver.RunUntilIdleAsync();
            long AsOf() => h.Runtime.Host.ReadModels.Get(ClassificationModule.HealthModel, "global")!.AsOfMs;
            long first = AsOf();
            for (int i = 0; i < 4; i++)
            {
                h.Clock.Advance(TimeSpan.FromSeconds(31));
                await h.Driver.RunUntilIdleAsync();
            }
            Assert.True(h.Driver.Ran.Count(r => r.Kind == "drain") >= 5);
            Assert.Equal(first, AsOf());
            h.Clock.Advance(TimeSpan.FromMinutes(5));
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Equal(h.Clock.NowMs, AsOf());
        }

        [Fact]
        public async Task ATaughtConcept_DoesNotEndTheColdStart()
        {
            await using var h = await SignalsHarness.StartAsync(classification: true);
            await h.Settings.SetAsync(ClassificationModule.TeacherCallsPerDaySetting, 0, "test");
            await h.Driver.RunUntilIdleAsync();
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, """
                    INSERT INTO classify_heads(task, kind, version, task_version, encoder, labels_json, dims, weights, bias, temperature, metrics_json, train_items, state, trained_at_ms)
                    VALUES('concept:c1','concept',1,1,'test','["no","yes"]',1,x'00000000',x'00000000',1.0,'{}',20,'active',0)
                    """);
                for (int i = 0; i < HeadTrainer.MinExamples; i++) Label(c, tx, "t" + i, ClassificationModule.TeacherVersion);
            });
            Assert.DoesNotContain(h.Driver.Ran, r => r.Kind == "train");
            h.Clock.Advance(TimeSpan.FromMinutes(31));
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Contains(h.Driver.Ran, r => r.Kind == "train");
        }

        [Theory]
        [InlineData("sentiment=positive:80|language=en:90", "language=en:55|sentiment=positive:61", true)]
        [InlineData("sentiment=positive:80", "sentiment=negative:80", false)]
        [InlineData("sentiment=positive:80", "sentiment=?positive:40", false)]
        [InlineData("sentiment=?positive:40", "sentiment=?negative:30", true)]
        [InlineData(null, "sentiment=?negative:30", false)]
        public void SameAnswers_LooksAtTheAnswersAndNotAtHowSureTheyAre(string? a, string? b, bool same) => Assert.Equal(same, ClassificationModule.SameAnswers(a, b));
    }
}
