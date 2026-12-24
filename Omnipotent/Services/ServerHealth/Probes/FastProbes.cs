using System.Diagnostics;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// The figures that change by the second. Called from one thread on a fixed beat; every rate is over the time
    /// since the call before.
    /// </summary>
    internal sealed class FastProbes : IDisposable
    {
        /// <summary>A program below all of these is added to "Small programs".</summary>
        internal const double OwnRowCpuPct = 0.05, OwnRowMemoryMB = 30, OwnRowClaimedMB = 200;
        /// <summary>Which Windows service is busy is worth asking only when they are.</summary>
        private const double NameServicesAtCpuPct = 0.5;
        private const double MB = 1024 * 1024;

        private readonly ProcessTable processes = new();
        private readonly ProcessorCounters processor = new();
        private readonly DiskCounters disks = new();
        private readonly NetworkCounters network = new();
        private readonly RuntimeCounters runtime = new();
        private readonly ServiceHosts serviceHosts = new();
        private readonly Dictionary<string, ProgramUsage> byProgram = new();
        private readonly Dictionary<string, int> ownedOf = new();
        private long lastBeat;

        /// <summary>What went wrong in the last call, for the log. Null when every probe answered.</summary>
        public string? Fault { get; private set; }

        /// <summary>From <see cref="SlowProbes.ReadCommitCeilingMB"/>, since finding out can take a while. NaN while it is not known.</summary>
        public double CommitCeilingMB { get; set; } = double.NaN;

        public FastReading? Read()
        {
            Fault = null;
            var reading = new FastReading { AtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            long now = Stopwatch.GetTimestamp();
            bool first = lastBeat == 0;
            reading.Seconds = first ? 0 : Stopwatch.GetElapsedTime(lastBeat, now).TotalSeconds;
            lastBeat = now;

            // Figures start as "not known", and only a probe that answered replaces them.
            reading.Cpu = new CpuNow { Pct = double.NaN, KernelPct = double.NaN, InterruptPct = double.NaN, OmnipotentPct = double.NaN };
            reading.Memory = new MemoryNow { TotalMB = double.NaN, AvailableMB = double.NaN, UsedPct = double.NaN, CommitMB = double.NaN, CommitLimitMB = double.NaN, CommitCeilingMB = double.NaN, CacheMB = double.NaN, KernelMB = double.NaN, HardFaultsPerSec = double.NaN, OmnipotentMB = double.NaN };
            reading.Network = new NetworkNow { InMBPerSec = double.NaN, OutMBPerSec = double.NaN };
            reading.GcCpuPct = reading.JitCpuPct = reading.ShortLivedCpuPct = double.NaN;
            reading.Runtime = new RuntimeNow { PrivateMB = double.NaN, WorkingSetMB = double.NaN, HeapMB = double.NaN, HeapFreeMB = double.NaN, LargeObjectsMB = double.NaN, AllocMBPerSec = double.NaN, GcPausePct = double.NaN, GcPauseLongestMs = double.NaN, FullGcPerMin = double.NaN, LockWaitsPerSec = double.NaN };

            // One straight after the other, so that both cover the same stretch of time.
            bool cpuKnown = Try("processor", () => processor.Read());
            bool processesKnown = Try("processes", () => { processes.Read(); return processes.Seconds > 0; });
            if (cpuKnown) Processor(reading);
            if (processesKnown) Try("programs", () => Processes(reading, cpuKnown));
            Try("processor speed", () => { (reading.Cpu.SpeedLimitPct, reading.Cpu.MaxMHz) = processor.ReadSpeed(); return true; });
            Try("memory", () => { MemoryCounters.Read(reading.Memory); reading.Memory.CommitCeilingMB = CommitCeilingMB > reading.Memory.CommitLimitMB ? CommitCeilingMB : reading.Memory.CommitLimitMB; return true; });
            Try("disks", () => { reading.Disks = disks.Read(); return true; });
            Try("network", () => { if (network.Read() is { } traffic) reading.Network = traffic; return true; });
            Try("runtime", () => Runtime(reading, processesKnown));
            if (first) return null;
            FillValues(reading, disks.Busiest);
            return reading;
        }

        private bool Try(string what, Func<bool> probe)
        {
            try
            {
                return probe();
            }
            catch (Exception ex)
            {
                Fault = (Fault == null ? "" : Fault + " ") + $"{what}: {ex.Message}";
                return false;
            }
        }

        private void Processor(FastReading reading)
        {
            reading.Cpu.Pct = processor.Pct;
            reading.Cpu.KernelPct = processor.KernelPct;
            reading.Cpu.InterruptPct = processor.InterruptPct;
            reading.Cpu.CorePct = processor.CorePct;
        }

        private bool Processes(FastReading reading, bool cpuKnown)
        {
            // 100 ns of processor time -> % of the whole machine.
            double toPct = 100 / (processes.Seconds * 1e7 * Environment.ProcessorCount);
            double toMBPerSec = 1 / MB / processes.Seconds;
            byProgram.Clear();
            ownedOf.Clear();
            double accounted = 0;
            ProcessTable.Entry? busiestHost = null;
            foreach (var process in processes.Entries)
            {
                double cpu = process.CpuDelta * toPct;
                accounted += cpu;
                if (process == processes.Own) continue;
                if (!byProgram.TryGetValue(process.Key, out var usage))
                {
                    var program = process.Program;
                    byProgram[process.Key] = usage = new ProgramUsage { Key = program.Key, Name = program.Name, About = program.About, IsSystem = program.IsSystem };
                }
                usage.CpuPct += cpu;
                usage.MemoryMB += process.PrivateWorkingSet / MB;
                usage.ClaimedMB += process.PrivateBytes / MB;
                usage.IoMBPerSec += process.IoDelta * toMBPerSec;
                usage.Processes++;
                usage.Threads += process.Threads;
                if (process.OwnedByUs) ownedOf[process.Key] = ownedOf.GetValueOrDefault(process.Key) + 1;
                if (process.Key == ProgramNames.ServiceHostKey && process.CpuDelta > (busiestHost?.CpuDelta ?? 0)) busiestHost = process;
            }

            ProgramUsage? small = null;
            foreach (var usage in byProgram.Values)
            {
                if (HasOwnRow(usage))
                {
                    // Someone's own Chrome with forty tabs is not Omnipotent's because one of the browsers is.
                    usage.StartedByOmnipotent = ownedOf.GetValueOrDefault(usage.Key) * 2 > usage.Processes;
                    reading.Programs.Add(usage);
                    continue;
                }
                small ??= new ProgramUsage { Key = ProgramNames.Small.Key, Name = ProgramNames.Small.Name, About = ProgramNames.Small.About };
                small.CpuPct += usage.CpuPct;
                small.MemoryMB += usage.MemoryMB;
                small.ClaimedMB += usage.ClaimedMB;
                small.IoMBPerSec += usage.IoMBPerSec;
                small.Processes += usage.Processes;
                small.Threads += usage.Threads;
            }
            if (small != null) reading.Programs.Add(small);
            reading.Programs.Sort((a, b) => b.CpuPct.CompareTo(a.CpuPct));
            if (busiestHost != null && byProgram[ProgramNames.ServiceHostKey] is { CpuPct: >= NameServicesAtCpuPct } hosts) NameServices(hosts, busiestHost, toPct);

            reading.Cpu.WaitingThreads = processes.WaitingThreads;
            reading.Memory.HardFaultsPerSec = processes.HardFaultsPerSec;
            reading.GcCpuPct = processes.GcCpu * toPct;
            reading.JitCpuPct = processes.JitCpu * toPct;
            if (processes.Own is { } own)
            {
                reading.Cpu.OmnipotentPct = own.CpuDelta * toPct;
                reading.Memory.OmnipotentMB = own.PrivateWorkingSet / MB;
            }
            // Interrupts are in here too: Windows charges them to no process.
            if (cpuKnown) reading.ShortLivedCpuPct = Math.Max(0, processor.Pct - accounted);
            return true;
        }

        /// <summary>What it claimed counts too: a program moved out to the page file holds next to nothing in memory, and is what fills that file.</summary>
        internal static bool HasOwnRow(ProgramUsage usage) =>
            usage.CpuPct >= OwnRowCpuPct || usage.MemoryMB >= OwnRowMemoryMB || usage.ClaimedMB >= OwnRowClaimedMB;

        private void NameServices(ProgramUsage hosts, ProcessTable.Entry busiest, double toPct) => Try("services", () =>
        {
            double pct = busiest.CpuDelta * toPct;
            if (pct * 2 >= hosts.CpuPct && serviceHosts.NameOf(busiest.Pid) is { } name) hosts.About = $"{hosts.About} Mostly {name} right now.";
            return true;
        });

        private bool Runtime(FastReading reading, bool processesKnown)
        {
            var now = runtime.Read();
            reading.OmnipotentCycles = runtime.Cycles;
            if (now == null) return false;
            reading.Runtime = now;
            if (processesKnown && processes.Own is { } own)
            {
                now.PrivateMB = own.PrivateBytes / MB;
                now.WorkingSetMB = own.WorkingSet / MB;
                now.Threads = own.Threads;
                now.Handles = own.Handles;
            }
            return true;
        }

        internal static void FillValues(FastReading r, (DiskNow Disk, double? WaitMs)? busiest)
        {
            void Set(HealthMetric metric, double? value) => r.Values[(int)metric] = value ?? double.NaN;

            Set(HealthMetric.Cpu, r.Cpu.Pct);
            Set(HealthMetric.CpuKernel, r.Cpu.KernelPct);
            Set(HealthMetric.CpuOmnipotent, r.Cpu.OmnipotentPct);
            Set(HealthMetric.CpuWaiting, r.Cpu.WaitingThreads);
            Set(HealthMetric.CpuSpeedLimit, r.Cpu.SpeedLimitPct);
            Set(HealthMetric.MemoryUsedPct, r.Memory.UsedPct);
            Set(HealthMetric.MemoryAvailableMB, r.Memory.AvailableMB);
            Set(HealthMetric.CommitPct, 100 * r.Memory.CommitMB / r.Memory.CommitCeilingMB);
            Set(HealthMetric.HardFaultsPerSec, r.Memory.HardFaultsPerSec);
            Set(HealthMetric.OmnipotentMB, r.Runtime.PrivateMB);
            Set(HealthMetric.HeapMB, r.Runtime.HeapMB);
            Set(HealthMetric.GcPausePct, r.Runtime.GcPausePct);
            Set(HealthMetric.AllocMBPerSec, r.Runtime.AllocMBPerSec);
            Set(HealthMetric.FullGcPerMin, r.Runtime.FullGcPerMin);
            Set(HealthMetric.PoolWaiting, r.Runtime.PoolWaiting);
            Set(HealthMetric.PoolThreads, r.Runtime.PoolThreads);
            Set(HealthMetric.LockWaitsPerSec, r.Runtime.LockWaitsPerSec);
            Set(HealthMetric.OmnipotentThreads, r.Runtime.Threads);
            Set(HealthMetric.OmnipotentHandles, r.Runtime.Handles);
            if (busiest is { } most)
            {
                Set(HealthMetric.DiskBusyPct, most.Disk.BusyPct);
                Set(HealthMetric.DiskLatencyMs, most.WaitMs);
                Set(HealthMetric.DiskReadMBPerSec, r.Disks.Sum(d => d.ReadMBPerSec));
                Set(HealthMetric.DiskWriteMBPerSec, r.Disks.Sum(d => d.WriteMBPerSec));
            }
            Set(HealthMetric.NetInMBPerSec, r.Network.InMBPerSec);
            Set(HealthMetric.NetOutMBPerSec, r.Network.OutMBPerSec);
            Set(HealthMetric.NetResentPct, r.Network.ResentPct);
        }

        public void Dispose()
        {
            disks.Dispose();
            network.Dispose();
            runtime.Dispose();
        }
    }
}
