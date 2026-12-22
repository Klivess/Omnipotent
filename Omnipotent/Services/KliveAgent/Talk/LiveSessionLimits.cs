using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.KliveAgent.Talk;

/// <summary>
/// The GPT-Live sessions open now, and what ends one that nobody ends. A session bills by the minute until it is
/// closed, standby included, and a forgotten tab reconnects when OpenAI expires it, so each is closed from here
/// after a time without a word, at an age limit, and when the KliveLLM page stops the voice lane (paused, or its
/// budget is used up). OpenAI reports that close as asked for, and the page does not reconnect after one.
/// </summary>
internal sealed class LiveSessionLimits
{
    internal static readonly LiveSessionLimits Shared = new();

    private readonly TimeSpan checkEvery;
    private readonly object gate = new();
    private readonly List<Session> sessions = new();

    internal LiveSessionLimits(TimeSpan? checkEvery = null) => this.checkEvery = checkEvery ?? TimeSpan.FromSeconds(15);

    internal sealed class Session
    {
        internal required DateTime StartedUtc { get; init; }
        internal required int MaxMinutes { get; init; }
        internal required int MaxQuietMinutes { get; init; }
        internal required double ActivePerMinuteUsd { get; init; }
        internal required double StandbyPerMinuteUsd { get; init; }
        internal DateTime LastWordUtc;
        internal OpenAILiveUsage? Usage;
        internal IOpenAILiveSideband? Sideband;
        internal readonly CancellationTokenSource Ended = new();
        internal bool Watched;
    }

    /// <summary>Takes a place for a new session; throws when as many are open as may be.</summary>
    internal Session Open(KliveAgentTalkSettings? settings, DateTime nowUtc)
    {
        var session = new Session
        {
            StartedUtc = nowUtc,
            LastWordUtc = nowUtc,
            MaxMinutes = settings?.MaxSessionMinutes ?? 240,
            MaxQuietMinutes = settings?.MaxQuietMinutes ?? 15,
            ActivePerMinuteUsd = settings?.ActivePerMinuteUsd ?? 0.05,
            StandbyPerMinuteUsd = settings?.StandbyPerMinuteUsd ?? 0.02,
        };
        int most = settings?.MaxSessions ?? 3;
        lock (gate)
        {
            if (sessions.Count >= most)
                throw new OpenAILiveException($"{sessions.Count} voice sessions are already open, the most allowed at once (KliveAgent_LiveMaxSessions). Close talk mode in another tab first.");
            sessions.Add(session);
        }
        return session;
    }

    internal void End(Session session)
    {
        lock (gate) if (!sessions.Remove(session)) return;
        try { session.Ended.Cancel(); } catch { }
    }

    internal int OpenCount { get { lock (gate) return sessions.Count; } }

    /// <summary>What the open sessions have cost so far, by OpenAI's last usage report or else the clock.</summary>
    internal double RunningCostUsd(DateTime nowUtc)
    {
        lock (gate)
            return sessions.Sum(s => (s.Usage ?? new OpenAILiveUsage(Math.Max(0, (nowUtc - s.StartedUtc).TotalSeconds), null, null, null))
                .CostUsd(s.ActivePerMinuteUsd, s.StandbyPerMinuteUsd));
    }

    /// <summary>Why a session should end now, or null.</summary>
    internal string? ReasonToEnd(Session session, DateTime nowUtc, string? blocked)
    {
        lock (gate)
        {
            if (blocked != null) return blocked;
            if (session.MaxMinutes > 0 && nowUtc - session.StartedUtc >= TimeSpan.FromMinutes(session.MaxMinutes))
                return $"it has been open for {session.MaxMinutes} min (KliveAgent_LiveMaxMinutes)";
            if (session.MaxQuietMinutes > 0 && nowUtc - session.LastWordUtc >= TimeSpan.FromMinutes(session.MaxQuietMinutes))
                return $"nobody has spoken for {session.MaxQuietMinutes} min (KliveAgent_LiveMaxQuietMinutes)";
            return null;
        }
    }

    /// <summary>The sideband to use for a session, watched from now on. A session attached again keeps its watch,
    /// which then closes it through the new sideband.</summary>
    internal IOpenAILiveSideband Watch(Session session, IOpenAILiveSideband sideband, Func<string?> blocked, Action<string> log)
    {
        var watched = new WatchedSideband(this, session, sideband);
        bool start;
        lock (gate)
        {
            session.Sideband = watched;
            start = !session.Watched;
            session.Watched = true;
        }
        if (start) _ = Task.Run(() => WatchAsync(session, blocked, log));
        return watched;
    }

    private async Task WatchAsync(Session session, Func<string?> blocked, Action<string> log)
    {
        bool said = false;
        try
        {
            while (true)
            {
                await Task.Delay(checkEvery, session.Ended.Token);
                try
                {
                    if (ReasonToEnd(session, DateTime.UtcNow, blocked()) is not { } why) continue;
                    if (!said) log($"[KliveAgent] Ending a GPT-Live voice session: {why.TrimEnd('.')}.");
                    said = true;
                    IOpenAILiveSideband? sideband;
                    lock (gate) sideband = session.Sideband;
                    if (sideband is { IsOpen: true }) await sideband.CloseSessionAsync(session.Ended.Token);
                }
                catch (Exception) when (!session.Ended.IsCancellationRequested)
                {
                    // The sideband may be dropping and coming back; the next check tries again.
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Saw(Session session, JObject evt)
    {
        lock (gate)
            switch ((string?)evt["type"])
            {
                case "session.input_transcript.delta" or "session.output_transcript.delta" or "session.delegation.created":
                    session.LastWordUtc = DateTime.UtcNow;
                    break;
                case "session.usage.updated":
                    session.Usage = OpenAILiveUsage.From(evt["usage"], evt["context_window"]) ?? session.Usage;
                    break;
            }
    }

    /// <summary>What KliveAgent hands the voice counts as use: a long task he is waiting on is not a quiet session.</summary>
    private void Used(Session session)
    {
        lock (gate) session.LastWordUtc = DateTime.UtcNow;
    }

    private sealed class WatchedSideband(LiveSessionLimits owner, Session session, IOpenAILiveSideband inner) : IOpenAILiveSideband
    {
        public string SessionId => inner.SessionId;
        public bool IsOpen => inner.IsOpen;

        public async IAsyncEnumerable<JObject> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var evt in inner.ReadEventsAsync(cancellationToken))
            {
                owner.Saw(session, evt);
                yield return evt;
            }
        }

        public Task AppendThinkingAsync(string? delegationId, string content, CancellationToken cancellationToken = default)
        {
            owner.Used(session);
            return inner.AppendThinkingAsync(delegationId, content, cancellationToken);
        }

        public Task AppendCommentaryAsync(string? delegationId, string content, CancellationToken cancellationToken = default)
        {
            owner.Used(session);
            return inner.AppendCommentaryAsync(delegationId, content, cancellationToken);
        }

        public Task AppendInstructionsAsync(string content, CancellationToken cancellationToken = default) => inner.AppendInstructionsAsync(content, cancellationToken);
        public Task CloseSessionAsync(CancellationToken cancellationToken = default) => inner.CloseSessionAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
