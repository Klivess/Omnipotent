using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using Xunit.Abstractions;

namespace Omnipotent.Tests.KliveLLM;

/// <summary>How long each router keeps a prefix, learned from the calls themselves.</summary>
public class RouterPrefixSurvivalTests
{
    private readonly ITestOutputHelper output;
    public RouterPrefixSurvivalTests(ITestOutputHelper output) => this.output = output;

    private static LlmCallRecord Call(string router, string session, int turn, double atSeconds, bool served, int completion = 100, int providerMs = 1_000) => new()
    {
        Router = router, SessionId = session, CacheEpochTurn = turn, StartedMs = (long)(atSeconds * 1000), Outcome = LlmOutcome.Ok, CacheMetrics = true,
        PromptTokens = 100_000, CachedTokens = served ? 98_000 : 0, CompletionTokens = completion, ProviderMs = providerMs,
    };

    /// <summary>A served call, and the next one of its session <paramref name="gap"/> seconds later.</summary>
    internal static void Pair(RouterPrefixSurvival meter, string router, string session, double gap, bool kept, bool firstServed = true)
    {
        meter.Observe(Call(router, session, 1, 0, firstServed));
        meter.Observe(Call(router, session, 2, gap, kept));
    }

    private static RouterPrefixSurvival ShortLived()
    {
        var meter = new RouterPrefixSurvival();
        for (int i = 0; i < 20; i++)
        {
            Pair(meter, "short", "a" + i, 20, kept: true);
            Pair(meter, "short", "b" + i, 50, kept: true);
            Pair(meter, "short", "c" + i, 80, kept: i % 2 == 0);
            Pair(meter, "short", "d" + i, 200, kept: false);
        }
        return meter;
    }

    [Fact]
    public void ALifetimeIsLearnedPerRouter()
    {
        var meter = ShortLived();
        Assert.Equal(TimeSpan.FromSeconds(60), meter.KeptFor("short"));
        Assert.Equal(TimeSpan.FromSeconds(180), meter.GoneAfter("short"));
        Assert.Null(meter.KeptFor("other"));
        Assert.Null(meter.GoneAfter("other"));
        Assert.Null(meter.KeptFor(null));

        // A router never seen to lose one sets no limit.
        for (int i = 0; i < 20; i++) Pair(meter, "long", "l" + i, 200, kept: true);
        Assert.Null(meter.KeptFor("long"));
    }

    [Fact]
    public void AProviderThatServesNothing_TeachesNothingAboutItsLifetime()
    {
        var meter = ShortLived();
        for (int i = 0; i < 300; i++) Pair(meter, "short", "o" + i, 20, kept: false, firstServed: false);
        Assert.Equal(TimeSpan.FromSeconds(60), meter.KeptFor("short"));
    }

    /// <summary>All agents of the fleet begin with the same 27,000 tokens, and those are always there. Of a small prompt that is
    /// more than half, which is not the same as keeping it.</summary>
    [Fact]
    public void ThePartThatEveryAgentShares_DoesNotCountAsAPrefixThatWasKept()
    {
        var meter = new RouterPrefixSurvival();
        for (int i = 0; i < 40; i++)
            foreach (var (turn, at, cached) in new[] { (1, 0.0, 39_000), (2, 20.0, 39_000), (3, 420.0, 27_000) })
            {
                var call = Call("router", "s" + i, turn, at, served: true);
                (call.PromptTokens, call.CachedTokens) = (40_000, cached);
                meter.Observe(call);
            }
        Assert.NotNull(meter.GoneAfter("router"));
    }

    /// <summary>What a call waits in our own queue is no pause of the provider's.</summary>
    [Fact]
    public void ThePauseIsCountedFromWhenACallWasSent()
    {
        RouterPrefixSurvival Learned(int queueMs)
        {
            var meter = new RouterPrefixSurvival();
            for (int i = 0; i < 40; i++)
            {
                var first = Call("router", "s" + i, 1, 0, served: true);
                first.QueueMs = queueMs;
                meter.Observe(first);
                meter.Observe(Call("router", "s" + i, 2, 400, served: false));
                Pair(meter, "router", "t" + i, 20, kept: true);
            }
            return meter;
        }
        Assert.True(Learned(0).GoneAfter("router") > TimeSpan.FromSeconds(180));
        Assert.True(Learned(320_000).GoneAfter("router") < TimeSpan.FromSeconds(180)); // sent 80 s apart
    }

