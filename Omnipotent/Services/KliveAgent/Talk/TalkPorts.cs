using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.KliveAgent.Talk;

/// <summary>The receipt for a spoken turn handed to the agent.</summary>
internal sealed record TalkTurnReceipt(string? RequestId, bool Steering, bool Accepted, string? Error);

/// <summary>What a voice session needs from KliveAgent. Lets the session be exercised without a live agent.</summary>
internal interface ITalkBackend
{
    KliveAgentTalkHub Hub { get; }
    Task<TalkTurnReceipt> QueueTurnAsync(string conversationId, string text, string clientMessageId);
    bool CancelRun(string requestId);
    IReadOnlyList<AgentSteeringMessage>? GetSteering(string requestId);
    Task EnsureWarmAsync(string conversationId, ITalkListener listener, CancellationToken cancellationToken);
    Task<string?> PrepareContextAsync(string text);
    /// <summary>The conversation's messages, oldest first, for the voice to start with.</summary>
    IReadOnlyList<(bool User, string Text)> RecentHistory(string conversationId, int max);
    void RecordStage(string stage, long ms);
    void LogError(Exception ex, string message);
}

/// <summary>What a voice session needs from KliveLLM: GPT-Live on the OpenAI key, the AIRouter slot
/// reserve for the agent behind it, and the ledger.</summary>
internal interface ITalkVoice
{
    /// <summary>Null when GPT-Live can be used; otherwise why not (the OpenAI router is switched off, or the voice
    /// lane is paused, may not spend or has used its budget).</summary>
    string? Unavailable { get; }
    Task<OpenAILiveCreated> CreateSessionAsync(JObject session, string offerSdp, CancellationToken cancellationToken);
    Task<IOpenAILiveSideband> AttachAsync(string sessionId, CancellationToken cancellationToken);
    Task WarmAsync(CancellationToken cancellationToken);
    void EngageReserve(string ownerId, TimeSpan ttl);
    void ReleaseReserve(string ownerId);
    void RecordSession(string sessionId, string model, DateTimeOffset started, DateTimeOffset ended,
        OpenAILiveUsage? usage, bool usageFinal, double activePerMinute, double standbyPerMinute, string outcome, string? error);
}

/// <summary>The live KliveAgent behind a voice session.</summary>
internal sealed class KliveAgentTalkBackend : ITalkBackend
{
    private readonly KliveAgent agent;
    private readonly string speaker;

    /// <param name="speaker">The profile the voice session was opened with. Its spoken turns count as that person's.</param>
    internal KliveAgentTalkBackend(KliveAgent agent, string? speaker)
    {
        this.agent = agent;
        this.speaker = string.IsNullOrWhiteSpace(speaker) ? "API" : speaker;
    }

    public KliveAgentTalkHub Hub => agent.Talk;

    public async Task<TalkTurnReceipt> QueueTurnAsync(string conversationId, string text, string clientMessageId)
    {
        var response = await agent.QueueIncomingApiMessageAsync(text, conversationId, speaker, clientMessageId);
        bool accepted = response.Success || response.IsPending;
        return new TalkTurnReceipt(response.PendingRequestId, response.WasSteering, accepted,
            accepted ? null : response.ErrorMessage ?? response.Response);
    }

    public bool CancelRun(string requestId) => agent.CancelPendingApiResponse(requestId);

    public IReadOnlyList<AgentSteeringMessage>? GetSteering(string requestId) =>
        agent.GetPendingApiResponse(requestId)?.SteeringMessages;

    public Task EnsureWarmAsync(string conversationId, ITalkListener listener, CancellationToken cancellationToken) =>
        agent.EnsureTalkSessionAsync(conversationId, listener, cancellationToken);

    public Task<string?> PrepareContextAsync(string text) => agent.PrepareTalkTurnContextAsync(text);

    public IReadOnlyList<(bool User, string Text)> RecentHistory(string conversationId, int max) =>
        agent.RecentTalkHistory(conversationId, max);

    public void RecordStage(string stage, long ms)
    {
        try { agent.Stats?.RecordStageSample(stage, ms); } catch { }
    }

    public void LogError(Exception ex, string message) => _ = agent.ServiceLogError(ex, message, false);
}

