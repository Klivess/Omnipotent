namespace Omnipotent.Services.ServerHealth
{
    /// <summary>What the operating system and the runtime said on one beat. Rates are over <see cref="Seconds"/>.</summary>
    internal sealed class FastReading
    {
        public long AtMs;
        /// <summary>Time since the reading before.</summary>
        public double Seconds;
        /// <summary>By <see cref="HealthMetric"/>; NaN where it could not be read.</summary>
        public double[] Values = HealthMetrics.Blank();
        public CpuNow Cpu = new();
        public MemoryNow Memory = new();
        public List<DiskNow> Disks = new();
        public NetworkNow Network = new();
        public RuntimeNow Runtime = new();
        /// <summary>Every other program, its processes added together. Omnipotent itself is not in here.</summary>
        public List<ProgramUsage> Programs = new();
        /// <summary>Omnipotent's threads that belong to the runtime, by what they do; % of the whole machine.</summary>
        public double GcCpuPct;
        public double JitCpuPct;
        /// <summary>Processor time that no process still running accounts for: programs that started and ended in between.</summary>
        public double ShortLivedCpuPct;
        /// <summary>Cycles Omnipotent used in this reading, to turn a service's cycles into a share.</summary>
        public ulong OmnipotentCycles;
    }

    internal sealed class ProgramUsage
    {
        /// <summary>Lower-case image name without ".exe": "chrome", "vmmemwsl".</summary>
        public string Key = "";
        /// <summary>What a person would call it: "Chrome", "WSL virtual machine".</summary>
        public string Name = "";
        public string? About;
        /// <summary>Part of Windows rather than something installed.</summary>
        public bool IsSystem;
        public double CpuPct;
        public double MemoryMB;
        /// <summary>Memory promised to it, in memory or in the page file.</summary>
        public double ClaimedMB;
        public double IoMBPerSec;
        public int Processes;
        public int Threads;
        public bool StartedByOmnipotent;
    }

    /// <summary>What the rules may look back at. Null means there is not enough history to say.</summary>
    internal interface IHealthWindow
    {
        /// <summary>Average over the last <paramref name="span"/>. Null unless readings cover at least 80% of it.</summary>
        double? Average(HealthMetric metric, TimeSpan span);
        /// <inheritdoc cref="Average"/>
        double? Highest(HealthMetric metric, TimeSpan span);
        /// <inheritdoc cref="Average"/>
        double? Lowest(HealthMetric metric, TimeSpan span);
        /// <summary>One average per hour for the last <paramref name="hours"/> hours of THIS run of Omnipotent, oldest first.</summary>
        IReadOnlyList<double> Hourly(HealthMetric metric, int hours);
    }

    internal sealed class RuleInput
    {
        public required HealthNow Now;
        public required IHealthWindow Window;
        /// <summary>Null until the first slow read finishes.</summary>
        public HardwareReport? Hardware;
        /// <summary>How long Omnipotent has been up. Start-up is busy by nature and is not a fault.</summary>
        public TimeSpan Up;
    }

    /// <summary>A rule's answer for one kind and subject right now.</summary>
    internal sealed class Finding
    {
        public required string Kind;
        public string Subject = "";
        /// <summary>"warn" or "crit" when it is wrong. "ok" says it has clearly passed, and closes the incident.
        /// A rule that is in between (below the opening threshold, above the closing one) returns nothing.</summary>
        public required string Tone;
        public string Title = "";
        public string Detail = "";
        public string? Advice;
        public double? Value;
        public string? Unit;
        public List<IncidentCause> Causes = new();
        /// <summary>For something that already happened (a crash): when. It is recorded as started and ended then.</summary>
        public long? HappenedMs;
        /// <summary>When that was over, if it lasted: the server was back.</summary>
        public long? OverMs;
        /// <summary>Klives should hear about it on Discord.</summary>
        public bool Urgent;
    }
}
