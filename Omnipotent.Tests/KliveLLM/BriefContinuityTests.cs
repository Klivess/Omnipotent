using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.Demiurge;
using Xunit.Abstractions;
using Llm = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM;

public class BriefContinuityTests(ITestOutputHelper output)
{
    private const string Id = "demiurge-commander-continuity-test";
    private static readonly DateTime Now = new(2026, 9, 5, 12, 0, 0, DateTimeKind.Utc);
    private static Llm.KliveLLMSession Session(Llm llm) =>
        ((Dictionary<string, Llm.KliveLLMSession>)typeof(Llm).GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(llm)!)[Id];
    private static ToolSessionBriefSection[] Brief(string directive = "Do the work", string clock = "12:00", bool approval = true) =>
        new[]
        {
            new ToolSessionBriefSection("directives", "── DIRECTIVES ──\n" + directive + "\n"),
            new ToolSessionBriefSection("plan", "── PLAN ──\n" + new string('p', 4000) + "\n"),
            new ToolSessionBriefSection("trigger", "── TRIGGER ──\nNow: " + clock + "\ncontinue\n", AlwaysSend: true),
        }.Concat(approval ? new[] { new ToolSessionBriefSection("approvals", "── APPROVALS ──\nBuy once\n") } : Array.Empty<ToolSessionBriefSection>()).ToArray();
    private static Llm.BriefSessionStart Begin(Llm llm, ToolSessionBriefSection[]? brief = null,
        string key = "route", int budget = 80_000, DateTime? now = null, string system = "SYSTEM") =>
        llm.StartOrContinueBriefedToolSession(Id, system, brief ?? Brief(), key, budget, now ?? Now);

    [Fact]
    public void WakeUpdate_PreservesEverySentByteAndRefreshesChangedAndClearedState()
    {
        var llm = new Llm();
        Assert.False(Begin(llm).Continued);
        CompleteBatch(Session(llm), 1);
        string sent = JsonConvert.SerializeObject(Session(llm).structuredMessages);
        int count = Session(llm).structuredMessages.Count;

        var result = Begin(llm, Brief("Do not buy anything", "12:01", approval: false));
        Assert.True(result.Continued);
        Assert.Equal(sent, JsonConvert.SerializeObject(Session(llm).structuredMessages.Take(count)));
        string delta = HFWrapper.ContentToText(Session(llm).structuredMessages[^1].content);
        Assert.Contains("Do not buy anything", delta);
        Assert.Contains("SECTION CLEARED: approvals", delta);
        Assert.Contains("12:01", delta);
        Assert.DoesNotContain(new string('p', 100), delta);
        Assert.True(result.AppendedTokens < result.FullBriefTokens / 4);
    }

    [Fact]
    public void Journal_SendsOnlyUnseenEntriesEvenWhenOldRenderingBecomesCompact()
    {
        var llm = new Llm();
        ToolSessionBriefSection Journal(string one, bool more) => new("events", "── EVENTS ──\n" + one,
            new[] { new ToolSessionBriefEntry("1:", one) }.Concat(more ? new[] { new ToolSessionBriefEntry("2:", "NEW EVENT") } : []).ToArray());
        Begin(llm, Brief().Append(Journal("OLD VERBATIM", false)).ToArray());
        Begin(llm, Brief().Append(Journal("OLD COMPACT", true)).ToArray());
        string delta = HFWrapper.ContentToText(Session(llm).structuredMessages[^1].content);
        Assert.Contains("NEW EVENT", delta);
        Assert.DoesNotContain("OLD", delta);
    }

    [Theory]
    [InlineData("configuration-changed")]
    [InlineData("idle-expired")]
    [InlineData("context-limit")]
    [InlineData("incomplete-tool-batch")]
    public void IncompatibleOrUnsafeSession_RehydratesCurrentState(string reason)
    {
        var llm = new Llm();
        Begin(llm);
        if (reason == "incomplete-tool-batch") CompleteBatch(Session(llm), 1, complete: false);
        if (reason == "context-limit") Session(llm).lastPromptTokens = 90_000;
        var start = Begin(llm, Brief("LATEST DIRECTIVE"), key: reason == "configuration-changed" ? "new-route" : "route",
            now: reason == "idle-expired" ? Now.AddMinutes(11) : Now);
        Assert.False(start.Continued);
        Assert.Equal(reason, start.Reason);
        Assert.Equal(2, Session(llm).structuredMessages.Count);
        Assert.Contains("LATEST DIRECTIVE", HFWrapper.ContentToText(Session(llm).structuredMessages[1].content));
    }

