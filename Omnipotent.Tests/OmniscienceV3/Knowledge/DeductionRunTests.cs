using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Knowledge.Evidence;
using Omnipotent.Services.OmniscienceV3.Knowledge.Prompting;
using Omnipotent.Services.OmniscienceV3.Knowledge.Store;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.Knowledge
{
    /// <summary>
    /// The extraction run as the server showed it on 19 Nov 2026, two days after launch: 141 calls, 87 of them cut off at
    /// exactly 12,000 output tokens (slices filled the model's 260,000-token window), jobs that read for hours and then
    /// failed on a later slice, over three hundred verified claims and not one fact. Invented people and text only.
    /// </summary>
    public class DeductionRunTests
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc));
        private const long Minute = 60_000L;

        private static bool IsCritic(string question) => question.Contains("sceptical reviewer", StringComparison.Ordinal);

        /// <summary>A model that finds "I live in X" in the subject's own messages, and a critic that agrees with every fact.</summary>
        private static void Wire(KnowledgeHarness h)
        {
            h.Llm.On("deduction.extract", call =>
            {
                if (IsCritic(call.Question))
                    return JsonSerializer.Serialize(new { verdicts = Regex.Matches(call.Question, @"^(f\d+):", RegexOptions.Multiline).Select(m => new { id = m.Groups[1].Value, verdict = "supported", reason = "stated" }) });
                var roster = FakeLlm.Roster(call.Prompt);
                string subject = roster["Dee Marsh"];
                var claims = new List<object>();
                foreach (var (reference, (handle, text)) in FakeLlm.EvidenceLines(call.Prompt))
                {
                    var m = Regex.Match(text, @"I live in (Town\d+)");
                    if (handle != subject || !m.Success) continue;
                    claims.Add(new
                    {
                        id = "c" + (claims.Count + 1).ToString(CultureInfo.InvariantCulture), subject, attribute = "city", value = m.Groups[1].Value, polarity = "affirmed",
                        modality = "literal", source_kind = "self_disclosure", speech_act = "statement", sincerity = "sincere",
                        evidence = new[] { new { @ref = reference, quote = m.Value } }, probability = 0.9,
                    });
                }
                return JsonSerializer.Serialize(new { claims });
            });
            h.Llm.On("deduction.values", call => JsonSerializer.Serialize(new
            {
                groups = Regex.Matches(call.Prompt, @"^- (.+)$", RegexOptions.Multiline).Select(m => m.Groups[1].Value.Trim()).Select(v => new { canonical = v, members = new[] { v } }),
            }));
            h.Llm.On("deduction.detective", _ => """{"inferences":[],"hypotheses":[]}""");
            h.Llm.On("deduction.hypothesis", _ => """{"outcome":"no_change","cites":[]}""");
        }

        /// <summary>One tracked person and a long private chat: a statement about where she lives every fortieth message.</summary>
        private static async Task SeedAsync(KnowledgeHarness h, int messages)
        {
            var corpus = new CorpusBuilder(h.Stores);
            await corpus.PersonAsync("me", "Klives", self: true);
            await corpus.PersonAsync("dee", "Dee Marsh", tier: "tracked");
            await corpus.ConversationAsync("discord:c-dee", "dm", "me", "dee");
            const string filler = "the weather has been all over the place again this week and nobody on the street can agree what to wear in the morning";
            for (int i = 0; i < messages; i++)
            {
                long at = Now - 400L * 86_400_000 + i * 20 * Minute;
                string text = i % 40 == 5 ? $"by the way I live in Town{i} now, moved last month" : $"{filler} ({i})";
                await corpus.MessageAsync(i % 3 == 0 ? "me" : "dee", "discord:c-dee", at, i % 3 == 0 ? $"right, {filler}" : text);
            }
        }

        private static async Task<List<string>> TurnAsync(KnowledgeHarness h)
        {
            while (await h.Runtime.Host.PumpChangesOnceAsync() > 0) { }
            await h.Runtime.Host.PlanOnceAsync();
            return await InquiryTests.DriveAsync(h);
        }

        private static List<LlmRequest> ExtractAsks(KnowledgeHarness h) =>
            h.Llm.Requests.Where(r => r.Purpose == "deduction.extract" && !IsCritic(r.Turns[^1].Content)).ToList();

        /// <summary>What a question carries ahead of the question itself: the job's context, which ends with the evidence.</summary>
        private static string Opening(LlmRequest request)
        {
            string text = request.Turns[^1].Content;
            return text[..(text.IndexOf(EvidenceRenderer.FenceClose, StringComparison.Ordinal) + EvidenceRenderer.FenceClose.Length)];
        }

        private static int Facts(KnowledgeHarness h) => h.Kit.Assertions.Query(new AssertionQuery
        {
            SubjectIds = new[] { "dee" }, AtMs = h.Clock.NowMs, Statuses = new[] { AssertionStatus.Accepted, AssertionStatus.Confirmed }, Limit = 500,
        }).Count(v => v.Record.Attribute == "city");

        [Fact]
        public async Task AJobReadsAsMuchAsTheWindowHolds_ASliceAtATime_OverOneContext()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            Wire(h);
            await SeedAsync(h, 900);

            var failures = await TurnAsync(h);
            Assert.True(failures.Count == 0, string.Join("\n", failures));

            var asks = ExtractAsks(h);
            // 900 messages are some 35,000 tokens, which the 260,000-token window holds: one job reads them all, as one
            // context that every question of the job carries. Until 29 Nov 2026 a job read four slices of its own, each a
            // prefix prefilled for its reading.
            string context = Opening(asks[0]);
            Assert.Equal(900, FakeLlm.EvidenceLines(context).Count);
            Assert.All(asks, a => Assert.Equal(context, Opening(a)));
            Assert.All(asks, a => Assert.Equal(asks[0].SessionKey, a.SessionKey));
            // What one reading writes claims for is still a slice sized to what can come back: filling the window, a reading's
            // answer could not fit under the output ceiling. The slices go through the context in order, each named by its
            // first and last reference, and together they are all of it.
            Assert.True(asks.Count >= 4, $"{asks.Count} readings");
            var ranges = asks.Select(a => FakeLlm.Focus(a.Turns[^1].Content) ?? throw new InvalidOperationException("a reading that names no slice")).ToList();
            Assert.Equal(1, ranges[0].First);
            for (int i = 1; i < ranges.Count; i++) Assert.Equal(ranges[i - 1].Last + 1, ranges[i].First);
            Assert.Equal(900, ranges[^1].Last);
            var estimator = new TokenEstimator();
            var lines = FakeLlm.EvidenceLines(context);
            Assert.All(ranges, r => Assert.InRange(lines.Where(l => EvidenceSlice.RefNumber(l.Key) >= r.First && EvidenceSlice.RefNumber(l.Key) <= r.Last).Sum(l => estimator.Estimate(l.Value.Text)), 500, 6_000));
            for (int i = 0; i < asks.Count; i++)
                Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"═══ PART {i + 1} of {asks.Count} · m:{ranges[i].First} to m:{ranges[i].Last} ═══"), context);

            // Every call says how hard to think, and its ceiling leaves room for that on top of the answer.
            Assert.All(asks, a => Assert.Equal("low", a.ReasoningEffort));
            Assert.All(asks, a => Assert.Equal(16_000 + 1_500, a.MaxOutputTokens));

            // The critic and consolidation's value groupings are questions of their own on the same session: the same context,
            // byte for byte, up to where the questions begin, and the same tool ahead of it, whichever schema each answers with.
            var requests = h.Llm.Requests.Where(r => r.SessionKey == asks[0].SessionKey).ToList();
            var critics = requests.Where(r => IsCritic(r.Turns[^1].Content)).ToList();
            var values = requests.Where(r => r.Purpose == "deduction.values").ToList();
            Assert.NotEmpty(critics);
            Assert.NotEmpty(values);
            Assert.Equal(0, h.Llm.Requests.Count(r => r.Purpose == "deduction.values" && r.SessionKey != asks[0].SessionKey));
            foreach (var r in requests)
            {
                Assert.Equal(context, Opening(r));
                Assert.Same(asks[0].SchemaFamily, r.SchemaFamily);
                Assert.True(r.Rewind && r.KeepSession);
                Assert.Equal("low", r.ReasoningEffort);
            }
            Assert.Equal(new[] { "emit_claims", "emit_verdicts", "emit_groups" }, asks[0].SchemaFamily!.Select(s => s.Name).ToArray());
            Assert.All(critics, c => Assert.Equal("emit_verdicts", c.OutputSchema!.Name));
            Assert.All(values, v => Assert.Equal("emit_groups", v.OutputSchema!.Name));
            // A critic carries the context and its own question, and nothing of the reading's answer.
            Assert.All(h.Llm.Calls.Where(c => IsCritic(c.Question)), c => { Assert.Equal(1, c.TurnInSession); Assert.DoesNotContain("\"claims\"", c.Prompt); });

            // What stays the same for the whole job comes first: the subject and what is known about them, then the roster
            // and the evidence.
            Assert.StartsWith("SUBJECT: ", context);
            Assert.True(context.IndexOf("KNOWN SO FAR ABOUT THE SUBJECT", StringComparison.Ordinal) < context.IndexOf("ROSTER (", StringComparison.Ordinal));
            Assert.True(context.IndexOf("ROSTER (", StringComparison.Ordinal) < context.IndexOf("EVIDENCE (", StringComparison.Ordinal));

            // Everything was read, and nothing is left for another job.
            using var intel = h.Stores.Intel.OpenRead();
            Assert.Equal(0L, intel.Scalar<long>(null, "SELECT pending FROM kn_person_state WHERE person_id='dee'"));
            Assert.Equal(0L, intel.Scalar<long>(null, "SELECT COUNT(*) FROM kn_evidence_queue WHERE person_id='dee'"));
            Assert.Equal(Statements(900), Claims(h));
            Assert.True(Facts(h) >= 1);
        }

        /// <summary>How many "I live in" statements of hers the seed wrote.</summary>
        private static long Statements(int messages) => Enumerable.Range(0, messages).Count(i => i % 40 == 5 && i % 3 != 0);

        /// <summary>The verified claims of where she lives: one per statement when every message was read exactly once.</summary>
        private static long Claims(KnowledgeHarness h)
        {
            using var intel = h.Stores.Intel.OpenRead();
            return intel.Scalar<long>(null, "SELECT COUNT(*) FROM kn_claims WHERE person_id='dee' AND verdict='verified' AND attribute='city'");
        }

        [Fact]
        public async Task ClaimsBecomeFactsAfterEverySlice_SoAJobThatFailsLaterLosesNothing()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            Wire(h);
            await SeedAsync(h, 900);
            int extractAsks = 0;
            h.Llm.Intercept = request =>
            {
                if (request.Purpose != "deduction.extract" || IsCritic(request.Turns[^1].Content)) return null;
                // The third slice meets an outage: the provider is unavailable.
                return ++extractAsks == 3 ? new LlmResult(false, null, null, LlmErrorKind.Other, "AIRouter request failed with status 502.", null, "fake-model", "fake", 0, 0, 0, 0, 1) : null;
            };

            var failures = await TurnAsync(h);

            // The job failed, and will be tried again...
            Assert.Contains(failures, f => f.StartsWith("knowledge.deduction/extract", StringComparison.Ordinal));
            using var intel = h.Stores.Intel.OpenRead();
            Assert.Equal(1L, intel.Scalar<long>(null, "SELECT COUNT(*) FROM jobs WHERE module_id='knowledge.deduction' AND kind='extract' AND state='queued'"));
            // ...but what the first two slices found is knowledge already. Before, facts were only made when the job
            // returned, so they stayed claims for as long as any later slice kept failing.
            Assert.True(intel.Scalar<long>(null, "SELECT COUNT(*) FROM kn_claims WHERE person_id='dee' AND verdict='verified'") >= 2);
            Assert.True(Facts(h) >= 1, "the slices read before the failure should have produced facts");
            // The run is closed as failed with what it managed, not left "running" for ever.
            var run = intel.Query(null, "SELECT outcome, slices, finished_at_ms FROM kn_extraction_runs WHERE person_id='dee'", r => (Outcome: r.GetString(0), Slices: r.GetInt32(1), Finished: r.GetInt64OrNull(2))).Single();
            Assert.Equal(("failed", 2), (run.Outcome, run.Slices));
            Assert.NotNull(run.Finished);

            // The retry reads on from where it stopped: nothing is read twice, and nothing is left out.
            h.Llm.Intercept = null;
            int before = ExtractAsks(h).Count;
            h.Clock.Advance(TimeSpan.FromMinutes(20));
            Assert.Empty(await TurnAsync(h));
            Assert.NotEmpty(ExtractAsks(h).Skip(before));
            Assert.Equal(Statements(900), Claims(h));
            Assert.Equal(1L, intel.Scalar<long>(null, "SELECT COUNT(*) FROM kn_extraction_runs WHERE person_id='dee' AND outcome='failed'"));
        }

        [Fact]
        public async Task AnAnswerCutOffBeforeItBegan_IsAskedAgainInHalves_OverTheSameContext()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            Wire(h);
            await SeedAsync(h, 300);
            int extractAsks = 0;
            h.Llm.Intercept = request =>
            {
                if (request.Purpose != "deduction.extract" || IsCritic(request.Turns[^1].Content)) return null;
                // The whole output ceiling went on thinking: finish_reason=length and no structured answer at all.
                return ++extractAsks == 1
                    ? new LlmResult(false, "", null, LlmErrorKind.NoStructuredOutput, "The model did not return the requested structured output.", "length", "fake-model", "fake", 9_000, 0, 17_500, 30_000, 1)
                    : null;
            };

            var failures = await TurnAsync(h);

            Assert.True(failures.Count == 0, string.Join("\n", failures));
            var asks = ExtractAsks(h);
            // Not asked again at the same size (it would be cut off again): its two halves are, each one more question over the
            // same context, so nothing is prefilled again. Until 29 Nov 2026 each half was rendered and prefilled anew.
            Assert.DoesNotContain(asks, a => a.Turns[^1].Content.Contains("could not be used", StringComparison.Ordinal));
            Assert.True(asks.Count >= 3);
            var (cut, first, second) = (FakeLlm.Focus(asks[0].Turns[^1].Content)!.Value, FakeLlm.Focus(asks[1].Turns[^1].Content)!.Value, FakeLlm.Focus(asks[2].Turns[^1].Content)!.Value);
            Assert.Equal((cut.First, cut.Last), (first.First, second.Last));
            Assert.Equal(first.Last + 1, second.First);
            Assert.Contains("of PART 1", asks[1].Turns[^1].Content);
            Assert.All(asks.Take(3), a => { Assert.Equal(asks[0].SessionKey, a.SessionKey); Assert.Equal(Opening(asks[0]), Opening(a)); });
            using var intel = h.Stores.Intel.OpenRead();
            Assert.Contains("\"splits\":1", intel.Scalar<string>(null, "SELECT rejections_json FROM kn_extraction_runs WHERE person_id='dee'"));
            Assert.Equal(Statements(300), Claims(h));
            Assert.True(Facts(h) >= 1);
        }
        /// <summary>
        /// A provider that keeps a prefix for a minute drops it while a two-minute answer is being written (NVIDIA, 19 to 23 Dec
        /// 2026). There a slice's reading is asked in pieces short enough to finish in time; everything after the reading
        /// still happens once per slice, and what is found is what one question finds.
        /// </summary>
        [Fact]
        public async Task WhereTheCacheIsShortLived_AReadingIsAskedInPieces_AndTheSliceStaysOneUnit()
        {
            async Task<(int Readings, int Critics, long Claims, long Slices, List<(int First, int Last)> Ranges)> RunAsync(int? answerTokens)
            {
                await using var h = await KnowledgeHarness.StartAsync(Now);
                Wire(h);
                h.Llm.AnswerTokens = answerTokens;
                await SeedAsync(h, 900);
                var failures = await TurnAsync(h);
                Assert.True(failures.Count == 0, string.Join("\n", failures));
                var asks = ExtractAsks(h);
                Assert.All(asks, a => { Assert.Equal(asks[0].SessionKey, a.SessionKey); Assert.Equal(Opening(asks[0]), Opening(a)); });
                using var intel = h.Stores.Intel.OpenRead();
                return (asks.Count, h.Llm.Requests.Count(r => r.Purpose == "deduction.extract" && IsCritic(r.Turns[^1].Content)), Claims(h),
                    intel.Scalar<long>(null, "SELECT slices FROM kn_extraction_runs WHERE person_id='dee'"), asks.Select(a => FakeLlm.Focus(a.Turns[^1].Content)!.Value).ToList());
            }

            var whole = await RunAsync(null);
            var pieces = await RunAsync(1_500);

            Assert.True(pieces.Readings >= 2 * whole.Readings, $"{pieces.Readings} against {whole.Readings} readings");
            Assert.Equal(whole.Critics, pieces.Critics);
            Assert.Equal(whole.Slices, pieces.Slices);
            Assert.Equal(Statements(900), whole.Claims);
            Assert.Equal(whole.Claims, pieces.Claims);
            // Every message is asked about once, in order.
            Assert.Equal(1, pieces.Ranges[0].First);
            for (int i = 1; i < pieces.Ranges.Count; i++) Assert.Equal(pieces.Ranges[i - 1].Last + 1, pieces.Ranges[i].First);
            Assert.Equal(900, pieces.Ranges[^1].Last);
        }

        [Fact]
        public async Task AnAnswerThatRunsAway_CostsOnlyItsOwnPiece()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            Wire(h);
            await SeedAsync(h, 900);
            h.Llm.AnswerTokens = 1_500;
            int n = 0;
            h.Llm.Intercept = request => request.Purpose != "deduction.extract" || IsCritic(request.Turns[^1].Content) || ++n != 3 ? null
                : new LlmResult(false, "", null, LlmErrorKind.Truncated, "cut off", "length", "fake-model", "fake", 9_000, 8_000, 4_500, 30_000, 1);

            var failures = await TurnAsync(h);

            Assert.True(failures.Count == 0, string.Join("\n", failures));
            var asks = ExtractAsks(h);
            // Twice what an answer may run to, and the room for thinking.
            Assert.All(asks, a => Assert.Equal(3_000 + 1_500, a.MaxOutputTokens));
            var r = asks.Select(a => FakeLlm.Focus(a.Turns[^1].Content)!.Value).ToList();
            // The question that opens the context is a short one: its answer waits for the whole context to be read.
            Assert.True(r[0].Last - r[0].First < r[1].Last - r[1].First);
            // The third was cut off: its halves are asked, and nothing before it again.
            Assert.Equal((r[2].First, r[2].Last), (r[3].First, r[4].Last));
            Assert.Equal(r[3].Last + 1, r[4].First);
            Assert.Equal(r[4].Last + 1, r[5].First);
            Assert.Equal(Statements(900), Claims(h));
            using var intel = h.Stores.Intel.OpenRead();
            Assert.Equal(0L, intel.Scalar<long>(null, "SELECT COUNT(*) FROM kn_evidence_queue WHERE person_id='dee'"));
        }

        /// <summary>One answer may be written for half an hour, and only a sign of progress keeps the job from being stopped as stuck.</summary>
        [Fact]
        public async Task EveryAnswerOfAReading_IsASignOfProgress()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            Wire(h);
            await SeedAsync(h, 300);
            int n = 0, signs = 0;
            var quiet = new List<int>(); // for each reading, the signs seen before it was asked
            h.Llm.Intercept = request =>
            {
                if (request.Purpose != "deduction.extract" || IsCritic(request.Turns[^1].Content)) return null;
                quiet.Add(signs);
                return ++n > 2 ? null : new LlmResult(false, "", null, LlmErrorKind.Truncated, "cut off", "length", "fake-model", "fake", 9_000, 8_000, 4_500, 30_000, 1);
            };
            await h.Runtime.Host.Jobs.EnqueueAsync(new JobRequest { ModuleId = "knowledge.deduction", Kind = "extract-under-test", Lane = Lane.Coordinator, Priority = 999 });
            var job = await h.Runtime.Host.Jobs.LeaseNextAsync(Lane.Coordinator, "test", TimeSpan.FromMinutes(10));
            await new ExtractionPipeline(h.Kit, new ClaimStore(h.Stores, h.Clock), new ExtractionOptions())
                .RunAsync("dee", new JobContext(job!, h.Clock, CancellationToken.None, _ => { signs++; return Task.FromResult(true); }));

            Assert.True(quiet.Count >= 5, $"{quiet.Count} readings");
            for (int i = 1; i < quiet.Count; i++) Assert.True(quiet[i] > quiet[i - 1], $"reading {i + 1} followed the one before it without a sign");
        }

        [Fact]
        public async Task WhenTheProviderServesNothingFromItsCache_TheJobStopsAfterASlice_AndTheRestWaits()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            Wire(h);
            await SeedAsync(h, 900);
            h.Llm.Uncached = true;
            // It did serve from its cache before (a provider that reports no cache figures is never held).
            using (var intel = h.Stores.Intel.OpenRead()) Assert.Equal(0L, intel.Scalar<long>(null, "SELECT COUNT(*) FROM llm_calls"));
            await h.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "INSERT INTO llm_calls(at_ms, module_id, purpose, provider, work_class, prompt_tokens, cached_tokens, outcome) VALUES($n, 'm', 'p', 'fake', 'Background', 1000, 900, 'ok')",
                ("$n", h.Clock.NowMs - 3_600_000)), CancellationToken.None);

            var failures = await TurnAsync(h);

            Assert.True(failures.Count == 0, string.Join("\n", failures));
            // The first question of a context is new to the provider; three more that got nothing back are what it takes to tell.
            Assert.InRange(h.Llm.Requests.Count(r => r.Purpose is "deduction.extract" or "deduction.values"), 4, 9);
            using (var intel = h.Stores.Intel.OpenRead())
            {
                Assert.Equal(1L, intel.Scalar<long>(null, "SELECT pending FROM kn_person_state WHERE person_id='dee'"));
                Assert.True(intel.Scalar<long>(null, "SELECT COUNT(*) FROM kn_evidence_queue WHERE person_id='dee'") > 0);
            }
            Assert.InRange(Claims(h), 1, Statements(900) - 1);
        }

        // ── the gateway's side of it ─────────────────────────────────────────────

        private sealed class ScriptedLlm : ILlmClient
        {
            public readonly List<LlmRequest> Requests = new();
            public readonly List<string> Ended = new();
            public readonly Queue<LlmResult> Answers = new();

            public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct)
            {
                Requests.Add(request);
                return Task.FromResult(Answers.Dequeue());
            }

            public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) =>
                Task.FromResult(new ModelContextInfo("fake", "fake-model", 260_000, 16_384, "test", null, 0, null));

            public void EndSession(string sessionKey) => Ended.Add(sessionKey);

            public static LlmResult Ok(string json) => new(true, json, json, LlmErrorKind.None, null, "tool_calls", "fake-model", "fake", 100, 0, 20, 400, 1);
            public static LlmResult Fail(LlmErrorKind kind, string? finish) => new(false, "", null, kind, "failed", finish, "fake-model", "fake", 100, 0, 0, 400, 1);
        }

        private sealed record Answer(List<string>? Items);

        private static async Task<(OmniLlm Llm, ScriptedLlm Client, OmniscienceStores Stores, string Root)> GatewayAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), "omniv3_llmshape_" + Guid.NewGuid().ToString("N"));
            var clock = new FixedClock(Now);
            var stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock);
            var client = new ScriptedLlm();
            return (new OmniLlm(client, stores.Intel, clock, new TokenEstimator()), client, stores, root);
        }

        private static async Task CloseAsync(OmniscienceStores stores, string root)
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        [Fact]
        public async Task EveryCall_SaysHowHardToThink_AndLeavesRoomForIt()
        {
            var (llm, _, stores, root) = await GatewayAsync();
            try
            {
                LlmRequest Request(int? max, string? effort = null) => new()
                {
                    Purpose = "p", SessionKey = "omniscience-bg-test", Turns = new[] { new LlmTurn("user", "q") }, MaxOutputTokens = max, ReasoningEffort = effort,
                };
                // A label or a line (links, watch rules, concepts, captions): thinking off. Their ceilings were sized for the
                // answer alone and the router's default "medium" thinking spent them: 10 of 10 link-filing calls came back cut off.
                Assert.Equal(("off", (int?)(1_550 + 256)), (llm.Shape(Request(1_550)).ReasoningEffort, llm.Shape(Request(1_550)).MaxOutputTokens));
                Assert.Equal(("off", (int?)(120 + 256)), (llm.Shape(Request(120)).ReasoningEffort, llm.Shape(Request(120)).MaxOutputTokens));
                // Longer answers think a little, with headroom on top of what the caller asked for the answer.
                Assert.Equal(("low", (int?)13_500), (llm.Shape(Request(12_000)).ReasoningEffort, llm.Shape(Request(12_000)).MaxOutputTokens));
                Assert.Equal(("low", (int?)null), (llm.Shape(Request(null)).ReasoningEffort, llm.Shape(Request(null)).MaxOutputTokens));
                // A caller that asks for more gets it, and the room for it.
                Assert.Equal(("medium", (int?)4_700), (llm.Shape(Request(700, "Medium")).ReasoningEffort, llm.Shape(Request(700, "Medium")).MaxOutputTokens));
                Assert.Equal(("high", (int?)14_000), (llm.Shape(Request(6_000, "high")).ReasoningEffort, llm.Shape(Request(6_000, "high")).MaxOutputTokens));
            }
            finally { await CloseAsync(stores, root); }
        }

        [Fact]
        public async Task AStructuredAsk_TreatsACutOffAsTruncation_AndSaysTheRequestAgainWhenItRetries()
        {
            var (llm, client, stores, root) = await GatewayAsync();
            try
            {
                var schema = StructuredLlm.Schema("emit", "items", """{"type":"object","properties":{"items":{"type":"array","items":{"type":"string"}}}}""");
                Func<Answer, string?> validate = a => a.Items == null ? "No items." : null;

                // Cut off before the answer began: one call, reported as truncated (the caller makes the request smaller).
                client.Answers.Enqueue(ScriptedLlm.Fail(LlmErrorKind.NoStructuredOutput, "length"));
                using (var s = llm.OpenSession("m", "p", "omniscience-bg-a", "system", "EVIDENCE one two three", AIRouterWorkClass.Background))
                {
                    var cut = await StructuredLlm.AskAsync(s, "List the items.", schema, 4_000, null, validate, default);
                    Assert.Equal((StructuredOutcome.Truncated, 1), (cut.Outcome, cut.Calls));
                    Assert.False(s.PrefixSent);
                }
                Assert.Contains("omniscience-bg-a", client.Ended);

                // No structured answer at all (not cut off): the session is started again, and the retry carries the
                // evidence and the request itself, not only "answer the same request again".
                client.Requests.Clear();
                client.Answers.Enqueue(ScriptedLlm.Fail(LlmErrorKind.NoStructuredOutput, "stop"));
                client.Answers.Enqueue(ScriptedLlm.Ok("""{"items":["a"]}"""));
                using (var s = llm.OpenSession("m", "p", "omniscience-bg-b", "system", "EVIDENCE one two three", AIRouterWorkClass.Background))
                {
                    var repaired = await StructuredLlm.AskAsync(s, "List the items.", schema, 4_000, null, validate, default);
                    Assert.Equal((StructuredOutcome.Repaired, 2), (repaired.Outcome, repaired.Calls));
                    string retry = client.Requests[1].Turns[^1].Content;
                    Assert.StartsWith("EVIDENCE one two three", retry);
                    Assert.Contains("List the items.", retry);
                    Assert.Contains("could not be used", retry);
                    Assert.True(s.PrefixSent);

                    // A follow-up after a success travels alone: the provider-side session holds the evidence and the
                    // answer it is about.
                    client.Answers.Enqueue(ScriptedLlm.Ok("""{"items":["b"]}"""));
                    await StructuredLlm.AskAsync(s, "And the rest?", schema, 4_000, null, validate, default, followUp: true);
                    Assert.Equal("And the rest?", client.Requests[2].Turns[^1].Content);
                    Assert.False(client.Requests[2].Rewind);

                    // A question of its own carries the evidence again (the provider has it cached) and starts from the
                    // system prompt, so none of the answers before it is sent back.
                    client.Answers.Enqueue(ScriptedLlm.Ok("""{"items":["c"]}"""));
                    await StructuredLlm.AskAsync(s, "List them again.", schema, 4_000, null, validate, default);
                    Assert.Equal("EVIDENCE one two three\n\nList them again.", client.Requests[3].Turns[^1].Content);
                    Assert.True(client.Requests[3].Rewind);
                }
            }
            finally { await CloseAsync(stores, root); }
        }
    }
}
