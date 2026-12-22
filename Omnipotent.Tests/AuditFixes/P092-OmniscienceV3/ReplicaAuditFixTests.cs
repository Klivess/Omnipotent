using System.Net;
using System.Net.Sockets;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Replica;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.Replica;
using ReplicaRoutes = Omnipotent.Services.OmniscienceV3.Replica.ReplicaRoutes;

namespace Omnipotent.Tests.AuditFixes.P092OmniscienceV3
{
    public class ReplicaAuditFixTests
    {
        private static Task<long> MaintenanceAsync(ReplicaHarness h) =>
            h.Runtime.Host.Jobs.EnqueueAsync(new JobRequest { ModuleId = ReplicaSchema.ModuleId, Kind = ReplicaModule.KindMaintenance, Lane = Lane.Cpu });

        private static IndexResult Index(ReplicaHarness h, string person)
        {
            using var corpus = h.Runtime.Stores.Corpus.OpenRead();
            return new ReplicaIndexer(corpus, (_, _) => (TimeZoneInfo.Utc, "test")).Build(People.Resolve(corpus, person)!, new IndexOptions());
        }

        // ── I0280 / I0281: the index ─────────────────────────────────────────────

        [Fact]
        public async Task Index_LateRepliesOfALongBusySession_KeepWhatTheyAnswered()
        {
            await using var h = await ReplicaHarness.StartAsync();
            const string conv = "discord:busy";
            long start = Personas.End + 86_400_000L;
            await h.Runtime.Stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "INSERT INTO conversations(conversation_id, platform, kind, guild_id, title, first_seen_ms) VALUES($c,'discord','guild_text','discord:777','busy',$f)", ("$c", conv), ("$f", start));
                long max = c.Scalar<long?>(tx, "SELECT MAX(order_key) FROM messages") ?? 0;
                var w = new Personas.Writer { C = c, Tx = tx, Now = h.Clock.NowMs, Snowflake = max };
                for (int i = 0; i < 6_000; i++)
                {
                    Personas.Post(w, conv, Personas.Bob, start + i * 2_000L, "line " + i);
                    if (i % 300 == 299) Personas.Post(w, conv, Personas.Lena, start + i * 2_000L + 1_000, "answer " + i);
                }
            });
            var pairs = Index(h, Personas.Lena).Pairs.Where(p => p.ConversationId == conv).ToList();
            Assert.Equal(20, pairs.Count);
            Assert.All(pairs, p =>
            {
                Assert.False(p.IsInitiation, p.ReplyText);
                Assert.Equal(new IndexOptions().MaxStimulusMessages, p.StimulusIds.Count);
                Assert.Equal(new IndexOptions().MaxContextMessages, p.ContextIds.Count);
                // The last line shown is the one right before the answer, one second earlier.
                Assert.EndsWith("line " + p.ReplyText["answer ".Length..], p.StimulusPlain);
                Assert.Equal(1_000L, p.LatencyMs);
            });
        }

        // ── I0282: the holdout ───────────────────────────────────────────────────

        [Theory]
        [InlineData(10)]
        [InlineData(15)]
        [InlineData(19)]
        public async Task Holdout_ASettingBelowTheUsualMinimum_IsTheTarget(int max)
        {
            await using var h = await ReplicaHarness.StartAsync();
            var pairs = Index(h, Personas.Lena).Pairs;
            Assert.True(pairs.Count(HoldoutPlanner.Eligible) >= 80);
            var splits = HoldoutPlanner.Assign(pairs, new HoldoutPlanner.Options(0.1, 20, max));
            Assert.Equal(max, splits.Values.Count(s => s is PairSplits.Tune or PairSplits.Test));
        }

        // ── I0283 / I0288: the assistant-voice house model ───────────────────────

        [Fact]
        public async Task AssistantVoice_NeverReadsSomeoneWhoseAnalysisIsOff_AndTheTrainedModelIsUsed()
        {
            await using var h = await ReplicaHarness.StartAsync();
            var s = h.R.Services;
            Assert.Null(s.AssistantVoice());
            await h.Runtime.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { Personas.Arthur }, h.Clock.NowMs));

            await h.Runtime.Host.Jobs.EnqueueAsync(new JobRequest { ModuleId = ReplicaSchema.ModuleId, Kind = AssistantVoiceTrainer.Kind, Lane = Lane.LlmBackground });
            await h.DrainAsync();

            string asked = string.Join("\n", h.Llm.Prompts("replica.assistant-teacher"));
            Assert.NotEmpty(asked);
            foreach (string his in new[] { "sensible plan", "thank you for asking", "rather unfortunate", "Certainly not before" }) Assert.DoesNotContain(his, asked);
            Assert.Contains("jajaja", asked); // the others' messages are still there
            Assert.NotNull(s.AssistantVoice());

            await h.TrainAsync(Personas.Lena);
            var chat = await h.R.Chat.CreateAsync(new ReplicaChatCreateRequest(Personas.Lena, Title: "test"), "tester", CancellationToken.None);
            await h.R.Chat.SendAsync(chat.ChatId, "hey how are you", "tester", CancellationToken.None);
            await h.DrainAsync();
            using var c = h.Runtime.Stores.Intel.OpenRead();
            Assert.True(c.Scalar<long>(null, "SELECT COUNT(*) FROM replica_generations WHERE chat_id=$c AND coverage_json LIKE '%assistant-voice%'", ("$c", chat.ChatId)) > 0);
        }

        // ── I0284: erasing a person ──────────────────────────────────────────────

        [Fact]
        public async Task ErasedPerson_LeavesNoCard_AndMaintenanceRemovesTheOnesLeftBefore()
        {
            await using var h = await ReplicaHarness.StartAsync();
            var cards = h.Runtime.Host.ReadModels;
            await h.R.Trainer.ComputeReadinessAsync(Personas.Lena, CancellationToken.None);
            await h.R.Trainer.ComputeReadinessAsync(Personas.Arthur, CancellationToken.None);
            var left = ReplicaCards.Build(h.R.Services, Personas.Lena)! with { PersonId = "p-gone" };
            await cards.PutAsync(ReplicaCards.ReadModelId, "p-gone", ReplicaCards.SchemaVersion, 0, 0, left);

            await h.Runtime.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM persons WHERE person_id=$p", ("$p", Personas.Lena)));
            await h.Runtime.Host.Jobs.EnqueueAsync(new JobRequest
            {
                ModuleId = ReplicaSchema.ModuleId, Kind = ReplicaModule.KindPersonChanged, SubjectKind = "person", SubjectId = Personas.Lena, Lane = Lane.Cpu,
            });
            await h.DrainAsync();
            Assert.Null(h.R.Services.Versions.Person(Personas.Lena));
            Assert.Null(cards.Get(ReplicaCards.ReadModelId, Personas.Lena));
            Assert.NotNull(cards.Get(ReplicaCards.ReadModelId, "p-gone"));

            await MaintenanceAsync(h);
            await h.DrainAsync();
            Assert.Null(cards.Get(ReplicaCards.ReadModelId, "p-gone"));
            Assert.NotNull(cards.Get(ReplicaCards.ReadModelId, Personas.Arthur));
        }

        // ── I0285: an encoder outage ─────────────────────────────────────────────

        [Fact]
        public async Task EncoderOutage_DoesNotRetrainEveryHour_AndTheVectorsComeOnceItAnswers()
        {
            await using var h = await ReplicaHarness.StartAsync();
            h.Encoder.Fail = true;
            var v1 = await h.TrainAsync(Personas.Arthur);
            Assert.Null(v1.EncoderModel);
            string? Serving() => h.R.Services.Versions.Person(Personas.Arthur)!.ServingVersionId;
            for (int hour = 0; hour < 30; hour += 3) // past the day after which a build is worth trying again
            {
                await MaintenanceAsync(h);
                await h.DrainAsync();
                Assert.Equal(v1.VersionId, Serving());
                Assert.False(h.R.Services.Versions.Person(Personas.Arthur)!.Stale);
                h.Clock.Advance(TimeSpan.FromHours(3));
            }
            h.Encoder.Fail = false;
            await MaintenanceAsync(h);
            await h.DrainAsync();
            Assert.NotEqual(v1.VersionId, Serving());
            Assert.Equal(h.R.Services.EncoderModel, h.R.Services.Versions.Version(Serving()!)!.EncoderModel);

            // A real change of encoder still retrains at the next look.
            string v2 = Serving()!;
            h.Encoder.ModelVersion = "2";
            await MaintenanceAsync(h);
            await h.DrainAsync();
            Assert.NotEqual(v2, Serving());
        }

        // ── I0289 / I0290 / I0291: group simulations ─────────────────────────────

        private static async Task<(ReplicaHarness H, string ChatId)> GroupAsync()
        {
            var h = await ReplicaHarness.StartAsync();
            await h.TrainAsync(Personas.Lena);
            await h.TrainAsync(Personas.Arthur);
            var (chat, _) = await h.R.Groups.CreateAsync(new[] { Personas.Lena, Personas.Arthur }, "where to go on Saturday", null, "tester", null, CancellationToken.None);
            return (h, chat.ChatId);
        }

        private static int Turns(ReplicaHarness h, string chatId) =>
            h.R.Chat.Chats.Lines(chatId).Where(l => l.Role == "assistant").Select(l => l.Meta.TurnId).Distinct().Count();

        private static JobRecord Job(ReplicaHarness h, string token) => h.Runtime.Host.Jobs.Query(new JobQuery { RunId = token }).Items.Single();

        [Fact]
        public async Task GroupAdvance_AskedAgainWhileOneRuns_IsAddedToItAndItsTokenIsReturned()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            string first = await h.R.Groups.AdvanceAsync(chatId, 2, CancellationToken.None);
            Assert.Equal(first, await h.R.Groups.AdvanceAsync(chatId, 1, CancellationToken.None)); // still queued

            // And once more while it is writing its second turn.
            bool asked = false;
            h.Llm.FailWhen = r =>
            {
                if (!asked && r.Purpose == "replica.compose" && Turns(h, chatId) == 1)
                {
                    asked = true;
                    Assert.Equal(first, h.R.Groups.AdvanceAsync(chatId, 2, CancellationToken.None).GetAwaiter().GetResult());
                }
                return false;
            };
            await h.DrainAsync();
            Assert.True(asked);
            Assert.Equal(5, Turns(h, chatId));
            Assert.Equal(JobStates.Succeeded, Job(h, first).State);

            string next = await h.R.Groups.AdvanceAsync(chatId, 1, CancellationToken.None);
            Assert.NotEqual(first, next);
            await h.DrainAsync();
            Assert.Equal(6, Turns(h, chatId));
        }

        [Fact]
        public async Task GroupAdvance_ThatHasNothingLeftToDo_TakesNoMoreTurns()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            var jobs = h.Runtime.Host.Jobs;
            string first = await h.R.Groups.AdvanceAsync(chatId, 2, CancellationToken.None);
            long id = Job(h, first).JobId;
            Assert.Contains("2", await jobs.PayloadOrCloseAsync(id, _ => false));
            Assert.Equal(first, await h.R.Groups.AdvanceAsync(chatId, 1, CancellationToken.None));
            await jobs.PayloadOrCloseAsync(id, _ => true);
            Assert.NotEqual(first, await h.R.Groups.AdvanceAsync(chatId, 1, CancellationToken.None));
        }

        /// <summary>Runs <paramref name="act"/> while the model writes the turn after the first <paramref name="written"/>.</summary>
        private static void DuringTurnAfter(ReplicaHarness h, string chatId, int written, Func<Task> act)
        {
            bool done = false;
            h.Llm.FailWhen = r =>
            {
                if (!done && r.Purpose == "replica.compose" && Turns(h, chatId) == written)
                {
                    done = true;
                    act().GetAwaiter().GetResult();
                }
                return false;
            };
        }

        [Fact]
        public async Task GroupAdvance_StoppedAfterAnotherRequestJoined_WritesOnlyWhatTheOtherAskedFor()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            var groups = h.R.Groups;
            string token = await groups.AdvanceAsync(chatId, 5, CancellationToken.None, "a");
            DuringTurnAfter(h, chatId, 2, async () =>
            {
                Assert.Equal(token, await groups.AdvanceAsync(chatId, 1, CancellationToken.None, "b"));
                await groups.LeaveAsync(chatId, token, "a", false, CancellationToken.None);
            });
            await h.DrainAsync();
            Assert.Equal(3, Turns(h, chatId));
            Assert.Equal(JobStates.Succeeded, Job(h, token).State);
        }

        [Fact]
        public async Task GroupAdvance_TheOneThatJoinedLeaves_TheFirstGetsAllItsTurns()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            var groups = h.R.Groups;
            string token = await groups.AdvanceAsync(chatId, 3, CancellationToken.None, "a");
            await groups.AdvanceAsync(chatId, 4, CancellationToken.None, "b");
            DuringTurnAfter(h, chatId, 1, () => groups.LeaveAsync(chatId, token, "b", false, CancellationToken.None));
            await h.DrainAsync();
            Assert.Equal(3, Turns(h, chatId));
            Assert.Equal(JobStates.Succeeded, Job(h, token).State);
        }

        [Fact]
        public async Task GroupAdvance_NobodyFollowsAnyMore_IsCancelledAndTheNextRequestGetsItsOwnRun()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            var groups = h.R.Groups;
            string token = await groups.AdvanceAsync(chatId, 5, CancellationToken.None, "a");
            await groups.AdvanceAsync(chatId, 5, CancellationToken.None, "b");
            await groups.LeaveAsync(chatId, token, "a", false, CancellationToken.None);
            Assert.Equal(JobStates.Queued, Job(h, token).State);
            DuringTurnAfter(h, chatId, 2, () => groups.LeaveAsync(chatId, token, "b", false, CancellationToken.None));
            await h.DrainAsync();
            Assert.Equal(JobStates.Cancelled, Job(h, token).State);
            Assert.Equal(3, Turns(h, chatId)); // the turn that was being written, and none after it

            Assert.NotEqual(token, await groups.AdvanceAsync(chatId, 1, CancellationToken.None, "c"));
            await h.DrainAsync();
            Assert.Equal(4, Turns(h, chatId));
        }

        [Fact]
        public async Task GroupAdvanceStreams_OneIsClosed_TheOtherGetsItsTurnAndDone()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            var host = new V3Host();
            host.Begin(h.Clock.NowMs);
            Assert.True(host.SetReady(h.Runtime, h.Clock.NowMs));
            var api = new Omnipotent.Services.KliveAPI.KliveAPI();
            await new ReplicaRoutes(host, new RouteRegistrar(api, () => Array.Empty<object>(), (_, _) => { })).RegisterAsync(CancellationToken.None);
            var advance = api.ControllerLookup["/omniscience/v3/replica/groups/advance"].action;

            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            async Task<(HttpResponseMessage Response, StreamReader Lines, Task Served)> OpenAsync(int turns)
            {
                var asked = client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/"), HttpCompletionOption.ResponseHeadersRead);
                var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var served = Task.Run(() => advance(new Omnipotent.Services.KliveAPI.KliveAPI.UserRequest
                {
                    context = context, req = context.Request, userMessageContent = $$"""{"chatId":"{{chatId}}","turns":{{turns}}}""",
                }));
                var response = await asked.WaitAsync(TimeSpan.FromSeconds(10));
                var lines = new StreamReader(await response.Content.ReadAsStreamAsync());
                Assert.Contains("accepted", await lines.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
                return (response, lines, served);
            }

            var first = await OpenAsync(5);
            var second = await OpenAsync(1);
            first.Response.Dispose(); // Stop: the server notices when it next writes
            await first.Served.WaitAsync(TimeSpan.FromSeconds(40));
            await h.DrainAsync();
            Assert.Equal(1, Turns(h, chatId));
            string rest = await second.Lines.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(rest.Contains("\"message\"") && rest.Contains("\"done\""), rest);
            await second.Served.WaitAsync(TimeSpan.FromSeconds(10));
            second.Response.Dispose();
        }

        [Fact]
        public async Task GroupAdvance_Retried_WritesOnlyTheTurnsThatAreMissing()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            string token = await h.R.Groups.AdvanceAsync(chatId, 5, CancellationToken.None);
            h.Llm.FailWhen = r => r.Purpose == "replica.compose" && Turns(h, chatId) == 3 && Job(h, token).Attempts == 1;
            await h.DrainAsync();
            Assert.Equal(2, Job(h, token).Attempts);
            Assert.Equal(JobStates.Succeeded, Job(h, token).State);
            Assert.Equal(5, Turns(h, chatId));
        }

        [Fact]
        public async Task GroupSimulation_LearnsTurnTakingOncePerChatForAWhile()
        {
            var (h, chatId) = await GroupAsync();
            await using var _ = h;
            var chat = h.R.Chat.Chats.Get(chatId)!;
            var model = h.R.Groups.ModelOf(chat);
            Assert.Same(model, h.R.Groups.ModelOf(chat));
            await h.R.Groups.RunTurnsAsync(chat, 1, "test", null, CancellationToken.None);
            Assert.Same(model, h.R.Groups.ModelOf(chat));
            h.Clock.Advance(TimeSpan.FromHours(1));
            Assert.NotSame(model, h.R.Groups.ModelOf(chat));
        }

        // ── I0286 / I0287: the routes ────────────────────────────────────────────

        [Fact]
        public async Task PersonsPage_FilteredByStatus_IsFullOrTheLast()
        {
            await using var h = await ReplicaHarness.StartAsync();
            var cards = h.Runtime.Host.ReadModels;
            await h.R.Trainer.ComputeReadinessAsync(Personas.Lena, CancellationToken.None);
            var one = ReplicaCards.Build(h.R.Services, Personas.Lena)!;
            await cards.DeleteAsync(ReplicaCards.ReadModelId, Personas.Lena);
            for (int i = 0; i < 230; i++)
                await cards.PutAsync(ReplicaCards.ReadModelId, $"x{i:000}", ReplicaCards.SchemaVersion, 0, 0, one with { PersonId = $"x{i:000}", Status = i % 100 == 99 || i >= 228 ? PersonStatus.Ready : PersonStatus.None });

            var first = ReplicaRoutes.PersonsPage(cards, PersonStatus.Ready, null, 3);
            Assert.Equal(new[] { "x099", "x199", "x228" }, first.Items.Select(p => p.PersonId));
            Assert.NotNull(first.NextCursor);
            var second = ReplicaRoutes.PersonsPage(cards, PersonStatus.Ready, first.NextCursor, 3);
            Assert.Equal("x229", Assert.Single(second.Items).PersonId);
            Assert.Null(second.NextCursor);
            Assert.Empty(ReplicaRoutes.PersonsPage(cards, PersonStatus.Failed, null, 50).Items);

            var all = new List<string>();
            string? cursor = null;
            do
            {
                var page = ReplicaRoutes.PersonsPage(cards, null, cursor, 46);
                Assert.Equal(46, page.Items.Count);
                all.AddRange(page.Items.Select(p => p.PersonId));
                cursor = page.NextCursor;
            } while (cursor != null);
            Assert.Equal(Enumerable.Range(0, 230).Select(i => $"x{i:000}"), all);
        }

        [Fact]
        public async Task CountingAPersonsWriting_NeedsThePermissionToTrain()
        {
            await using var h = await ReplicaHarness.StartAsync(seed: false);
            var host = new V3Host();
            host.Begin(h.Clock.NowMs);
            Assert.True(host.SetReady(h.Runtime, h.Clock.NowMs));
            var api = new Omnipotent.Services.KliveAPI.KliveAPI();
            var registrar = new RouteRegistrar(api, () => Array.Empty<object>(), (m, e) => Assert.Fail(m + " " + e));
            await new ReplicaRoutes(host, registrar).RegisterAsync(CancellationToken.None);
            Assert.Equal(OmnisciencePerms.ReplicaTrain, api.ControllerLookup["/omniscience/v3/replica/readiness"].permission);
            Assert.Equal(OmnisciencePerms.ReplicaRead, api.ControllerLookup["/omniscience/v3/replica/persons"].permission);
        }
    }
}
