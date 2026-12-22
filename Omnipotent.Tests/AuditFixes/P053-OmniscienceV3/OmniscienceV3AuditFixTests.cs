using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Kernel.Explore;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Knowledge;
using Omnipotent.Services.OmniscienceV3.Knowledge.Store;
using Omnipotent.Services.OmniscienceV3.Knowledge.Tactics;
using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Modules.Briefs;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.Knowledge;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P053_OmniscienceV3
{
    public class OmniscienceV3AuditFixTests
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc));

        private static AssertionDraft Draft(string subject, long atMs, double probability = 0.8) => new()
        {
            SubjectKind = "person", SubjectId = subject, Attribute = "city", Value = new AssertionValue("Lisbon", "lisbon"),
            Status = AssertionStatus.Accepted, Probability = probability, Producer = Producers.Extract, ModuleVersion = 1, SourceSeq = 1,
            Evidence = new[] { new EvidenceRef("m-1", 1, EvidenceRoles.Support, "I live in Lisbon", 1) },
            Dims = new AssertionDims(atMs, atMs, subject, "discord", null, null, "c-1", "dm", 1, 1),
        };

        // ── the knowledge store ──────────────────────────────────────────────────

        [Fact]
        public async Task ARetractedFact_RedraftedWithItsFirstContent_IsLiveAgain_AndHistoryStillShowsTheGap()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var store = h.Kit.Assertions;
            var ids = new[] { "p-audit" };
            Task<ReconcileResult> Reconcile(params AssertionDraft[] drafts) => store.ReconcileAsync("test", Producers.Extract, "person", ids, drafts);
            long first = h.Clock.NowMs;
            Assert.Equal(1, (await Reconcile(Draft("p-audit", first))).Inserted);

            h.Clock.Advance(TimeSpan.FromHours(1));
            long supersededAt = h.Clock.NowMs;
            Assert.Equal(1, (await Reconcile(Draft("p-audit", first, 0.9))).Superseded);
            h.Clock.Advance(TimeSpan.FromHours(1));
            long retractedAt = h.Clock.NowMs;
            Assert.Equal(1, (await Reconcile()).Retracted);

            // Back, gone and back again in one instant: every version is a row of its own.
            h.Clock.Advance(TimeSpan.FromHours(1));
            for (int i = 0; i < 2; i++)
            {
                Assert.Equal(1, (await Reconcile(Draft("p-audit", first))).Inserted);
                if (i == 0) Assert.Equal(1, (await Reconcile()).Retracted);
            }

            double? Believed(long t, KnowledgeMode mode = KnowledgeMode.AsKnownAt) =>
                store.Query(new AssertionQuery { SubjectIds = ids, AtMs = t, Mode = mode, Statuses = new[] { AssertionStatus.Accepted } }).SingleOrDefault()?.Record.Probability;
            Assert.Equal(0.8, Believed(h.Clock.NowMs, KnowledgeMode.Current));
            Assert.Equal(0.8, Believed(h.Clock.NowMs));
            Assert.Null(Believed(first - 1));
            Assert.Equal(0.8, Believed(supersededAt - 1));
            Assert.Equal(0.9, Believed(supersededAt));
            Assert.Null(Believed(retractedAt));

            string live = store.Query(new AssertionQuery { SubjectIds = ids, AtMs = h.Clock.NowMs }).Single().Record.AssertionId;
            Assert.Equal(store.Evidence(live), store.Evidence(new[] { live, "absent" })[live]);
        }

        [Fact]
        public async Task AsKnownAt_SeeksTheLiveAndTheLaterDeadVersions_NotEveryVersion()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            using var c = h.Stores.Intel.OpenRead();
            var plan = c.Query(null, "EXPLAIN QUERY PLAN " + AssertionStore.KnownAtSql, r => r.GetString(3), ("$k", "person"), ("$s", "p-a"), ("$t", Now));
            Assert.Contains(plan, p => p.Contains("ix_assertions_current"));
            Assert.Contains(plan, p => p.Contains("ix_kn_assertions_superseded") && p.Contains("superseded_at_ms>?"));
            Assert.Contains(plan, p => p.Contains("ix_kn_assertions_retracted") && p.Contains("retracted_at_ms>?"));
            Assert.DoesNotContain(plan, p => p.Contains("ix_kn_assertions_subject_recorded"));
        }

        // ── tactics ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task NewestInRange_ReadsTheRecentEndOfABusyConversation()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var b = new CorpusBuilder(h.Stores);
            await b.PersonAsync("p-a", "Ann");
            await b.PersonAsync("p-c", "Cy");
            await b.ConversationAsync("conv-busy", "guild_text", "p-a", "p-c");
            long start = Now - 10 * 86_400_000L;
            string early = await b.MessageAsync("p-a", "conv-busy", start - 1, "before the period");
            string mine = await b.MessageAsync("p-a", "conv-busy", start, "the first one");
            for (int i = 1; i <= 30; i++) await b.MessageAsync("p-c", "conv-busy", start + i * 60_000L, "noise " + i);
            string late = await b.MessageAsync("p-a", "conv-busy", start + 40 * 60_000L, "the recent one");

            var hers = ReasoningTactics.NewestInRange(h.Kit, "conv-busy", start, Now, 5, new[] { CorpusBuilder.Identity("p-a") });
            Assert.Equal(new[] { mine, late }, hers.Select(m => m.MessageId)); // however much the others wrote in between
            Assert.DoesNotContain(early, hers.Select(m => m.MessageId));

            var newest = ReasoningTactics.NewestInRange(h.Kit, "conv-busy", start, Now, 3);
            Assert.Equal(new[] { "noise 29", "noise 30", "the recent one" }, newest.Select(m => m.Content));
        }

        [Fact]
        public async Task X15_TheCitationCheck_IsShownTheCitedMessages_AndOnlyWhatItConfirmsIsVerified()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var b = new CorpusBuilder(h.Stores);
            await b.PersonAsync("p-a", "Ann");
            await b.ConversationAsync("conv", "guild_text", "p-a");
            await b.MessageAsync("p-a", "conv", Now - 86_400_000L, "I started as a nurse at the harbour clinic");
            int step = 0;
            string? checkedText = null;
            Func<string, string?> verdict = _ => null;
            h.Llm.On("inquiry.research", c =>
            {
                if (c.Question.Contains("For each citation", StringComparison.Ordinal))
                {
                    checkedText = c.Question;
                    return verdict(Regex.Match(c.Question, @"^(E\d+) — ", RegexOptions.Multiline).Groups[1].Value);
                }
                return step++ == 0
                    ? JsonSerializer.Serialize(new { action = "search", query = "nurse clinic" })
                    : JsonSerializer.Serialize(new { action = "answer", answer = "Ann is a nurse.", cites = new[] { "E1" }, confidence = 0.9 });
            });
            async Task<JsonElement> AskAsync()
            {
                step = 0;
                var (_, _, outputs) = await InquiryTests.RunAsync(h, "x15.ask_corpus", new TacticInput(Array.Empty<Selection>(), JsonSerializer.SerializeToElement(new { question = "What is Ann's job?" })));
                return outputs.Single(o => o.Kind == TacticOutputKind.Answer).Data!.Value;
            }

            verdict = id => JsonSerializer.Serialize(new { checks = new[] { new { id, supports = true } } });
            var confirmed = await AskAsync();
            Assert.Contains("harbour clinic", checkedText);
            Assert.Single(confirmed.GetProperty("citations").EnumerateArray());
            Assert.Equal(0.9, confirmed.GetProperty("confidence").GetDouble(), 3);

            foreach (var unproven in new Func<string, string?>[] { _ => null, _ => """{"checks":[]}""" }) // the check failed; it left the citation out
            {
                verdict = unproven;
                var answer = await AskAsync();
                Assert.Empty(answer.GetProperty("citations").EnumerateArray());
                Assert.Equal("E1", Assert.Single(answer.GetProperty("unverified").EnumerateArray()).GetString());
                Assert.True(answer.GetProperty("confidence").GetDouble() <= 0.3);
            }
        }

        /// <summary>Refuses as the Explore engine does when the caller may not read message records.</summary>
        private sealed class PermissionProbe : IExploreEngine
        {
            public Exception Failure { get; set; } = new InvalidOperationException("records were read");

            public Task<ExploreResult> QueryAsync(ExploreQuery query, Func<string, bool> mayReadPermission, CancellationToken ct) => throw new NotSupportedException();

            public Task<ExploreRecordsPage> RecordsAsync(ExploreRecordsRequest request, Func<string, bool> mayReadPermission, CancellationToken ct) =>
                throw (mayReadPermission("omniscience.messages.read") ? Failure : ApiException.Forbidden("Message-level records need the Messages permission."));
        }

        [Fact]
        public async Task X11_ReadsRecordsWithThePermissionsOfThePersonBehindTheRun()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            var live = h.Context;
            var module = new ModuleContext
            {
                Stores = live.Stores, Clock = live.Clock, Jobs = live.Jobs, Events = live.Events, Settings = live.Settings, Log = live.Log, LogError = live.LogError,
                ReadModels = live.ReadModels, Policy = live.Policy, Llm = live.Llm,
                ActorPermissions = actor => actor switch { "reader" => key => key == "omniscience.messages.read", "asker" => _ => false, _ => null },
            };
            var probe = new PermissionProbe();
            KnowledgeKit.For(module).Explore = probe;
            var input = new TacticInput(new[] { new Selection(SelectionKind.ExploreDrill, new[] { new SelectionItem("forged") }) });
            Task Run(string actor) => new ExplainMetricTactic().RunAsync(new TacticRunContext("run", input, actor, Now, module, p => p, CancellationToken.None,
                _ => Task.FromResult<string?>(null), (_, _) => Task.CompletedTask, _ => Task.CompletedTask));

            Assert.Equal("records were read", (await Assert.ThrowsAsync<InvalidOperationException>(() => Run("reader"))).Message);
            await Assert.ThrowsAsync<TacticRefusedException>(() => Run("asker"));

            // A playbook's step reads with the permissions of whoever last saved the playbook.
            async Task<string> SaveAsync(string? id, string actor) => (await h.Runtime.Tactics.Playbooks.SaveAsync(id, "Weekly", new PlaybookDefinition(new[]
            {
                new PlaybookStep("x11.explain_metric", null, new PlaybookStepInput(PlaybookStepInput.FromLiteral, Selections: input.Selections)),
            }), new PlaybookTrigger(PlaybookTriggerKind.Manual), true, actor)).Id;
            string weekly = await SaveAsync(null, "reader"), other = await SaveAsync(null, "asker");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("playbook:" + weekly));
            await Assert.ThrowsAsync<TacticRefusedException>(() => Run("playbook:" + other));
            await SaveAsync(weekly, "asker");
            await SaveAsync(other, "reader");
            await Assert.ThrowsAsync<TacticRefusedException>(() => Run("playbook:" + weekly));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("playbook:" + other));
            await Assert.ThrowsAsync<TacticRefusedException>(() => Run("playbook:unrecorded")); // nobody's permissions: only what the tactic needs

            // A slow or failed read is no refusal: it reaches the job, which tries the run again.
            foreach (var passing in new[] { new ApiException(HttpStatusCode.UnprocessableEntity, "too_slow", "The query took too long."), ApiException.BadRequest("The query could not run.") })
            {
                probe.Failure = passing;
                Assert.Same(passing, await Assert.ThrowsAsync<ApiException>(() => Run("reader")));
            }
        }

        [Theory]
        [InlineData("Klives (u-1)", "u-1")]
        [InlineData("A (b) (u-2)", "u-2")]
        [InlineData("playbook:x (u-1)", null)]
        [InlineData("schedule", null)]
        [InlineData("unknown", null)]
        public void AnActorNamesItsProfileOnlyWhenAPersonStartedTheRun(string actor, string? userId) => Assert.Equal(userId, ApiBody.ActorUserId(actor));

        [Fact]
        public async Task ASummaryOfAPeriod_ReadsTheNewestAndReportsTheRealTotal()
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            long t0 = h.Clock.NowMs;
            var ids = new List<string>();
            for (int i = 0; i < 25; i++) ids.Add(await h.PostAsync(SignalsHarness.General, SignalsHarness.Ana, "pizza number " + i));
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            foreach (var selections in new[]
                     {
                         new[] { Selection.Window(t0 - 1, h.Clock.NowMs) },
                         new[] { Selection.Of(SelectionKind.Conversation, new[] { SignalsHarness.General }), Selection.Window(t0 - 1, h.Clock.NowMs) },
                     })
            {
                string runId = await h.Runtime.Tactics.StartAsync(SummariseSelectionTactic.Key, new TacticInput(selections, JsonSerializer.SerializeToElement(new { maxMessages = 10 })), "tester");
                await h.Driver.RunUntilIdleAsync();
                h.Driver.AssertNoFailures();
                var report = JsonSerializer.Deserialize<List<TacticOutput>>(h.Runtime.Tactics.Get(runId)!.OutputsJson!, KernelJson.Options)![0].Data!.Value;
                Assert.Equal(25, report.GetProperty("messages").GetInt32());
                Assert.True(report.GetProperty("truncated").GetBoolean());
                string prompt = h.Llm.Requests.Last(r => r.Purpose == "briefs.summarise").Turns[^1].Content;
                Assert.Contains("pizza number 24", prompt);
                Assert.DoesNotContain("pizza number 14", prompt);
            }
        }

        // ── models and vectors ───────────────────────────────────────────────────

        [Fact]
        public void AFailedOnnxLoad_IsTriedAgainOnTheNextCall()
        {
            using var host = new OnnxRuntimeHost(1, preferDirectML: false, _ => { });
            string missing = Path.Combine(Path.GetTempPath(), "omniv3_missing_" + Guid.NewGuid().ToString("N") + ".onnx");
            var first = Record.Exception(() => host.Get(missing));
            var second = Record.Exception(() => host.Get(missing));
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.NotSame(first, second);
        }

        /// <summary>Serves one file; a range that starts at or past its end is answered 416, as Hugging Face does.</summary>
        private sealed class RangeServer(byte[] file) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                long from = request.Headers.Range?.Ranges.Single().From ?? 0;
                if (from > 0 && from >= file.Length)
                {
                    var none = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                    none.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(file.Length);
                    return Task.FromResult(none);
                }
                return Task.FromResult(new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(file[(int)from..]) });
            }
        }

        [Theory]
        [InlineData(0)]   // the whole file was there
        [InlineData(5)]   // longer than the file: not this file
        public async Task AModelPartFileAtOrPastTheEnd_DoesNotStopTheDownload(int extra)
        {
            string root = Path.Combine(Path.GetTempPath(), "omniv3_hub_" + Guid.NewGuid().ToString("N"));
            try
            {
                byte[] file = Enumerable.Range(0, 1000).Select(i => (byte)(i * 7)).ToArray();
                using var http = new HttpClient(new RangeServer(file));
                var hub = new ModelHub(root, http, new FixedClock(Now), _ => { });
                var artifact = new ModelArtifact("m", "model.bin", new Uri("https://models.test/model.bin"), Licence: "MIT", ExpectedSha256: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)));
                string path = hub.LocalPath(artifact);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path + ".part", file.Concat(new byte[extra]).ToArray());
                Assert.Equal(path, await hub.EnsureAsync(artifact));
                Assert.Equal(file, await File.ReadAllBytesAsync(path));
                Assert.False(File.Exists(path + ".part"));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public async Task AnIndexedSpace_StillFindsRowsNotFiledYet_AndProbesOnUntilItHasEnough()
        {
            string root = Path.Combine(Path.GetTempPath(), "omniv3_ivf_" + Guid.NewGuid().ToString("N"));
            var stores = await OmniscienceStores.OpenAsync(new StorePaths(root), new FixedClock(Now));
            try
            {
                var vectors = new VectorStore(stores.Vectors, new FixedClock(Now));
                await vectors.InitializeAsync();
                var rng = new Random(3);
                // Images are stored under their conversation, which sorts before or after the index's own keys.
                var items = Enumerable.Range(0, 400).Select(i => new VectorItem("i" + i, VectorMath.Normalized(Enumerable.Range(0, 16).Select(_ => (float)(rng.NextDouble() - 0.5)).ToArray()), 1,
                    (i % 2 == 0 ? "discord:" : "whatsapp:") + i % 7)).ToList();
                await vectors.UpsertAsync(VectorSpaces.Image, "clip", items);
                Assert.False(vectors.IndexDue(VectorSpaces.Image, "clip", 1_000));
                Assert.True(vectors.IndexDue(VectorSpaces.Image, "clip", 400));

                await vectors.TrainAsync(VectorSpaces.Image, "clip", lists: 20);
                foreach (var i in new[] { 10, 11 })
                    Assert.Equal("i" + i, vectors.Search(VectorSpaces.Image, "clip", items[i].Vector, 1, new VectorFilter(Probes: 1))[0].ItemId);

                Assert.True(vectors.IndexDue(VectorSpaces.Image, "clip", 400)); // built, but nothing is filed yet
                Assert.Equal(400, await vectors.BuildIndexAsync(VectorSpaces.Image, "clip"));
                Assert.False(vectors.IndexDue(VectorSpaces.Image, "clip", 400));
                Assert.Equal(1, vectors.Status(VectorSpaces.Image, "clip")!.ActiveVersion);
                Assert.Equal("i10", vectors.Search(VectorSpaces.Image, "clip", items[10].Vector, 1, new VectorFilter(Probes: 1))[0].ItemId);

                // Everything in the nearest list is refused: the search goes on to the next ones.
                string nearest = vectors.Get(VectorSpaces.Image, "clip", new[] { "i10" })["i10"].PartitionKey!;
                var refused = vectors.Page(VectorSpaces.Image, "clip", null, 1_000).Where(v => v.PartitionKey == nearest).Select(v => v.ItemId).ToHashSet();
                var hits = vectors.Search(VectorSpaces.Image, "clip", items[10].Vector, 5, new VectorFilter(Probes: 1, Accept: id => !refused.Contains(id)));
                Assert.Equal(5, hits.Count);
            }
            finally
            {
                await stores.DisposeAsync();
                try { Directory.Delete(root, true); }
                catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
            }
        }
    }
}
