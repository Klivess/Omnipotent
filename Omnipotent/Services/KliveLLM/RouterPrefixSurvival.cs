using Omnipotent.Services.KliveLLM.Telemetry;

namespace Omnipotent.Services.KliveLLM;

/// <summary>
/// How long each router's provider keeps a prefix after it last read it, learned from the call ledger.
///
/// <see cref="PrefixSurvivalMeter"/> measures AIRouter alone, and its lifetime was used for every router. On
/// 19 Dec 2026 the fleet moved to NVIDIA, which keeps a prefix for a fraction of the time: over 3,853 continuations
/// it was still there 99% of the time up to 30 s, 88% at 60 s, 56% at 2 minutes and 17% past 3 minutes, where AIRouter
/// still had it at 7 minutes. Two things followed. An answer that took two minutes to write used the prefix up by
/// itself, and the question asked straight after it was prefilled from nothing (46% of what Omniscience had prefilled
/// on NVIDIA). And a Demiurge wake that paused for five minutes sent its whole transcript again to a prefix that was gone.
///
/// The gap is counted from when one call was sent to when the next was, without the time either waited in our own queue: the
/// prompt is read when a call starts, and reading it is what renews it (70 of 73 calls hit when a short call had come in
/// between). A prefix counts as kept when nearly all of the earlier prompt came back, not half of it: the head that every
/// agent of the fleet shares is half of a small prompt and is never lost. A pair is only learned from
/// when the earlier call was itself served from cache. While a provider serves nothing at all (NVIDIA on the afternoons of
/// 21 and 22 Dec) every pair is a miss whatever its gap, and says nothing about a lifetime.
/// </summary>
internal sealed class RouterPrefixSurvival
{
    private static readonly int[] EdgesSeconds = { 15, 30, 45, 60, 75, 90, 105, 120, 150, 180, 240, 300, 420, 600 };

    /// <summary>Smaller prompts are mostly a shared head: whether they were served says little about the prefix.</summary>
    internal const int MinPromptTokens = 4_000;
    /// <summary>A bucket of gaps with fewer pairs than this is not judged.</summary>
    internal const int MinBucket = 8;
    internal const double KeptShare = 0.85, GoneShare = 0.35;
    private const int MaxPairsPerBucket = 200, MaxSpeeds = 400, MaxSessions = 2_000, MinSpeeds = 20;
    private const int SpeedMinTokens = 500;
    /// <summary>What may be missing of a prefix that was kept: a tenth, as the queue's own meter has it, or a block or two
    /// of a router that stores whole blocks.</summary>
    private const int BlockTokens = 2_048;

    private static bool IsKept(long cachedTokens, long reusableTokens) => cachedTokens >= reusableTokens - Math.Max(reusableTokens / 10, BlockTokens);

    private sealed class Router
    {
        /// <summary>The latest pairs of each bucket of gaps. Kept by bucket, not in one queue: once answers are kept short,
        /// long gaps become rare, and the few that showed where the prefix ends must not be pushed out by thousands of short
        /// ones (the limit would be forgotten, answers would grow again, and it would have to be learned anew).</summary>
        public readonly Queue<bool>[] Pairs = EdgesSeconds.Select(_ => new Queue<bool>()).ToArray();
        public readonly Queue<double> Speeds = new();
    }

    private sealed record Last(string Router, long SentMs, long PromptTokens, bool Served);

    private readonly object sync = new();
    private readonly Dictionary<string, Router> routers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Last> sessions = new(StringComparer.Ordinal);

