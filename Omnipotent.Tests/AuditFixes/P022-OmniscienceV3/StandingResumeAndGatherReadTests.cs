using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Events;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Knowledge;
using Omnipotent.Services.OmniscienceV3.Knowledge.Evidence;
using Omnipotent.Services.OmniscienceV3.Knowledge.Inquiry;
using Omnipotent.Services.OmniscienceV3.Knowledge.Policy;
using Omnipotent.Services.OmniscienceV3.Knowledge.Quality;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.Knowledge;

namespace Omnipotent.Tests.AuditFixes.P022_OmniscienceV3
{
    /// <summary>What a resumed standing evaluation has seen (I0206), and what the gather stage reads per message (I0204).</summary>
    public class StandingResumeAndGatherReadTests
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc));
        private const string Dee = "planted-dee";

        private static string[] Mentioning(IReadOnlyDictionary<string, string> dossier, string words) =>
            dossier.Where(kv => Regex.IsMatch(kv.Value, @"\b" + words + @"\b", RegexOptions.IgnoreCase)).Select(kv => kv.Key).ToArray();

        /// <summary>A standing question "Does Dee live in Glasgow?" (Yes until she says she left), re-evaluated at most every 6 h.</summary>
        private static async Task<(KnowledgeHarness H, InquiryModule Module, string Id, string Dm)> StandingAsync()
        {
            var h = await KnowledgeHarness.StartAsync(Now);
            var corpus = await PlantedFactCorpus.WriteAsync(h.Stores, Now);
            Wire(h);
            var input = new TacticInput(new[] { Selection.Of(SelectionKind.Person, new[] { Dee }) }, JsonSerializer.SerializeToElement(new { question = "Does Dee live in Glasgow?", minIntervalHours = 6 }));
            var (_, first, _) = await InquiryTests.RunAsync(h, "x14.standing_question", input);
            Assert.Equal(InquiryVerdict.Yes, first!.Verdict);
            h.Clock.Advance(TimeSpan.FromHours(7));
            return (h, h.Module<InquiryModule>(), first.StandingId!, corpus.Messages.First(m => m.AuthorPersonId == Dee && m.Text.Contains("Bristol")).ConversationId);
        }

        private static void Wire(KnowledgeHarness h) => new ScriptedInquirer
        {
            Understand = _ => new { restatement = "Does Dee Marsh live in Glasgow?", answer_type = "binary", subjects = new[] { new { person_id = Dee } } },
            Plan = new { facets = new[] { new { name = "home", kind = "direct", queries = new[] { "live in", "moved to", "Glasgow" }, counter_queries = Array.Empty<string>() } } },
            Pass = (_, dossier) => Mentioning(dossier, "left Glasgow") is { Length: > 0 } left
                ? new { answer = "no", probability = 0.1, evidence_for = left, evidence_against = Mentioning(dossier, "moved to Glasgow"), reasoning = "She has left." }
                : new { answer = "yes", probability = 0.9, evidence_for = Mentioning(dossier, "moved to Glasgow"), evidence_against = Array.Empty<string>(), reasoning = "She moved there." },
        }.Wire(h.Llm);

        private static async Task<string> EvaluateAsync(KnowledgeHarness h, InquiryModule module, string id) =>
            JsonSerializer.SerializeToElement(await module.EvaluateStandingAsync(id, h.Job("knowledge.inquiry", InquiryModule.StandingKind, id), force: false), KernelJson.Options)
                .GetProperty("outcome").GetString()!;

        /// <summary>A live message of Dee's; returns its place in the corpus's order of arrival.</summary>
        private static async Task<long> LiveAsync(KnowledgeHarness h, string conversation, string text)
        {
            string id = CorpusIds.Message("discord", "live-" + Guid.NewGuid().ToString("N")[..12]);
            long at = h.Clock.NowMs - 10_000, seq = 0;
            await h.Stores.Corpus.WriteAsync((c, tx) =>
            {
                seq = ChangeLog.Append(c, tx, at, ChangeKinds.MessageInsert, id, Dee, conversation, SourceKinds.Live);
                c.Exec(tx, """
                    INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                        first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                    VALUES($id,'discord',$pm,$c,$a,$t,0,$t,1,$x,'live','planted',0,$t,$seq)
                    """, ("$id", id), ("$pm", CorpusIds.Native(id)), ("$c", conversation), ("$a", PlantedFactCorpus.Identity(Dee)), ("$t", at), ("$x", text), ("$seq", seq));
                c.Exec(tx, "INSERT INTO message_versions(message_id, version, content, recorded_at_ms, source_id) VALUES($m,1,$x,$t,'planted')", ("$m", id), ("$x", text), ("$t", at));
            });
            return seq;
        }

        [Fact]
        public async Task AMessageAfterTheFailedAttempt_IsNotMarkedSeenByItsResume_AndIsEvaluatedNext()
        {
            var (h, module, id, dm) = await StandingAsync();
            await using var _h = h;
            long triggered = await LiveAsync(h, dm, "the flat in Glasgow is freezing today");
            h.Llm.On("inquiry.reason", _ => throw new FakeLlm.OutageException());
            await Assert.ThrowsAnyAsync<Exception>(() => EvaluateAsync(h, module, id));
            int planned = h.Llm.CountPurpose("inquiry.plan");

            // Two hours later the provider is back, and what she writes now is what triggers the job.
            Wire(h);
            h.Clock.Advance(TimeSpan.FromHours(2));
            long left = await LiveAsync(h, dm, "big news, I left Glasgow for good");
            Assert.Equal("evaluated", await EvaluateAsync(h, module, id));
            Assert.Equal(planned, h.Llm.CountPurpose("inquiry.plan")); // resumed, not started over
            var resumed = module.State(id)!;
            Assert.Equal("Yes", resumed.LastVerdict);
            Assert.InRange(resumed.LastSeq, triggered, left - 1);
            Assert.True(resumed.Pending);

            // The sweep takes it up again: held inside the interval, evaluated after it, and the flip is alerted.
            Assert.Equal("deferred", await EvaluateAsync(h, module, id));
            Assert.True(module.State(id)!.Pending);
            h.Clock.Advance(TimeSpan.FromHours(5));
            long before = h.Runtime.Host.Events.Bounds().LatestEver;
            Assert.Equal("evaluated", await EvaluateAsync(h, module, id));
            var after = module.State(id)!;
            Assert.Equal("No", after.LastVerdict);
            Assert.True(after.LastSeq >= left);
            Assert.False(after.Pending);
            Assert.Contains("standing_question.flip", Assert.Single(h.Runtime.Host.Events.Replay(before, 100), e => e.Topic == Topics.Alert).PayloadJson);
        }

        [Fact]
        public async Task AnAttemptThatFinishedNoStage_LooksAtEverythingWhenItIsRetried()
        {
            var (h, module, id, dm) = await StandingAsync();
            await using var _h = h;
            await LiveAsync(h, dm, "the flat in Glasgow is freezing today");
            h.Llm.On("inquiry.understand", _ => throw new FakeLlm.OutageException());
            await Assert.ThrowsAnyAsync<Exception>(() => EvaluateAsync(h, module, id));

            Wire(h);
            h.Clock.Advance(TimeSpan.FromHours(2));
            long left = await LiveAsync(h, dm, "big news, I left Glasgow for good");
            Assert.Equal("evaluated", await EvaluateAsync(h, module, id));
            var state = module.State(id)!;
            Assert.Equal(("No", false), (state.LastVerdict, state.Pending));
            Assert.True(state.LastSeq >= left);
        }

        // ── the gather stage's reads ─────────────────────────────────────────────

        private sealed class CountingModality : IModalityOracle
        {
            private readonly IModalityOracle inner;
            public int Singles, Batches;
            public CountingModality(IModalityOracle inner) => this.inner = inner;
            public ModalityOpinion? Get(string messageId, int version) { Interlocked.Increment(ref Singles); return inner.Get(messageId, version); }
            public IReadOnlyDictionary<string, ModalityOpinion> GetMany(IReadOnlyCollection<(string MessageId, int Version)> messages) { Interlocked.Increment(ref Batches); return inner.GetMany(messages); }
        }

        private sealed class CountingZones : IPersonZoneOracle
        {
            public int PerMessage;
            public readonly ConcurrentQueue<string> Resolved = new();
            public TimeZoneInfo? ZoneAt(string canonicalPersonId, long atMs) { Interlocked.Increment(ref PerMessage); return TimeZoneInfo.Utc; }
            public Func<long, TimeZoneInfo?> ZoneOf(string canonicalPersonId) { Resolved.Enqueue(canonicalPersonId); return _ => TimeZoneInfo.Utc; }
        }

        private sealed class CountingPolicy : IPolicyOracle
        {
            private readonly IPolicyOracle inner;
            public int Canonicals;
            public CountingPolicy(IPolicyOracle inner) => this.inner = inner;
            public AgeBand BandOf(string personId, long atMs) => inner.BandOf(personId, atMs);
            public string Canonical(string personId) { Canonicals++; return inner.Canonical(personId); }
        }

        [Fact]
        public async Task Gather_ReadsOpinionsInOneBatch_AndEachAuthorsZoneOnce()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            await PlantedFactCorpus.WriteAsync(h.Stores, Now);
            Wire(h);
            var fallback = new CountingModality(new LabelTableModalityOracle(h.Stores.Intel));
            var zones = new CountingZones();
            h.Kit.Modality = new ClassifierModalityOracle(h.Stores, fallback);
            h.Kit.Zones = zones;
            var input = new TacticInput(new[] { Selection.Of(SelectionKind.Person, new[] { Dee }) }, JsonSerializer.SerializeToElement(new { question = "Does Dee live in Glasgow?" }));
            var (_, report, _) = await InquiryTests.RunAsync(h, "x01.ask_yes_no", input);
            Assert.True(report!.Coverage.MessagesConsidered > 1);
            Assert.Equal((0, 1), (fallback.Singles, fallback.Batches));
            Assert.Equal(0, zones.PerMessage);
            Assert.NotEmpty(zones.Resolved);
            Assert.Equal(zones.Resolved.Distinct().Count(), zones.Resolved.Count);
        }

        [Fact]
        public async Task SelfZone_LooksThePersonUpOnce_ForAnyNumberOfInstants()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            await PlantedFactCorpus.WriteAsync(h.Stores, Now);
            var policy = new CountingPolicy(new OperatorPolicyOracle(h.Stores));
            IPersonZoneOracle oracle = new SelfZoneOracle(new CorpusReader(h.Stores, policy), () => TimeZoneInfo.Utc);
            var klives = oracle.ZoneOf("planted-klives");
            var dee = oracle.ZoneOf(Dee);
            for (int i = 0; i < 500; i++)
            {
                Assert.Equal(TimeZoneInfo.Utc, klives(Now - i));
                Assert.Null(dee(Now - i));
            }
            Assert.Equal(2, policy.Canonicals);
        }

        [Fact]
        public async Task LabelTable_ReadsManyMessages_AsItReadsEachAlone()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var oracle = new LabelTableModalityOracle(h.Stores.Intel);
            var asked = Enumerable.Range(0, 900).Select(i => ("m" + i, i % 7 == 0 ? 2 : 1)).ToList(); // more than one IN list
            await h.Stores.Intel.WriteAsync((c, tx) =>
            {
                void Label(string id, int version, string task, string label, double p, string model, long at, int abstained = 0) => c.Exec(tx, """
                    INSERT INTO labels(item_kind, item_id, item_version, task, label, probability, abstained, signals_json, model, model_version, as_of_ms, source_seq)
                    VALUES('message',$m,$v,$k,$l,$p,$a,'{}','test',$mv,$t,0)
                    """, ("$m", id), ("$v", version), ("$k", task), ("$l", label), ("$p", p), ("$a", abstained), ("$mv", model), ("$t", at));
                for (int i = 0; i < 900; i++)
                {
                    if (i % 3 == 0) Label("m" + i, 1, "modality", "joke", 0.9, "old", Now - 5);
                    if (i % 6 == 0) Label("m" + i, 1, "modality", "literal", 0.7, "new", Now, abstained: i % 12 == 0 ? 1 : 0);
                    if (i % 5 == 0) Label("m" + i, 1, "dialogue_act", "question", 0.8, "old", Now);
                }
            });
            var many = oracle.GetMany(asked);
            foreach (var (id, version) in asked) Assert.Equal(oracle.Get(id, version), many.GetValueOrDefault(id));
            Assert.False(many.ContainsKey("m0"));                       // labelled at version 1, asked about at version 2
            Assert.False(many.ContainsKey("m1"));                       // no label
            Assert.Equal("joke", many["m3"].Label);
            Assert.Equal("literal", many["m6"].Label);                  // the newest answer
            Assert.Equal("joke", many["m12"].Label);                    // the newest abstained
            Assert.Equal(0.8, many["m5"].QuestionProbability, 3);
        }
    }
}
