using Omnipotent.Service_Manager;

namespace Omnipotent.Services.ServerHealth
{
    /// <summary>
    /// Sums per key over the last few minutes. Only keys that did something are stored per beat, so thousands of
    /// idle routes cost nothing.
    /// </summary>
    internal sealed class RollingUsage<TKey> where TKey : notnull
    {
        public struct Amount
        {
            /// <summary>Processor %, times the seconds it lasted.</summary>
            public double CpuPctSeconds;
            public double AllocMB;
            public double Exceptions;
        }

        private sealed class Sum { public Amount Total; public int Beats; }

        private readonly TimeSpan span;
        private readonly Queue<(double Seconds, List<(TKey Key, Amount Amount)> Entries)> beats = new();
        private readonly Dictionary<TKey, Sum> sums;

        public RollingUsage(TimeSpan span, IEqualityComparer<TKey>? comparer = null)
        {
            this.span = span;
            sums = new Dictionary<TKey, Sum>(comparer);
        }

        /// <summary>Time the sums cover: less than the span until that long has passed.</summary>
        public double Seconds { get; private set; }

        public void Add(double seconds, List<(TKey Key, Amount Amount)> entries)
        {
            beats.Enqueue((seconds, entries));
            Seconds += seconds;
            foreach (var (key, amount) in entries)
            {
                if (!sums.TryGetValue(key, out var sum)) sums[key] = sum = new Sum();
                sum.Total.CpuPctSeconds += amount.CpuPctSeconds;
                sum.Total.AllocMB += amount.AllocMB;
                sum.Total.Exceptions += amount.Exceptions;
                sum.Beats++;
            }

            while (beats.Count > 1 && Seconds - beats.Peek().Seconds >= span.TotalSeconds)
            {
                var (oldSeconds, oldEntries) = beats.Dequeue();
                Seconds -= oldSeconds;
                foreach (var (key, amount) in oldEntries)
                {
                    if (!sums.TryGetValue(key, out var sum)) continue;
                    // The last beat of a key takes its rounding error with it.
                    if (--sum.Beats <= 0) { sums.Remove(key); continue; }
                    sum.Total.CpuPctSeconds -= amount.CpuPctSeconds;
                    sum.Total.AllocMB -= amount.AllocMB;
                    sum.Total.Exceptions -= amount.Exceptions;
                }
            }
        }

        public Amount this[TKey key] => sums.TryGetValue(key, out var sum) ? sum.Total : default;
        public IEnumerable<(TKey Key, Amount Total)> All => sums.Select(entry => (entry.Key, entry.Value.Total));
    }

    /// <summary>
    /// Turns the operating system's figures and <see cref="WorkMeter"/>'s into one list of who used the machine. The
    /// parts add up: every consumer's processor share plus idle time makes the whole machine.
    /// </summary>
    internal sealed class UsageAccounting
    {
        internal static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
        internal const string BackgroundWork = "Background work";
        private const int MaxActivities = 8;

        private sealed class Seen { public long Cycles; public long Bytes; public long Exceptions; }

        private readonly Dictionary<WorkTag, Seen> seen = new();
        private readonly RollingUsage<WorkTag> byTag = new(Window);
        private readonly RollingUsage<string> byConsumer = new(Window, StringComparer.Ordinal);
        /// <summary>Everyone with a share in the window, as listed last, so that a program that has ended still has a name.</summary>
        private Dictionary<string, Consumer> lately = new(StringComparer.Ordinal);
        private readonly Queue<Allocation> allocated = new();

        private sealed class Allocation
        {
            public double Seconds;
            /// <summary>What Omnipotent allocated in this reading, whoever did it. NaN when that is not known.</summary>
            public double MB;
            /// <summary>What was put to services in this reading, whenever they allocated it.</summary>
            public double PlacedMB;
        }

        /// <summary>Of the processor time Omnipotent used in the last reading, the % that could be named.</summary>
        public double AccountedPct { get; private set; } = 100;

        /// <summary>Totals go back to the start of the process. What comes after this look is what counts.</summary>
        public void StartFrom(IReadOnlyList<WorkMeter.Reading> work)
        {
            foreach (var item in work) seen[item.Tag] = new Seen { Cycles = item.Cycles, Bytes = item.Bytes, Exceptions = item.Exceptions };
        }

