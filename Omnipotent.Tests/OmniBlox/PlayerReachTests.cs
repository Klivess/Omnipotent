using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniBlox;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Omnipotent.Services.OmniBlox.Pipeline;
using Xunit;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// Whether players can join a public game. The first launched game (Oct 2026) went public with no maturity rating:
    /// Roblox answered ContextualPlayabilityUnrated / isPlayable false, nobody but the owner could open it for four days,
    /// and the studio called it live while its maintainer read the empty numbers as a slow start.
    /// </summary>
    public class PlayerReachTests
    {
        private static readonly CancellationToken None = CancellationToken.None;

        private static JObject Json(object view) => JObject.Parse(OmniBloxViews.Serialize(view));
        private static StudioStatus Status() => new("idle", null, true, null, null, null);

        /// <summary>A public game in experience 1001, launched a day ago.</summary>
        private static string SeedPublicGame(StudioHarness h, string id = "g-live")
        {
            h.Ctx.Store.Mutate(s =>
            {
                s.Games[id] = new GameDossier
                {
                    GameId = id,
                    WorkingTitle = "Pumpkin Patch",
                    Stage = GameStage.Live,
                    CreatedUtc = h.Now.AddDays(-3),
                    UpdatedUtc = h.Now,
                    StageEnteredUtc = h.Now.AddDays(-1),
                    Slot = new ExperienceSlot { UniverseId = 1001, PlaceId = 2002 },
                    Brief = new GameBrief { Title = "Pumpkin Patch", Genre = "Simulator", Pitch = "Squash pumpkins and sell the candy.", CoreLoop = "Squash, fill the bag, sell, upgrade." },
                    Store = new StorePage { Title = "Squash the Pumpkin Patch", Description = "Squash giant pumpkins, fill your bag and sell candy for coins.", Genre = "Simulator" },
                    Publish = new PublishRecord { IsPublic = true, WentPublicUtc = h.Now.AddDays(-1), FirstPublishedUtc = h.Now.AddDays(-1) },
                };
                s.Studio.SlotAssignments["1001:2002"] = id;
                s.MarkStudio();
                s.MarkGame(id);
            });
            return id;
        }

        private static List<OwnerTask> Open(StudioHarness h) => h.Ctx.Store.Read(s => s.Studio.OwnerTasks.Where(t => t.Status == OwnerTaskStatus.Open).Select(OmniBloxStore.Clone).ToList());

        [Fact]
        public void RobloxsAnswers_AsCapturedLive_ReadAsClosedAndOpen()
        {
            // multiget-playability-status as a signed-out visitor saw the unrated game and a joinable one (Oct 28 2026).
            Assert.False(PlayerReach.Interpret("ContextualPlayabilityUnrated", false));
            Assert.True(PlayerReach.Interpret("GuestProhibited", false));
            Assert.True(PlayerReach.Interpret("Playable", true));
            Assert.Null(PlayerReach.Interpret("SomethingRobloxAddsLater", false));
            Assert.Contains("maturity rating", PlayerReach.Why(new ReachRecord { Status = PlayerReach.Unrated, Playable = false }));
        }

        [Fact]
        public async Task TheClientReadsBothPublicEndpoints()
        {
            using var h = new StudioHarness(apiKey: false);
            h.Roblox.Playability = PlayerReach.Unrated;
            h.Roblox.Maturity = "unrated";
            var playability = Assert.Single(await h.Ctx.Public.GetPlayabilityAsync(new long[] { 1001 }, None));
            Assert.Equal((1001L, PlayerReach.Unrated, false), (playability.UniverseId, playability.Status, playability.IsPlayable));
            var rating = await h.Ctx.Public.GetMaturityAsync(1001, None);
            Assert.False(rating!.Rated);

            h.Roblox.Maturity = "minimal";
            Assert.True((await h.Ctx.Public.GetMaturityAsync(1001, None))!.Rated);
        }

        [Fact]
        public async Task AnUnratedPublicGame_IsFlaggedEverywhere_TheOwnerIsToldOnce_AndItClearsWhenTheOwnerAnswers()
        {
            using var h = new StudioHarness();
            string id = SeedPublicGame(h);
            h.Roblox.Playability = PlayerReach.Unrated;
            h.Roblox.Maturity = "unrated";

            var reach = await PlayerReach.CheckAsync(h.Ctx, id, None);
            Assert.False(reach!.Playable);
            Assert.Equal(PlayerReach.Unrated, h.Game(id).Publish.Reach!.Status);
            Assert.Equal(h.Game(id).Publish.WentPublicUtc, reach.SinceUtc); // never rated: closed since it went public

            // The owner: one Discord message, a questionnaire task that says what is at stake, an error on the dashboard.
            Assert.Contains("Nobody can play", Assert.Single(h.Alerts));
            var task = Assert.Single(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
            Assert.Contains("nobody can play", task.Title);
            Assert.Contains("no players at all", task.Detail);
            var overview = Json(OmniBloxViews.Overview(h.Ctx, Status()));
            var first = ((JArray)overview["Attention"]!)[0];
            Assert.Equal("error", (string)first["Level"]!);
            Assert.StartsWith("Nobody can play", (string)first["Title"]!);
            Assert.False((bool)overview["Games"]![0]!["Reach"]!["Playable"]!);
            Assert.Contains(h.Ctx.Store.Read(s => s.Events.ToList()), e => e.Kind == "reach.closed");

            // The agents read the numbers knowing why they are empty.
            Assert.Contains("PLAYERS CANNOT JOIN", AnalyticsSync.Describe(h.Game(id)));
            Assert.Contains("PLAYERS CANNOT JOIN", Briefing.Build(h.Game(id), h.Ctx, ""));

            // Checked again later: still closed, but no second message.
            h.Now += LiveWatch.ReachEvery;
            await PlayerReach.CheckAsync(h.Ctx, id, None);
            Assert.Single(h.Alerts);

            // The owner answers in the Creator Dashboard: the studio sees the rating, records it as theirs, and closes the task.
            h.Roblox.Maturity = "minimal";
            h.Roblox.Playability = "GuestProhibited";
            h.Now += LiveWatch.ReachEvery;
            reach = await PlayerReach.CheckAsync(h.Ctx, id, None);
            Assert.True(reach!.Playable);
            Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
            Assert.True(h.Game(id).Publish.Questionnaire is { Published: true, ByOwner: true });
            Assert.Contains(h.Ctx.Store.Read(s => s.Events.ToList()), e => e.Kind == "reach.open");
            Assert.DoesNotContain(((JArray)Json(OmniBloxViews.Overview(h.Ctx, Status()))["Attention"]!), a => ((string)a["Title"]!).StartsWith("Nobody can play"));
            Assert.Null(PlayerReach.Describe(h.Game(id)));

            // Housekeeping does not file the questionnaire task again for an answer the owner gave.
            await StorePageChores.SweepAsync(h.Ctx, None);
            Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
        }

        [Fact]
        public async Task RobloxUnreachable_KeepsWhatWasKnown_AndAlertsNobody()
        {
            using var h = new StudioHarness();
            string id = SeedPublicGame(h);
            await PlayerReach.CheckAsync(h.Ctx, id, None);
            Assert.True(h.Game(id).Publish.Reach!.Playable);

            h.Roblox.Playability = PlayerReach.Unrated;
            h.Roblox.ReachDown = true;
            h.Now += LiveWatch.ReachEvery;
            var reach = await PlayerReach.CheckAsync(h.Ctx, id, None);
            Assert.True(reach!.Playable);
            Assert.NotNull(reach.Error);
            Assert.Empty(h.Alerts);
        }

        [Fact]
        public async Task TheLaunchWaitsForAMaturityRating_BeforeGoingPublic()
        {
            using var h = new StudioHarness();
            await h.Harvester.RunOnceAsync(None);
            PipelineEndToEndTests.ScriptResearch(h.Llm);
            PipelineEndToEndTests.ScriptBuild(h);
            PipelineEndToEndTests.ScriptReview(h.Llm);
            await h.StepUntilAsync(() => h.Ctx.Store.Read(s => s.Games.Count) == 1 && h.OnlyGame().Stage == GameStage.Launch, 60);

            // No session to answer the questionnaire with, and Roblox shows the experience unrated.
            h.Roblox.Maturity = "unrated";
            PipelineEndToEndTests.ScriptMarketing(h.Llm);
            await h.StepUntilAsync(() => h.OnlyGame().WaitingReason?.Contains("maturity rating") == true, 60);
            var game = h.OnlyGame();
            Assert.False(game.Publish.IsPublic);
            Assert.Equal(GameStage.Launch, game.Stage);
            Assert.DoesNotContain(h.Roblox.Requests, r => r.Method == "PATCH" && r.Body.Contains("PUBLIC"));
            Assert.Contains("nobody can play", Assert.Single(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire).Title);

            // The owner answers it; the next attempt goes public, and the task closes by itself.
            h.Roblox.Maturity = "minimal";
            h.Now += Orchestrator.WaitRecheck;
            await h.StepUntilAsync(() => h.OnlyGame().Stage == GameStage.Live);
            game = h.OnlyGame();
            Assert.True(game.Publish.IsPublic);
            Assert.True(game.Publish.Reach!.Playable);
            Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
        }

        // ─────────────── the studio gets the rating itself ───────────────

        private static async Task<string> LaunchToTheRating(StudioHarness h)
        {
            await h.Harvester.RunOnceAsync(None);
            PipelineEndToEndTests.ScriptResearch(h.Llm);
            PipelineEndToEndTests.ScriptBuild(h);
            PipelineEndToEndTests.ScriptReview(h.Llm);
            await h.StepUntilAsync(() => h.Ctx.Store.Read(s => s.Games.Count) == 1 && h.OnlyGame().Stage == GameStage.Launch, 60);
            h.Roblox.Maturity = "unrated";
            PipelineEndToEndTests.ScriptMarketing(h.Llm);
            await h.StepUntilAsync(() => h.OnlyGame().WaitingReason?.Contains("maturity rating") == true, 60);
            return h.OnlyGame().GameId;
        }

        /// <summary>
        /// The live bug (Dec 2026): the answers were with Roblox, which rates them in its own time, and the owner had a
        /// task for 41 hours telling them to answer the questionnaire. There is nothing for the owner to do.
        /// </summary>
        [Fact]
        public async Task WhileRobloxRatesTheAnswers_TheOwnerIsNotAsked_AndTheGameGoesPublicByItself()
        {
            using var h = new StudioHarness(session: true);
            h.Roblox.PublishState = "pending";
            string id = await LaunchToTheRating(h);
            Assert.Contains("the studio sent Roblox the answers", h.Game(id).WaitingReason);
            Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);

            // The task an older studio left closes at the next look.
            h.Ctx.Store.Mutate(s => s.FileOwnerTask(OwnerTaskKind.Questionnaire, StorePageChores.QuestionnaireKey(id), "Answer the maturity questionnaire: nobody can play it until you do", "…", id, h.Now));
            h.Now += Orchestrator.WaitRecheck;
            for (int i = 0; i < 4; i++) await h.Orchestrator.StepAsync(None);
            Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
            Assert.Equal("pending", h.Game(id).Publish.Questionnaire!.RobloxState);
            Assert.False(h.Game(id).Publish.IsPublic);
            Assert.Single(h.Roblox.Published); // waited for, not sent again

            h.Roblox.Rate();
            h.Now += Orchestrator.WaitRecheck;
            await h.StepUntilAsync(() => h.OnlyGame().Stage == GameStage.Live);
            Assert.True(h.Game(id).Publish.IsPublic);
        }

        [Fact]
        public async Task ARatingRobloxTellsOnlyTheOwnersSession_IsEnoughToGoPublic()
        {
            using var h = new StudioHarness(session: true);
            h.Roblox.PublishState = "pending";
            h.Roblox.ShowsRatingPublicly = false; // a private experience still reads as unrated signed out
            string id = await LaunchToTheRating(h);
            h.Roblox.Rate();
            h.Now += Orchestrator.WaitRecheck;
            await h.StepUntilAsync(() => h.OnlyGame().Stage == GameStage.Live);
            Assert.True(h.Game(id).Publish.IsPublic);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // Roblox starts over on the refused request's own row
        public async Task RefusedAnswers_AreAnsweredAgain_AndOnlyAfterThreeTimesIsTheOwnerAsked(bool reusesRow)
        {
            using var h = new StudioHarness(session: true);
            string id = SeedPublicGame(h);
            h.Roblox.Maturity = "unrated";
            h.Roblox.Playability = PlayerReach.Unrated;
            h.Roblox.ReusesPublishRow = reusesRow;
            (h.Roblox.PublishState, h.Roblox.PublishError) = ("rejected", "Answers do not match the experience");

            async Task Pass()
            {
                h.Now += StorePageChores.MaxRetry;
                await PlayerReach.CheckAsync(h.Ctx, id, None);
                await StorePageChores.SweepAsync(h.Ctx, None);
            }
            await Pass(); // answered and sent
            Assert.Single(h.Roblox.Published);
            for (int sent = 1; sent < StorePageChores.MaxRefusals; sent++)
            {
                await Pass(); // refused
                Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
                await Pass(); // sent again
                Assert.Equal(sent + 1, h.Roblox.Published.Count);
                Assert.Contains("do not match the experience", string.Join("\n", h.Llm.QuestionnairePrompts[^1]));
            }
            await Pass();
            Assert.Contains("refused the answers 3 times", Assert.Single(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire).Detail);
            await Pass();
            Assert.Equal(StorePageChores.MaxRefusals, h.Roblox.Published.Count); // and nothing more is sent by itself
        }

        [Fact]
        public async Task AnswersRobloxNeverRecorded_AreSentAgain()
        {
            using var h = new StudioHarness(session: true);
            string id = SeedPublicGame(h);
            h.Roblox.Maturity = "unrated";
            h.Roblox.Playability = PlayerReach.Unrated;
            h.Roblox.PublishState = null;
            await PlayerReach.CheckAsync(h.Ctx, id, None);
            await StorePageChores.SweepAsync(h.Ctx, None);
            Assert.Single(h.Roblox.Published);

            h.Now += TimeSpan.FromMinutes(10); // it may still turn up
            await StorePageChores.SweepAsync(h.Ctx, None);
            Assert.True(h.Game(id).Publish.Questionnaire!.Published);

            h.Roblox.PublishState = "assigned";
            h.Now += StorePageChores.PublishGrace;
            await StorePageChores.SweepAsync(h.Ctx, None);
            Assert.False(h.Game(id).Publish.Questionnaire!.Published);
            h.Now += StorePageChores.FirstRetry;
            await StorePageChores.SweepAsync(h.Ctx, None);
            Assert.Equal(2, h.Roblox.Published.Count);
            Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
        }

        [Fact]
        public async Task ARatingThatTakesAWeek_IsTheOwnersToLookAt_WithoutSayingTheyMustAnswer()
        {
            using var h = new StudioHarness(session: true);
            string id = SeedPublicGame(h);
            h.Roblox.Maturity = "unrated";
            h.Roblox.PublishState = "pending";
            await PlayerReach.CheckAsync(h.Ctx, id, None);
            await StorePageChores.SweepAsync(h.Ctx, None);
            Assert.DoesNotContain(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);

            h.Now += StorePageChores.RatingOverdue;
            await PlayerReach.CheckAsync(h.Ctx, id, None);
            var task = Assert.Single(Open(h), t => t.Kind == OwnerTaskKind.Questionnaire);
            Assert.StartsWith("Roblox has not rated", task.Title);
            Assert.DoesNotContain("until this is answered", task.Detail);
            Assert.Contains("Content ratings page", task.Detail);
        }

        // ─────────────── abandoned games ───────────────

        /// <summary>Two games abandoned before abandoning closed their sign-offs left them in the inbox for seven weeks, with the studio off.</summary>
        [Fact]
        public async Task AbandonedGames_AskForNothing_EvenWithTheStudioOff()
        {
            using var h = new StudioHarness();
            h.Ctx.Settings.Enabled = false;
            h.Ctx.Store.Mutate(s =>
            {
                foreach (var (id, title, stage) in new[] { ("g-candy", "Candy Mountain Harvest", GameStage.Abandoned), ("g-build", "Lava Forest Obby", GameStage.Launch) })
                {
                    s.Games[id] = new GameDossier { GameId = id, WorkingTitle = title, Stage = stage, CreatedUtc = h.Now, UpdatedUtc = h.Now, StageEnteredUtc = h.Now };
                    s.FileOwnerTask(OwnerTaskKind.BuildSignoff, Approvals.SignoffKey(id), $"Play and sign off \"{title}\" (r20)", "…", id, h.Now);
                    s.FileOwnerTask(OwnerTaskKind.Questionnaire, StorePageChores.QuestionnaireKey(id), "Answer the maturity questionnaire", "…", id, h.Now);
                    s.Studio.Chores[StorePageChores.IconKey(id)] = new ChoreState { Failures = 3 };
                }
                s.FileOwnerTask(OwnerTaskKind.Other, StorePageChores.RetireKey(5), "Take \"VIP\" off sale", "…", "g-candy", h.Now);
                s.FileOwnerTask(OwnerTaskKind.ApiKey, "apikey", "Add a Roblox Open Cloud API key", "…", null, h.Now);
            });

            await new LiveWatch(h.Ctx).StepAsync(None);

            // A product still on sale has to come off whatever became of its game; the rest of its tasks are gone.
            Assert.Equal(StorePageChores.RetireKey(5), Assert.Single(Open(h), t => t.GameId == "g-candy").DedupeKey);
            Assert.Equal(2, Open(h).Count(t => t.GameId == "g-build"));
            Assert.Single(Open(h), t => t.GameId == null);
            Assert.Equal(new[] { StorePageChores.IconKey("g-build") }, h.Ctx.Store.Read(s => s.Studio.Chores.Keys.ToArray()));

            // Abandoning clears them at once, and a sign-off its tests were about to ask for is not asked.
            Orchestrator.Abandon(h.Ctx, "g-build", "not fun");
            Approvals.RequestSignoff(h.Ctx, "g-build");
            Assert.DoesNotContain(Open(h), t => t.GameId == "g-build");
            Assert.Null(h.Game("g-build").WaitingReason);
        }

        [Fact]
        public async Task TheWatchRunsWithTheStudioSwitchedOff()
        {
            using var h = new StudioHarness();
            string id = SeedPublicGame(h);
            h.Ctx.Settings.Enabled = false;
            h.Roblox.Playability = PlayerReach.Unrated;
            var watch = new LiveWatch(h.Ctx);

            await watch.StepAsync(None);
            var game = h.Game(id);
            Assert.False(game.Publish.Reach!.Playable);
            Assert.NotNull(game.Stats.LastSyncUtc);
            Assert.Single(h.Alerts);

            // Nothing is due a minute later; both run again once due.
            int requests = h.Roblox.Requests.Count;
            h.Now += TimeSpan.FromMinutes(1);
            await watch.StepAsync(None);
            Assert.Equal(requests, h.Roblox.Requests.Count);
            h.Now += LiveWatch.ReachEvery;
            await watch.StepAsync(None);
            Assert.Contains(h.Roblox.Requests.Skip(requests), r => r.Url.Contains("multiget-playability-status"));
        }

        [Fact]
        public async Task AMetricRobloxDoesNotServe_IsNoData_NotAnError_AndImpressionsAreRead()
        {
            using var h = new StudioHarness();
            string id = SeedPublicGame(h);
            h.Roblox.UnavailableMetrics.Add("PeakConcurrentPlayers"); // as the live game got on every sync

            string result = await h.Ctx.Analytics.SyncAsync(id, None);
            var game = h.Game(id);
            Assert.Null(game.Stats.LastSyncError);
            Assert.DoesNotContain("problems", result);
            var day = Assert.Single(game.Stats.Daily);
            Assert.Null(day.PeakConcurrent);
            Assert.Equal(5, day.Impressions);
            Assert.Equal(1.0, day.ClickThrough);
            Assert.Contains("impressions 5", AnalyticsSync.Describe(game));

            // A metric the game cannot do without is still an error.
            h.Roblox.UnavailableMetrics.Add("Visits");
            await h.Ctx.Analytics.SyncAsync(id, None);
            Assert.Contains("Visits", h.Game(id).Stats.LastSyncError);
        }

        // ─────────────── the dashboard's world results ───────────────

        [Fact]
        public async Task ConcurrentRequestsForOneWorldResult_ShareOneComputation()
        {
            var cache = new SingleFlightCache(TimeSpan.FromMinutes(10), 48, 2);
            var gate = new TaskCompletionSource();
            int builds = 0;
            object Build() { Interlocked.Increment(ref builds); gate.Task.Wait(); return new object(); }

            var waiting = Enumerable.Range(0, 8).Select(_ => cache.GetAsync("map|g1|abc", Build)).ToList();
            await Task.Delay(100);
            gate.SetResult();
            var results = await Task.WhenAll(waiting);
            Assert.Equal(1, builds);
            Assert.All(results, r => Assert.Same(results[0], r));
            Assert.Same(results[0], await cache.GetAsync("map|g1|abc", Build));
            Assert.Equal(1, builds);
        }

        [Fact]
        public async Task OnlyAFewWorldComputationsRunAtOnce()
        {
            var cache = new SingleFlightCache(TimeSpan.FromMinutes(10), 48, 2);
            var gate = new TaskCompletionSource();
            var entered = new SemaphoreSlim(0);
            int running = 0, peak = 0;
            object Build()
            {
                int now = Interlocked.Increment(ref running);
                lock (cache) peak = Math.Max(peak, now);
                entered.Release();
                gate.Task.Wait();
                Interlocked.Decrement(ref running);
                return new object();
            }

            var all = Enumerable.Range(0, 6).Select(i => cache.GetAsync("render|g1|" + i, Build)).ToList();
            try
            {
                // Both slots really building (a busy thread pool may take its time to start them) before the gate opens.
                for (int i = 0; i < 2; i++) Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30)), $"only {i} of 2 computations started");
                Assert.False(await entered.WaitAsync(200), "a third computation started");
                Assert.Equal(2, cache.Computing);
            }
            finally { gate.SetResult(); }
            await Task.WhenAll(all);
            Assert.Equal(2, peak);
        }

        [Fact]
        public async Task AFailedWorldComputation_IsNotKept()
        {
            var cache = new SingleFlightCache(TimeSpan.FromMinutes(10), 48, 2);
            int calls = 0;
            await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync<object>("map|g1|x", () => { calls++; throw new InvalidOperationException("the world is empty"); }));
            Assert.NotNull(await cache.GetAsync("map|g1|x", () => { calls++; return new object(); }));
            Assert.Equal(2, calls);
        }
    }
}
