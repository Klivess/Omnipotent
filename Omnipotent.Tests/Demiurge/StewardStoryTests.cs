using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

[Collection("DemiurgeSerial")]
public sealed class StewardStoryTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 0, 1];
    private readonly string root = Path.Combine(Path.GetTempPath(), "steward-story-tests", Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(root, true); } catch { } }

    private static PlanMilestone Stone(string id, MilestoneStatus status = MilestoneStatus.Pending, double? doneDaysAgo = null,
        string? target = null, int order = 0, params string[] after) => new()
    {
        ID = id, Title = "Title " + id, Status = status, Order = order, Target = target, DependsOn = after.ToList(),
        UpdatedAt = doneDaysAgo == null ? null : Now.AddDays(-doneDaysAgo.Value),
        Evidence = doneDaysAgo == null ? new() : [new PlanEvidence { Summary = "Proof.", RecordedAt = Now.AddDays(-doneDaysAgo.Value) }],
    };

    private static Dictionary<string, MilestoneTiming> Estimate(params PlanMilestone[] stones) =>
        StewardStoryTimeline.Estimate(stones, Now.AddDays(-12), Now.AddDays(-12), Now, running: true);

    // ── dates ──

    [Fact]
    public void FutureDatesFollowThePaceSoFar()
    {
        var t = Estimate(Stone("m1", MilestoneStatus.Done, 8, order: 1), Stone("m2", MilestoneStatus.Done, 4, order: 2), Stone("m3", order: 3), Stone("m4", order: 4));
        Assert.Equal(Now.AddDays(-8), t["m1"].ReachedAt);
        // Two in eight days, and four days since the last: the third is due about now, the fourth four days on.
        Assert.Equal("pace", t["m3"].Basis);
        Assert.InRange(t["m3"].ExpectedAt!.Value, Now, Now.AddDays(2));
        Assert.InRange((t["m4"].ExpectedAt - t["m3"].ExpectedAt)!.Value.TotalDays, 3.9, 4.1);
    }

    [Fact]
    public void NothingFinishedMeansNoInventedDates()
    {
        var t = Estimate(Stone("m1", MilestoneStatus.InProgress, order: 1), Stone("m2", order: 2));
        Assert.All(t.Values, x => Assert.Null(x.ExpectedAt));
    }

    [Fact]
    public void StalledWorkMovesDatesOutAndNeverIntoThePast()
    {
        var t = StewardStoryTimeline.Estimate([Stone("m1", MilestoneStatus.Done, 30, order: 1), Stone("m2", order: 2), Stone("m3", order: 3)],
            Now.AddDays(-31), Now.AddDays(-31), Now, true);
        Assert.True(t["m2"].ExpectedAt > Now.AddDays(5));
        Assert.True(t["m3"].ExpectedAt > t["m2"].ExpectedAt!.Value.AddDays(10));
    }

    [Fact]
    public void StatedDatesWin_PastOnesAreOverdue_AndDependentsNeverComeFirst()
    {
        var t = Estimate(Stone("m1", MilestoneStatus.Done, 2, order: 1), Stone("m2", target: "2027-01-10", order: 2),
            Stone("m3", target: "2026-12-10", order: 3), Stone("m4", order: 4, after: "m2"));
        Assert.Equal(("target", false), (t["m2"].Basis, t["m2"].Overdue));
        Assert.Equal(new DateTime(2027, 1, 10), t["m2"].ExpectedAt!.Value.Date);
        Assert.True(t["m3"].Overdue);
        Assert.True(t["m3"].ExpectedAt >= Now);
        Assert.True(t["m4"].ExpectedAt >= t["m2"].ExpectedAt);
    }

    [Fact]
    public void PausedStewardKeepsStatedDatesOnly()
    {
        var t = StewardStoryTimeline.Estimate([Stone("m1", MilestoneStatus.Done, 2), Stone("m2"), Stone("m3", target: "2027-01-10")],
            Now.AddDays(-12), Now.AddDays(-12), Now, running: false);
        Assert.Null(t["m2"].ExpectedAt);
        Assert.Equal("target", t["m3"].Basis);
    }

    [Theory]
    [InlineData("2026-12-31", "2026-12-31")]
    [InlineData("by 3rd January 2027", "2027-01-03")]
    [InlineData("Jan 15", "2027-01-15")]
    [InlineData("within 3 days", "2026-12-23")]
    [InlineData("week 2", "2026-12-24")]
    [InlineData("Day 5", "2026-12-15")]
    public void ReadsDates(string text, string expected) =>
        Assert.Equal(expected, StewardStoryTimeline.ParseTarget(text, Now.AddDays(-10), Now)?.ToString("yyyy-MM-dd"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("after the data feed")]
    [InlineData("50 listings")]
    [InlineData("Q3")]
    [InlineData("31 February 2027")]
    public void DoesNotGuessADate(string? text) => Assert.Null(StewardStoryTimeline.ParseTarget(text, Now, Now));

    [Fact]
    public void RoadPutsReachedStonesFirstInTheOrderTheyWereReached()
    {
        var road = StewardStoryTimeline.InRoadOrder([Stone("a", order: 1), Stone("b", MilestoneStatus.Done, 1, order: 2), Stone("c", MilestoneStatus.Done, 5, order: 3)]);
        Assert.Equal(["c", "b", "a"], road.Select(m => m.ID));
    }

    // ── pictures ──

    [Fact]
    public void KeptPicturesSurviveRetentionAndARestart()
    {
        var store = new StewardArtifactStore(_ => { }, root);
        string kept = store.Save("p", Png, "image/png", "kept").ArtifactID, dropped = store.Save("p", Png, "image/png", "dropped").ArtifactID;
        Assert.True(store.Keep("p", kept));
        Assert.False(store.Keep("p", "unknown"));
        string index = Path.Combine(root, "p.index.jsonl");
        var aged = File.ReadAllLines(index).Where(l => l.Length > 0).Select(JObject.Parse).ToList();
        foreach (var line in aged) line["CapturedAt"] = DateTime.UtcNow.AddHours(-72);
        File.WriteAllLines(index, aged.Select(l => l.ToString(Formatting.None)));

        var reopened = new StewardArtifactStore(_ => { }, root);
        Assert.Equal(1, reopened.RunRetentionSweep());
        Assert.True(reopened.HasBytes("p", kept));
        Assert.False(reopened.HasBytes("p", dropped));
        Assert.False(reopened.Keep("p", dropped));
        Assert.Equal(kept, reopened.LatestScreenshot("p")!.ArtifactID);
    }

    [Fact]
    public void OnlyRealPicturesCountAsPictures()
    {
        Assert.Equal("image/png", StewardShowcase.TypeOf(Png));
        Assert.Equal("image/jpeg", StewardShowcase.TypeOf([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/webp", StewardShowcase.TypeOf("RIFF1234WEBP"u8));
        Assert.Null(StewardShowcase.TypeOf("<svg xmlns="u8));
        Assert.Null(StewardShowcase.TypeOf([]));
    }

    // ── the record ──

    [Fact]
    public void StorySurvivesARestart_AndRefusesInternalReferences()
    {
        var store = new StewardStoryStore(directory: root);
        store.SetStanding("p", "The shop is open.", [new() { Title = "Fill the shop first", Why = "Ads need shelves." }], 50, "obs");
        store.AddHighlight("p", new() { Title = "First mug", ArtifactID = "pic" });
        store.AddHighlight("p", new() { Title = "first mug", Detail = "Now in blue." });
        var read = new StewardStoryStore(directory: root).Get("p");
        Assert.Equal(("The shop is open.", 50d), (read.Summary, read.ResultTarget));
        var highlight = Assert.Single(read.Highlights);
        Assert.Equal(("pic", "Now in blue."), (highlight.ArtifactID, highlight.Detail));
        foreach (string bad in new[] { "Finished m3 today.", "Agent sub-1a2b3c4d is on it.", "See 0123456789abcdef0123456789abcdef." })
            Assert.Throws<ArgumentException>(() => store.SetStanding("p", bad, null, null, null));
        store.SetStanding("p", "Made 40 MP3 files at 5% cost.", null, null, null);
        Assert.Throws<ArgumentException>(() => store.SetStanding("p", null, null, 50, null));
        Assert.Throws<ArgumentException>(() => store.SetStanding("p", null, [], null, null));
    }

    [Fact]
    public void AnUnreadableStoryIsSetAside()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "p.story.json"), "{ not json");
        var store = new StewardStoryStore(directory: root);
        Assert.Equal("", store.Get("p").Summary);
        store.SetStanding("p", "Back again.", null, null, null);
        Assert.Single(Directory.GetFiles(root, "*.corrupt-*"));
    }

    // ── joining ──

    [Fact]
    public void ProgressNeedsATargetForTheMeasureShown()
    {
        var steward = new Steward { CommanderResult = new() { ObservableID = "o", Direction = "higher" } };
        var o = new StewardObservable { ObservableID = "o", Name = "listings live", Type = ObservableType.Numeric, NumericValue = 37, ObservedAt = Now };
        var record = new StewardStoryRecord { ResultTarget = 50, ResultTargetObservableID = "o" };
        Assert.Equal(74, StewardStoryService.BuildProgress(steward, record, [o], Now)!.Percent);
        record.ResultTargetObservableID = "other";
        Assert.Null(StewardStoryService.BuildProgress(steward, record, [o], Now));
    }

    [Fact]
    public void MadeJoinsMilestonesHighlightsAndActions_WithoutAnyIDs()
    {
        var plan = new GrandPlanVersion { Content = new() { Milestones = [Stone("m1", MilestoneStatus.Done, 3), Stone("m2")] } };
        plan.Content.Milestones[0].OwnerAgentID = "sub-1";
        plan.Content.Milestones[0].Evidence[0].ArtifactIDs = ["gone", "pic"];
        var actions = Enumerable.Range(1, 5).Select(i => new StewardEvent
        {
            Sequence = i, Timestamp = Now.AddHours(-i),
            Text = StewardExternalActions.Compose("email_sent", $"shop{i}@example.com", "Asked for stock", "message accepted"),
        }).Append(new StewardEvent { Sequence = 9, Timestamp = Now, Text = StewardExternalActions.Compose("content_published", "example.com", "Launch post", "200 OK") }).ToList();
        var record = new StewardStoryRecord
        {
            Highlights = [new() { Title = "Logo", At = Now.AddDays(-1), ArtifactID = "gone" }],
            ActionPictures = new() { [9] = "pic" },
        };
        var made = StewardStoryService.BuildMade(record, plan, actions, [], new Dictionary<string, string> { ["sub-1"] = "Shop builder" }, id => id == "pic");
        Assert.Equal(["Published on example.com", "5 emails sent", "Logo", "Title m1"], made.Select(m => m.Title));
        Assert.Equal(["pic", null, null, "pic"], made.Select(m => m.ArtifactID));
        Assert.Equal("Shop builder", made[^1].By);
    }

    [Fact]
    public void ActionsReadBackWhatTheLedgerWrote()
    {
        var a = StewardStoryService.ParseAction(StewardExternalActions.Compose("listing_created", "etsy.com", "Blue mug [v2]", "url seen"));
        Assert.Equal(("listing_created", "etsy.com", "Blue mug [v2]"), (a.Kind, a.Target, a.Summary));
        Assert.Equal("other", StewardStoryService.ParseAction("Something else entirely").Kind);
    }

    [Fact]
    public void SummaryFallsBackToThePlanAndThenTheGoal()
    {
        var steward = new Steward { Goal = "Run a shop." };
        var plan = new GrandPlanVersion { Summary = "Open, fill, then advertise." };
        Assert.Equal("goal", StewardStoryService.Standing(new(), null, steward).Source);
        Assert.Equal("plan", StewardStoryService.Standing(new(), plan, steward).Source);
        Assert.Equal("commander", StewardStoryService.Standing(new() { Summary = "Open." }, plan, steward).Source);
    }

    // ── tools ──

    private (StewardCommanderTools Tools, StewardStoryStore Stories, StewardArtifactStore Artifacts, StewardGrandPlanStore Plans, Steward Steward) Setup(string agent)
    {
        var store = new StewardStore(_ => { });
        var steward = store.CreateSteward("story", "goal", 100, 100, 10, 5);
        steward.Status = StewardStatus.Active;
        store.SaveSteward(steward);
        var log = new StewardEventLogStore(_ => { });
        var budget = new StewardBudgetLedger(store, log, new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
        var stories = new StewardStoryStore(directory: Path.Combine(root, "stories"));
        var artifacts = new StewardArtifactStore(_ => { }, Path.Combine(root, "artifacts"));
        var plans = new StewardGrandPlanStore(_ => { });
        return (new StewardCommanderTools(steward, log, new StewardDigestStore(_ => { }), new StewardSubAgentManager(store, log),
            new StewardGateManager(log, _ => { }), budget, new StewardVault(_ => { }), store, agent, "w1")
            { Stories = stories, Artifacts = artifacts, GrandPlans = plans }, stories, artifacts, plans, steward);
    }

    [Fact]
    public async Task CommanderWritesTheStory_WorkersCannot_ButCanShowResults()
    {
        var (tools, stories, artifacts, _, steward) = Setup("commander");
        var ok = await tools.DispatchAsync("update_story", """{"summary":"The shop is open.","strategy":[{"title":"Fill the shop first","why":"Ads need shelves."}]}""", default);
        Assert.True(ok.Succeeded, ok.ResultText);
        Assert.Equal("Fill the shop first", stories.Get(steward.StewardID).Strategy[0].Title);
        Assert.False((await tools.DispatchAsync("update_story", """{"resultTarget":50}""", default)).Succeeded);
        Assert.False((await tools.DispatchAsync("showcase_result", """{"title":"Shop front","useScreen":true}""", default)).Succeeded);
        string shot = artifacts.Save(steward.StewardID, Png, "image/png", "shot", agentID: "commander").ArtifactID;
        Assert.True((await tools.DispatchAsync("showcase_result", """{"title":"Shop front","useScreen":true}""", default)).Succeeded);
        Assert.Equal(shot, stories.Get(steward.StewardID).Highlights[0].ArtifactID);
        Assert.True(artifacts.GetRecord(steward.StewardID, shot)!.Kept);

        var worker = Setup("sub-1").Tools;
        Assert.False((await worker.DispatchAsync("update_story", """{"summary":"Hello."}""", default)).Succeeded);
        Assert.True((await worker.DispatchAsync("showcase_result", """{"title":"Price list"}""", default)).Succeeded);
    }

    [Fact]
    public async Task MilestoneEvidencePicturesAreKept()
    {
        var (tools, _, artifacts, plans, steward) = Setup("commander");
        var v = plans.SubmitVersion(steward.StewardID, new GrandPlanContent { Mission = "m", Milestones = [new() { Title = "Open" }], SuccessCriteria = [new() { Text = "c" }] }, "s", "", material: false, "w1");
        plans.MarkApproved(steward.StewardID, v.Version, null, null);
        string shot = artifacts.Save(steward.StewardID, Png, "image/png", "shot").ArtifactID;
        artifacts.Validate(steward.StewardID, shot, true, "ok");
        string id = plans.GetCurrentApproved(steward.StewardID)!.Content!.Milestones[0].ID;
        var result = await tools.DispatchAsync("update_plan_progress", JsonConvert.SerializeObject(new { milestoneId = id, status = "done", evidence = "It is open.", evidenceArtifactIDs = new[] { shot } }), default);
        Assert.True(result.Succeeded, result.ResultText);
        Assert.True(artifacts.GetRecord(steward.StewardID, shot)!.Kept);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // plan approval is off by default, so most plans are the Steward's own decision
    public async Task WholeStoryAndMapRowComeFromTheRealStores(bool planAdoptedWithoutApproval)
    {
        var store = new StewardStore(_ => { }, Path.Combine(root, "stewards.json"));
        var steward = store.CreateSteward("Mug shop", "Run a shop.", 100, 0, 0, 5);
        steward.Status = StewardStatus.Active;
        store.SaveSteward(steward);
        string id = steward.StewardID;
        var events = new StewardEventLogStore(_ => { });
        var agents = new StewardSubAgentManager(store, events);
        var budgets = new StewardBudgetLedger(store, events, new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
        var files = new StewardFileStore(new StewardFileStoreOptions
        {
            VolumesRoot = Path.Combine(root, "volumes"), MetadataRoot = Path.Combine(root, "metadata"), MinimumFreeDiskBytes = 0,
        });
        files.EnsureStewardScaffold(id);
        var parent = new Omnipotent.Services.Demiurge.Demiurge();
        void Set(string property, object value) => parent.GetType().GetProperty(property)!.SetValue(parent, value);
        Set("Store", store); Set("EventLog", events); Set("SubAgents", agents); Set("Budget", budgets); Set("Files", files);
        Set("Activity", new StewardAgentActivityTracker()); Set("Digests", new StewardDigestStore(_ => { }));
        Set("RuntimeState", new StewardRuntimeStateStore(_ => { }, Path.Combine(root, "runtime")));
        Set("Settings", new StewardSettingsStore(_ => { })); Set("Gates", new StewardGateManager(events, _ => { }));
        Set("Observables", new StewardObservableStore(_ => { })); Set("GrandPlans", new StewardGrandPlanStore(_ => { }));
        Set("Artifacts", new StewardArtifactStore(_ => { }, Path.Combine(root, "artifacts")));
        Set("WakeAdmission", new StewardWakeAdmission(() => 4));
        Set("Analytics", new StewardAnalyticsService(store, budgets, events, agents, new StewardCouncilStore(_ => { })));
        Set("CommanderRunner", new StewardCommanderRunner(parent)); Set("SubAgentRunner", new StewardSubAgentRunner(parent));
        Set("Stories", new StewardStoryStore(directory: Path.Combine(root, "stories")));
        Set("Story", new StewardStoryService(parent));
        events.EventAppended += parent.Story.OnEvent;

        agents.EnsureCommander(id);
        var plan = parent.GrandPlans.SubmitVersion(id, new GrandPlanContent
        {
            Mission = "Sell mugs.", Milestones = [new() { Title = "Open the shop" }, new() { Title = "Sell fifty" }], SuccessCriteria = [new() { Text = "Fifty sold" }],
        }, "Open, then sell.", "", material: true, "w1");
        Assert.Empty(parent.Story.Get(steward).Milestones);
        if (planAdoptedWithoutApproval) parent.GrandPlans.Adopt(id, plan.Version, 1);
        else parent.GrandPlans.MarkApproved(id, plan.Version, null, null);
        string first = parent.GrandPlans.GetCurrentApproved(id)!.Content!.Milestones[0].ID;
        parent.GrandPlans.UpdateMilestoneStatus(id, first, MilestoneStatus.Done, new PlanEvidence { Summary = "It opened.", EventSequence = 1 });
        string shot = parent.Artifacts.Save(id, Png, "image/png", "Desktop", agentID: "commander").ArtifactID;
        StewardExternalActions.Record(events, id, "w1", null, "commander", "listing_created", "etsy.com", "Blue mug", "url seen");
        for (int i = 0; i < 200 && parent.Stories.Get(id).ActionPictures.Count == 0; i++) await Task.Delay(20);

        var story = parent.Story.Get(steward);
        Assert.Empty(story.Warnings);
        Assert.Equal(["Done", "Pending"], story.Milestones.Select(m => m.Status));
        Assert.Equal("pace", story.Milestones[1].ExpectedBasis);
        Assert.NotNull(story.ExpectedFinishAt);
        Assert.Equal(["Listed on etsy.com", "Open the shop"], story.Made.Select(m => m.Title));
        Assert.Equal(shot, story.Made[0].ArtifactID);
        Assert.True(parent.Artifacts.GetRecord(id, shot)!.Kept);
        Assert.Equal(shot, story.Now.ArtifactID);

        var overview = new StewardOverviewService(parent).Get("24h");
        var row = Assert.Single(overview.Stewards);
        Assert.DoesNotContain(overview.Warnings, w => w.ToString()!.Contains("story"));
        Assert.Equal(2, row.Milestones.Count);
        Assert.Equal("Commander", Assert.Single(row.Agents).Name);
        Assert.Equal("Listed on etsy.com", row.LatestMade?.Title);
    }

    [Fact]
    public void FacadeReachesBothTools()
    {
        Assert.Equal("update_story", StewardToolFacade.Unfold("observable", """{"op":"story","summary":"x"}""").ToolName);
        Assert.Equal("showcase_result", StewardToolFacade.Unfold("observable", """{"op":"showcase","title":"x"}""").ToolName);
        Assert.True(StewardTierRouter.IsCommanderOnly("update_story"));
        Assert.False(StewardTierRouter.IsCommanderOnly("showcase_result"));
    }
}