    [Fact]
    public void ChangedSystemOrTools_RotateWithoutMixingAssignments()
    {
        var llm = new Llm();
        Begin(llm);
        Assert.False(Begin(llm, system: "NEW ASSIGNMENT").Continued);
        var tools = new List<HFWrapper.HFTool>();
        string first = StewardPromptContinuity.CompatibilityKey("provider", "model", tools);
        // A model changed on the KliveLLM page starts a fresh session: the old one's prefix is not in its cache.
        Assert.NotEqual(first, StewardPromptContinuity.CompatibilityKey("provider", "other-model", tools));
        tools.Add(new() { function = new() { name = "new-tool", description = "changed" } });
        Assert.NotEqual(first, StewardPromptContinuity.CompatibilityKey("provider", "model", tools));
    }

    [Fact]
    public void Compaction_ProtectsLatestDirectiveAndClearedApprovalInsteadOfObsoleteSeed()
    {
        var llm = new Llm();
        Begin(llm);
        for (int i = 0; i < 12; i++) CompleteBatch(Session(llm), i);
        Begin(llm, Brief("CURRENT POLICY", approval: false));
        for (int i = 12; i < 22; i++) CompleteBatch(Session(llm), i);
        Assert.True(Llm.CompactToolSessionIfNeeded(Session(llm), 7000, 4, 1));
        string seed = HFWrapper.ContentToText(Session(llm).structuredMessages[1].content);
        Assert.Contains("CURRENT POLICY", seed);
        Assert.DoesNotContain("Buy once", seed);
        Assert.True(Llm.HasCompleteToolExchanges(Session(llm).structuredMessages));
        // The next refresh must not assume a forgotten update is still present.
        Assert.True(Begin(llm, Brief("CURRENT POLICY", "12:02", approval: false)).Continued);
    }

    [Fact]
    public async Task ImpossibleWindow_FailsBeforeNetworkRatherThanClippingCurrentDirectives()
    {
        var llm = new Llm();
        Begin(llm, Brief(new string('D', 20_000)));
        string original = HFWrapper.ContentToText(Session(llm).structuredMessages[1].content);
        var response = await llm.QueryToolSessionAsync(Id, new(), maxTokensOverride: 500,
            contextWindowTokensOverride: 4000, enableOpenRouterContextCompression: true);
        Assert.False(response.Success);
        Assert.Contains("authoritative brief", response.ErrorMessage);
        Assert.Equal(original, HFWrapper.ContentToText(Session(llm).structuredMessages[1].content));
    }

    [Fact]
    public void StructuredCommanderBrief_IsIdenticalToExistingSeedAndKeepsJournalIdentities()
    {
        var sections = new List<ToolSessionBriefSection>();
        var events = Enumerable.Range(1, 60).Select(i => new StewardEvent
        {
            Sequence = i, Timestamp = Now, Type = StewardEventTypes.CommanderMessage, Author = "commander", Text = $"Entry {i}",
        }).ToList();
        string seed = StewardCommanderPrompts.BuildWakeSeed(new Steward { StewardID = "p", Goal = "Build" },
            new StewardDigest(), events, new(), "go", directivesBlock: "── SOME BODY HEADING ──\nObey this", briefSections: sections);
        Assert.Equal(seed, ToolSessionBriefState.FullText(sections));
        Assert.Single(sections.Where(section => section.Key == "directives"));
        var journal = Assert.Single(sections.Where(section => section.Key == "recent-events"));
        Assert.Equal(60, journal.Entries!.Count);
        Assert.Equal("1:", journal.Entries[0].Key);
        Assert.Equal("60:", journal.Entries[^1].Key);
        Assert.True(sections.Single(section => section.Key == "trigger").AlwaysSend);
    }

