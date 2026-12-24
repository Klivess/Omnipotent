namespace Omnipotent.Services.ServerHealth
{
    // The shapes below are what the probes fill, the rules read, the store keeps and the page draws. They go out
    // as camelCase JSON (see HealthRoutes). A figure the machine would not give is null, never zero: "0 °C" and
    // "Windows did not say" must not look alike. Percentages of the processor are always of the WHOLE machine.

    /// <summary>Everything measured on a fixed beat and kept in history. Order is the storage order: only add at the end.</summary>
    public enum HealthMetric
    {
        /// <summary>Processor in use, % of the whole machine.</summary>
        Cpu,
        /// <summary>Part of <see cref="Cpu"/> spent inside Windows itself.</summary>
        CpuKernel,
        /// <summary>Part of <see cref="Cpu"/> used by Omnipotent.</summary>
        CpuOmnipotent,
        /// <summary>Threads ready to run with no core free for them.</summary>
        CpuWaiting,
        /// <summary>Speed the processor is allowed to run at, % of its rated speed. Low means heat or a power plan holds it back.</summary>
        CpuSpeedLimit,
        MemoryUsedPct,
        MemoryAvailableMB,
        /// <summary>Memory promised to programs, % of memory plus page file. At 100 allocations fail.</summary>
        CommitPct,
        /// <summary>Pages read back from disk a second because they were not in memory.</summary>
        HardFaultsPerSec,
        /// <summary>Memory only Omnipotent uses, MB.</summary>
        OmnipotentMB,
        HeapMB,
        /// <summary>Share of time every Omnipotent thread was stopped for garbage collection, %.</summary>
        GcPausePct,
        AllocMBPerSec,
        FullGcPerMin,
        PoolWaiting,
        PoolThreads,
        LockWaitsPerSec,
        ExceptionsPerSec,
        /// <summary>Busiest disk, % of time with a request outstanding.</summary>
        DiskBusyPct,
        /// <summary>Average milliseconds a request took on that same disk, so that the two always speak of one disk.</summary>
        DiskLatencyMs,
        DiskReadMBPerSec,
        DiskWriteMBPerSec,
        NetInMBPerSec,
        NetOutMBPerSec,
        /// <summary>TCP segments sent again, % of those sent.</summary>
        NetResentPct,
        /// <summary>Hottest sensor Windows reports, °C. Often a disk's: see <see cref="MachineTemperatureC"/>.</summary>
        TemperatureC,
        /// <summary>Longest the monitor itself was kept waiting for a turn, ms: everything else waited too.</summary>
        StallMs,
        OmnipotentThreads,
        OmnipotentHandles,
        /// <summary>Hottest sensor of the processor or mainboard, °C. Not known on the many machines where only disks have one.</summary>
        MachineTemperatureC,
    }

    public static class HealthMetrics
    {
        public static readonly int Count = Enum.GetValues<HealthMetric>().Length;
        /// <summary>A reading with every metric marked "not known".</summary>
        public static double[] Blank()
        {
            var values = new double[Count];
            Array.Fill(values, double.NaN);
            return values;
        }
    }

    /// <summary>ok, warn or crit. "unknown" where nothing could be read.</summary>
    public static class HealthTone
    {
        public const string Ok = "ok", Warn = "warn", Crit = "crit", Unknown = "unknown";
    }

    public static class ConsumerKind
    {
        /// <summary>An Omnipotent service.</summary>
        public const string Service = "service";
        /// <summary>Omnipotent work that belongs to no service: garbage collection, compiling, native threads.</summary>
        public const string Runtime = "runtime";
        /// <summary>Another program on the machine (all its processes together).</summary>
        public const string Program = "program";
        /// <summary>Windows itself.</summary>
        public const string System = "system";
    }

    /// <summary>Something that uses the machine, over the last reading and the last five minutes.</summary>
    public sealed class Consumer
    {
        /// <summary>Stable: "service:KliveAPI", "runtime:gc", "program:chrome", "system:kernel".</summary>
        public string Key = "";
        public string Kind = ConsumerKind.Program;
        public string Name = "";
        /// <summary>One plain sentence for a program or runtime part whose name does not explain itself.</summary>
        public string? About;
        public double CpuPct;
        public double Cpu5mPct;
        /// <summary>Memory only it uses. Null for services: they share one heap, so it cannot be divided honestly.</summary>
        public double? MemoryMB;
        /// <summary>Programs only: memory Windows has promised it, wherever that is now: in memory or moved out to the page file.</summary>
        public double? ClaimedMB;
        /// <summary>Services only: memory allocated a second, which is what drives garbage collection.</summary>
        public double? AllocMBPerSec;
        public double? Alloc5mMBPerSec;
        /// <summary>Programs only: bytes moved through files, network and devices, MB a second.</summary>
        public double? IoMBPerSec;
        /// <summary>Services only.</summary>
        public double? ExceptionsPerMin;
        public int Processes;
        public int Threads;
        /// <summary>Programs only: it was busy within the last five minutes, but has ended since or does next to nothing now.</summary>
        public bool Gone;
        /// <summary>Programs only: Omnipotent started it (a browser, a game server).</summary>
        public bool StartedByOmnipotent;
        /// <summary>Services only: the routes and jobs behind the figure over five minutes, largest first (up to 8).</summary>
        public List<ConsumerActivity> Activities = new();
    }

    public sealed class ConsumerActivity
    {
        /// <summary>"GET /omniscience/people", "Visual search", "Steward Atlas", or "Background work".</summary>
        public string Name = "";
        public double Cpu5mPct;
        public double Alloc5mMBPerSec;
    }

    public sealed class MachineInfo
    {
        public string Name = "";
        public string Os = "";
        public string Processor = "";
        public int Cores;
        public int LogicalProcessors;
        public double MemoryTotalMB;
        public long BootedMs;
        public long OmnipotentStartedMs;
    }

    public sealed class CpuNow
    {
        public double Pct;
        public double Avg5mPct;
        public double KernelPct;
        /// <summary>Handling hardware interrupts, %. High means a driver or device misbehaves.</summary>
        public double InterruptPct;
        public double OmnipotentPct;
        public double[] CorePct = [];
        public int? WaitingThreads;
        public double? SpeedLimitPct;
        public double? MaxMHz;
    }

    public sealed class MemoryNow
    {
        public double TotalMB;
        public double AvailableMB;
        public double UsedPct;
        public double CommitMB;
        /// <summary>What Windows can hand out as the page file is now.</summary>
        public double CommitLimitMB;
        /// <summary>What it can hand out once the page file has grown as far as it may. Never less than the limit of now.
        /// <see cref="HealthMetric.CommitPct"/> is a share of this.</summary>
        public double CommitCeilingMB;
        /// <summary>File contents Windows keeps in spare memory and gives back on demand (counted in Available).</summary>
        public double CacheMB;
        /// <summary>Windows' own pools and drivers.</summary>
        public double KernelMB;
        public double HardFaultsPerSec;
        /// <summary>Omnipotent's private memory.</summary>
        public double OmnipotentMB;
    }

    public sealed class DiskNow
    {
        public int Index;
        /// <summary>"Samsung SSD 980 1TB"</summary>
        public string Name = "";
        /// <summary>"C:", "D:"</summary>
        public string[] Drives = [];
        public double BusyPct;
        /// <summary>The same over five minutes. Null, like the other two, until there are four of them,
        /// and always for a USB stick or memory card.</summary>
        public double? Busy5mPct;
        /// <summary>How long a request took over the five minutes, those still waiting included. Null when there were hardly any.</summary>
        public double? Wait5mMs;
        public double? Moved5mMBPerSec;
        public double? Requests5mPerSec;
        /// <summary>How much of the five minutes requests waited and next to none was finished.</summary>
        public double? Silent5mPct;
        public double ReadMBPerSec;
        public double WriteMBPerSec;
        public double? ReadLatencyMs;
        public double? WriteLatencyMs;
        public double RequestsPerSec;
        public int Queue;
    }

    public sealed class NetworkNow
    {
        public double InMBPerSec;
        public double OutMBPerSec;
        public double? ResentPct;
        public int? Connections;
        public List<AdapterNow> Adapters = new();
    }

    public sealed class AdapterNow
    {
        public string Name = "";
        public string Description = "";
        public double SpeedMbps;
        public double InMBPerSec;
        public double OutMBPerSec;
        public long Errors;
    }

    /// <summary>Omnipotent's own runtime.</summary>
    public sealed class RuntimeNow
    {
        public double PrivateMB;
        public double WorkingSetMB;
        public double HeapMB;
        /// <summary>Heap space held but empty, MB: what a compaction could give back.</summary>
        public double HeapFreeMB;
        public double LargeObjectsMB;
        public double AllocMBPerSec;
        /// <summary>The same over five minutes, whoever allocated it. What the services' own figures leave of it could not be put to one.</summary>
        public double? Alloc5mMBPerSec;
        public double GcPausePct;
        public double GcPauseLongestMs;
        public double FullGcPerMin;
        /// <summary>Why the collections of the last five minutes ran, most frequent first.</summary>
        public List<GcReason> GcReasons = new();
        public int? Threads;
        public int? PoolThreads;
        public long? PoolWaiting;
        public int? Handles;
        public double LockWaitsPerSec;
        public double ExceptionsPerSec;
    }

    public sealed class GcReason
    {
        /// <summary>"Something allocated quickly", "Code called GC.Collect", "The machine was short of memory"…</summary>
        public string Reason = "";
        public int Count;
        /// <summary>How many of them were full collections.</summary>
        public int Full;
    }

    /// <summary>What watching costs, so the monitor is held to its own standard.</summary>
    public sealed class MonitorCost
    {
        /// <summary>The sampler thread and the per-switch accounting together, % of the whole machine.</summary>
        public double CpuPct;
        public double SwitchesPerSec;
        /// <summary>Share of Omnipotent's processor time that could be put to a service or runtime part, %.</summary>
        public double AccountedPct;
    }

    public sealed class HealthVerdict
    {
        public string Tone = HealthTone.Ok;
        /// <summary>One line: "The processor is full. OmniscienceV3 is using most of it."</summary>
        public string Title = "";
        public string? Detail;
    }

    /// <summary>One look at the machine: the answer to /serverhealth/now, rebuilt every reading.</summary>
    public sealed class HealthNow
    {
        public long AtMs;
        public int StepSeconds;
        public MachineInfo Machine = new();
        public HealthVerdict Verdict = new();
        public CpuNow Cpu = new();
        public MemoryNow Memory = new();
        public List<DiskNow> Disks = new();
        public List<VolumeNow> Volumes = new();
        public NetworkNow Network = new();
        public RuntimeNow Runtime = new();
        public double? TemperatureC;
        /// <summary>Largest user of the processor over five minutes first.</summary>
        public List<Consumer> Consumers = new();
        public List<Incident> Open = new();
        /// <summary>Over already, but recent enough to count in the verdict: a freeze in the last hour; a power cut, blue
        /// screen, crash or serious error in the last day. Newest first.</summary>
        public List<Incident> Lately = new();
        public MonitorCost Monitor = new();
    }

    public sealed class VolumeNow
    {
        /// <summary>"C:"</summary>
        public string Drive = "";
        public string? Label;
        public double TotalGB;
        public double FreeGB;
        public double UsedPct;
        /// <summary>Change in used space a day over the last week, GB. Null until there are four days of readings.</summary>
        public double? GrowthGBPerDay;
        /// <summary>Days until full at that rate. Null when it is not growing or not yet known.</summary>
        public double? FullInDays;
    }

    /// <summary>Something that went wrong with the machine, from when it began to when it stopped.</summary>
    public sealed class Incident
    {
        public long Id;
        /// <summary>"cpu", "memory", "commit", "gc", "disk-busy", "disk-space", "disk-health", "disk-heat", "speed-limit", "heat",
        /// "leak", "pool", and what is over by the time it is noticed: "stall", "shutdown", "hardware-error",
        /// "out-of-memory", "omnipotent-crash"</summary>
        public string Kind = "";
        /// <summary>Which one, when a kind can happen to several things at once: a drive letter, a disk. Empty otherwise.</summary>
        public string Subject = "";
        public string Severity = HealthTone.Warn;
        public string Title = "";
        public string Detail = "";
        /// <summary>What to do about it, in one sentence.</summary>
        public string? Advice;
        public long StartedMs;
        /// <summary>Null while it is still going on.</summary>
        public long? EndedMs;
        /// <summary>Worst value reached, in <see cref="Unit"/>.</summary>
        public double? Peak;
        public string? Unit;
        /// <summary>Who was behind it, largest first (up to 4). Percentages are of the whole machine for "cpu",
        /// of all allocation for "gc", of all memory for "memory", of memory and page file together for "commit".</summary>
        public List<IncidentCause> Causes = new();
        /// <summary>Discord was told.</summary>
        public bool Notified;
    }

    public sealed class IncidentCause
    {
        public string Key = "";
        public string Name = "";
        public string Kind = ConsumerKind.Program;
        public double Pct;
        /// <summary>The route or job behind most of it, when one stands out.</summary>
        public string? Activity;
    }

    /// <summary>The slow facts about the machine: read at start and every half hour.</summary>
    public sealed class HardwareReport
    {
        public long AtMs;
        public List<PhysicalDisk> Disks = new();
        public List<MemoryModule> Memory = new();
        public List<TemperatureReading> Temperatures = new();
        /// <summary>Crashes, power cuts, hardware and disk errors from the Windows event log, newest first (30 days, up to 60).</summary>
        public List<MachineEvent> Events = new();
        /// <summary>How far back Windows' log could be read for them. Null when it would not open.</summary>
        public long? EventsFromMs;
        public bool RestartPending;
        /// <summary>Why, in plain words: "Windows Update needs a restart to finish".</summary>
        public List<string> RestartReasons = new();
        public long? LastWindowsUpdateMs;
        public string? LastWindowsUpdate;
        /// <summary>"Dell OptiPlex 7050", null when unknown.</summary>
        public string? Model;
        public string? Bios;
        public string? PowerPlan;
        public bool? OnBattery;
        /// <summary>What could not be read, and why, in plain words. Shown as such rather than as good news.</summary>
        public List<string> NotKnown = new();
    }

    public sealed class PhysicalDisk
    {
        public int Index;
        public string Name = "";
        /// <summary>"SSD", "Hard disk", "NVMe SSD", "Virtual disk" or null.</summary>
        public string? Type;
        public double SizeGB;
        public string[] Drives = [];
        /// <summary><see cref="HealthTone"/>.</summary>
        public string Health = HealthTone.Unknown;
        /// <summary>Why, when it is not ok.</summary>
        public string? HealthDetail;
        public double? TemperatureC;
        /// <summary>An NVMe disk's own alarm about its heat.</summary>
        public bool SaysTooHot;
        /// <summary>Where the disk itself says it gets too hot. Null when it does not say.</summary>
        public double? WarnAtC;
        /// <summary>Of an SSD's rated life, % used up.</summary>
        public double? WearPct;
        public double? PowerOnHours;
        public double? ReadErrors;
        public double? WriteErrors;
    }

    public sealed class MemoryModule
    {
        public string Slot = "";
        public double SizeGB;
        public double? SpeedMHz;
        public string? Maker;
    }

    public sealed class TemperatureReading
    {
        public string Name = "";
        public double Celsius;
        /// <summary>A disk's own sensor. It says nothing about the processor.</summary>
        public bool IsDisk;
    }

    public sealed class MachineEvent
    {
        public long AtMs;
        /// <summary>"shutdown" (power cut or freeze), "bluescreen", "hardware", "disk", "memory", "omnipotent-crash".</summary>
        public string Kind = "";
        public string Severity = HealthTone.Warn;
        public string Title = "";
        public string? Detail;
        /// <summary>The disk or part it is about, by name. Null when that is not known.</summary>
        public string? About;
        /// <summary>For one that took the server down: when it was back.</summary>
        public long? BackMs;
        /// <summary>The same event repeated within a day is one entry.</summary>
        public int Count = 1;
    }

    public sealed class StorageReport
    {
        public List<VolumeHistory> Volumes = new();
        /// <summary>What Omnipotent keeps, by service folder, largest first.</summary>
        public List<FolderSize> Folders = new();
        public long? FoldersAtMs;
        public double? FoldersScanSeconds;
        /// <summary>Folders that could not be read in full.</summary>
        public int FoldersSkipped;
    }

    public sealed class VolumeHistory
    {
        public VolumeNow Now = new();
        public long[] T = [];
        public double[] FreeGB = [];
    }

    public sealed class FolderSize
    {
        public string Name = "";
        public double SizeGB;
        public long Files;
        /// <summary>Change since about a week ago. Null until there is a reading that old.</summary>
        public double? WeekChangeGB;
    }

    /// <summary>/serverhealth/history: one array per metric, all the length of <see cref="T"/>. NaN goes out as null.</summary>
    public sealed class HistoryReport
    {
        /// <summary>1h, 6h, 24h, 7d, 30d or 1y.</summary>
        public string Range = "";
        public long FromMs;
        public long ToMs;
        public int StepSeconds;
        public long[] T = [];
        /// <summary>By metric name in camelCase ("cpu", "memoryUsedPct"): the average over each step.</summary>
        public Dictionary<string, double?[]> Avg = new();
        /// <summary>The highest reading within each step (the lowest for memoryAvailableMB and cpuSpeedLimit).</summary>
        public Dictionary<string, double?[]> Peak = new();
        public UsageHistory Usage = new();
        /// <summary>When Omnipotent started within the range.</summary>
        public long[] Starts = [];
        public List<Incident> Incidents = new();
        /// <summary>From here on they are complete; before it only the most serious and the longest are among them. Null when
        /// nothing was left out.</summary>
        public long? IncidentsFromMs;
        /// <summary>The file could not be read, so only those since the start are certain to be here.</summary>
        public bool IncidentsUnread;
    }

    /// <summary>Who used the processor over the range.</summary>
    public sealed class UsageHistory
    {
        public int StepSeconds;
        public long[] T = [];
        /// <summary>The largest users of the range (up to 10), then "Everything else". Stacked, they reach the machine's total.</summary>
        public List<UsageSeries> Series = new();
        /// <summary>Totals over the range for a table (up to 40).</summary>
        public List<UsageTotal> Totals = new();
    }

    public sealed class UsageSeries
    {
        public string Key = "";
        public string Name = "";
        public string Kind = "";
        /// <summary>% of the whole machine at each step.</summary>
        public double?[] CpuPct = [];
    }

    public sealed class UsageTotal
    {
        public string Key = "";
        public string Name = "";
        public string Kind = "";
        /// <summary>Average over the range, % of the whole machine.</summary>
        public double CpuPct;
        public double PeakCpuPct;
        /// <summary>Average over the whole range, like the processor: what was there for a tenth of it counts for a tenth.</summary>
        public double? MemoryMB;
        public double? PeakMemoryMB;
        public double? AllocMBPerSec;
        public double? IoMBPerSec;
    }
}