/// <summary>GPT-Live through KliveLLM's OpenAI router, plus the AIRouter slot reserve and connection warm-up
/// for the agent that answers. A session starts only when the KliveLLM page's routing for the voice lane lets it,
/// and is ended when it passes a limit or the lane is paused or out of budget (see <see cref="LiveSessionLimits"/>).</summary>
internal sealed class KliveLLMTalkVoice : ITalkVoice
{
    private readonly KliveLLM.KliveLLM llm;
    private readonly LiveSessionLimits limits;
    private readonly Func<Task<KliveAgentTalkSettings?>> loadSettings;
    private LiveSessionLimits.Session? open;

    internal KliveLLMTalkVoice(KliveLLM.KliveLLM llm, LiveSessionLimits? limits = null, Func<Task<KliveAgentTalkSettings?>>? loadSettings = null)
    {
        this.llm = llm;
        this.limits = limits ?? LiveSessionLimits.Shared;
        this.loadSettings = loadSettings ?? (async () =>
            llm.GetActiveServices().OfType<KliveAgent>().FirstOrDefault() is { } agent ? await KliveAgentTalkSettings.LoadAsync(agent) : null);
    }

    public string? Unavailable => !llm.OpenAIEnabled ? "The OpenAI router is switched off on the KliveLLM page." : Blocked();

    /// <summary>Why the KliveLLM page's routing does not let the voice lane run now, counting what the open sessions
    /// have cost so far (the ledger hears of a session only when it ends). Null when it may.</summary>
    private string? Blocked()
    {
        var caller = LlmConsumerCatalog.Callers.KliveAgentVoice;
        double running = limits.RunningCostUsd(DateTime.UtcNow);
        var decision = LlmRouteResolver.Resolve(llm.Routing.Peek, llm.Routers(), llm.DefaultRouterIdNow(), caller, false, DateTime.UtcNow, key =>
        {
            var spent = llm.Ledger?.Usage(key) ?? LlmUsageSnapshot.Zero;
            return spent with { DayCostUsd = spent.DayCostUsd + running, MonthCostUsd = spent.MonthCostUsd + running };
        });
        if (decision.IsBlocked) return decision.BlockReason ?? "The voice is blocked on the KliveLLM page.";
        // A fallback router can answer a chat call, but only OpenAI serves GPT-Live.
        return string.Equals(decision.Primary?.Id, LlmRouterIds.OpenAI, StringComparison.OrdinalIgnoreCase) ? null
            : "The KliveLLM page's spending rules or budget keep the voice off OpenAI, and GPT-Live runs nowhere else.";
    }

    public async Task<OpenAILiveCreated> CreateSessionAsync(JObject session, string offerSdp, CancellationToken cancellationToken)
    {
        var settings = await loadSettings();
        // Checked again here: this is the last step before a session that bills.
        if (Unavailable is { } why) throw new OpenAILiveException(why);
        var slot = limits.Open(settings, DateTime.UtcNow);
        try
        {
            var created = await llm.OpenAILive.CreateWebRtcSessionAsync(session, offerSdp, cancellationToken);
            open = slot;
            return created;
        }
        catch
        {
            limits.End(slot);
            throw;
        }
    }

    public async Task<IOpenAILiveSideband> AttachAsync(string sessionId, CancellationToken cancellationToken)
    {
        IOpenAILiveSideband sideband = await llm.OpenAILive.AttachAsync(sessionId, cancellationToken);
        return open is { } slot ? limits.Watch(slot, sideband, Blocked, message => { try { _ = llm.ServiceLog(message); } catch { } }) : sideband;
    }

    public Task WarmAsync(CancellationToken cancellationToken) =>
        llm.WarmUpConnectionAsync(cancellationToken, LlmConsumerCatalog.Callers.KliveAgentTalk);

    public void EngageReserve(string ownerId, TimeSpan ttl) => llm.EngageInteractiveReserve(ownerId, ttl);

    public void ReleaseReserve(string ownerId) => llm.ReleaseInteractiveReserve(ownerId);

    public void RecordSession(string sessionId, string model, DateTimeOffset started, DateTimeOffset ended,
        OpenAILiveUsage? usage, bool usageFinal, double activePerMinute, double standbyPerMinute, string outcome, string? error)
    {
        if (open is { } slot) limits.End(slot);
        llm.RecordLiveSession(sessionId, model, started, ended, usage, usageFinal, activePerMinute, standbyPerMinute, outcome, error);
    }
}
