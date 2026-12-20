using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Knowledge.Entities;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.Knowledge;

namespace Omnipotent.Tests.AuditFixes.P021_OmniscienceV3
{
    /// <summary>Audit package P021 (Omniscience v3: playbooks, tactic runs, deduction, entities).</summary>
    public class OmniscienceV3AuditFixTests
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc));

        private static JsonElement Params(object p) => JsonSerializer.SerializeToElement(p);

        private static PlaybookDefinition SortStep() => new(new[]
        {
            new PlaybookStep(SetAlgebraTactic.Key, Params(new { op = "sort" }), new PlaybookStepInput(PlaybookStepInput.FromTrigger)),
        });

        [Fact]
        public async Task EventPlaybooks_CannotListenToTheirOwnTopicsOrFireMoreThanOnceAMinute()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var engine = h.Runtime.Tactics.Playbooks;
            foreach (string topic in new[] { "tactic", "t", "tactic.finished", "readmodel", "job.finished", "job", "stream.reset" })
                Assert.NotEmpty(engine.Validate(SortStep(), new PlaybookTrigger(PlaybookTriggerKind.Event, Topic: topic)));
            Assert.NotEmpty(engine.Validate(SortStep(), new PlaybookTrigger(PlaybookTriggerKind.Event, Topic: "live.message", MinIntervalMs: 0)));
            Assert.Empty(engine.Validate(SortStep(), new PlaybookTrigger(PlaybookTriggerKind.Event, Topic: "live.message")));
            Assert.Empty(engine.Validate(SortStep(), new PlaybookTrigger(PlaybookTriggerKind.Event, Topic: "alert", MinIntervalMs: 120_000)));
        }

        [Fact]
        public async Task EventPlaybooks_CatchUpPastAThousandEventsInOneTick()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var engine = h.Runtime.Tactics.Playbooks;
            var playbook = await engine.SaveAsync(null, "On alert", SortStep(), new PlaybookTrigger(PlaybookTriggerKind.Event, Topic: "alert"), true, "tester");
            for (int i = 0; i < 1_500; i++) await h.Context.Events.PublishAsync("readmodel.updated", new { i });
            await h.Context.Events.PublishAsync("alert", new { personId = "p-x" });
            await engine.TickAsync(h.Job("core.tactics", TacticRunner.PlaybookTickKind));
            Assert.Single(engine.Runs(playbook.Id));
        }

        [Fact]
        public async Task RunsWhoseJobDied_AreClosedInsteadOfStandingRunningForever()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            long t = h.Clock.NowMs;
            await h.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, """
                    INSERT INTO jobs(module_id, kind, subject_kind, subject_id, priority, lane, state, attempts, max_attempts, not_before_ms, error_message, created_at_ms, finished_at_ms)
                    VALUES('core.tactics','run','tactic_run','run-dead',200,'LlmInteractive','dead',3,3,$t,'Lease expired on the final attempt.',$t,$t)
                    """, ("$t", t));
                long dead = c.Scalar<long>(tx, "SELECT last_insert_rowid()");
                c.Exec(tx, """
                    INSERT INTO tactic_runs(run_id, tactic_key, tactic_version, actor, state, input_json, watermark_seq, job_id, created_at_ms, started_at_ms)
                    VALUES('run-dead','builtin.set_algebra',1,'tester','running','{}',0,$j,$t,$t)
                    """, ("$j", dead), ("$t", t));
                c.Exec(tx, "INSERT INTO playbook_runs(playbook_run_id, playbook_id, state, steps_json, job_id, created_at_ms) VALUES('pbr-dead','pb','running','[]',$j,$t)",
                    ("$j", dead), ("$t", t));
            });
            await h.Runtime.Tactics.Playbooks.TickAsync(h.Job("core.tactics", TacticRunner.PlaybookTickKind));
            Assert.Equal(TacticRunStates.Failed, h.Runtime.Tactics.Get("run-dead")!.State);
            Assert.Equal("failed", h.Runtime.Tactics.Playbooks.GetRun("pbr-dead")!.State);
        }

        [Fact]
        public async Task APastTenseClaimInsideARun_ClosesItWithoutBreakingConsolidation()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var corpus = new CorpusBuilder(h.Stores);
            await corpus.PersonAsync("p-gil", "Gil");
            await corpus.ConversationAsync("dm-gil", "dm", "p-gil");
            long jan = Instant.FromUtc(new DateTime(2025, 1, 10, 12, 0, 0, DateTimeKind.Utc));
            long feb = Instant.FromUtc(new DateTime(2025, 2, 10, 12, 0, 0, DateTimeKind.Utc));
            long mar = Instant.FromUtc(new DateTime(2025, 3, 10, 12, 0, 0, DateTimeKind.Utc));
            var messages = new[]
            {
                (Id: await corpus.MessageAsync("p-gil", "dm-gil", jan, "I play guitar"), At: jan, Current: true),
                (Id: await corpus.MessageAsync("p-gil", "dm-gil", feb, "I used to play guitar"), At: feb, Current: false),
                (Id: await corpus.MessageAsync("p-gil", "dm-gil", mar, "I play guitar"), At: mar, Current: true),
            };
            await h.Stores.Intel.WriteAsync((c, tx) =>
            {
                int n = 0;
                foreach (var m in messages)
                {
                    var evidence = new[] { new ClaimEvidence("m:1", m.Id, 1, "guitar", "p-gil", m.At, false, "dm-gil", null, "discord", "dm", "import", "test", null) };
                    c.Exec(tx, """
                        INSERT INTO kn_claims(claim_id, run_id, person_id, slice_index, attribute, category, value_text, value_norm, polarity, source_kind, probability, detail_json,
                            evidence_json, agreement, verdict, asserted_at_ms, recorded_at_ms, source_seq, prompt_version)
                        VALUES($id,'run-1','p-gil',0,'hobby','interests','guitar','guitar','affirmed','self_disclosure',0.9,$d,$e,'both','verified',$t,$t,1,'test/1')
                        """, ("$id", "c-" + (++n)), ("$d", JsonSerializer.Serialize(new { isCurrent = m.Current }, KernelJson.Options)),
                        ("$e", JsonSerializer.Serialize(evidence, KernelJson.Options)), ("$t", m.At));
                }
            });
            var deduction = h.Module<DeductionModule>();
            await deduction.ExecuteAsync(h.Job("knowledge.deduction", DeductionModule.ConsolidateKind, "p-gil"));
            using var r = h.Stores.Intel.OpenRead();
            Assert.True(r.Scalar<long>(null, "SELECT COUNT(*) FROM assertions WHERE subject_id='p-gil' AND attribute='hobby'") > 0);
            // Said again in March, after "used to" in February: it still holds.
            Assert.Equal(0, r.Scalar<long>(null, "SELECT COUNT(*) FROM assertions WHERE subject_id='p-gil' AND attribute='hobby' AND retracted_at_ms IS NULL AND valid_to_latest_ms IS NOT NULL"));
        }

        [Fact]
        public async Task AFailedValueGrouping_IsNotStoredAsADecision()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var resolver = new ValueResolver(h.Kit);
            var values = new[] { ("london", "London"), ("london uk", "London UK") };
            // No handler: the provider call fails.
            try { await resolver.ResolveAsync("city", values, null, CancellationToken.None); }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { /* a failure may surface; what matters is what was stored */ }
            using (var c = h.Stores.Intel.OpenRead())
                Assert.Equal(0, c.Scalar<long>(null, "SELECT COUNT(*) FROM kn_value_groups"));
            h.Llm.On(ValueResolver.Purpose, _ => """{"groups":[{"canonical":"London","members":["London","London UK"]}]}""");
            var map = await resolver.ResolveAsync("city", values, null, CancellationToken.None);
            Assert.Equal(map["london"].Norm, map["london uk"].Norm);
            using (var c = h.Stores.Intel.OpenRead())
                Assert.Equal(2, c.Scalar<long>(null, "SELECT COUNT(*) FROM kn_value_groups"));
        }

        [Fact]
        public void Sharers_CountsEveryRowOfTheUrl_NotTheFirstFiveHundredOfItsHost()
        {
            using var c = new SqliteConnection("Data Source=:memory:");
            c.Open();
            c.Exec(null, "CREATE TABLE messages(message_id TEXT PRIMARY KEY, author_identity_id TEXT NOT NULL)");
            c.Exec(null, "CREATE TABLE message_embeds(message_id TEXT NOT NULL, idx INTEGER NOT NULL, url TEXT, PRIMARY KEY(message_id, idx))");
            int n = 0;
            void Embed(string author, string url)
            {
                string id = "m" + (++n);
                c.Exec(null, "INSERT INTO messages(message_id, author_identity_id) VALUES($m,$a)", ("$m", id), ("$a", author));
                c.Exec(null, "INSERT INTO message_embeds(message_id, idx, url) VALUES($m,0,$u)", ("$m", id), ("$u", url));
            }
            for (int i = 0; i < 2_600; i++) Embed("other" + (i % 50), "https://www.youtube.com/watch?v=video" + i);
            for (int i = 0; i < 6; i++) Embed("fan" + i, "https://youtube.com/watch?v=viral&utm_source=x");
            Embed("fan0", "https://youtube.com/watch?v=rare");
            Embed("fan1", "https://www.youtube.com/watch?v=rare");
            Assert.True(IdentityLinkEngine.Sharers(c, "youtube.com/watch?v=viral") > 3);
            Assert.Equal(2, IdentityLinkEngine.Sharers(c, "youtube.com/watch?v=rare"));
        }
    }
}
