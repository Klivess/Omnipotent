namespace Omnipotent.Services.KliveLLM;

public partial class KliveLLM
{
    public sealed record BriefSessionStart(bool Continued, string Reason, int AppendedTokens, int FullBriefTokens);

    // A retained transcript costs attention and cached-input money too. Do not keep growing it
    // merely to inflate a hit percentage, or resend it cold after a long idle period.
    internal const int MaxBriefSessionTokens = 96_000;
    internal const int MaxRetainedHistoryTokens = 24_000;
    internal static readonly TimeSpan BriefSessionIdleLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Never re-seed more often than this, whatever the measured lifetime says. A re-seed buys a
    /// small cold prompt in place of a large one; doing it on every brief pause would spend more on
    /// fresh seeds than the dead resends it avoids.
    /// </summary>
    internal static readonly TimeSpan MinimumBriefSessionIdleLimit = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The idle gap past which a session must be RE-SEEDED rather than continued.
    ///
    /// This used to be the flat 10-minute <see cref="BriefSessionIdleLimit"/>, and the gap between
    /// that constant and the provider's real prefix lifetime is the most expensive region this fleet
    /// operates in. Measured over the live journal: a continuation resumed inside the lifetime reuses
    /// 98–99% of its prefix, while one resumed in the DEAD ZONE — past what the provider kept, short
    /// of what made us rotate — re-sends a ~125K transcript against a prefix that is already gone and
    /// gets ~20% of it back. On the fleet's healthiest measured day those were 5% of requests and
    /// 51% of all wasted prefill.
    ///
    /// The perverse consequence of a fixed limit is that a six-minute pause cost MORE than a
    /// twelve-minute one: the longer pause rotated to a ~55K seed, the shorter one paid full price
    /// for a cache that no longer existed. Rotating on the MEASURED lifetime removes the dead zone:
    /// past it there is nothing left to preserve, so the cheapest correct prompt is a fresh one.
    ///
    /// No circularity with <see cref="PrefixSurvivalMeter.LifetimeCeiling"/>, which is pinned to the
    /// constant above rather than to this: the measurement bounds the rotation, never the reverse.
    /// </summary>
    internal static TimeSpan EffectiveBriefIdleLimit() => EffectiveBriefIdleLimit(AIRouterMeasuredPrefixLifetime());

    /// <summary>The limit for a given measured prefix lifetime, null while nothing has measured one.</summary>
    internal static TimeSpan EffectiveBriefIdleLimit(TimeSpan? measuredLifetime)
    {
        if (measuredLifetime is not { } measured) return BriefSessionIdleLimit;
        if (measured < MinimumBriefSessionIdleLimit) measured = MinimumBriefSessionIdleLimit;
        return measured < BriefSessionIdleLimit ? measured : BriefSessionIdleLimit;
    }

    /// <summary>How long each router's provider keeps a prefix, learned from this service's own calls.</summary>
    internal RouterPrefixSurvival PrefixSurvival { get; } = new();

    /// <summary>
    /// <see cref="EffectiveBriefIdleLimit()"/> for a session a given router served last. Every router is judged by the gap
    /// from which its own calls came back to nothing, and is given the constant until they have shown one.
    /// The idle time compared with it starts when the last answer ended, a little after the prompt was read, so a session is
    /// called dead late rather than early.
    ///
    /// AIRouter used to be judged by the queue's meter, which says how long a prefix is still kept 99 times in 100, and not
    /// when it is gone. A few misses of any age hold that at 45 s, so from 90 s on every pause was the end of a conversation:
    /// on 30 and 31 December 2026 an agent that waited two minutes for a tool lost its history down to 24,000 tokens, while
    /// all 21 calls that came after 2 to 30 minutes were served from cache. And since a new prefix has no gap, none of them
    /// could ever teach the meter better. It is judged that way again with AIRouterNewcomersUseIdleSlots off, as the queue
    /// then goes by seats alone and more conversations that keep their place leave none for a new one, and while the provider
    /// forgets: pauses teach where it does only after half an hour or more.
    /// </summary>
    internal TimeSpan BriefIdleLimitOn(string? routerId) =>
        JudgedByTheQueue(routerId) ? EffectiveBriefIdleLimit() : EffectiveBriefIdleLimit(PrefixSurvival.GoneAfter(routerId));