    [Fact]
    public void RollingBreakpoints_CacheToolsAndPinPreviousWriteAcrossLargeBatchesWithoutEditingHistory()
    {
        var llm = new Llm();
        Begin(llm);
        CompleteBatch(Session(llm), 0);
        int priorCount = Session(llm).structuredMessages.Count;
        for (int i = 1; i < 25; i++) CompleteBatch(Session(llm), i);
        string original = JsonConvert.SerializeObject(Session(llm).structuredMessages);
        var payload = new HFWrapper.HFLLMInferenceRequest();
        payload.BuildMessagesFromList(Session(llm).structuredMessages);
        Llm.ApplyPromptCaching(ref payload, Router(), priorCount);
        var json = JObject.FromObject(payload);
        Assert.NotNull(json["messages"]![priorCount - 1]!["content"]![0]!["cache_control"]);
        Assert.NotNull(json["messages"]!.Last!["content"]![0]!["cache_control"]);
        Assert.Equal(3, json.SelectTokens("$..messages[*].content[*].cache_control").Count());
        Assert.Equal(original, JsonConvert.SerializeObject(Session(llm).structuredMessages));
        Assert.Equal("tool", payload.messages[^1].role);
    }

    [Fact]
    public void MediaBreakpoint_DoesNotAddWhitespaceOrMutateParts()
    {
        var text = new HFWrapper.HFTextPart { text = "screenshot" };
        var content = new List<object> { text, new HFWrapper.HFImagePart() };
        var payload = new HFWrapper.HFLLMInferenceRequest { messages = [new() { role = "user", content = content }] };
        Llm.ApplyConversationCacheBreakpoint(payload);
        Assert.Equal(2, Assert.IsType<List<object>>(payload.messages[0].content).Count);
        Assert.Null(text.cache_control);
        Assert.Equal("screenshot", HFWrapper.ContentToText(payload.messages[0].content));
    }

    [Fact]
    public void ReferenceBudget_ReducesReplayButPreservesDirectivesApprovalsAndPolicyEvents()
    {
        var journal = Enumerable.Range(1, 30).Select(i => new ToolSessionBriefEntry(i.ToString(),
            new string((char)('a' + i % 20), 3000), MustKeep: i == 1)).ToArray();
        var raw = Brief().Append(new ToolSessionBriefSection("files", new string('f', 16000)))
            .Append(new ToolSessionBriefSection("recent-events", "── EVENTS ──\n" + string.Join("\n", journal.Select(entry => entry.Text)), journal)).ToArray();
        var fitted = StewardPromptContinuity.FitReferences(raw);
        Assert.Equal(raw.Single(s => s.Key == "directives"), fitted.Single(s => s.Key == "directives"));
        Assert.Equal(raw.Single(s => s.Key == "approvals"), fitted.Single(s => s.Key == "approvals"));
        Assert.True(ToolSessionBriefState.FullText(fitted).Length < ToolSessionBriefState.FullText(raw).Length / 3);
        var entries = fitted.Single(s => s.Key == "recent-events").Entries!;
        Assert.Contains(entries, entry => entry.Key == "1");
        Assert.Contains(entries, entry => entry.Key == "30");
    }

    [Fact]
    public void EmptyCacheDetails_AreUnknownWhereasExplicitZeroIsMeasured()
    {
        var missing = JsonConvert.DeserializeObject<HFWrapper.HFLLMInferenceResponse.PromptTokensDetails>("{\"audio_tokens\":40}")!;
        var zero = JsonConvert.DeserializeObject<HFWrapper.HFLLMInferenceResponse.PromptTokensDetails>("{\"cached_tokens\":0}")!;
        Assert.False(missing.HasCacheReadMetrics);
        Assert.True(zero.HasCacheReadMetrics);
    }

    [Fact]
    public void MultiWakeReplay_MeasuresWeightedReuseAndAbsoluteUncachedVolumeIncludingColdStarts()
    {
        var legacy = Replay(continuity: false);
        var current = Replay(continuity: true);
        output.WriteLine($"Replay: real commander doctrine/tool schemas with synthetic reference data; 24 wakes x 8 turns, 600-token tool results; cold starts and rotations included. " +
            $"Before: {legacy.Hit:P2}, {legacy.Uncached:N0} uncached character-equivalent tokens, {legacy.Total:N0} total. " +
            $"After: {current.Hit:P2}, {current.Uncached:N0} uncached, {current.Total:N0} total, {current.Rotations} rotations. " +
            $"Uncached reduction: {1 - current.Uncached / legacy.Uncached:P2}. " +
            $"Input cost at 10% cached-read price: {1 - (current.Uncached + .1 * (current.Total - current.Uncached)) / (legacy.Uncached + .1 * (legacy.Total - legacy.Uncached)):P2} lower.");
        Assert.True(current.Uncached < legacy.Uncached * .55);
        Assert.True(current.Hit > .95);
        // The doctrine and tool schemas are re-read from cache on every turn either way, and are most of the input.
        // Counted in, they pull the ratio towards 1 with every tool added, whatever continuity saves.
        double Cost((double Hit, double Uncached, double Total, int Rotations, double FixedReads) run, double readRate) =>
            run.Uncached + readRate * (run.Total - run.Uncached - run.FixedReads);
        void Cheaper(double readRate, double atMost)
        {
            double ratio = Cost(current, readRate) / Cost(legacy, readRate);
            Assert.True(ratio < atMost, $"at a cached-read price of {readRate:P0}, continuity costs {ratio:P1} of a fresh seed per wake");
        }
        Cheaper(.1, .65);
        Cheaper(.25, .75);
        Assert.True(current.Rotations > 0); // the benchmark must exercise bounded rebasing
    }

