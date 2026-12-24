using System.Diagnostics.Tracing;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// Why garbage collections ran and how long each one stopped the program. The runtime tells this only through
    /// its events; the ones listened to here come a few times per collection, not per allocation.
    /// </summary>
    internal sealed class GcEvents : EventListener
    {
        private const EventKeywords GcKeyword = (EventKeywords)0x1;
        private const int GcStart = 1, RestartEnd = 3, SuspendBegin = 9;
        private const int BucketSeconds = 10, Buckets = 30;

        private static readonly string[] Reasons =
        [
            "Something allocated quickly",
            "Large objects were allocated",
            "Code called GC.Collect",
            "The machine was short of memory",
            "Other",
        ];

        private readonly object gate = new();
        private readonly int[,] counts = new int[Buckets, Reasons.Length], full = new int[Buckets, Reasons.Length];
        private readonly long[] bucketOf = new long[Buckets];
        private DateTime stoppedAt;
        private double longestMs;
        private EventSource? source;

        protected override void OnEventSourceCreated(EventSource created)
        {
            if (created.Name != "Microsoft-Windows-DotNETRuntime") return;
            source = created;
            // Verbose would add an event for every 100 KB allocated.
            EnableEvents(created, EventLevel.Informational, GcKeyword);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            switch (e.EventId)
            {
                case SuspendBegin:
                    // Threads are also stopped for other reasons (a debugger, swapping in faster code): not collections.
                    stoppedAt = e.Payload is [uint reason, ..] && reason is 1 or 6 ? e.TimeStamp : default;
                    break;
                case RestartEnd when stoppedAt != default:
                    double ms = (e.TimeStamp - stoppedAt).TotalMilliseconds;
                    stoppedAt = default;
                    lock (gate) longestMs = Math.Max(longestMs, ms);
                    break;
                case GcStart when e.Payload is [_, uint generation, uint why, ..]:
                    Count(IndexOf(why), generation >= 2, Environment.TickCount64);
                    break;
            }
        }

        /// <summary>The runtime's own numbering of reasons (gc_reason).</summary>
        internal static int IndexOf(uint reason) => reason switch
        {
            0 => 0,
            4 => 1,
            1 or 7 or 10 or 17 => 2,
            2 or 9 or 11 or 13 => 3,
            _ => 4,
        };

        internal void Count(int reason, bool isFull, long nowMs)
        {
            long bucket = nowMs / 1000 / BucketSeconds;
            int slot = (int)(bucket % Buckets);
            lock (gate)
            {
                if (bucketOf[slot] != bucket)
                {
                    bucketOf[slot] = bucket;
                    for (int r = 0; r < Reasons.Length; r++) counts[slot, r] = full[slot, r] = 0;
                }
                counts[slot, reason]++;
                if (isFull) full[slot, reason]++;
            }
        }

        /// <summary>The last five minutes, most frequent first.</summary>
        internal List<GcReason> Recent(long nowMs)
        {
            long bucket = nowMs / 1000 / BucketSeconds;
            var result = new List<GcReason>(2);
            lock (gate)
            {
                for (int r = 0; r < Reasons.Length; r++)
                {
                    int count = 0, fulls = 0;
                    for (int slot = 0; slot < Buckets; slot++)
                    {
                        if (bucket - bucketOf[slot] >= Buckets) continue;
                        count += counts[slot, r];
                        fulls += full[slot, r];
                    }
                    if (count > 0) result.Add(new GcReason { Reason = Reasons[r], Count = count, Full = fulls });
                }
            }
            result.Sort((a, b) => b.Count.CompareTo(a.Count));
            return result;
        }

        /// <summary>The longest stop since this was last asked, ms.</summary>
        internal double TakeLongestMs()
        {
            lock (gate)
            {
                double longest = longestMs;
                longestMs = 0;
                return longest;
            }
        }

        public override void Dispose()
        {
            if (source != null) DisableEvents(source);
            base.Dispose();
        }
    }
}
