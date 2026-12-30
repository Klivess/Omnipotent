using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Tests.KliveLLM;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>Whole wakes against a model that says a conversation has become too long: the work goes on in a new
    /// conversation, and nothing that was only in the old one is lost.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class ConversationLimitWakeTests : IDisposable
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private const string TooLong = "{\"error\":{\"message\":\"This model's maximum context length is 131072 tokens. However, you requested 190000 tokens.\",\"code\":400}}";
        private readonly string temp = Path.Combine(Path.GetTempPath(), "too-long", Guid.NewGuid().ToString("N"));
        private readonly DemiurgeService svc = new();
        private readonly Steward steward;
        private LlmService llm = null!;

        public ConversationLimitWakeTests()
        {
            Directory.CreateDirectory(temp);
            Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
            Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
            Set(nameof(DemiurgeService.Digests), new StewardDigestStore(_ => { }));
            Set(nameof(DemiurgeService.RuntimeState), new StewardRuntimeStateStore(_ => { }, Path.Combine(temp, "runtime")));
            Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
            Set(nameof(DemiurgeService.TierRouter), new StewardTierRouter(svc.Settings));
            Set(nameof(DemiurgeService.Activity), new StewardAgentActivityTracker());
            Set(nameof(DemiurgeService.Gates), new StewardGateManager(svc.EventLog, _ => { }));
            Set(nameof(DemiurgeService.Directives), new StewardDirectiveStore(_ => { }, Path.Combine(temp, "directives")));
            Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(svc.Store, svc.EventLog));
            Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => 3));
            Set(nameof(DemiurgeService.CacheHealth), new StewardCacheHealthMonitor(temp));
            Set(nameof(DemiurgeService.Budget), new StewardBudgetLedger(svc.Store, svc.EventLog,
                new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { }));
            Set(nameof(DemiurgeService.GrandPlans), new StewardGrandPlanStore(_ => { }));
            Set(nameof(DemiurgeService.WakeCycle), new StewardWakeCycle(svc.EventLog, svc.Digests, new StewardRetrievalIndex(svc.EventLog))
                { DescribeTaskForce = svc.DescribeTaskForceForSeed, DescribeRuntimeState = id => svc.RuntimeState.DescribeForWake(id) });
            Set(nameof(DemiurgeService.StimulusQueue), new StimulusQueue(_ => { }) { OnClaim = _ => Task.FromResult<string?>(null) });
            Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
            Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));
            steward = svc.Store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            steward.Status = StewardStatus.Active;
            svc.Store.SaveSteward(steward);
            svc.SubAgents.EnsureCommander(steward.StewardID);
            svc.Settings.Update(steward.StewardID, s => s.LiveActivityStreaming = false);
        }

        public void Dispose()
        {
            steward.Status = StewardStatus.Paused;
            svc.Store.SaveSteward(steward); // or it goes on into another wake
            svc.StimulusQueue.Stop();
            svc.CommanderRunner.CancelAllActiveWakes("test over");
            SpinWait.SpinUntil(() => svc.RuntimeState.Get(steward.StewardID).ActiveWakeLease == null, TimeSpan.FromSeconds(20));
            try { Directory.Delete(temp, recursive: true); } catch { }
        }

        private void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);

        private FakeProvider Model(Func<string, int, HttpResponseMessage> answer)
        {
            var provider = new FakeProvider(answer);
            llm = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter(), byDefault: LlmService.LLMProvider.CustomOpenAI);
            typeof(OmniService).GetField("ServiceActive", Private)!.SetValue(llm, true);
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService> { llm };
            svc.ReplaceDataManager(manager);
            return provider;
        }

        private static HttpResponseMessage Answer(int promptTokens, string text, bool callsATool) => LlmSendingKit.Json(new JObject
        {
            ["id"] = "g", ["model"] = "served",
            ["choices"] = new JArray(new JObject
            {
                ["index"] = 0, ["finish_reason"] = callsATool ? "tool_calls" : "stop",
                ["message"] = new JObject
                {
                    ["role"] = "assistant", ["content"] = text,
                    ["tool_calls"] = callsATool ? new JArray(new JObject { ["id"] = "c1", ["type"] = "function", ["function"] = new JObject { ["name"] = "no_such_tool", ["arguments"] = "{}" } }) : null,
                },
            }),
            ["usage"] = new JObject { ["prompt_tokens"] = promptTokens, ["completion_tokens"] = 5, ["total_tokens"] = promptTokens + 5 },
        }.ToString());

        /// <summary>As a turn of its own, not told about in a new conversation's summary.</summary>
        private static bool SaidBefore(string body, string text) => JObject.Parse(body)["messages"]!
            .Any(m => (string?)m["role"] == "assistant" && m["content"]?.ToString().Contains(text) == true);

        private string Log() => string.Join("\n", svc.EventLog.ReadTail(steward.StewardID, 60).Select(e => e.Type + ": " + e.Text));

        [Fact]
        public void WhatKlivesWroteJustBeforeTheRefusal_IsInTheNewConversation()
        {
            var provider = Model((_, n) =>
            {
                if (n == 1)
                {
                    svc.CommanderRunner.Steer(steward, "Use the BLUE-HERON logo from now on."); // arrives while the model is answering
                    return Answer(120_000, "Looking around.", callsATool: true);
                }
                return n == 2 ? LlmSendingKit.Json(TooLong, HttpStatusCode.BadRequest) : Answer(20_000, "Done.", callsATool: false);
            });
            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Go on."));

            // The digest is written by a model too, and asks without any tools.
            List<string> Later() => provider.Bodies.Skip(2).Where(b => JObject.Parse(b)["tools"] is JArray { Count: > 0 }).ToList();
            Assert.True(SpinWait.SpinUntil(() => Later().Count > 0, TimeSpan.FromSeconds(60)), Log());
            Assert.Contains("BLUE-HERON", provider.Bodies[1]); // the refused request carried it
            string fresh = Later()[0];
            Assert.Contains("BLUE-HERON", fresh);
            Assert.Contains("have not read or answered them yet", fresh);
            Assert.True(SaidBefore(provider.Bodies[1], "Looking around."));
            Assert.False(SaidBefore(fresh, "Looking around.")); // so it is a new conversation, not the refused one again
        }

        [Fact]
        public void AConversationCarriedOverIsTooLongForTheModel_AndTheNextWakeStartsAfresh()
        {
            int refused = 0;
            var provider = Model((body, _) =>
            {
                if (body.Contains("SECOND-TRIGGER") && SaidBefore(body, "FIRST-WAKE-SAID-THIS"))
                {
                    Interlocked.Increment(ref refused);
                    return LlmSendingKit.Json(TooLong, HttpStatusCode.BadRequest);
                }
                return Answer(60_000, "FIRST-WAKE-SAID-THIS", callsATool: false);
            });
            bool Asleep() => svc.RuntimeState.Get(steward.StewardID).ActiveWakeLease == null;
            Assert.NotNull(svc.CommanderRunner.Wake(steward, "The first."));
            Assert.True(SpinWait.SpinUntil(() => provider.Count > 0 && Asleep(), TimeSpan.FromSeconds(60)), Log());
            svc.CommanderRunner.Wake(steward, "SECOND-TRIGGER");

            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref refused) > 0 && Asleep(), TimeSpan.FromSeconds(60)), Log()); // it went on in the same conversation
            Assert.Equal(1, refused);
            Assert.Equal(0, llm.GetToolSessionContextTokens("demiurge-commander-" + steward.StewardID)); // which is gone
            var until = StewardWakeRecovery.BlockedUntil(svc.RuntimeState.Get(steward.StewardID), "commander", DateTime.UtcNow);
            Assert.True(until == null || until < DateTime.UtcNow.AddMinutes(2), $"It rests until {until:O}."); // not the quarter of an hour
        }

        private const string Unusable = "{\"error\":{\"message\":\"messages.3.content: this field is required\",\"code\":400}}";
        private static List<string> WithTools(FakeProvider provider) => provider.Bodies.Where(b => JObject.Parse(b)["tools"] is JArray { Count: > 0 }).ToList();

        [Fact] // an answer to an approval comes once: no queue offers it again
        public void ANoticeThatOnlyTheRefusedConversationHeld_IsToldInTheNewOne()
        {
            int asked = 0;
            var provider = Model((body, _) =>
            {
                if (JObject.Parse(body)["tools"] is not JArray { Count: > 0 }) return Answer(500, "A digest.", callsATool: false);
                int n = Interlocked.Increment(ref asked);
                if (n == 1)
                {
                    svc.CommanderRunner.DeliverNotice(steward, "[approval] Klives answered: BLUE-HERON is approved.");
                    svc.CommanderRunner.TellRunningWake(steward.StewardID, "YOUR-TURN-ENDS-SOON");
                    return Answer(30_000, "Looking around.", callsATool: true);
                }
                return n == 2 ? LlmSendingKit.Json(Unusable, HttpStatusCode.BadRequest) : Answer(20_000, "Done.", callsATool: false);
            });
            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Go on."));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asked) == 2 && svc.RuntimeState.Get(steward.StewardID).ActiveWakeLease == null, TimeSpan.FromSeconds(60)), Log());

            svc.RuntimeState.RecordDependencyHealth(steward.StewardID, StewardWakeRecovery.DependencyKey("commander"), true, "ok", "the half minute is over");
            Assert.True(SpinWait.SpinUntil(() => { svc.CommanderRunner.Wake(steward, "Once more."); return Volatile.Read(ref asked) > 2; }, TimeSpan.FromSeconds(60)), Log());
            Assert.Contains("BLUE-HERON", WithTools(provider)[1]);
            string fresh = WithTools(provider)[2];
            Assert.Contains("BLUE-HERON", fresh);
            Assert.Contains("have not read or answered them yet", fresh);
            Assert.False(SaidBefore(fresh, "Looking around."));
            Assert.DoesNotContain("YOUR-TURN-ENDS-SOON", fresh); // that was about the turn of the wake that ended
        }

        [Fact] // the agent was told not to ask again, so a call that is lost leaves it waiting for good
        public void ACallToItsComputerThatCameAsTheWakeEnded_StartsTheNextOne()
        {
            int asked = 0;
            var provider = Model((body, _) =>
            {
                if (JObject.Parse(body)["tools"] is JArray { Count: > 0 } && Interlocked.Increment(ref asked) == 1)
                {
                    svc.CommanderRunner.TellRunningWake(steward.StewardID, "YOUR-TURN-ENDS-SOON");
                    svc.CommanderRunner.DeliverNotice(steward, StewardCommanderRunner.ComputerCallPrefix + "IT-RUNS-NOW");
                }
                return Answer(20_000, "Done.", callsATool: false);
            });
            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Go on."));
            Assert.True(SpinWait.SpinUntil(() => WithTools(provider).Any(b => b.Contains("IT-RUNS-NOW")), TimeSpan.FromSeconds(60)), Log());
            Assert.False(StewardCommanderRunner.ComputerCallPrefix.StartsWith(StewardCommanderRunner.ComputerNotePrefix, StringComparison.Ordinal));
        }

        [Fact]
        public void AWorkerIsToldAgainToo()
        {
            var worker = svc.SubAgents.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "researcher", "Find ten shops.");
            int asked = 0;
            var provider = Model((body, _) =>
            {
                if (JObject.Parse(body)["tools"] is not JArray { Count: > 0 }) return Answer(500, "A digest.", callsATool: false);
                int n = Interlocked.Increment(ref asked);
                if (n == 1)
                {
                    svc.SubAgentRunner.Wake(steward, worker, "Leave out BLUE-HERON shops.");
                    return Answer(30_000, "Looking around.", callsATool: true);
                }
                return n == 2 ? LlmSendingKit.Json(Unusable, HttpStatusCode.BadRequest) : Answer(20_000, "Done.", callsATool: false);
            });
            Assert.NotNull(svc.SubAgentRunner.Wake(steward, worker, "Begin."));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asked) == 2 && svc.RuntimeState.Get(steward.StewardID).ActiveAgentWakeLeases.GetValueOrDefault(worker.AgentID) == null, TimeSpan.FromSeconds(60)), Log());

            svc.RuntimeState.RecordDependencyHealth(steward.StewardID, StewardWakeRecovery.DependencyKey(worker.AgentID), true, "ok", "the half minute is over");
            Assert.True(SpinWait.SpinUntil(() => { svc.SubAgentRunner.Wake(steward, worker, "Once more."); return Volatile.Read(ref asked) > 2; }, TimeSpan.FromSeconds(60)), Log());
            string fresh = WithTools(provider)[2];
            Assert.Contains("BLUE-HERON", fresh);
            Assert.Contains("have not read or answered them yet", fresh);
            Assert.False(SaidBefore(fresh, "Looking around."));
        }

        [Fact]
        public void ARateLimitIsNotALongConversation()
        {
            Model((_, _) => LlmSendingKit.Ok());
            const string perMinute = "Request too large: too many tokens per minute, limit 30000 tokens";
            Assert.False(svc.RefusedAsTooLong(new RemoteLLMException(RemoteLLMFailureKind.RateLimited, perMinute, "p", "m", HttpStatusCode.TooManyRequests), 180_000));
            Assert.False(svc.RefusedAsTooLong(new RemoteLLMException(RemoteLLMFailureKind.InvalidRequest, TooLong, "p", "m", HttpStatusCode.BadRequest), 9_000));
            Assert.True(svc.RefusedAsTooLong(new RemoteLLMException(RemoteLLMFailureKind.InvalidRequest, TooLong, "p", "m", HttpStatusCode.BadRequest), 180_000));
        }

        [Fact]
        public async Task ALimitIsOnlyShownWhenTheModelsSizeIsKnown()
        {
            Model((_, _) => LlmSendingKit.Ok());
            Assert.Null(await svc.ContextCeilingAsync(steward.StewardID));
        }
    }
}
