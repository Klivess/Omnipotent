using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.Demiurge;

/// <summary>Retry inference without replaying tools or discarding the current conversation.</summary>
internal sealed class StewardWakeRecovery
{
    internal const int MaxRetries = 2;
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);
    public int Retries { get; private set; }
    public long WaitMs { get; private set; }
    private TimeSpan reservedWait;

    /// <summary>Close an orphan once. A process can stop after the outcome was committed but
    /// before releasing its lease; that completed/deferred outcome must survive recovery.</summary>
    internal static string RecordInterruption(StewardEventLogStore events, string stewardID,
        string wakeID, string? agentID) =>
        RecordInterruptions(events, stewardID, new[] { (wakeID, agentID) })[wakeID];

    /// <summary>
    /// <see cref="RecordInterruption"/> for several wakes of one Steward with a single read of its
    /// event log. The log is never truncated, so reading it once for the terminal event and again for
    /// the tool calls of every orphaned lease made restart recovery scale with leases x log size.
    /// Returns each wake's outcome by wake ID.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> RecordInterruptions(StewardEventLogStore events,
        string stewardID, IReadOnlyCollection<(string WakeID, string? AgentID)> wakes)
    {
        var wanted = wakes.Select(w => w.WakeID).Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var terminal = new Dictionary<string, string>(StringComparer.Ordinal);
        var toolEvents = new Dictionary<string, List<StewardEvent>>(StringComparer.Ordinal);
        if (wanted.Count > 0)
        {
            foreach (var e in events.ReadWakes(stewardID, wanted))
            {
                if (e.Type is StewardEventTypes.WakeCompleted or StewardEventTypes.WakeDeferred
                    or StewardEventTypes.WakeFailed or StewardEventTypes.WakeCancelled)
                    terminal[e.WakeID!] = e.Type; // the last one wins
                else if (e.Type is StewardEventTypes.ToolCall or StewardEventTypes.ToolResult)
                {
                    if (!toolEvents.TryGetValue(e.WakeID!, out var list)) toolEvents[e.WakeID!] = list = new List<StewardEvent>();
                    list.Add(e);
                }
            }
        }

        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (wakeID, agentID) in wakes)
        {
            if (outcomes.ContainsKey(wakeID)) continue;
            if (terminal.TryGetValue(wakeID, out string? type)) { outcomes[wakeID] = type; continue; }
            int uncertain = StewardToolCallJournal.ReconcileInterruptedWake(events, stewardID, wakeID, agentID,
                toolEvents.GetValueOrDefault(wakeID) ?? new List<StewardEvent>());
            events.Append(new StewardEvent
            {
                StewardID = stewardID, WakeID = wakeID, AgentID = agentID, Author = "system",
                Type = StewardEventTypes.WakeCancelled,
                Text = "Omnipotent restarted mid-wake. Committed work was preserved for recovery." +
                    (uncertain > 0 ? $" {uncertain} interrupted tool outcome(s) require inspection before retry." : ""),
                PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { reason = "process-restart", uncertainToolCalls = uncertain }),
            });
            outcomes[wakeID] = StewardEventTypes.WakeCancelled;
        }
        return outcomes;
    }

    internal async Task<bool> WaitForAdmissionAsync(Func<DateTime?> blockedUntil,
        Action heartbeat, CancellationToken ct)
    {
        while (blockedUntil() is { } retryAt)
        {
            var remaining = retryAt - DateTime.UtcNow;
            if (remaining > MaxWait - reservedWait) return false;
            var delay = TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 1, 15_000));
            heartbeat();
            reservedWait += delay;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try { await Task.Delay(delay, ct); }
            finally { WaitMs += timer.ElapsedMilliseconds; }
        }
        return true;
    }

    internal static string DependencyKey(string agentID) => StewardProviderFailure.DependencyKey + ":" + agentID;

    /// <summary>
    /// How long the keepalive rests a Commander after <paramref name="consecutiveFailures"/> failed wakes in a
    /// row: 5, 10, 20, 40, 80, then 120 minutes. It used to start at 30 and double to four hours, so two
    /// transient infrastructure failures alone left a Steward silent for half an hour. A deterministic bug
    /// still backs off geometrically; Klives' messages and resume skip the rest entirely.
    /// </summary>
    internal static TimeSpan KeepaliveBackoff(int consecutiveFailures) =>
        consecutiveFailures < 2 ? TimeSpan.Zero
            : TimeSpan.FromMinutes(Math.Min(120, 5 * Math.Pow(2, consecutiveFailures - 2)));

    // Authentication, account credit and rate limits can affect every route. A bad model/request
    // or a transient failure on one worker's route must not take healthy teammates offline.
    internal static bool IsSharedFailure(RemoteLLMException ex) => ex.Kind is
        RemoteLLMFailureKind.Authentication or RemoteLLMFailureKind.InsufficientProviderCredit
        or RemoteLLMFailureKind.RateLimited;

    internal static DateTime AutomaticRetryAt(RemoteLLMException ex, bool flatFeeProvider) =>
        ex.IsRetryable && !(ex.RetryAfter > TimeSpan.Zero)
            ? DateTime.UtcNow.AddSeconds(ex.Kind == RemoteLLMFailureKind.RateLimited ? 60 : 30)
            : StewardProviderFailure.AutomaticRetryAt(ex, flatFeeProvider: flatFeeProvider);

    /// <summary>
    /// Conversations a provider refused, by agent. A 400 after answers in the same wake is about what the
    /// conversation holds, and a new one starts within a minute instead of after the quarter of an hour a
    /// wrong setting gets. Once per agent per half hour: a wake that breaks its conversation again rests as before.
    /// </summary>
    internal sealed class RefusedConversations
    {
        private static readonly TimeSpan Apart = TimeSpan.FromMinutes(30);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> last = new(StringComparer.Ordinal);

        public bool StartsAfresh(RemoteLLMException ex, string agent, DateTime now)
        {
            if (ex.Kind != RemoteLLMFailureKind.InvalidRequest) return false;
            if (last.TryGetValue(agent, out var before) && now - before < Apart) return false;
            last[agent] = now;
            return true;
        }
    }

    internal static DateTime? BlockedUntil(StewardRuntimeState runtime, string agentID, DateTime now)
    {
        var circuit = runtime.Health.Circuit;
        DateTime? until = null;
        if (circuit.Status == StewardCircuitStatus.Open
            && (!circuit.RetryAt.HasValue || circuit.RetryAt > now))
            until = circuit.RetryAt ?? DateTime.MaxValue;
        var dependency = runtime.Health.Dependencies.GetValueOrDefault(DependencyKey(agentID));
        if (dependency is { Healthy: false, RetryAt: not null } && dependency.RetryAt > now
            && (!until.HasValue || dependency.RetryAt > until)) until = dependency.RetryAt;
        return until;
    }

    internal static bool RetryDue(StewardRuntimeState runtime, string agentID, DateTime now)
    {
        if (BlockedUntil(runtime, agentID, now).HasValue) return false;
        var dependency = runtime.Health.Dependencies.GetValueOrDefault(DependencyKey(agentID));
        return dependency is { Healthy: false, RetryAt: not null } && dependency.RetryAt <= now
            || runtime.Health.Circuit.Status == StewardCircuitStatus.Open
                && runtime.Health.Circuit.RetryAt <= now;
    }

    internal static TimeSpan? RetryDelay(RemoteLLMException ex, int retries, TimeSpan waited)
    {
        if (!ex.IsRetryable || retries >= MaxRetries) return null;
        var delay = ex.RetryAfter is { } requested && requested > TimeSpan.Zero
            ? requested
            : ex.Kind == RemoteLLMFailureKind.RateLimited
                ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(5 * Math.Pow(3, retries));
        return delay <= MaxWait - waited ? delay : null;
    }

    internal async Task<T> ExecuteAsync<T>(Func<Task<T>> query,
        Action<RemoteLLMException, int, TimeSpan> onRetry, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        string? model = null)
    {
        delayAsync ??= Task.Delay;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                try { return await query(); }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    // HTTP/internal timeouts can use cancellation exceptions without cancelling
                    // the wake. Retry inference in the same session; never report a user stop.
                    throw new RemoteLLMException(RemoteLLMFailureKind.Timeout,
                        "Inference timed out without a wake cancellation request.",
                        "KliveLLM", model ?? "unknown", innerException: ex);
                }
            }
            catch (RemoteLLMException ex)
            {
                var delay = RetryDelay(ex, Retries, reservedWait);
                if (!delay.HasValue) throw;
                onRetry(ex, ++Retries, delay.Value);
                reservedWait += delay.Value;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                try { await delayAsync(delay.Value, ct); }
                finally { WaitMs += timer.ElapsedMilliseconds; }
            }
        }
    }
}