    private static (double Hit, double Uncached, double Total, int Rotations, double FixedReads) Replay(bool continuity)
    {
        var llm = new Llm();
        string previous = "";
        double total = 0, reused = 0, fixedReads = 0;
        int rotations = 0;
        var steward = new Steward { StewardID = "replay", Name = "Replay", Goal = "Execute the plan" };
        string doctrine = StewardCommanderAgent.BuildSystemPrompt(steward, visionEnabled: false);
        var tools = StewardToolFacade.Fold(StewardAgentToolCatalog.BuildCommanderCanonical(visionEnabled: false));
        string toolPrefix = JsonConvert.SerializeObject(tools) + "\n";
        for (int wake = 0; wake < 24; wake++)
        {
            var brief = new[]
            {
                new ToolSessionBriefSection("directives", "Steward rules\n" + new string('d', 5000)),
                new ToolSessionBriefSection("state", $"State revision: {wake}\n" + new string('s', 800)),
                new ToolSessionBriefSection("files", "── FILES ──\n" + new string('f', 16000)),
                new ToolSessionBriefSection("knowledge", "── KNOWLEDGE ──\n" + new string('k', 16000)),
                new ToolSessionBriefSection("kliveagent", "── CAPABILITIES ──\n" + new string('r', 16000)),
                new ToolSessionBriefSection("trigger", $"Now: wake {wake}\nContinue the next task.\n", AlwaysSend: true),
            };
            if (continuity)
            {
                var start = Begin(llm, StewardPromptContinuity.FitReferences(brief).ToArray(), budget: 96_000, system: doctrine);
                if (!start.Continued && wake > 0) rotations++;
            }
            else
            {
                llm.StartToolSession(Id, doctrine);
                llm.AppendCacheStableWakeSeedToToolSession(Id, ToolSessionBriefState.FullText(brief));
            }
            for (int turn = 0; turn < 8; turn++)
            {
                var payload = new HFWrapper.HFLLMInferenceRequest();
                payload.BuildMessagesFromList(Session(llm).structuredMessages);
                Llm.ApplyPromptCaching(ref payload, new(Llm.LLMProvider.AIRouter, "test", "https://example.invalid", "unused", "test"));
                string current = toolPrefix + string.Join("\n", payload.messages.Select(message => JsonConvert.SerializeObject(message)));
                int prefix = 0;
                while (prefix < Math.Min(previous.Length, current.Length) && previous[prefix] == current[prefix]) prefix++;
                total += current.Length / 4.0;
                reused += prefix / 4.0;
                int fixedLength = toolPrefix.Length + JsonConvert.SerializeObject(payload.messages[0]).Length;
                fixedReads += Math.Min(prefix, fixedLength) / 4.0;
                previous = current;
                CompleteBatch(Session(llm), wake * 8 + turn);
            }
        }
        return (reused / total, total - reused, total, rotations, fixedReads);
    }

    // ── The dead zone: past what the provider kept, short of what used to make us rotate ──

