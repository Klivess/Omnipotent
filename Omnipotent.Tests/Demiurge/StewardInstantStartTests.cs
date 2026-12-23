using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>A new Steward works at once, and an approval nobody has answered yet stops nothing but the thing it asks about.</summary>
    [Collection("DemiurgeSerial")]
    public class StewardInstantStartTests
    {
        private static DemiurgeService NewService(int budget = 4)
        {
            var svc = new DemiurgeService();
            void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);
            Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
            Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
            Set(nameof(DemiurgeService.Digests), new StewardDigestStore(_ => { }));
            Set(nameof(DemiurgeService.RuntimeState), new StewardRuntimeStateStore(_ => { }));
            Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
            Set(nameof(DemiurgeService.Activity), new StewardAgentActivityTracker());
            Set(nameof(DemiurgeService.Gates), new StewardGateManager(svc.EventLog, _ => { }) { AnswerGrace = TimeSpan.FromMilliseconds(50) });
            Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(svc.Store, svc.EventLog));
            Set(nameof(DemiurgeService.GrandPlans), new StewardGrandPlanStore(_ => { }));
            Set(nameof(DemiurgeService.Files), new StewardFileStore(new StewardFileStoreOptions
            {
                VolumesRoot = Path.Combine(Path.GetTempPath(), "steward-start-tests", Guid.NewGuid().ToString("N"), "v"),
                MetadataRoot = Path.Combine(Path.GetTempPath(), "steward-start-tests", Guid.NewGuid().ToString("N"), "m"),
            }));
            Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => budget));
            Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
            Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));
            Set(nameof(DemiurgeService.Budget), new StewardBudgetLedger(svc.Store, svc.EventLog,
                new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { }));
            return svc;
        }

        private static string NewSteward(DemiurgeService svc, StewardStatus status = StewardStatus.Active)
        {
            var steward = svc.Store.CreateSteward("t", "goal", 100, 100, 10, 5);
            steward.Status = status;
            svc.Store.SaveSteward(steward);
            return steward.StewardID;
        }

        private static StewardCommanderTools Tools(DemiurgeService svc, string pid, string agentID = "commander") =>
            new(svc.Store.GetSteward(pid)!, svc.EventLog, svc.Digests, svc.SubAgents, svc.Gates, svc.Budget, new StewardVault(_ => { }), svc.Store, agentID, "w1")
            {
                GrandPlans = svc.GrandPlans,
                RuntimeState = svc.RuntimeState,
                PlanApprovalRequired = svc.Settings.Get(pid).PlanApprovalRequired,
                ActivateStewardAsync = () => svc.ActivateStewardAsync(svc.Store.GetSteward(pid)!, svc.Settings.Get(pid).PlanApprovalRequired),
                CompleteStewardAsync = () => { svc.Store.GetSteward(pid)!.Status = StewardStatus.Completed; return Task.CompletedTask; },
            };

        private static string Plan(string mission = "Win", object[]? risks = null) => JsonConvert.SerializeObject(new
        {
            mission,
            milestones = new[] { new { title = "Deliver" } },
            successCriteria = new[] { new { text = "Delivered" } },
            risks = risks ?? Array.Empty<object>(),
            summary = "sum",
        });

        private static List<StewardWakeTrigger> Inbox(DemiurgeService svc, string pid) => svc.RuntimeState.ListPendingTriggers(pid);

        // â”€â”€ start â”€â”€

        [Fact]
        public async Task ANewSteward_IsActive_AndItsFirstWakeStartsPastAFullFleet()
        {
            var svc = NewService(budget: 1);
            Assert.True(svc.WakeAdmission.TryAdmit("busy", "commander", "working", out _));

            var steward = await svc.CreateStewardAsync("Shop", "Run a shop", 10, 0, 0, 5);

            Assert.Equal(StewardStatus.Active, svc.Store.GetSteward(steward.StewardID)!.Status);
            Assert.False(svc.WakeAdmission.IsDeferred(steward.StewardID, StewardWakeAdmission.CommanderAgentID));
            // The wake runs in the background and, without an LLM here, fails: that it was started is on the log.
            Assert.NotNull(await Eventually(() => svc.EventLog.ReadTail(steward.StewardID, 50).FirstOrDefault(e => e.Type == StewardEventTypes.CommanderWake)));
            Assert.Contains("Work starts now", svc.EventLog.ReadTail(steward.StewardID, 50).First(e => e.Type == StewardEventTypes.CommanderWake).Text);
        }

        [Fact]
        public async Task PlanApprovalAtCreation_StillStartsInPlanning()
        {
            var svc = NewService();
            var steward = await svc.CreateStewardAsync("Shop", "Run a shop", 10, 0, 0, 5,
                new Dictionary<string, JToken> { ["planApprovalRequired"] = true });
            Assert.Equal(StewardStatus.Planning, svc.Store.GetSteward(steward.StewardID)!.Status);
        }

        [Fact]
        public async Task AStewardLeftInPlanning_IsPutToWorkByTheKeepalive()
        {
            var svc = NewService();
            string pid = NewSteward(svc, StewardStatus.Planning);
            svc.KeepaliveSteward(svc.Store.GetSteward(pid)!);
            Assert.Equal(StewardStatus.Active, svc.Store.GetSteward(pid)!.Status);
            Assert.NotNull(await Eventually(() => svc.EventLog.ReadTail(pid, 50).FirstOrDefault(e => e.Type == StewardEventTypes.CommanderWake)));

            string held = NewSteward(svc, StewardStatus.Planning);
            svc.Settings.Update(held, s => s.PlanApprovalRequired = true);
            svc.KeepaliveSteward(svc.Store.GetSteward(held)!);
            Assert.Equal(StewardStatus.Planning, svc.Store.GetSteward(held)!.Status);
        }

        // â”€â”€ plan â”€â”€

        [Fact]
        public async Task ASubmittedPlan_TakesEffectAtOnce_AndIsNotCreditedToKlives()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            var result = await Tools(svc, pid).DispatchAsync("submit_grand_plan",
                Plan(risks: new object[] { new { description = "Slow", severity = "low", status = "accepted" } }), CancellationToken.None);

            Assert.True(result.Succeeded, result.ResultText);
            Assert.Empty(svc.Gates.ListPending(pid));
            var plan = svc.GrandPlans.GetCurrentApproved(pid)!;
            Assert.Null(plan.GateID);
            var evidence = Assert.Single(Assert.Single(plan.Content!.Risks).Evidence);
            Assert.Equal("commander", evidence.RecordedBy);
            Assert.DoesNotContain(svc.EventLog.ReadSince(pid, 0), e => e.Type == StewardEventTypes.GrandPlanApproved || e.Author == "klives");
        }

        [Fact]
        public async Task ANewerPlan_WithdrawsTheOldCard_WithoutAnsweringIt()
        {
            var svc = NewService();
            string pid = NewSteward(svc, StewardStatus.Planning);
            svc.Settings.Update(pid, s => s.PlanApprovalRequired = true);
            await Tools(svc, pid).DispatchAsync("submit_grand_plan", Plan("One"), CancellationToken.None);
            var old = Assert.Single(svc.Gates.ListPending(pid));
            await Tools(svc, pid).DispatchAsync("submit_grand_plan", Plan("Two"), CancellationToken.None);

            Assert.NotEqual(old.GateID, Assert.Single(svc.Gates.ListPending(pid)).GateID);
            Assert.False(svc.Gates.ResolveGate(pid, old.GateID, new(GateDecision.Approve, "", "klives")));
            Assert.False(svc.GrandPlans.HasApprovedPlan(pid));
        }

        // â”€â”€ approvals â”€â”€

        [Fact]
        public async Task AnUnansweredApproval_ReturnsToTheAgent_AndIsNotTakenForAYes()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            var result = await Tools(svc, pid).DispatchAsync("request_user_approval", """{"title":"Post it","description":"d"}""", CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.StartsWith(StewardCommanderTools.PendingApprovalPrefix, result.ResultText);
            Assert.False(DemiurgeService.IsGateApproved(result));
            Assert.Single(svc.Gates.ListPending(pid));
        }

        [Fact]
        public async Task ALateAnswer_IsCarriedOutOnce_AndReachesTheCommander()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            var resolutions = Resolutions(svc);
            await Tools(svc, pid).DispatchAsync("request_budget_increase", """{"kind":"money","amount":250}""", CancellationToken.None);
            Assert.Equal(100, svc.Store.GetSteward(pid)!.MoneyBudgetUsd);

            svc.Digests.Update(pid, d => d.ActiveWakeID = "running");
            Assert.True(svc.Gates.ResolveGate(pid, svc.Gates.ListPending(pid)[0].GateID, new(GateDecision.Approve, "ok", "klives")));
            var (gate, resolution) = Assert.Single(resolutions);
            Assert.False(gate.AnsweredLive);
            await svc.ApplyLateDecisionAsync(gate, resolution);
            Assert.Equal(250, svc.Store.GetSteward(pid)!.MoneyBudgetUsd);
        }

        [Fact]
        public async Task ALatePlanApproval_PutsThePlanInEffect_AndActivatesTheSteward()
        {
            var svc = NewService();
            string pid = NewSteward(svc, StewardStatus.Planning);
            svc.Settings.Update(pid, s => s.PlanApprovalRequired = true);
            var resolutions = Resolutions(svc);
            await Tools(svc, pid).DispatchAsync("submit_grand_plan", Plan(), CancellationToken.None);
            Assert.False(svc.GrandPlans.HasApprovedPlan(pid));

            svc.Gates.ResolveGate(pid, svc.Gates.ListPending(pid)[0].GateID, new(GateDecision.Approve, "", "klives"));
            await svc.ApplyLateDecisionAsync(resolutions[0].Gate, resolutions[0].Answer);
            Assert.True(svc.GrandPlans.HasApprovedPlan(pid));
            Assert.Equal(StewardStatus.Active, svc.Store.GetSteward(pid)!.Status);
        }

        [Fact]
        public async Task ALateNo_ToAPausedSteward_WaitsInItsInbox()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            var resolutions = Resolutions(svc);
            await Tools(svc, pid).DispatchAsync("request_user_approval", """{"title":"Post it","description":"d"}""", CancellationToken.None);
            svc.Store.GetSteward(pid)!.Status = StewardStatus.Paused;
            svc.Gates.ResolveGate(pid, svc.Gates.ListPending(pid)[0].GateID, new(GateDecision.Deny, "not yet", "klives"));
            await svc.ApplyLateDecisionAsync(resolutions[0].Gate, resolutions[0].Answer);
            Assert.Contains(Inbox(svc, pid), t => t.Payload.Contains("not yet"));
        }

        [Fact]
        public async Task AnAnswerInsideTheGrace_StaysWithTheWaitingAgent()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            svc.Gates.AnswerGrace = TimeSpan.FromSeconds(20);
            var resolutions = Resolutions(svc);
            var asking = Tools(svc, pid).DispatchAsync("request_user_approval", """{"title":"Post it","description":"d"}""", CancellationToken.None);
            var gate = await Eventually(() => svc.Gates.WaitingOn(pid, "commander"));
            svc.Gates.ResolveGate(pid, gate!.GateID, new(GateDecision.Approve, "go", "klives"));
            Assert.True(DemiurgeService.IsGateApproved(await asking.WaitAsync(TimeSpan.FromSeconds(10))));
            Assert.True(resolutions[0].Gate.AnsweredLive);
        }

        [Fact]
        public async Task AMessageFromKlives_FreesAnAgentThatWaitsForAnApproval()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            svc.Gates.AnswerGrace = TimeSpan.FromMinutes(5);
            var asking = Tools(svc, pid).DispatchAsync("request_user_approval", """{"title":"Post it","description":"d"}""", CancellationToken.None);
            Assert.NotNull(await Eventually(() => svc.Gates.WaitingOn(pid, "commander")));
            svc.Gates.ReleaseWaiters(pid);
            Assert.StartsWith(StewardCommanderTools.PendingApprovalPrefix, (await asking.WaitAsync(TimeSpan.FromSeconds(10))).ResultText);
            Assert.Single(svc.Gates.ListPending(pid));
        }

        // â”€â”€ completion â”€â”€

        [Fact]
        public async Task Completion_IsSentBackWithGaps_ThenLeftToKlives()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            var tools = Tools(svc, pid);
            tools.AuditCompletionAsync = (_, _) => Task.FromResult<IReadOnlyList<string>?>(new[] { "No sale was made" });
            for (int i = 0; i < 2; i++)
            {
                var sentBack = await tools.DispatchAsync("complete_steward", """{"summary":"done"}""", CancellationToken.None);
                Assert.Contains("No sale was made", sentBack.ResultText);
                Assert.Empty(svc.Gates.ListPending(pid));
            }
            await tools.DispatchAsync("complete_steward", """{"summary":"done"}""", CancellationToken.None);
            var gate = Assert.Single(svc.Gates.ListPending(pid));
            Assert.True(gate.IsCompletion);
            Assert.Contains("No sale was made", gate.Rationale);
            Assert.Equal("approval", StewardSchedule.Describe(svc, pid, DateTime.UtcNow).Agents[0].State);

            // Asking again in other words opens no second card.
            Assert.Contains("APPROVAL_ALREADY_PENDING", (await tools.DispatchAsync("complete_steward", """{"summary":"really done"}""", CancellationToken.None)).ResultText);
        }

        [Theory]
        [InlineData("""{"achieved": true, "gaps": []}""", 0)]
        [InlineData("Looking {at it}: ```json\n{\"achieved\": false, \"gaps\": [\"a\", \"b\"]}\n```", 2)]
        [InlineData("""{"achieved": false, "gaps": []}""", -1)]
        [InlineData("no idea", -1)]
        [InlineData(null, -1)]
        public void CompletionCheck_ReadsTheVerdict_OrSaysNothing(string? reply, int gaps) =>
            Assert.Equal(gaps, StewardCompletionCheck.Parse(reply)?.Count ?? -1);

        [Fact]
        public async Task ACompletionCard_IsTakenBack_WhenKlivesDiscussesIt()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            await Tools(svc, pid).DispatchAsync("complete_steward", """{"summary":"done"}""", CancellationToken.None);
            var gate = Assert.Single(svc.Gates.ListPending(pid));
            Assert.True(svc.Gates.BeginDiscussion(pid, gate.GateID, "also do X"));
            Assert.Empty(svc.Gates.ListPending(pid));
            Assert.Equal(StewardStatus.Active, svc.Store.GetSteward(pid)!.Status);
            await Tools(svc, pid).DispatchAsync("complete_steward", """{"summary":"done, X too"}""", CancellationToken.None);
            Assert.Single(svc.Gates.ListPending(pid));
        }

        [Fact]
        public async Task TheSameRequest_OpensOneCard_AndAnIncreaseNeverLowersALimit()
        {
            var svc = NewService();
            string pid = NewSteward(svc);
            var tools = Tools(svc, pid);
            for (int i = 0; i < 2; i++)
            {
                await tools.DispatchAsync("request_budget_increase", """{"kind":"tokens","amount":150}""", CancellationToken.None);
                await tools.DispatchAsync("record_money_spend", """{"amount":60,"description":"Domain"}""", CancellationToken.None);
                await tools.RequestApprovalAsync("Ask-first site: paypal.com", $"page {i}", "",
                    new StewardGateEffect { Kind = StewardGateEffect.AskFirstSite, Subject = "paypal.com" }, CancellationToken.None);
            }
            Assert.Equal(3, svc.Gates.ListPending(pid).Count);

            await tools.DispatchAsync("request_budget_increase", """{"kind":"tokens","amount":300}""", CancellationToken.None);
            foreach (double amount in new[] { 300d, 150d })
            {
                var gate = svc.Gates.ListPending(pid).Single(g => g.Effect!.Kind == StewardGateEffect.Budget && g.Effect.Amount == amount);
                await svc.ApplyLateDecisionAsync(gate, new(GateDecision.Approve, "", "klives"));
            }
            Assert.Equal(300, svc.Store.GetSteward(pid)!.TokenBudgetUsd);
        }

        [Theory]
        [InlineData("action", "Complete the Steward?", "done", "complete", 0)]
        [InlineData("budget", "Budget increase: tokens → 12.5", "", "budget", 12.5)]
        [InlineData("money", "Approve real-money spend: $40", "Domain ($40).", "money-spend", 40)]
        [InlineData("action", "Post it", "d", null, 0)]
        public void CardsFromBeforeEffectsWereStored_StillSayWhatTheyAskFor(string kind, string title, string description, string? effect, double amount)
        {
            var found = new StewardGate { Kind = kind, Title = title, Description = description }.EffectOrLegacy;
            Assert.Equal(effect, found?.Kind);
            Assert.Equal(amount, found?.Amount ?? 0);
        }

        private static List<(StewardGate Gate, GateResolution Answer)> Resolutions(DemiurgeService svc)
        {
            var seen = new List<(StewardGate, GateResolution)>();
            svc.Gates.GateResolved += (g, r) => seen.Add((g, r));
            return seen;
        }

        private static async Task<T?> Eventually<T>(Func<T?> read) where T : class
        {
            for (int i = 0; i < 300; i++)
            {
                if (read() is { } value) return value;
                await Task.Delay(20);
            }
            return null;
        }
    }
}