    private bool JudgedByTheQueue(string? routerId) => !FairUse.FillsIdleSlots
        && (string.IsNullOrEmpty(routerId) || string.Equals(routerId, LlmRouterIds.AIRouter, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a session idle for longer than <see cref="BriefIdleLimitOn"/> is a new one to the queue. Not while only
    /// the constant says so: then its prefix may well be there, and whether it was is worth knowing.</summary>
    internal bool PauseEndsPrefix(string? routerId) => JudgedByTheQueue(routerId) || PrefixSurvival.GoneAfter(routerId) != null;

    /// <summary><see cref="PrefixIsDead(KliveLLMSession, DateTime)"/>, judged by the router that served the session last.</summary>
    internal bool PrefixIsGone(KliveLLMSession session, DateTime now)
        => session.briefState != null && now - session.lastUpdated > BriefIdleLimitOn(session.lastRouterId);

    /// <summary>
    /// How many tokens an answer to <paramref name="caller"/> may run to before writing it outlasts the cache its router
    /// keeps, or the time one request may take, so that the next question over the same prompt still finds it. Null for
    /// the local model, which has neither.
    /// </summary>
    public int? AnswerTokensWithinPrefixLife(LlmCaller caller) =>
        RouterFor(caller) is var router && string.Equals(router, LlmRouterIds.Local, StringComparison.OrdinalIgnoreCase) ? null : PrefixSurvival.AnswerTokens(router);

    /// <summary>
    /// Has the provider certainly dropped this session's prefix? True when the session has been idle
    /// longer than <see cref="EffectiveBriefIdleLimit"/> — the point past which continuing costs a
    /// full re-prefill of whatever is retained and preserves nothing.
    /// </summary>
    internal static bool PrefixIsDead(KliveLLMSession session, DateTime now)
        => session.briefState != null && now - session.lastUpdated > EffectiveBriefIdleLimit();

    /// <summary>
    /// What a briefed session's prefix depends on, hashed: the router and model its lane is routed to,
    /// their service tier and the reasoning ceiling. A change re-seeds the session instead of continuing
    /// one whose cached prefix belongs to another router. With no routing set, this is the same value it
    /// always was, so a deploy does not cold-start every briefed session. The same goes for
    /// <paramref name="fixedThinking"/>, the level the session's calls will be sent with: picking one re-seeds, none changes nothing.
    /// </summary>
    internal async Task<string> GetBriefProviderKeyAsync(LlmCaller? caller = null, string? fixedThinking = null,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
    {
        var decision = await ResolveRouteAsync(LlmConsumerCatalog.Resolve(caller, callerFile));
        var provider = decision.Primary is { IsLocal: false } router && !decision.IsBlocked
            ? await BuildRouterConfigurationAsync(router, decision) ?? await GetRemoteProviderConfigurationAsync()
            : await GetRemoteProviderConfigurationAsync();
        string model = decision.Pin && decision.Model != null ? decision.Model : provider.Model;
        string thinking = fixedThinking == null ? decision.Thinking ?? thinkingType
            : ResolveThinkingLevel(fixedThinking, decision.Thinking ?? fixedThinking);
        string value = Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            provider.Provider, provider.ChatCompletionsEndpoint, Model = model, provider.ServiceTier, thinkingType = thinking,
        });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    }

    public BriefSessionStart StartOrContinueBriefedToolSession(string sessionId, string systemPrompt,
        IReadOnlyList<ToolSessionBriefSection> sections, string compatibilityKey, int messageBudget,
        DateTime? nowUtc = null, LlmCaller? caller = null,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
    {
        var who = LlmConsumerCatalog.Resolve(caller, callerFile);
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("sessionId required", nameof(sessionId));
        if (sections.Select(section => section.Key).Distinct(StringComparer.Ordinal).Count() != sections.Count)
            throw new ArgumentException("Brief section keys must be unique.", nameof(sections));
        DateTime now = nowUtc ?? DateTime.UtcNow;
        string system = systemPrompt + ThinkingDirective;
        string full = ToolSessionBriefState.FullText(sections);
        int fullTokens = (full.Length + 3) / 4;
        int ceiling = Math.Min(Math.Max(1, messageBudget), MaxBriefSessionTokens);
        lock (sessions)
        {
            string reason = "cold-start";
            sessions.TryGetValue(sessionId, out var session);
            var state = session?.briefState;
            if (session != null && state != null)
            {
                string delta = state.Delta(sections);
                // Reserve headroom for the next response/tool batch. The caller additionally reserves
                // tools and completion tokens using the actual route's context window.
                long projected = Math.Max(EstimateToolSessionTokens(session.structuredMessages),
                    (long)session.lastPromptTokens + session.lastCompletionTokens) + (delta.Length + 3) / 4;
                long retainedHistory = EstimateToolSessionTokens(session.structuredMessages)
                    - fullTokens - (system.Length + 3) / 4;
                if (!string.Equals(state.CompatibilityKey, compatibilityKey, StringComparison.Ordinal)
                    || !string.Equals(HFWrapper.ContentToText(session.structuredMessages.FirstOrDefault()?.content), system, StringComparison.Ordinal))
                    reason = "configuration-changed";
                else if (now - session.lastUpdated > BriefIdleLimitOn(session.lastRouterId))
                    reason = "idle-expired";
                else if (!HasCompleteToolExchanges(session.structuredMessages))
                    reason = "incomplete-tool-batch";
                else if (projected > ceiling * 0.85 || session.structuredMessages.Count > 1500)
                    reason = "context-limit";
                else if (retainedHistory > MaxRetainedHistoryTokens)
                    reason = "history-cost-limit";
                else
                {
                    var message = new HFWrapper.HFMessage { role = "user", content = delta };
                    session.structuredMessages.Add(message);
                    state.Remember(sections, message);
                    session.caller = who;
                    return new(true, "continued", (delta.Length + 3) / 4, fullTokens);
                }
            }

            // Only remove expired brief sessions. Ordinary chat sessions and active tool loops have
            // their own lifecycle. A generous grace period avoids reclaiming a long-running tool.
            foreach (var stale in sessions.Where(pair => pair.Key != sessionId && pair.Value.briefState != null
                && now - pair.Value.lastUpdated > TimeSpan.FromHours(2)
                && pair.Value.structuredMessages.LastOrDefault() is { role: "assistant", tool_calls: null or { Count: 0 } })
                .Select(pair => pair.Key).ToArray())
                sessions.Remove(stale);

            StartToolSession(sessionId, systemPrompt, who);
            session = sessions[sessionId];
            session.lastUpdated = now;
            var seed = new HFWrapper.HFMessage { role = "user", content = full };
            session.structuredMessages.Add(seed);
            session.briefState = new ToolSessionBriefState { CompatibilityKey = compatibilityKey };
            session.briefState.Remember(sections, seed);
            return new(false, reason, fullTokens, fullTokens);
        }
    }

    /// <summary>A completed batch may end in tool results, not an assistant final. Reject the entire
    /// session if any call is unmatched, duplicated or interleaved with a new user/assistant turn.</summary>
    internal static bool HasCompleteToolExchanges(IReadOnlyList<HFWrapper.HFMessage> messages)
    {
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.role == "tool")
            {
                if (string.IsNullOrEmpty(message.tool_call_id) || !pending.Remove(message.tool_call_id)) return false;
                continue;
            }
            if (pending.Count != 0) return false;
            if (message.role != "assistant") continue;
            foreach (var call in message.tool_calls ?? new())
                if (string.IsNullOrEmpty(call.id) || !pending.Add(call.id)) return false;
        }
        return pending.Count == 0;
    }

    // Compaction is an intentional cache reset. Materialise CURRENT state before summarising,
    // otherwise the old protected seed survives while later directive/approval updates are lost.
    internal static void MaterializeBriefForCompaction(KliveLLMSession session)
    {
        var state = session.briefState;
        if (state == null) return;
        session.structuredMessages.RemoveAll(message => state.BriefMessages.Contains(message));
        int insertAt = session.structuredMessages.TakeWhile(message => message.role == "system").Count();
        var seed = new HFWrapper.HFMessage { role = "user", content = ToolSessionBriefState.FullText(state.Sections) };
        session.structuredMessages.Insert(insertAt, seed);
        state.BriefMessages.Clear();
        state.JournalEntries.Clear();
        state.Remember(state.Sections, seed);
    }
}