    /// <summary>
    /// The rotation limit is a CEILING now, not a constant, and the measurement is what bounds it —
    /// never the other way round. If this ever inverted, the survival meter's own ceiling
    /// (BriefSessionIdleLimit − 30s) would feed back into the limit that produced it and collapse
    /// both to the floor.
    /// </summary>
    [Fact]
    public void RotationLimit_IsBoundedByTheConstant_AndFallsBackToItWithoutEvidence()
    {
        Assert.True(Llm.MinimumBriefSessionIdleLimit < Llm.BriefSessionIdleLimit);
        Assert.True(Llm.EffectiveBriefIdleLimit() <= Llm.BriefSessionIdleLimit);
        Assert.True(Llm.EffectiveBriefIdleLimit() >= Llm.MinimumBriefSessionIdleLimit);
        // With nothing measured the honest answer is the constant: a rotation policy must not act on a
        // lifetime nobody has observed. Asked with the measurement given, because the process-wide curve
        // is fed by every test that completes AIRouter calls.
        Assert.Equal(Llm.BriefSessionIdleLimit, Llm.EffectiveBriefIdleLimit(null));

        // A measured lifetime is used as it is between the floor and the ceiling, and never outside them.
        TimeSpan between = (Llm.MinimumBriefSessionIdleLimit + Llm.BriefSessionIdleLimit) / 2;
        Assert.Equal(between, Llm.EffectiveBriefIdleLimit(between));
        Assert.Equal(Llm.MinimumBriefSessionIdleLimit, Llm.EffectiveBriefIdleLimit(TimeSpan.FromSeconds(1)));
        Assert.Equal(Llm.BriefSessionIdleLimit, Llm.EffectiveBriefIdleLimit(Llm.BriefSessionIdleLimit + TimeSpan.FromHours(1)));
    }

    [Fact]
    public void ASession_IsJudgedByTheRouterThatServedIt()
    {
        var llm = new Llm { FairUse = new AIRouterFairUseLimiter() };
        Begin(llm);
        var session = Session(llm);
        session.lastUpdated = Now;
        session.lastRouterId = "short";
        // Nothing known about the router: the constant.
        Assert.False(llm.PrefixIsGone(session, Now + TimeSpan.FromMinutes(6)));
        for (int i = 0; i < 40; i++) RouterPrefixSurvivalTests.Pair(llm.PrefixSurvival, "short", "s" + i, i % 2 == 0 ? 20 : 200, kept: i % 2 == 0);
        Assert.True(llm.PrefixIsGone(session, Now + TimeSpan.FromMinutes(6)));
        Assert.False(llm.PrefixIsGone(session, Now + TimeSpan.FromMinutes(2)));
        session.lastRouterId = "other";
        Assert.False(llm.PrefixIsGone(session, Now + TimeSpan.FromMinutes(6)));
        // AIRouter too: how long its prefixes are kept 99 times in 100, which the queue goes by, is not when they are gone.
        session.lastRouterId = LlmRouterIds.AIRouter;
        Assert.False(llm.PrefixIsGone(session, Now + TimeSpan.FromMinutes(6)));
        for (int i = 0; i < 40; i++) RouterPrefixSurvivalTests.Pair(llm.PrefixSurvival, LlmRouterIds.AIRouter, "a" + i, i % 2 == 0 ? 20 : 200, kept: i % 2 == 0);
        Assert.True(llm.PrefixIsGone(session, Now + TimeSpan.FromMinutes(6)));
        session.lastRouterId = "short";
        session.briefState = null;
        Assert.False(llm.PrefixIsGone(session, Now.AddHours(4)));
    }

    /// <summary>The queue then goes by seats alone, and a conversation that keeps its name through a long pause keeps its seat
    /// from others: so with the switch off a pause ends a conversation as soon as it did before, and only on that router.</summary>
    [Fact]
    public void WithTheSwitchOff_APauseEndsAConversationOnAIRouterAsItDid()
    {
        var llm = new Llm { FairUse = new AIRouterFairUseLimiter() };
        Assert.Equal(Llm.BriefSessionIdleLimit, llm.BriefIdleLimitOn(LlmRouterIds.AIRouter));
        Assert.False(llm.PauseEndsPrefix(LlmRouterIds.AIRouter));
        llm.FairUse.SetNewcomersUseIdleSlots(false);
        Assert.Equal(Llm.EffectiveBriefIdleLimit(), llm.BriefIdleLimitOn(LlmRouterIds.AIRouter));
        Assert.True(llm.PauseEndsPrefix(LlmRouterIds.AIRouter));
        Assert.Equal(Llm.BriefSessionIdleLimit, llm.BriefIdleLimitOn("other"));
        Assert.False(llm.PauseEndsPrefix("other"));
        // Where a router was seen to forget, it is a new conversation to the queue with the switch on too.
        llm.FairUse.SetNewcomersUseIdleSlots(true);
        for (int i = 0; i < 40; i++) RouterPrefixSurvivalTests.Pair(llm.PrefixSurvival, LlmRouterIds.AIRouter, "a" + i, i % 2 == 0 ? 20 : 200, kept: i % 2 == 0);
        Assert.True(llm.PauseEndsPrefix(LlmRouterIds.AIRouter));
    }

