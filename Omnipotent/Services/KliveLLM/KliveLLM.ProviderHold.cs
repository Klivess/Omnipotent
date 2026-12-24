namespace Omnipotent.Services.KliveLLM;

/// <summary>
/// Background calls to a provider that refuses everything. A lane with a fallback has its circuit for this
/// (<see cref="LlmCircuitBreaker"/>); one without asked again with every job it had. On 23 Dec 2026 NVIDIA answered 429 for
/// half an hour, and Omniscience sent each of its calls five times, job after job, until the jobs were dead.
/// The holds are kept in <see cref="LlmGates"/>; only the background class opens and obeys them.
/// </summary>
public partial class KliveLLM
{
    /// <summary>Hold background calls while a provider refuses everything.</summary>
    internal const string ProviderHoldSwitch = "KliveLLM_HoldRefusingProvider";

    /// <summary>However long a provider asks for, it is tried once a day.</summary>
    private static readonly TimeSpan LongestHold = TimeSpan.FromDays(1);

    /// <summary>Whether a call that ended this way says the next would end so too. AIRouter's 429s do not: its limiter
    /// already pauses every caller for them.</summary>
    private static bool IsRefusingEverything(RemoteLLMException ex, RemoteLLMProviderConfiguration router) => ex.Kind switch
    {
        RemoteLLMFailureKind.RateLimited => router.Provider != LLMProvider.AIRouter,
        RemoteLLMFailureKind.InsufficientProviderCredit or RemoteLLMFailureKind.ModelUnavailable => true,
        _ => false,
    };

    /// <summary>Refuses a background call the provider is held for; otherwise returns the number of the probe the call is, or 0.</summary>
    private long EnterProviderHold(LlmPlannedRoute route, string model, long revision)
    {
        if (Gates.EnterProvider(route.Router.Id, model, revision, out long probe) is { } hold)
        {
            var left = Gates.Left(hold);
            throw new RemoteLLMException(RemoteLLMFailureKind.ProviderHeld, DescribeHold(hold), route.Router.Name, model, retryAfter: left) { HeldFor = left };
        }
        return probe;
    }

    /// <summary>Holds background calls after one was refused for good, and tells its caller for how long.</summary>
    private async Task HoldProviderAsync(LlmPlannedRoute route, string model, RemoteLLMException refused, long revision, long probe)
    {
        string why = refused.Kind switch
        {
            RemoteLLMFailureKind.RateLimited => "is rate limiting",
            RemoteLLMFailureKind.InsufficientProviderCredit => "has no credit left for",
            _ => "does not serve",
        };
        // A short Retry-After was obeyed between the call's own attempts, and each was refused all the same: it is not the
        // wait that is needed. A long one ended the call at its first attempt, and is taken at its word.
        TimeSpan? wait = refused.RetryAfter is { } asked && asked > TimeSpan.FromMilliseconds(RateLimitMaxDelayMs)
            ? (asked < LongestHold ? asked : LongestHold) : null;
        var hold = Gates.HoldProvider(route.Router.Id, model, $"{route.Router.Name} {why} {model}", wait, revision, probe);
        refused.HeldFor = Gates.Left(hold);
        try { await ServiceLog($"{hold.Reason}: background calls to it wait {refused.HeldFor.Value.TotalMinutes:0.#} min, then one tries again."); } catch { }
    }

    private static string DescribeHold(LlmGates.ProviderHold hold) =>
        hold.Reason + (hold.Probe != 0 ? "; one call is trying it again." : $"; one call tries it again at {hold.UntilUtc:HH:mm} UTC.");

    /// <summary>Why background calls of <paramref name="caller"/> are held for its provider right now, or null. Nothing to do
    /// with the routing policy, which <see cref="CheckRouteAsync"/> answers for.</summary>
    internal async Task<string?> ProviderHoldAsync(LlmCaller caller, CancellationToken ct)
    {
        if (!await SwitchedOnAsync(ProviderHoldSwitch).ConfigureAwait(false)) return null;
        var decision = await ResolveRouteAsync(caller).ConfigureAwait(false);
        if (decision.IsBlocked || decision.Fallbacks.Count > 0) return null;
        var (router, model) = await ServedByAsync(caller, null, ct).ConfigureAwait(false);
        return Gates.ProviderHeld(router.RouterId, model, Routing.Peek.Revision) is { } hold ? DescribeHold(hold) : null;
    }
}
