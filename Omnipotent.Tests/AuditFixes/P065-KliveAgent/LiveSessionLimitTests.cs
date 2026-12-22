using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Talk;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.P065KliveAgent;

/// <summary>A voice session is only started when the voice lane may run, and one nobody ends is ended.</summary>
public sealed class LiveSessionLimitTests
{
    private static KliveAgentTalkSettings Settings(int minutes = 240, int quiet = 15, int most = 3) => new(true, "m", "marin", 20, 500, "", 20, 10, 0.05, 0.02, "low", "", "", "", false, 3, 48_000)
    {
        MaxSessionMinutes = minutes, MaxQuietMinutes = quiet, MaxSessions = most,
    };

    private sealed class Sideband : IOpenAILiveSideband
    {
        public List<JObject> Events = new();
        public int Closes;
        public bool Up = true;
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string SessionId => "s";
        public bool IsOpen => Up;
        public async IAsyncEnumerable<JObject> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var e in Events) { await Task.Yield(); yield return e; }
        }
        public Task AppendThinkingAsync(string? delegationId, string content, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AppendCommentaryAsync(string? delegationId, string content, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AppendInstructionsAsync(string content, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseSessionAsync(CancellationToken cancellationToken = default) { Interlocked.Increment(ref Closes); Closed.TrySetResult(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // ── I0533 ──

    [Fact]
    public void OnlySoManySessions_AreOpenAtOnce()
    {
        var limits = new LiveSessionLimits();
        var one = limits.Open(Settings(most: 2), DateTime.UtcNow);
        limits.Open(Settings(most: 2), DateTime.UtcNow);
        Assert.Contains("already open", Assert.Throws<OpenAILiveException>(() => limits.Open(Settings(most: 2), DateTime.UtcNow)).Message);
        limits.End(one);
        limits.End(one);
        limits.Open(Settings(most: 2), DateTime.UtcNow);
        Assert.Equal(2, limits.OpenCount);
    }

    [Fact]
    public async Task ASession_EndsForItsAge_OrWhenNobodySpeaks()
    {
        var limits = new LiveSessionLimits();
        var start = DateTime.UtcNow.AddMinutes(-20);
        var session = limits.Open(Settings(minutes: 60), start);
        Assert.Contains("nobody has spoken", limits.ReasonToEnd(session, DateTime.UtcNow, null));

        var sideband = limits.Watch(session, new Sideband { Events = { new JObject { ["type"] = "session.input_transcript.delta" } } }, () => null, _ => { });
        await foreach (var _ in sideband.ReadEventsAsync(default)) { }
        Assert.Null(limits.ReasonToEnd(session, DateTime.UtcNow, null));
        Assert.Contains("open for 60 min", limits.ReasonToEnd(session, start.AddMinutes(60), null));

        var unlimited = limits.Open(Settings(minutes: 0, quiet: 0), start.AddDays(-2));
        Assert.Null(limits.ReasonToEnd(unlimited, DateTime.UtcNow, null));
        limits.End(session);
    }

    [Fact]
    public async Task AnOverdueSession_IsClosed_ThroughTheSidebandItHasNow_AndNotAfterItEnded()
    {
        var limits = new LiveSessionLimits(TimeSpan.FromMilliseconds(20));
        var session = limits.Open(Settings(quiet: 1), DateTime.UtcNow.AddMinutes(-5));
        var dropped = new Sideband { Up = false };
        var again = new Sideband();
        limits.Watch(session, dropped, () => null, _ => { });
        await Task.Delay(100);
        limits.Watch(session, again, () => null, _ => { });
        await again.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, dropped.Closes);
        limits.End(session);
        await Task.Delay(100);
        int closes = again.Closes;
        await Task.Delay(150);
        Assert.Equal(closes, again.Closes);
    }

    // ── I0534 ──

    private static LlmService Service(LlmRoutePolicy? voice)
    {
        var doc = new LlmRoutingDocument();
        if (voice != null) doc.Lanes["KliveAgent/voice"] = voice;
        return new LlmService(new HttpClient()) { Routing = LlmRoutingStore.InMemory(doc) };
    }

    [Fact]
    public async Task ABlockedVoiceLane_StartsNoSession()
    {
        Assert.Null(new KliveLLMTalkVoice(Service(null), new LiveSessionLimits()).Unavailable);
        Assert.Contains("paused", new KliveLLMTalkVoice(Service(new LlmRoutePolicy { Paused = true }), new LiveSessionLimits()).Unavailable);
        Assert.NotNull(new KliveLLMTalkVoice(Service(new LlmRoutePolicy { Spending = LlmSpending.Never }), new LiveSessionLimits()).Unavailable);

        var limits = new LiveSessionLimits();
        var voice = new KliveLLMTalkVoice(Service(new LlmRoutePolicy { Paused = true }), limits, () => Task.FromResult<KliveAgentTalkSettings?>(Settings()));
        await Assert.ThrowsAsync<OpenAILiveException>(() => voice.CreateSessionAsync(new JObject(), "v=0\r\n", default));
        Assert.Equal(0, limits.OpenCount);
    }

    [Fact]
    public async Task WhatOpenSessionsHaveCost_CountsAgainstTheBudget()
    {
        var limits = new LiveSessionLimits();
        var voice = new KliveLLMTalkVoice(Service(new LlmRoutePolicy { Budget = new LlmBudget { DailyUsd = 1, Action = "block" } }), limits);
        var session = limits.Open(Settings(), DateTime.UtcNow);
        Assert.Null(voice.Unavailable);

        var usage = new JObject { ["type"] = "session.usage.updated", ["usage"] = new JObject { ["seconds"] = 1800, ["active_seconds"] = 1500, ["paused_seconds"] = 300 } };
        await foreach (var _ in limits.Watch(session, new Sideband { Events = { usage } }, () => null, _ => { }).ReadEventsAsync(default)) { }
        Assert.Equal(1.35, limits.RunningCostUsd(DateTime.UtcNow), 3);
        Assert.Contains("budget", voice.Unavailable);
        Assert.Contains("budget", limits.ReasonToEnd(session, DateTime.UtcNow, voice.Unavailable));
        limits.End(session);
        Assert.Null(voice.Unavailable);
    }
}
