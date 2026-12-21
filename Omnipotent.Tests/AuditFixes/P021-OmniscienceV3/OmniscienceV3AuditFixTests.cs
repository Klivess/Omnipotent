using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Knowledge.Api;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Knowledge.Entities;
using Omnipotent.Services.OmniscienceV3.Knowledge.Plans;
using Omnipotent.Services.OmniscienceV3.Knowledge.Store;
using Omnipotent.Services.OmniscienceV3.Storage;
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

            // However the stored URL is written, the rows that normalise to the same address are found.
            foreach (string raw in new[]
                     {
                         "https://ja.wikipedia.org/wiki/\u65e5\u672c", "https://fr.wikipedia.org/wiki/Caf\u00e9 au lait", "http://files.example.org:8080/shared/list",
                         "https://example.org/search?q=\u65e5\u672c&page=2", "https://example.org/a/./b/../c", "https://example.org/%41bc%7Edef", "https://M\u00dcNCHEN.example/plan",
                         "http://127.0.0.1:9000/x",
                     })
            {
                for (int i = 0; i < 5; i++) Embed("sharer" + i, raw);
                Assert.True(IdentityLinkEngine.Sharers(c, IdentityLinkEngine.NormalizeUrl(raw)!) > 3, raw);
            }
        }

        [Fact]
        public async Task PlansList_ShowsOnlyPlansALiveFactStandsBehind()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            await h.Stores.Intel.WriteAsync((c, tx) =>
            {
                void Plan(string key, string owner, string status) => c.Exec(tx, """
                    INSERT INTO kn_plans(plan_id, kind, owner_person_id, involves_klives, klives_promised, title, all_day, firmness, status, assertion_id, natural_key, evidence_json,
                        created_at_ms, updated_at_ms, source_seq, said_at_ms)
                    VALUES($k,'plan',$o,0,0,$k,1,'firm',$s,'a-old',$k,'[]',$t,$t,1,$t)
                    """, ("$k", key), ("$o", owner), ("$s", status), ("$t", Now));
                void Fact(string key, string subject, string status = "accepted", bool retracted = false, string? change = null, string polarity = Polarity.Affirmed) => c.Exec(tx, """
                    INSERT INTO assertions(assertion_id, natural_key, subject_kind, subject_id, attribute, attr_class, value_json, recorded_at_ms, retracted_at_ms, status, module_id, module_version, source_seq)
                    VALUES($i,$k,'person',$p,'plan','Event',$v,$t,$r,$s,'knowledge.deduction',1,1)
                    """, ("$i", "a-" + key), ("$k", key), ("$p", subject), ("$t", Now), ("$r", retracted ? Now : null), ("$s", status),
                    ("$v", JsonSerializer.Serialize(new AssertionValue(key, key, polarity, Detail: change == null ? null : Params(new { planUpdates = new[] { new { change } } })), KernelJson.Options)));
                Plan("live", "p-bo", "undated"); // its fact has a newer id than the row
                Fact("live", "p-bo");
                Plan("merged-away", "p-al", "undated"); // p-al was merged into p-bo: the fact is retracted, the row stays as it was
                Fact("merged-away", "p-al", retracted: true);
                Plan("withdrawn", "p-bo", "cancelled"); // the projection's mark for a row whose fact has gone
                Fact("withdrawn", "p-bo", retracted: true);
                Plan("faded", "p-bo", "cancelled"); // still a fact, too weak to be a plan; nobody cancelled it
                Fact("faded", "p-bo", "proposed");
                Plan("rejected", "p-bo", "undated");
                Fact("rejected", "p-bo", "rejected");
                Plan("denied", "p-bo", "undated"); // "I am not going": the fact stands, the plan does not
                Fact("denied", "p-bo", polarity: Polarity.Negated);
                Plan("called-off", "p-bo", "cancelled");
                Fact("called-off", "p-bo", change: "cancelled");
            });
            List<string> Listed(string? status, int limit = 100)
            {
                var ids = new List<string>();
                string? cursor = null;
                do
                {
                    var (items, next) = KnowledgeRoutes.PlansPage(h.Runtime, h.Module<PlansModule>(), null, status, null, false, cursor, limit);
                    ids.AddRange(items.Select(i => i.PlanId));
                    cursor = next;
                } while (cursor != null);
                return ids;
            }
            Assert.Equal(new[] { "live" }, Listed(null));
            Assert.Equal(new[] { "called-off" }, Listed("cancelled"));
            Assert.Equal(new[] { "called-off" }, Listed("cancelled", limit: 1));
        }

        [Fact]
        public async Task Hypotheses_AreNotJudgedTwiceOnMessagesTheClassificationDrainHasNotReached()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var corpus = new CorpusBuilder(h.Stores);
            await corpus.PersonAsync("p-gil", "Gil");
            await corpus.ConversationAsync("dm-gil", "dm", "p-gil");
            string message = await corpus.MessageAsync("p-gil", "dm-gil", Now - 3_600_000, "thinking about guitar lessons");
            await h.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "CREATE TABLE classify_cursors(name TEXT PRIMARY KEY, seq INTEGER NOT NULL, updated_at_ms INTEGER NOT NULL)");
                c.Exec(tx, "INSERT INTO classify_cursors(name, seq, updated_at_ms) VALUES('drain',0,0)");
                c.Exec(tx, """
                    INSERT INTO kn_hypotheses(hypothesis_id, person_id, statement, derived_from_json, confirm_queries_json, refute_queries_json, probability, status, created_at_ms, expires_at_ms, source_seq)
                    VALUES('hy-1','p-gil','Gil plays the guitar','[]','["guitar"]','[]',0.4,'open',$t,$e,0)
                    """, ("$t", Now - 86_400_000), ("$e", Now + 86_400_000L * 30));
            });
            h.Kit.Encoder = new FakeEncoder();
            var detective = new Detective(h.Kit, DeductionModule.ModuleVersion);
            Task Watch() => detective.WatchAsync("p-gil", h.Job(subject: "p-gil"), new ReviewQueue(h.Stores, h.Clock), h.Kit.Corpus.MaxSeq());

            h.Llm.On("deduction.hypothesis", _ => null); // refused: nothing was judged
            await Watch();
            h.Llm.On("deduction.hypothesis", _ => """{"outcome":"no_change","cites":[]}""");
            int failed = h.Llm.CountPurpose("deduction.hypothesis");
            Assert.True(failed > 0);
            await Watch();
            await Watch();
            Assert.Equal(failed + 1, h.Llm.CountPurpose("deduction.hypothesis"));
            using (var c = h.Stores.Intel.OpenRead())
                Assert.Equal(0, c.Scalar<long>(null, "SELECT last_checked_seq FROM kn_hypotheses WHERE hypothesis_id='hy-1'")); // the drain has embedded nothing yet

            // An edited message is new evidence.
            await h.Stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE messages SET content='I play the guitar', current_version=2 WHERE message_id=$m", ("$m", message));
                c.Exec(tx, "INSERT INTO message_versions(message_id, version, content, recorded_at_ms, source_id) VALUES($m,2,'I play the guitar',$t,'test')", ("$m", message), ("$t", Now));
                ChangeLog.Append(c, tx, Now, ChangeKinds.MessageVersion, message, "p-gil", "dm-gil", SourceKinds.Import);
            });
            await Watch();
            Assert.Equal(failed + 2, h.Llm.CountPurpose("deduction.hypothesis"));
        }

        /// <summary>A verified "call me Ace" by the person themselves.</summary>
        private static VerifiedClaim Nickname(string person, string name) => new()
        {
            ClaimId = "c-" + person + name, RunId = "run-1", SliceIndex = 0, SubjectPersonId = person, Attribute = "nickname", Category = "identity", ValueText = name,
            ValueNorm = NaturalKeys.Normalize(name), NameKind = "nickname", Polarity = Polarity.Affirmed, Modality = Modality.Literal, SourceKind = ClaimSource.SelfDisclosure, Probability = 0.9,
            Evidence = new[] { new ClaimEvidence("m:1", "m-" + person, 1, "call me " + name, person, Now - 1_000, false, "dm-1", null, "discord", "dm", "import", "test", null) },
            AgreementKind = "both", AssertedAtMs = Now - 1_000, PromptVersion = "test/1",
        };

        private static string AliasReviewItem(string person, string name) =>
            ReviewQueue.ItemIdFor(ReviewKinds.Alias, NaturalKeys.Canonical(("a", NaturalKeys.Normalize(name)), ("s", "person:" + person), ("scope", "conversation:dm-1")));

        [Fact]
        public async Task AliasesOfAMergedAwayPerson_FollowTheClaimsToTheSurvivor_AndGoWithThem()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var corpus = new CorpusBuilder(h.Stores);
            await corpus.PersonAsync("p-old", "Olga");
            await corpus.PersonAsync("p-new", "Nora");
            var review = new ReviewQueue(h.Stores, h.Clock);
            var engine = new AliasEngine(h.Kit, review);
            string Status(string person, string name)
            {
                using var c = h.Stores.Intel.OpenRead();
                return c.Scalar<string>(null, "SELECT status FROM kn_aliases WHERE person_id=$p AND alias=$a", ("$p", person), ("$a", name)) ?? "none";
            }
            var claims = new[] { Nickname("p-old", "Ace"), Nickname("p-old", "Zed"), Nickname("p-old", "Kit") };
            await engine.RebuildAsync("p-old", claims, 1, CancellationToken.None);
            Assert.Equal(("accepted", "accepted"), (Status("p-old", "Ace"), Status("p-old", "Zed")));
            // Klives decided two of them before the merge.
            foreach (var (name, verdict, status) in new[] { ("Zed", GoldVerdicts.Reject, "rejected"), ("Kit", GoldVerdicts.Confirm, "confirmed") })
            {
                await h.Kit.Gold.RecordAsync(GoldKinds.Alias, NaturalKeys.Canonical(("a", NaturalKeys.Normalize(name)), ("s", "person:p-old"), ("scope", "conversation:dm-1")), verdict, null, null, "tester");
                await h.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE kn_aliases SET status=$s WHERE alias=$a", ("$s", status), ("$a", name)));
            }

            await h.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "UPDATE person_canonical SET canonical_id='p-new' WHERE person_id='p-old'"));
            await engine.RebuildAsync("p-new", claims, 2, CancellationToken.None);
            Assert.Equal(("accepted", "retracted"), (Status("p-new", "Ace"), Status("p-old", "Ace")));
            Assert.Equal(ReviewStates.Resolved, review.Get(AliasReviewItem("p-old", "Ace"))!.State);
            Assert.Equal(ReviewStates.Open, review.Get(AliasReviewItem("p-new", "Ace"))!.State);
            // What he decided about them holds for the survivor, and his own rows stand.
            Assert.Equal(("rejected", "confirmed"), (Status("p-new", "Zed"), Status("p-new", "Kit")));
            Assert.Equal(("rejected", "confirmed"), (Status("p-old", "Zed"), Status("p-old", "Kit")));

            // The claim behind it is superseded: nobody is called that any more.
            await engine.RebuildAsync("p-new", claims[1..], 3, CancellationToken.None);
            Assert.Equal(("retracted", "retracted"), (Status("p-new", "Ace"), Status("p-old", "Ace")));

            // Unmerged and consolidated again, each side has its own names back.
            await h.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "UPDATE person_canonical SET canonical_id='p-old' WHERE person_id='p-old'"));
            await engine.RebuildAsync("p-old", claims, 4, CancellationToken.None);
            Assert.Equal("accepted", Status("p-old", "Ace"));
            Assert.Equal(ReviewStates.Open, review.Get(AliasReviewItem("p-old", "Ace"))!.State);
            // The survivor does not keep a name it was only confirmed under through the merge; the one he confirmed stays.
            await engine.RebuildAsync("p-new", Array.Empty<VerifiedClaim>(), 5, CancellationToken.None);
            Assert.Equal(("retracted", "confirmed"), (Status("p-new", "Kit"), Status("p-old", "Kit")));
            // His own confirmation also stands when no claim supports it any more.
            await engine.RebuildAsync("p-old", Array.Empty<VerifiedClaim>(), 6, CancellationToken.None);
            Assert.Equal(("retracted", "confirmed"), (Status("p-old", "Ace"), Status("p-old", "Kit")));
        }

        [Fact]
        public async Task AnAliasFoundAgain_IsOfferedForConfirmationAgain_UnlessKlivesClosedIt()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            await new CorpusBuilder(h.Stores).PersonAsync("p-gil", "Gil");
            var review = new ReviewQueue(h.Stores, h.Clock);
            var engine = new AliasEngine(h.Kit, review);
            var claims = new[] { Nickname("p-gil", "Ace") };
            string item = AliasReviewItem("p-gil", "Ace");
            await engine.RebuildAsync("p-gil", claims, 1, CancellationToken.None);
            Assert.Equal(ReviewStates.Open, review.Get(item)!.State);
            await engine.RebuildAsync("p-gil", Array.Empty<VerifiedClaim>(), 2, CancellationToken.None);
            Assert.Equal(ReviewStates.Resolved, review.Get(item)!.State);
            await engine.RebuildAsync("p-gil", claims, 3, CancellationToken.None);
            var reopened = review.Get(item)!;
            Assert.Equal((ReviewStates.Open, null, null, null), (reopened.State, reopened.Resolution, reopened.ResolvedAtMs, reopened.Actor));

            foreach (string state in new[] { ReviewStates.Dismissed, ReviewStates.Resolved })
            {
                await h.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE kn_review_items SET state='open' WHERE item_id=$i", ("$i", item)));
                await review.ResolveAsync(item, state, "not now", "Klives (1)", CancellationToken.None);
                await engine.RebuildAsync("p-gil", Array.Empty<VerifiedClaim>(), 4, CancellationToken.None);
                await engine.RebuildAsync("p-gil", claims, 5, CancellationToken.None);
                Assert.Equal(state, review.Get(item)!.State);
            }
        }
    }
}