    [Fact]
    public void PrefixIsDead_TracksTheEffectiveLimit_AndOnlyAppliesToBriefedSessions()
    {
        var llm = new Llm();
        Begin(llm);
        var session = Session(llm);
        session.lastUpdated = Now;

        Assert.False(Llm.PrefixIsDead(session, Now + Llm.EffectiveBriefIdleLimit()));
        Assert.True(Llm.PrefixIsDead(session, Now + Llm.EffectiveBriefIdleLimit() + TimeSpan.FromSeconds(1)));

        // A plain chat session has no authoritative brief to re-seed from, so there is nothing safe
        // to throw away and this must leave it alone.
        session.briefState = null;
        Assert.False(Llm.PrefixIsDead(session, Now.AddHours(4)));
    }

    /// <summary>
    /// What the mid-wake re-seed is actually worth. A wake that went quiet long enough for the
    /// provider to drop its prefix used to re-send the WHOLE retained transcript against a cache
    /// entry that no longer existed — measured over the live journal those turns averaged a 125K
    /// prompt and got ~20% of it back. Re-seeding trims the transcript to the retention budget, so
    /// the unavoidable cold turn is a small one and every turn after it extends a small warm prompt.
    /// </summary>
    [Fact]
    public void DeadPrefixReseed_TrimsTheTranscriptToTheRetentionBudget()
    {
        var llm = new Llm();
        Begin(llm);
        var session = Session(llm);
        for (int i = 0; i < 60; i++) CompleteBatch(Session(llm), i);

        int before = Llm.EstimateToolSessionTokens(session.structuredMessages);
        int budget = Llm.IrreducibleSessionTokens(session) + Llm.MaxRetainedHistoryTokens;
        Assert.True(before > budget, $"the fixture has to be over the budget to test anything (was {before} vs {budget})");

        Assert.True(Llm.CompactToolSessionIfNeeded(session, budget, keepRecent: 16, protectPrefixMessages: 1));
        int after = Llm.EstimateToolSessionTokens(session.structuredMessages);
        Assert.True(after <= budget, $"re-seed left {after} tokens against a {budget} budget");
        Assert.True(after < before);
        // The brief survives: re-seeding is not amnesia, it is dropping the retained transcript the
        // provider is no longer holding a prefix for.
        Assert.Contains(session.structuredMessages, m => HFWrapper.ContentToText(m.content).Contains("── DIRECTIVES ──"));
    }

    /// <summary>A session already inside the retention budget is left alone — there is nothing to
    /// save, and rewriting it would throw away history for no cache benefit at all.</summary>
    [Fact]
    public void DeadPrefixReseed_LeavesASmallSessionUntouched()
    {
        var llm = new Llm();
        Begin(llm);
        var session = Session(llm);
        CompleteBatch(session, 0);
        string before = JsonConvert.SerializeObject(session.structuredMessages);

        int budget = Llm.IrreducibleSessionTokens(session) + Llm.MaxRetainedHistoryTokens;
        Assert.False(Llm.CompactToolSessionIfNeeded(session, budget, keepRecent: 16, protectPrefixMessages: 1));
        Assert.Equal(before, JsonConvert.SerializeObject(session.structuredMessages));
    }

    private static void CompleteBatch(Llm.KliveLLMSession session, int index, bool complete = true)
    {
        session.structuredMessages.Add(new HFWrapper.HFMessage { role = "assistant", content = "Next action", tool_calls =
            [new() { id = $"call-{index}", function = new() { name = "read", arguments = "{}" } }] });
        if (complete) session.structuredMessages.Add(new HFWrapper.HFMessage
            { role = "tool", tool_call_id = $"call-{index}", name = "read", content = new string('x', 2400) });
    }
    private static Llm.RemoteLLMProviderConfiguration Router() =>
        new(Llm.LLMProvider.OpenRouter, "OpenRouter", "https://example.invalid", "unused", "test");
}