    [Fact]
    public void WhatWasLearnedOfLongGaps_OutlivesThousandsOfShortOnes()
    {
        var meter = ShortLived();
        for (int i = 0; i < 6_000; i++) Pair(meter, "short", "n" + i, 20, kept: true);
        Assert.Equal(TimeSpan.FromSeconds(60), meter.KeptFor("short"));
    }

    /// <summary>A conversation taken for gone starts a new epoch. Only such calls can show that the router keeps it longer
    /// than one bad afternoon made it look, so those that sent the same text again count.</summary>
    [Fact]
    public void CallsServedAfterAPauseThatWasTakenForTheEnd_CorrectTheLifetime()
    {
        var meter = ShortLived();
        void Again(string session, LlmCallFlags flags)
        {
            meter.Observe(Call("short", session, 5, 0, true));
            var call = Call("short", session, 1, 200, true);
            call.Flags = flags;
            meter.Observe(call);
        }
        for (int i = 0; i < 60; i++) Again("cold" + i, LlmCallFlags.ColdStart);
        Assert.Equal(TimeSpan.FromSeconds(180), meter.GoneAfter("short"));
        for (int i = 0; i < 60; i++) Again("same" + i, LlmCallFlags.ColdStart | LlmCallFlags.AfterPause);
        Assert.Null(meter.GoneAfter("short"));
    }

    [Fact]
    public void AnAnswerMayRunAsLongAsThePrefixIsKept_AtThePaceOfTheRouter()
    {
        var meter = ShortLived();
        Assert.Equal(1_920, meter.AnswerTokens("short")); // no pace known yet: 48 s at the assumed 40
        for (int i = 0; i < 30; i++) meter.Observe(Call("short", "v" + i, 1, 0, true, completion: 5_000, providerMs: 100_000));
        // 60 s, less a fifth, at 50 tokens a second.
        Assert.Equal(2_400, meter.AnswerTokens("short"));
        // A router that keeps a prefix for long is still bound by the time one request may take (half of five minutes).
        Assert.Equal(6_000, meter.AnswerTokens("other"));
        Assert.Null(meter.AnswerTokens(null));
    }

    [Fact]
    public void AQuestionAskedAgainInOtherWords_BeginsWithTheSamePictures()
    {
        var llm = new global::Omnipotent.Services.KliveLLM.KliveLLM();
        var sessions = (Dictionary<string, global::Omnipotent.Services.KliveLLM.KliveLLM.KliveLLMSession>)typeof(global::Omnipotent.Services.KliveLLM.KliveLLM)
            .GetField("sessions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(llm)!;
        string Sent(string id, string words)
        {
            llm.StartToolSession(id, "system");
            llm.AppendUserContentToToolSession(id, words, new List<(byte[], string)> { (new byte[] { 1, 2, 3 }, "image/jpeg") }, preservePromptPrefix: true, stampReceipt: false, imagesFirst: true);
            return Newtonsoft.Json.JsonConvert.SerializeObject(sessions[id].structuredMessages);
        }
        string first = Sent("a", "Write the JSON now."), again = Sent("b", "Write the JSON now. Your previous reply could not be used.");
        int same = first.Zip(again).TakeWhile(p => p.First == p.Second).Count();
        Assert.True(same >= first.IndexOf("Write the JSON now.", StringComparison.Ordinal) + "Write the JSON now.".Length);
        Assert.True(first.IndexOf("base64", StringComparison.Ordinal) < first.IndexOf("Write the JSON", StringComparison.Ordinal));
    }

    /// <summary>The live ledger, when a copy is given (pages of /klivellm/calls, which name two fields differently): what the meter makes of each router. Not run without one.</summary>
    [Fact]
    public void OnTheRealLedger()
    {
        string? dir = Environment.GetEnvironmentVariable("KLIVELLM_LEDGER_JSON");
        if (string.IsNullOrEmpty(dir)) return;
        var calls = Directory.GetFiles(dir, "calls_*.json").SelectMany(f => JToken.Parse(File.ReadAllText(f)) is JArray a ? a : new JArray())
            .Select(j => { ((JObject)j).Remove("flags"); var c = j.ToObject<LlmCallRecord>()!; c.SessionId = (string?)j["session"]; c.CacheEpochTurn = (int?)j["epochTurn"] ?? 0; return c; }).OrderBy(c => c.EndedMs).ToList();
        var meter = new RouterPrefixSurvival();
        foreach (var c in calls) meter.Observe(c);
        foreach (string router in calls.Select(c => c.Router).Distinct())
            output.WriteLine($"{router}: kept {meter.KeptFor(router)?.TotalSeconds}, gone {meter.GoneAfter(router)?.TotalSeconds}, answer {meter.AnswerTokens(router)}");
    }
}