    public void Observe(LlmCallRecord record)
    {
        if (record.Outcome != LlmOutcome.Ok || !record.CacheMetrics || record.PromptTokens < MinPromptTokens
            || string.IsNullOrEmpty(record.SessionId) || string.IsNullOrEmpty(record.Router)) return;
        long sentMs = record.StartedMs + Math.Max(0, record.QueueMs);
        lock (sync)
        {
            if (!routers.TryGetValue(record.Router, out var router)) routers[record.Router] = router = new Router();
            // A cold start (a new epoch: compacted, re-seeded, another router) was never going to be served. One that only a
            // pause began is judged like any other: without it, a router once taken to forget early could never show otherwise.
            if ((record.CacheEpochTurn > 1 || record.Has(LlmCallFlags.AfterPause)) && sessions.TryGetValue(record.SessionId, out var last) && last.Served
                && string.Equals(last.Router, record.Router, StringComparison.OrdinalIgnoreCase) && sentMs >= last.SentMs)
            {
                double gap = (sentMs - last.SentMs) / 1000.0;
                int bucket = Array.FindIndex(EdgesSeconds, edge => gap < edge);
                if (bucket >= 0)
                {
                    var pairs = router.Pairs[bucket];
                    pairs.Enqueue(IsKept(record.CachedTokens, Math.Min(last.PromptTokens, record.PromptTokens)));
                    if (pairs.Count > MaxPairsPerBucket) pairs.Dequeue();
                }
            }
            // Only calls whose prompt was served: otherwise the time is the prefill's.
            if (record.CompletionTokens >= SpeedMinTokens && record.ProviderMs > 0 && record.CachedTokens >= 0.8 * record.PromptTokens)
            {
                router.Speeds.Enqueue(record.CompletionTokens * 1000.0 / record.ProviderMs);
                if (router.Speeds.Count > MaxSpeeds) router.Speeds.Dequeue();
            }
            if (sessions.Count >= MaxSessions && !sessions.ContainsKey(record.SessionId))
                foreach (string old in sessions.OrderBy(s => s.Value.SentMs).Take(MaxSessions / 4).Select(s => s.Key).ToList()) sessions.Remove(old);
            sessions[record.SessionId] = new Last(record.Router, sentMs, record.PromptTokens, record.CachedTokens >= 0.5 * record.PromptTokens);
        }
    }

    /// <summary>The longest gap after which the prefix is still nearly always there. Null when nothing shorter than ten
    /// minutes has been seen to lose it (or too little has been seen): there is no limit to plan around.</summary>
    public TimeSpan? KeptFor(string? routerId)
    {
        int safe = 0;
        foreach (var (_, to, kept) in Judged(routerId))
        {
            if (kept < KeptShare) return safe == 0 ? null : TimeSpan.FromSeconds(safe);
            safe = to;
        }
        return null;
    }

    /// <summary>The gap from which the prefix is nearly always gone; null when no such gap has been seen.</summary>
    public TimeSpan? GoneAfter(string? routerId)
    {
        foreach (var (from, _, kept) in Judged(routerId))
            if (kept < GoneShare) return from == 0 ? null : TimeSpan.FromSeconds(from);
        return null;
    }

    /// <summary>
    /// How long a request may take before our own HTTP client gives up on it (<c>KliveLLM.client</c>, five minutes). A
    /// router that keeps a prefix longer than this still loses it to a longer answer: the call times out, is sent again,
    /// and by the time an answer comes back ten minutes have gone. On AIRouter (17 to 19 Dec 2026) 558 of 561 questions
    /// asked within seven minutes of the one before were served from cache, and 27 of the 54 asked after ten or more; nearly
    /// all of those followed an opening answer of 6,000 to 72,000 tokens that had been sent two or three times.
    /// </summary>
    internal static readonly TimeSpan RequestLimit = TimeSpan.FromMinutes(5);
    /// <summary>The pace assumed of a router nothing has been measured on, in tokens a second.</summary>
    internal const double AssumedSpeed = 40;

    /// <summary>
    /// How many tokens an answer may run to and still leave the prefix there for the next question, at the pace the
    /// router's slower answers are written: inside the time the prefix is kept, and inside half of what one request may
    /// take (the other half is for reading the prompt). Null without a router.
    /// </summary>
    public int? AnswerTokens(string? routerId)
    {
        if (string.IsNullOrEmpty(routerId)) return null;
        double seconds = RequestLimit.TotalSeconds / 2;
        // A fifth is left for what goes on between two questions.
        if (KeptFor(routerId) is { } kept) seconds = Math.Min(seconds, kept.TotalSeconds * 0.8);
        double speed = AssumedSpeed;
        lock (sync)
        {
            if (routers.TryGetValue(routerId, out var router) && router.Speeds.Count >= MinSpeeds)
            {
                var speeds = router.Speeds.OrderBy(s => s).ToList();
                speed = speeds[speeds.Count / 4];
            }
        }
        return (int)(seconds * speed);
    }

    private List<(int From, int To, double Kept)> Judged(string? routerId)
    {
        var result = new List<(int, int, double)>();
        if (string.IsNullOrEmpty(routerId)) return result;
        lock (sync)
        {
            if (!routers.TryGetValue(routerId, out var router)) return result;
            for (int i = 0; i < EdgesSeconds.Length; i++)
                if (router.Pairs[i].Count >= MinBucket)
                    result.Add((i == 0 ? 0 : EdgesSeconds[i - 1], EdgesSeconds[i], router.Pairs[i].Count(kept => kept) / (double)router.Pairs[i].Count));
        }
        return result;
    }
}
