using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Omnipotent.Service_Manager
{
    /// <summary>
    /// What a piece of work is charged to: a service, and optionally which of its activities (a route, a kind
    /// of job). One object per pair for the life of the process; its counters only ever rise.
    /// </summary>
    public sealed class WorkTag
    {
        internal long cycles;
        internal long bytes;
        internal long exceptions;

        internal WorkTag(string service, string? activity)
        {
            Service = service;
            Activity = activity;
        }

        public string Service { get; }
        /// <summary>Null for work the service did outside any named activity.</summary>
        public string? Activity { get; }

        public override string ToString() => Activity == null ? Service : $"{Service}: {Activity}";
    }

    /// <summary>
    /// Counts the processor time and allocated memory of each service, always on.
    /// <para>
    /// Every service shares one thread pool, so the operating system cannot say which of them is busy. The tag of
    /// the running work therefore travels with it (an <see cref="AsyncLocal{T}"/>, so through awaits, Task.Run,
    /// timers and new threads), and the runtime calls <see cref="OnTagChanged"/> on a thread at the moment it goes
    /// from one tag to another. There the thread's own cycle counter is read and the difference is charged to the
    /// tag it just stopped working for. Nothing is sampled, so nothing is missed between samples.
    /// </para>
    /// <para>
    /// Work is charged to whoever started it: a service calling another's method pays for the call. Work that
    /// runs with no tag (sockets, garbage collection, native threads) stays unassigned and is reported as such.
    /// </para>
    /// <para>
    /// ⚠ <see cref="OnTagChanged"/> runs inside every context switch of the process, and the runtime ends the
    /// process at once if it throws. It must stay tiny and must not let anything escape.
    /// </para>
    /// </summary>
    public static class WorkMeter
    {
        /// <summary>Most tags kept. Activities come from routes and job kinds, a bounded set; past this the work is
        /// charged to the service alone.</summary>
        internal const int MaxTags = 6000;

        private static readonly ConcurrentDictionary<(string Service, string? Activity), WorkTag> tags = new();
        private static readonly AsyncLocal<WorkTag?> current = new(OnTagChanged);

        /// <summary>One thread's position: which tag it is working for, and its counters when it began.</summary>
        private sealed class Slot
        {
            // Odd while the thread is writing, so a reader never pairs one tag with another's start.
            public int Version;
            public WorkTag? Tag;
            public ulong StartCycles;
            public long StartBytes;
            public long Switches;
            public IntPtr Handle;
            public volatile bool ThreadEnded;
        }

        /// <summary>Lives in the thread's static storage; collected once the thread is gone, which is how its slot is retired.</summary>
        private sealed class SlotOwner
        {
            public readonly Slot Slot;
            public SlotOwner(Slot slot) { Slot = slot; }
            ~SlotOwner() { Slot.ThreadEnded = true; }
        }

        [ThreadStatic] private static SlotOwner? threadSlot;
        private static readonly object slotsGate = new();
        private static readonly List<Slot> slots = new();
        private static long retiredSwitches;
        private const int FewSlots = 64;
        private static int clearSlotsAt = FewSlots;
        private static long exceptionsTotal;

        /// <summary>The tag of the work running here, or null.</summary>
        public static WorkTag? Current => current.Value;

        /// <summary>
        /// Exceptions thrown anywhere in the process, caught or not, since counting began. One on its way up through
        /// many awaits is thrown again at each and counts once. It counts again when it goes on on another thread, or
        /// when another exception was thrown on its thread in between.
        /// </summary>
        public static long ExceptionsTotal => Interlocked.Read(ref exceptionsTotal);

        public static WorkTag TagFor(string? service, string? activity = null)
        {
            string name = string.IsNullOrWhiteSpace(service) ? "Unnamed service" : service;
            if (string.IsNullOrWhiteSpace(activity)) activity = null;
            if (tags.TryGetValue((name, activity), out var known)) return known;
            if (activity != null && tags.Count >= MaxTags) return TagFor(name);
            return tags.GetOrAdd((name, activity), key => new WorkTag(key.Service, key.Activity));
        }

        /// <summary>
        /// Charges this flow of work to <paramref name="tag"/> from here on. Called inside an async method it ends
        /// with that method; elsewhere it lasts until the next call on the same flow.
        /// </summary>
        public static void Enter(WorkTag? tag) => current.Value = tag;

        /// <summary>Names what the current service is doing from here on. Does nothing for work no service started.</summary>
        public static void EnterActivity(string activity)
        {
            if (current.Value is { } tag) current.Value = TagFor(tag.Service, activity);
        }

        /// <summary>Runs <paramref name="work"/> charged to <paramref name="tag"/>, and nothing after it.</summary>
        public static async Task RunAsync(WorkTag? tag, Func<Task> work)
        {
            Enter(tag);
            await work().ConfigureAwait(false);
        }

        /// <summary>
        /// For work started under <see cref="ExecutionContext.SuppressFlow"/>, which drops the tag along with
        /// everything else ambient: the returned delegate takes only the tag with it.
        /// </summary>
        public static Action Carry(Action work)
        {
            var tag = current.Value;
            return tag == null ? work : () => { Enter(tag); work(); };
        }

        /// <inheritdoc cref="Carry(Action)"/>
        public static Func<T> Carry<T>(Func<T> work)
        {
            var tag = current.Value;
            return tag == null ? work : () => { Enter(tag); return work(); };
        }

        private static void OnTagChanged(AsyncLocalValueChangedArgs<WorkTag?> change)
        {
            try
            {
                var owner = threadSlot;
                if (owner == null)
                {
                    // Nothing to charge if this thread has only been doing untagged work until now.
                    if (change.CurrentValue == null) return;
                    owner = threadSlot = Register();
                }
                Slot slot = owner.Slot;
                QueryThreadCycleTime(CurrentThreadHandle, out ulong cycles);
                long bytes = GC.GetAllocatedBytesForCurrentThread();

                WorkTag? before = slot.Tag;
                ulong startCycles = slot.StartCycles;
                long startBytes = slot.StartBytes;

                Volatile.Write(ref slot.Version, slot.Version + 1);
                Thread.MemoryBarrier();
                slot.Tag = change.CurrentValue;
                slot.StartCycles = cycles;
                slot.StartBytes = bytes;
                Volatile.Write(ref slot.Version, slot.Version + 1);
                slot.Switches++;

                // After the new position is published: a reader in between misses this stretch until its next
                // look, where the other order would have it counted twice.
                if (before != null)
                {
                    if (cycles > startCycles) Interlocked.Add(ref before.cycles, (long)(cycles - startCycles));
                    if (bytes > startBytes) Interlocked.Add(ref before.bytes, bytes - startBytes);
                }
            }
            catch
            {
                // See the class remarks: an exception here would end the process.
            }
        }

        private static SlotOwner Register()
        {
            var slot = new Slot { Handle = OpenThread(ThreadQueryLimitedInformation, false, GetCurrentThreadId()) };
            lock (slotsGate)
            {
                // Nobody may be reading, and each slot holds a handle.
                if (slots.Count >= clearSlotsAt) ClearEndedThreads();
                slots.Add(slot);
            }
            return new SlotOwner(slot);
        }

        /// <summary>Charges what ended threads did last and lets go of them. Call under <see cref="slotsGate"/>.</summary>
        private static void ClearEndedThreads()
        {
            for (int i = slots.Count - 1; i >= 0; i--)
            {
                var slot = slots[i];
                if (!slot.ThreadEnded) continue;
                // The counter of a finished thread can still be read through its handle.
                if (slot.Tag is { } last && QueryThreadCycleTime(slot.Handle, out ulong final) && final > slot.StartCycles)
                    Interlocked.Add(ref last.cycles, (long)(final - slot.StartCycles));
                if (slot.Handle != IntPtr.Zero) CloseHandle(slot.Handle);
                retiredSwitches += slot.Switches;
                slots.RemoveAt(i);
            }
            clearSlotsAt = Math.Max(FewSlots, slots.Count * 2);
        }

        /// <summary>Threads the meter holds a handle to.</summary>
        internal static int ThreadsHeld { get { lock (slotsGate) return slots.Count; } }

        /// <summary>Totals since the process started. <see cref="Bytes"/> lags for a thread that has not switched since.</summary>
        public readonly record struct Reading(WorkTag Tag, long Cycles, long Bytes, long Exceptions);

        /// <summary>
        /// Every tag's totals, with what the threads working right now have used so far added in, so a service that
        /// sits on one thread for an hour shows from the first second. A total can come out slightly below an earlier
        /// one when a thread switches during the read; callers take differences no lower than zero.
        /// </summary>
        public static List<Reading> Read(out long switches, out int threads)
        {
            var all = tags.Values.ToArray();
            var committed = new Dictionary<WorkTag, long>(all.Length);
            // Held throughout, so that no handle is closed while it is being asked.
            lock (slotsGate)
            {
                ClearEndedThreads();
                foreach (var tag in all) committed[tag] = Interlocked.Read(ref tag.cycles);
                threads = slots.Count;
                switches = retiredSwitches;
                foreach (var slot in slots)
                {
                    switches += Volatile.Read(ref slot.Switches);
                    if (slot.Handle == IntPtr.Zero) continue;
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        int version = Volatile.Read(ref slot.Version);
                        if ((version & 1) != 0) { Thread.SpinWait(20); continue; }
                        WorkTag? tag = slot.Tag;
                        ulong start = slot.StartCycles;
                        bool read = QueryThreadCycleTime(slot.Handle, out ulong cycles);
                        Thread.MemoryBarrier();
                        if (Volatile.Read(ref slot.Version) != version) continue;
                        if (read && tag != null && cycles > start)
                            committed[tag] = committed.GetValueOrDefault(tag) + (long)(cycles - start);
                        break;
                    }
                }
            }

            var result = new List<Reading>(committed.Count);
            foreach (var (tag, cycles) in committed)
                result.Add(new Reading(tag, cycles, Interlocked.Read(ref tag.bytes), Interlocked.Read(ref tag.exceptions)));
            return result;
        }

        private static int countingExceptions;
        [ThreadStatic] private static int lastException;

        /// <summary>Starts counting thrown exceptions per service. They are slow in .NET, and a caught one leaves no trace.</summary>
        public static void CountExceptions()
        {
            if (Interlocked.Exchange(ref countingExceptions, 1) != 0) return;
            AppDomain.CurrentDomain.FirstChanceException += (_, thrown) =>
            {
                // A number and not the exception itself, which would be kept alive.
                int which = RuntimeHelpers.GetHashCode(thrown.Exception);
                if (which == lastException) return;
                lastException = which;
                Interlocked.Increment(ref exceptionsTotal);
                if (current.Value is { } tag) Interlocked.Increment(ref tag.exceptions);
            };
        }

        /// <summary>What one switch costs on this machine, in nanoseconds: nearly all of it is reading the cycle counter.</summary>
        public static double MeasureSwitchNanoseconds()
        {
            const int reads = 2000;
            double best = double.MaxValue;
            for (int round = 0; round < 5; round++)
            {
                long started = Stopwatch.GetTimestamp();
                for (int i = 0; i < reads; i++) QueryThreadCycleTime(CurrentThreadHandle, out _);
                best = Math.Min(best, Stopwatch.GetElapsedTime(started).TotalNanoseconds / reads);
            }
            return best + 80;
        }

        private static readonly IntPtr CurrentThreadHandle = new(-2);
        private const uint ThreadQueryLimitedInformation = 0x0800;

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint threadId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