        public List<Consumer> Build(FastReading reading, IReadOnlyList<WorkMeter.Reading> work)
        {
            double seconds = Math.Max(0.001, reading.Seconds);
            double omnipotent = Known(reading.Values[(int)HealthMetric.CpuOmnipotent]);

            // ── services: what each tag added since the last look ──
            var deltas = new List<(WorkTag Tag, double Cycles, double MB, double Exceptions)>();
            foreach (var item in work)
            {
                if (!seen.TryGetValue(item.Tag, out var before)) seen[item.Tag] = before = new Seen();
                // Never below zero: a total read while its thread was switching can come out a little low once.
                long cycles = Math.Max(0, item.Cycles - before.Cycles);
                long bytes = Math.Max(0, item.Bytes - before.Bytes);
                long exceptions = Math.Max(0, item.Exceptions - before.Exceptions);
                before.Cycles = Math.Max(before.Cycles, item.Cycles);
                before.Bytes = Math.Max(before.Bytes, item.Bytes);
                before.Exceptions = Math.Max(before.Exceptions, item.Exceptions);
                if (cycles > 0 || bytes > 0 || exceptions > 0)
                    deltas.Add((item.Tag, cycles, bytes / 1048576.0, exceptions));
            }

            // What a thread allocated is only seen when it changes hands, so hours of it can arrive at once. The services
            // cannot have allocated more than the whole program did: not in this reading, and not over the five minutes
            // with what is already put to them.
            var allocation = Remember(new Allocation { Seconds = seconds, MB = Math.Max(0, reading.Runtime.AllocMBPerSec) * seconds });
            double servicesMB = deltas.Sum(d => d.MB), nowPart = 1;
            if (double.IsFinite(allocation.MB))
            {
                double left = Math.Max(0, allocated.Where(a => double.IsFinite(a.MB)).Sum(a => a.MB - a.PlacedMB));
                if (servicesMB > left)
                {
                    deltas = deltas.ConvertAll(d => d with { MB = d.MB * left / servicesMB });
                    servicesMB = left;
                }
                if (servicesMB > allocation.MB) nowPart = allocation.MB / servicesMB;
            }
            allocation.PlacedMB = servicesMB;

            double perCycle = reading.OmnipotentCycles > 0 ? omnipotent / reading.OmnipotentCycles : 0;
            double runtimePct = Known(reading.GcCpuPct) + Known(reading.JitCpuPct);
            double servicesPct = deltas.Sum(d => d.Cycles) * perCycle;
            // The two clocks (cycles for services, processor time for the rest) can disagree by a little. The parts
            // must not come to more than the whole.
            double room = Math.Max(0, omnipotent - runtimePct);
            if (servicesPct > room && servicesPct > 0) { perCycle *= room / servicesPct; servicesPct = room; }
            double unassigned = Math.Max(0, omnipotent - runtimePct - servicesPct);
            AccountedPct = omnipotent > 0.5 ? Math.Clamp(100 * (omnipotent - unassigned) / omnipotent, 0, 100) : 100;

            var tagBeat = new List<(WorkTag, RollingUsage<WorkTag>.Amount)>(deltas.Count);
            var consumerBeat = new List<(string, RollingUsage<string>.Amount)>();
            var consumers = new Dictionary<string, Consumer>(StringComparer.Ordinal);

            foreach (var group in deltas.GroupBy(d => d.Tag.Service, StringComparer.Ordinal))
            {
                double cpu = 0, alloc = 0, exceptions = 0;
                foreach (var (tag, cycles, mb, thrown) in group)
                {
                    double pct = cycles * perCycle;
                    cpu += pct; alloc += mb; exceptions += thrown;
                    tagBeat.Add((tag, new() { CpuPctSeconds = pct * seconds, AllocMB = mb, Exceptions = thrown }));
                }
                string key = ServiceKey(group.Key);
                consumers[key] = new Consumer { Key = key, Kind = ConsumerKind.Service, Name = group.Key, CpuPct = cpu, AllocMBPerSec = alloc * nowPart / seconds };
                consumerBeat.Add((key, new() { CpuPctSeconds = cpu * seconds, AllocMB = alloc, Exceptions = exceptions }));
            }
            byTag.Add(seconds, tagBeat);

            // ── the rest of Omnipotent, other programs, Windows ──
            void Add(string key, string kind, string name, string? about, double cpu, Action<Consumer>? more = null)
            {
                cpu = Known(cpu);
                var consumer = new Consumer { Key = key, Kind = kind, Name = name, About = about, CpuPct = cpu };
                more?.Invoke(consumer);
                consumers[key] = consumer;
                if (cpu > 0) consumerBeat.Add((key, new() { CpuPctSeconds = cpu * seconds }));
            }

            Add("runtime:gc", ConsumerKind.Runtime, "Garbage collection",
                "Omnipotent clearing out memory its services have finished with. The more they allocate, the more of this there is.", reading.GcCpuPct);
            Add("runtime:jit", ConsumerKind.Runtime, "Compiling",
                "Omnipotent turning its code into faster machine code, mostly in the first minutes after a start.", reading.JitCpuPct);
            Add("runtime:unassigned", ConsumerKind.Runtime, "Omnipotent, unassigned",
                "Omnipotent work that could not be put to a service: network plumbing and native libraries.", unassigned);

            foreach (var program in reading.Programs)
            {
                string key = (program.IsSystem ? "system:" : "program:") + program.Key;
                Add(key, program.IsSystem ? ConsumerKind.System : ConsumerKind.Program, program.Name, program.About, program.CpuPct, consumer =>
                {
                    consumer.MemoryMB = program.MemoryMB;
                    consumer.ClaimedMB = program.ClaimedMB > 0 ? program.ClaimedMB : null;
                    consumer.IoMBPerSec = program.IoMBPerSec;
                    consumer.Processes = program.Processes;
                    consumer.Threads = program.Threads;
                    consumer.StartedByOmnipotent = program.StartedByOmnipotent;
                });
            }

            double interrupts = Known(reading.Cpu.InterruptPct);
            Add("system:interrupts", ConsumerKind.System, "Hardware interrupts",
                "Windows answering devices. High figures mean a driver or a device is misbehaving.", interrupts);
            // Interrupt time belongs to no process, so it is inside what is left over.
            Add("system:short-lived", ConsumerKind.System, "Programs that came and went",
                "Programs that started and finished between two readings, so they could not be named.", Math.Max(0, Known(reading.ShortLivedCpuPct) - interrupts));

            byConsumer.Add(seconds, consumerBeat);

            // ── five minutes ──
            double covered = Math.Max(0.001, byConsumer.Seconds);
            var inWindow = new Dictionary<string, Consumer>(StringComparer.Ordinal);
            foreach (var (key, total) in byConsumer.All)
            {
                // Quiet this beat but busy within the window: a service that pauses or a program that has ended must not
                // vanish from the list, and what it used with it.
                if (!consumers.TryGetValue(key, out var consumer))
                {
                    if (!lately.TryGetValue(key, out var last)) continue;
                    consumers[key] = consumer = new Consumer { Key = key, Kind = last.Kind, Name = last.Name, About = last.About, StartedByOmnipotent = last.StartedByOmnipotent };
                    if (last.Kind == ConsumerKind.Service) consumer.AllocMBPerSec = 0;
                    else consumer.Gone = true;
                }
                inWindow[key] = consumer;
                consumer.Cpu5mPct = Math.Max(0, total.CpuPctSeconds / covered);
                if (consumer.Kind != ConsumerKind.Service) continue;
                consumer.Alloc5mMBPerSec = Math.Max(0, total.AllocMB / covered);
                consumer.ExceptionsPerMin = Math.Max(0, total.Exceptions * 60 / covered);
            }
            lately = inWindow;
            // The services' own figures can be the higher ones when some readings did not know the total.
            var known = allocated.Where(a => double.IsFinite(a.MB)).ToList();
            reading.Runtime.Alloc5mMBPerSec = known.Count == 0 ? null
                : Math.Max(known.Sum(a => a.MB) / known.Sum(a => a.Seconds), inWindow.Values.Sum(c => c.Alloc5mMBPerSec ?? 0));

            double tagCovered = Math.Max(0.001, byTag.Seconds);
            foreach (var group in byTag.All.GroupBy(entry => entry.Key.Service, StringComparer.Ordinal))
            {
                if (!consumers.TryGetValue(ServiceKey(group.Key), out var consumer)) continue;
                consumer.Activities = group
                    .Select(entry => new ConsumerActivity
                    {
                        Name = entry.Key.Activity ?? BackgroundWork,
                        Cpu5mPct = Math.Max(0, entry.Total.CpuPctSeconds / tagCovered),
                        Alloc5mMBPerSec = Math.Max(0, entry.Total.AllocMB / tagCovered),
                    })
                    .Where(activity => activity.Cpu5mPct >= 0.005 || activity.Alloc5mMBPerSec >= 0.05)
                    .OrderByDescending(activity => activity.Cpu5mPct).ThenByDescending(activity => activity.Alloc5mMBPerSec)
                    .Take(MaxActivities).ToList();
            }

            return consumers.Values
                .Where(c => c.Cpu5mPct >= 0.005 || c.CpuPct >= 0.005 || (c.MemoryMB ?? 0) >= 1 || (c.Alloc5mMBPerSec ?? 0) >= 0.05)
                .OrderByDescending(c => c.Cpu5mPct).ThenByDescending(c => c.MemoryMB ?? 0)
                .ToList();
        }

        private Allocation Remember(Allocation latest)
        {
            allocated.Enqueue(latest);
            double covered = allocated.Sum(a => a.Seconds);
            while (allocated.Count > 1 && covered - allocated.Peek().Seconds >= Window.TotalSeconds) covered -= allocated.Dequeue().Seconds;
            return latest;
        }

        private static string ServiceKey(string service) => "service:" + service;
        private static double Known(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;
    }
}
