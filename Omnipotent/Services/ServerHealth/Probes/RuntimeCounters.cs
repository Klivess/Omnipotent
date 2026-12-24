using System.Diagnostics;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>Omnipotent's own runtime since the call before.</summary>
    internal sealed class RuntimeCounters : IDisposable
    {
        private const double MB = 1024 * 1024;
        private readonly GcEvents events = new();
        private readonly Queue<(long At, int Count)> fullCollections = new();
        private long lastAt, lastAllocated, lastContentions;
        private TimeSpan lastPause;
        private ulong lastCycles;

        /// <summary>Cycles Omnipotent used since the call before.</summary>
        public ulong Cycles { get; private set; }

        /// <summary>Everything but the figures that come from the process table. Null on the first call.</summary>
        public RuntimeNow? Read()
        {
            long now = Stopwatch.GetTimestamp();
            NativeMethods.QueryProcessCycleTime(NativeMethods.CurrentProcess, out ulong cycles);
            long allocated = GC.GetTotalAllocatedBytes(), contentions = Monitor.LockContentionCount;
            var pause = GC.GetTotalPauseDuration();
            double longest = events.TakeLongestMs();

            bool first = lastAt == 0;
            double seconds = first ? 0 : Stopwatch.GetElapsedTime(lastAt, now).TotalSeconds;
            Cycles = first ? 0 : cycles - lastCycles;
            RuntimeNow? result = null;
            if (seconds > 0)
            {
                var heap = GC.GetGCMemoryInfo();
                result = new RuntimeNow
                {
                    // Before the first collection there is no "size after a collection" yet.
                    HeapMB = (heap.Index > 0 ? heap.HeapSizeBytes : GC.GetTotalMemory(false)) / MB,
                    HeapFreeMB = heap.FragmentedBytes / MB,
                    LargeObjectsMB = heap.GenerationInfo.Length > 3 ? heap.GenerationInfo[3].SizeAfterBytes / MB : 0,
                    AllocMBPerSec = Math.Max(0, allocated - lastAllocated) / MB / seconds,
                    GcPausePct = Math.Clamp(100 * (pause - lastPause).TotalSeconds / seconds, 0, 100),
                    GcPauseLongestMs = longest,
                    FullGcPerMin = FullCollectionsInLastMinute(now),
                    GcReasons = events.Recent(Environment.TickCount64),
                    PoolThreads = ThreadPool.ThreadCount,
                    PoolWaiting = ThreadPool.PendingWorkItemCount,
                    LockWaitsPerSec = Math.Max(0, contentions - lastContentions) / seconds,
                };
            }
            else fullCollections.Enqueue((now, GC.CollectionCount(2)));
            (lastAt, lastCycles, lastAllocated, lastContentions, lastPause) = (now, cycles, allocated, contentions, pause);
            return result;
        }

        private double FullCollectionsInLastMinute(long now)
        {
            int count = GC.CollectionCount(2);
            fullCollections.Enqueue((now, count));
            // Keeps the newest reading that is at least a minute old, to count from.
            while (fullCollections.Count > 2 && Stopwatch.GetElapsedTime(fullCollections.ElementAt(1).At, now).TotalSeconds >= 60) fullCollections.Dequeue();
            var from = fullCollections.Peek();
            // Early on the readings span less than a minute; one collection in the first five seconds is not twelve a minute.
            return (count - from.Count) / Math.Max(1, Stopwatch.GetElapsedTime(from.At, now).TotalMinutes);
        }

        public void Dispose() => events.Dispose();
    }
}
