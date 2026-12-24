using System.Globalization;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.ServerHealth
{
    /// <summary>
    /// What counts as wrong, and how to say it. No memory and no clock of its own: the same input gives the same answer.
    /// Every rule opens at one level and says "ok" only at a clearly better one, so a figure that hovers around a
    /// limit is one incident and not twenty.
    /// </summary>
    internal sealed class HealthRules
    {
        // ── the processor: this server is often nearly full, so only one with nothing left to give is worth a word ──
        private const double CpuWarnPct = 90, CpuCritPct = 97, CpuOkPct = 75;
        /// <summary>Below this someone is not a cause, only present.</summary>
        private const double CauseAtLeastPct = 3;
        /// <summary>A second one is only named beside the first when it has at least this much of the first one's share.</summary>
        private const double SecondCausePart = 1.0 / 3;

        // ── memory: Windows starts swapping in earnest at a few hundred MB, and on 16 GB 8% is 1.3 GB ──
        private const double MemoryWarnFreePct = 8, MemoryCritFreePct = 4, MemoryOkFreePct = 12;
        /// <summary>Of memory and the largest page file there can be. At 100% programs are refused memory and crash, whatever is still free.</summary>
        private const double CommitWarnPct = 90, CommitCritPct = 96, CommitOkPct = 85;
        /// <summary>Someone with less than this is not to blame for full memory, even when nobody holds more.</summary>
        private const double BlameHolderPct = 20;
        /// <summary>Free memory dips for a few minutes on an ordinary day. Klives hears of it when it stays that low.</summary>
        private static readonly TimeSpan MemoryUrgentAfter = TimeSpan.FromMinutes(15);

        // ── garbage collection: a healthy server program is stopped 1 to 3% of the time ──
        private const double GcPauseWarnPct = 10, GcPauseCritPct = 25, GcPauseOkPct = 5;
        private const double FullGcWarnPerMin = 40, FullGcOkPerMin = 25;
        /// <summary>With less than this free, .NET clears out everything it can over and over. It hardly ever gives that as its reason.</summary>
        private const double GcShortFreePct = 10;

        // ── disks: busy alone is fine, busy with requests waiting is not. An SSD answers in 1 ms, a hard disk in 10 ──
        private const double DiskBusyWarnPct = 90, DiskBusyOkPct = 60, DiskSlowMs = 25, DiskVerySlowMs = 100;
        /// <summary>A disk that lets everyone wait this long and moves next to nothing is not overloaded but failing. One kept busy
        /// with tiny requests does not move much either, but it still answers dozens of them a second.</summary>
        private const double DiskFailingMs = 1000, DiskFailingMBPerSec = 0.5, DiskFailingRequestsPerSec = 10, DiskSilentPct = 50;
        /// <summary>A program is only named for a slow disk when it moves at least this share of the traffic, and this
        /// many times what the next one does. It is what it moved at the last look, so it is not called the cause.</summary>
        private const double DiskBlamePct = 50, DiskBlameTimes = 2;

        // ── space: both a share and a size, since 10% of a large drive is plenty and 5 GB of a small one is not ──
        private const double SpaceWarnFreePct = 10, SpaceWarnFreeGB = 50, SpaceCritFreePct = 4, SpaceCritFreeGB = 5;
        private const double SpaceOkFreePct = 12, SpaceOkFreeGB = 60;
        private const double FullWarnDays = 14, FullCritDays = 3, FullOkDays = 21;
        /// <summary>Recovery and boot partitions are small and full by design.</summary>
        private const double SmallestVolumeGB = 2;

        // ── disk health: makers rate SSDs to 70 °C and hard disks to 60 °C, for a disk that gives no limit of its own ──
        private const double WearWarnPct = 90, SsdHotC = 70, HardDiskHotC = 60, DiskCooledByC = 5;

        // ── a processor told to run slowly while there is work to do ──
        private const double SpeedWarnPct = 70, SpeedOkPct = 85, SpeedNeedsCpuPct = 40;
        /// <summary>Most processors slow themselves down at 95 to 100 °C.</summary>
        private const double HotWarnC = 90, HotCritC = 98, HotOkC = 80;

        // ── growth that never stops. Filling caches also grows, but it levels off: a leak goes up in a straight line ──
        private static readonly int[] LeakHours = { 8, 12, 24, 48 };
        private const double LeakStraightness = 0.85, LeakRisingShare = 0.75, LeakShareOfMemoryPct = 5, LeakCritHoursLeft = 6;
        private const double LeakHandles = 20_000;
        /// <summary>The last hours must still climb at this share of the whole rate.</summary>
        private const double LeakStillRising = 1.0 / 3;
        /// <summary>Up to this much in two hours is flat.</summary>
        private const double LeakFlatMemoryPct = 0.5, LeakFlatHandles = 1000;

        // ── work piling up with processor to spare: something holds the workers up ──
        private const double PoolWarnWaiting = 200, PoolOkWaiting = 50, PoolCpuBelowPct = 75;

        private const double StallMs = 10_000;

        /// <summary>Starting up is busy by nature.</summary>
        internal static readonly TimeSpan SettlingIn = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan EventsFrom = TimeSpan.FromHours(24);
        private const int MaxCauses = 4;

        private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

        public List<Finding> Evaluate(RuleInput input)
        {
            var found = new List<Finding>();
            if (input.Up >= SettlingIn)
            {
                Cpu(input, found);
                GarbageCollection(input, found);
                Pool(input, found);
                DiskBusy(input, found);
            }
            Memory(input, found);
            Commit(input, found);
            DiskSpace(input, found);
            DiskHealth(input, found);
            DiskHeat(input, found);
            SpeedLimit(input, found);
            Heat(input, found);
            Leak(input, found);
            Stall(input, found);
            Events(input, found);
            return found;
        }

        // ───────────────────────── processor ─────────────────────────

        private static void Cpu(RuleInput x, List<Finding> found)
        {
            double? five = x.Window.Average(HealthMetric.Cpu, Lookback("cpu", HealthTone.Warn));
            double? fifteen = x.Window.Average(HealthMetric.Cpu, Lookback("cpu", HealthTone.Crit));
            bool crit = fifteen >= CpuCritPct;
            if (!crit && !(five >= CpuWarnPct))
            {
                if (x.Window.Average(HealthMetric.Cpu, 3 * Minute) < CpuOkPct) Ok(found, "cpu");
                return;
            }

            double level = crit ? fifteen!.Value : five!.Value;
            var consumers = x.Now.Consumers.Where(c => c.Cpu5mPct >= CauseAtLeastPct).OrderByDescending(c => c.Cpu5mPct).ToList();
            var causes = consumers.Take(MaxCauses).Select(c => Cause(c, c.Cpu5mPct, Standout(c, a => a.Cpu5mPct, c.Cpu5mPct))).ToList();
            double omnipotent = x.Now.Consumers.Where(c => IsOmnipotent(c.Kind)).Sum(c => c.Cpu5mPct);
            string who = causes.Count == 0 ? ""
                : causes[0].Pct >= level / 2 ? $", mostly {InSentence(causes[0])}"
                : TwoMakeHalf(causes, level) ? $", mostly {InSentence(causes[0])} and {InSentence(causes[1])}"
                : omnipotent >= level / 2 && causes.Any(c => IsOmnipotent(c.Kind)) ? $", mostly many parts of Omnipotent at once, led by {InSentence(causes.First(c => IsOmnipotent(c.Kind)))}"
                : $", shared by many programs at once, led by {InSentence(causes[0])}";
            string tone = crit ? HealthTone.Crit : HealthTone.Warn;
            found.Add(new Finding
            {
                Kind = "cpu",
                Tone = tone,
                Title = $"The processor has been full {For("cpu", tone)}{who}",
                Detail = $"On average {Pct(level)} of it was in use." + (causes.Count == 0 ? " No single user stood out." : $" {Join(causes.Select((c, i) =>
                    $"{(i == 0 ? $"{AtStart(c)} used" : InSentence(c))} {Pct(c.Pct)}{(c.Activity == null ? "" : $" (mostly {c.Activity})")}"))}."),
                Advice = consumers.Count == 0 ? null : CpuAdvice(ToActOn(consumers, level), x),
                Value = Math.Round(level, 1),
                Unit = "%",
                Causes = causes,
            });
        }

        /// <summary>The largest, unless it has finished since and was not most of it: then the largest that is still there.</summary>
        private static Consumer ToActOn(List<Consumer> consumers, double level) =>
            consumers[0].Gone && consumers[0].Cpu5mPct < level / 2 ? consumers.Find(c => !c.Gone) ?? consumers[0] : consumers[0];

        private static bool TwoMakeHalf(List<IncidentCause> causes, double whole) =>
            causes.Count > 1 && causes[1].Pct >= causes[0].Pct * SecondCausePart && causes[0].Pct + causes[1].Pct >= whole / 2;

        private static string CpuAdvice(Consumer top, RuleInput x)
        {
            if (top.Kind == ConsumerKind.Service)
                return Standout(top, a => a.Cpu5mPct, top.Cpu5mPct) is { } activity
                    ? $"If other things need the server, pause or slow down {activity} in {top.Name}."
                    : $"If other things need the server, pause what {top.Name} is doing.";
            if (top.Key == "runtime:gc")
            {
                var garbage = WhyCollected(x);
                return garbage.ShortOfMemory ? "Garbage is most likely collected this much because the server itself is short of memory. Free some, and most of it stops."
                    : garbage.Asked ? "Something keeps asking for garbage to be collected. Find the code that calls GC.Collect and take the call out."
                    : garbage.Largest.Count == 0 ? "Garbage collection follows from memory being used up quickly: look at which service allocates the most."
                    : $"Garbage collection follows from memory being used up quickly, and {garbage.Largest[0].Name} uses the most: {Rate(garbage.Largest[0].Alloc5mMBPerSec!.Value)}.";
            }
            if (top.Key == "runtime:jit") return "Omnipotent is still turning its code into machine code after a start. It passes by itself.";
            if (top.Kind == ConsumerKind.Runtime) return "Much of Omnipotent's own work could not be put to a service, so look at what was running at the time.";
            return BusyAdvice(top) ?? $"Close or restart {top.Name} if nobody needs it.";
        }

        // ───────────────────────── what kind of program it is ─────────────────────────

        /// <summary>What can be done about a program depends on this: an ordinary one can be closed, a part of Windows cannot.</summary>
        private enum Sort { Ordinary, StartedByOmnipotent, Script, InsideOthers, VirtualMachine, Small, ShortLived, Interrupts, Update, VirusScanner, Windows }

        private static readonly HashSet<string> WindowsUpdate = new(StringComparer.OrdinalIgnoreCase)
            { "tiworker", "trustedinstaller", "wuauclt", "wuaucltcore", "usoclient", "usocoreworker", "mousocoreworker", "updateassistant", "sihclient", "setuphost" };
        private static readonly HashSet<string> Defender = new(StringComparer.OrdinalIgnoreCase)
            { "msmpeng", "mpdefendercoreservice", "mpcmdrun", "nissrv", "mssense" };
        /// <summary>They come with Windows but run what someone else wrote.</summary>
        private static readonly HashSet<string> RunsScripts = new(StringComparer.OrdinalIgnoreCase) { "powershell", "pwsh", "cmd", "conhost", "curl", "wscript", "cscript", "python" };
        private const string SmallPrograms = "program:other-programs", WholeOfOmnipotent = "omnipotent", CompressedMemory = "system:memory compression";
        private static readonly HashSet<string> VirtualMachine = new(StringComparer.OrdinalIgnoreCase)
            { "vmmem", "vmmemwsl", "vmwp" };

        private static Sort SortOf(Consumer c)
        {
            string program = AfterColon(c.Key);
            // The update service itself runs inside a shared Windows process and is known by name only.
            return WindowsUpdate.Contains(program) || c.Name.Contains("Windows Update", StringComparison.OrdinalIgnoreCase) ? Sort.Update
                : Defender.Contains(program) || c.Name.Contains("Defender", StringComparison.OrdinalIgnoreCase) ? Sort.VirusScanner
                : VirtualMachine.Contains(program) ? Sort.VirtualMachine
                : c.Key == "system:short-lived" ? Sort.ShortLived
                : c.Key == "system:interrupts" ? Sort.Interrupts
                : c.Key == SmallPrograms ? Sort.Small
                : c.StartedByOmnipotent ? Sort.StartedByOmnipotent
                : RunsScripts.Contains(program) ? Sort.Script
                : program == "msedgewebview2" ? Sort.InsideOthers
                : c.Kind == ConsumerKind.System ? Sort.Windows
                : Sort.Ordinary;
        }

        /// <summary>For one that keeps the processor or a disk busy. Null for an ordinary program.</summary>
        private static string? BusyAdvice(Consumer c) => c.Gone ? "It has finished since, so there is nothing to close or pause any more. If it keeps coming back, find out what starts it." : SortOf(c) switch
        {
            Sort.Update => "Windows is installing updates. Let it finish, and set its active hours so it does this when the server is quiet.",
            Sort.VirusScanner => "Windows' virus scanner is reading files. It ends by itself; plan its full scan for a quiet hour if it keeps coming back.",
            Sort.VirtualMachine => "Something inside a virtual machine or container is busy. \"docker stats\" shows which one.",
            Sort.ShortLived => "Many small programs were started one after another. Look for something that starts them in a loop.",
            Sort.Interrupts => "A device or its driver keeps interrupting the processor. Update or unplug the one added last.",
            Sort.Small => "Many small programs add up to this. Task Manager lists them one by one.",
            Sort.StartedByOmnipotent => $"Omnipotent started {c.Name}. Close it if nothing needs it, or find which service opened it.",
            Sort.Script => $"A script is running in {c.Name}. Task Manager shows which one, under command line.",
            Sort.InsideOthers => "This is Edge showing pages inside other programs. Task Manager shows which ones: close those that nobody needs.",
            Sort.Windows => "This is part of Windows. If it stays this busy, a restart of the server usually ends it.",
            _ => null,
        };

        // ───────────────────────── memory ─────────────────────────

        private static void Memory(RuleInput x, List<Finding> found)
        {
            double total = x.Now.Memory.TotalMB;
            if (!(total > 0) || x.Window.Average(HealthMetric.MemoryAvailableMB, Lookback("memory")) is not { } free) return;
            double freePct = 100 * free / total;
            if (freePct >= MemoryWarnFreePct)
            {
                if (freePct > MemoryOkFreePct) Ok(found, "memory");
                return;
            }
            var holders = Holders(x.Now, c => c.MemoryMB, total);
            var causes = holders.Select(c => Cause(c, 100 * c.MemoryMB!.Value / total, null)).ToList();
            bool crit = freePct < MemoryCritFreePct;
            found.Add(new Finding
            {
                Kind = "memory",
                Tone = crit ? HealthTone.Crit : HealthTone.Warn,
                Title = $"Memory has been almost full {For("memory")}{Mostly(causes, 100 - freePct, "", "holding")}",
                Detail = $"Only {Size(free)} of {Size(total)} was left. {HowMuch(holders, c => c.MemoryMB, "held")}",
                Advice = MemoryAdvice(holders, causes, "give the server more memory"),
                Value = Math.Round(100 - freePct, 1),
                Unit = "%",
                Causes = causes,
                Urgent = crit && 100 * x.Window.Average(HealthMetric.MemoryAvailableMB, MemoryUrgentAfter) / total < MemoryCritFreePct,
            });
        }

        private static void Commit(RuleInput x, List<Finding> found)
        {
            if (x.Window.Average(HealthMetric.CommitPct, Lookback("commit")) is not { } taken) return;
            if (taken < CommitWarnPct)
            {
                if (taken < CommitOkPct) Ok(found, "commit");
                return;
            }
            // By what they claimed: a program that Windows moved out to the page file holds little and still fills this up.
            double limit = Math.Max(x.Now.Memory.CommitCeilingMB, x.Now.Memory.CommitLimitMB);
            string canGrow = limit > x.Now.Memory.CommitLimitMB * 1.01 ? ", a larger page file included" : "";
            var holders = Holders(x.Now, c => c.ClaimedMB, limit);
            var causes = holders.Select(c => Cause(c, 100 * c.ClaimedMB!.Value / limit, null)).ToList();
            string tone = taken >= CommitCritPct ? HealthTone.Crit : HealthTone.Warn;
            found.Add(new Finding
            {
                Kind = "commit",
                Tone = tone,
                Title = $"Memory and page file together have been {Pct(taken)} taken {For("commit")}{Mostly(causes, taken, "by ", "claiming")}",
                Detail = $"Programs had claimed {(limit > 0 ? $"{Pct(taken)} of the {Size(limit)}" : $"{Pct(taken)} of what")} Windows can hand out{canGrow}. At 100% they are refused memory and crash. {HowMuch(holders, c => c.ClaimedMB, "had claimed")}",
                Advice = MemoryAdvice(holders, causes, "give Windows a larger page file"),
                Value = Math.Round(taken, 1),
                Unit = "%",
                Causes = causes,
                Urgent = tone == HealthTone.Crit,
            });
        }

        /// <summary>Omnipotent's services share one heap, so it counts as one.</summary>
        private static List<Consumer> Holders(HealthNow now, Func<Consumer, double?> amount, double ofMB)
        {
            if (!(ofMB > 0)) return new();
            var omnipotent = new Consumer { Key = WholeOfOmnipotent, Name = "Omnipotent", MemoryMB = now.Memory.OmnipotentMB, ClaimedMB = now.Runtime.PrivateMB };
            return now.Consumers.Append(omnipotent).Where(c => 100 * amount(c) / ofMB >= CauseAtLeastPct).OrderByDescending(amount).Take(MaxCauses).ToList();
        }

        private static string HowMuch(List<Consumer> holders, Func<Consumer, double?> amount, string held) => holders.Count == 0
            ? $"No single program {held} much of it."
            : $"{Join(holders.Select((c, i) => $"{(i == 0 ? $"{AtStart(c.Key, c.Name)} {held}" : InSentence(c.Key, c.Name))} {Size(amount(c)!.Value)}"))}.";

        private static bool SomeoneToBlame(List<IncidentCause> causes) => causes[0].Pct >= BlameHolderPct && causes[0].Key != SmallPrograms;

        private static string Mostly(List<IncidentCause> causes, double usedPct, string by, string holding) => causes.Count == 0 ? ""
            : !SomeoneToBlame(causes) ? ", shared by many programs"
            : causes[0].Pct >= usedPct / 2 ? $", mostly {by}{InSentence(causes[0])}" : $", with {InSentence(causes[0])} {holding} the most";

        private static string MemoryAdvice(List<Consumer> holders, List<IncidentCause> causes, string orElse)
        {
            if (causes.Count == 0) return "Restart the server if it does not clear by itself.";
            if (!SomeoneToBlame(causes)) return $"No single program is to blame. Close what is not needed, or {orElse}.";
            var top = holders[0];
            if (top.Key == WholeOfOmnipotent) return "Restarting Omnipotent gives its memory back. If it fills up again, the chart of its memory shows when it grows.";
            if (top.Key == CompressedMemory) return $"This is memory of other programs that Windows squeezed to save room. Close programs that are not needed, or {orElse}.";
            return SortOf(top) switch
            {
                Sort.VirtualMachine => $"Stop the containers that are not needed, or {orElse}. \"docker stats\" shows what each one holds.",
                Sort.VirusScanner or Sort.Windows => $"This is part of Windows and cannot be closed. Close programs that are not needed, or {orElse}.",
                Sort.Ordinary => $"Close or restart {top.Name}, or {orElse}.",
                _ => BusyAdvice(top)!,
            };
        }

        // ───────────────────────── garbage collection ─────────────────────────

        /// <param name="Reasons">Those that count here, most frequent first.</param>
        /// <param name="Asked">Mostly because code calls GC.Collect.</param>
        /// <param name="HardlyFreeMB">What is left of the machine's memory, when that is so little that it must be the reason.</param>
        /// <param name="Largest">Services by what they allocate.</param>
        /// <param name="PlacedMBPerSec">What all services allocate, of <paramref name="AllMBPerSec"/>.</param>
        private sealed record Garbage(double? PausePct, double? FullPerMin, List<GcReason> Reasons, Func<GcReason, int> Times,
            bool Asked, double? HardlyFreeMB, bool ShortOfMemory, List<Consumer> Largest, double PlacedMBPerSec, double AllMBPerSec);

        /// <summary>Why garbage is collected. The advice about a full processor goes by this too: the two must not contradict each other.</summary>
        private static Garbage WhyCollected(RuleInput x)
        {
            double? pause = x.Window.Average(HealthMetric.GcPausePct, Lookback("gc"));
            double? full = x.Window.Average(HealthMetric.FullGcPerMin, Lookback("gc"));
            var services = x.Now.Consumers.Where(c => c.Alloc5mMBPerSec > 0).OrderByDescending(c => c.Alloc5mMBPerSec).ToList();
            // Shares are of everything that was allocated, not of what could be put down to a service: work that stays on
            // one thread is not, and the one service that is would get the blame for all of it.
            double placed = services.Sum(c => c.Alloc5mMBPerSec!.Value);
            double all = Math.Max(placed, x.Now.Runtime.Alloc5mMBPerSec ?? x.Window.Average(HealthMetric.AllocMBPerSec, Lookback("gc")) ?? 0);
            var largest = services.Where(c => 100 * c.Alloc5mMBPerSec!.Value / all >= CauseAtLeastPct).Take(MaxCauses).ToList();

            // Quick collections far outnumber full ones, and have reasons of their own.
            Func<GcReason, int> times = !(pause >= GcPauseWarnPct) && full >= FullGcWarnPerMin ? r => r.Full : r => r.Count;
            var reasons = x.Now.Runtime.GcReasons.Where(r => times(r) > 0 && r.Reason != "Other").OrderByDescending(times).ToList();
            bool FirstReason(string part) => reasons.Count > 0 && reasons[0].Reason.Contains(part, StringComparison.OrdinalIgnoreCase);
            bool asked = FirstReason("GC.Collect");
            double? free = x.Window.Average(HealthMetric.MemoryAvailableMB, Lookback("gc"));
            bool hardlyAnyFree = !asked && full >= FullGcOkPerMin && x.Now.Memory.TotalMB > 0 && 100 * free / x.Now.Memory.TotalMB < GcShortFreePct;
            return new Garbage(pause, full, reasons, times, asked, hardlyAnyFree ? free : null, hardlyAnyFree || FirstReason("short of memory"), largest, placed, all);
        }

        private static void GarbageCollection(RuleInput x, List<Finding> found)
        {
            var (pause, full, reasons, times, asked, hardlyFree, shortOfMemory, largest, placed, all) = WhyCollected(x);
            bool pausing = pause >= GcPauseWarnPct;
            if (!pausing && !(full >= FullGcWarnPerMin))
            {
                if (pause < GcPauseOkPct && full < FullGcOkPerMin) Ok(found, "gc");
                return;
            }
            var causes = largest.Select(c => Cause(c, 100 * c.Alloc5mMBPerSec!.Value / all, Standout(c, a => a.Alloc5mMBPerSec, c.Alloc5mMBPerSec!.Value))).ToList();

            string who = shortOfMemory ? ", most likely for lack of memory"
                : causes.Count == 0 || asked ? ""
                : causes[0].Pct >= 50 ? $", mostly because of {causes[0].Name}"
                : TwoMakeHalf(causes, 100) ? $", mostly because of {causes[0].Name} and {causes[1].Name}"
                : placed >= all / 2 ? $", with {causes[0].Name} using up the most memory" : "";
            string why = hardlyFree is { } left ? $"Only {Size(left)} of the server's {Size(x.Now.Memory.TotalMB)} of memory was free, and .NET then clears out everything it can over and over."
                : reasons.Count == 0 ? "Why they ran is not known."
                : $"{(pausing ? "They" : "The full ones")} ran because {Join(reasons.Take(3).Select(r => $"{LowerFirst(r.Reason)} ({Times(times(r))}{(!pausing || r.Full == 0 ? "" : r.Full < r.Count ? $", {Whole(r.Full)} of them full" : ", all full")})"))}.";
            string allocates = causes.Count == 0 ? "" : $" {Join(largest.Select((c, i) => $"{c.Name} {(i == 0 ? "used up " : "")}{Rate(c.Alloc5mMBPerSec!.Value)}{(i == 0 ? " of new memory" : "")}{(causes[i].Activity == null ? "" : $" (mostly {causes[i].Activity})")}"))}.";
            if (all - placed >= Math.Max(1, all / 4)) allocates += $" {Rate(all - placed)} of {(causes.Count == 0 ? "new memory" : "it")} could not be put down to any service.";
            string counts = (pause is { } p ? $"Its threads were all stopped {Pct(p)} of the time" : "How long its threads were stopped is not known")
                + (full is { } f ? $", with {Whole(f)} full collections a minute." : ".");

            string tone = pause >= GcPauseCritPct ? HealthTone.Crit : HealthTone.Warn;
            found.Add(new Finding
            {
                Kind = "gc",
                Tone = tone,
                Title = pausing
                    ? $"Garbage collection has been stopping Omnipotent {Pct(pause!.Value)} of the time {For("gc")}{who}"
                    : $"Omnipotent has been running {Whole(full!.Value)} full garbage collections a minute {For("gc")}{who}",
                Detail = $"{counts} {why}{allocates}",
                Advice = shortOfMemory ? "The server itself is short of memory. Free some, and most of these collections stop."
                    : asked ? "Find the code that calls GC.Collect and take the call out: the runtime knows better when to collect."
                    : causes.Count == 0 ? "Find what in Omnipotent uses up the most new memory. A job that has run on one thread for a long time is the first suspect."
                    : causes[0].Activity == null ? $"Make {causes[0].Name} create less short-lived data, or have it do its work in smaller pieces."
                    : $"Make {causes[0].Activity} in {causes[0].Name} create less short-lived data, or do its work in smaller pieces.",
                Value = pausing ? Math.Round(pause!.Value, 1) : Math.Round(full!.Value),
                Unit = pausing ? "%" : "a minute",
                Causes = causes,
            });
        }

        // ───────────────────────── disks ─────────────────────────

        private static void DiskBusy(RuleInput x, List<Finding> found)
        {
            var fine = new List<(string, bool)>();
            foreach (var disk in x.Now.Disks)
            {
                string subject = DiskSubject(disk.Drives, disk.Name, disk.Index);
                fine.Add((subject, disk.Busy5mPct < DiskBusyOkPct));
                if (disk.Busy5mPct is not { } busy || busy < DiskBusyWarnPct) continue;
                // A disk that hangs, comes back and hangs again does thousands of quick requests in between. On average nothing is wrong with it.
                bool silent = disk.Silent5mPct >= DiskSilentPct;
                double? wait = disk.Wait5mMs;
                if (!silent && !(wait >= DiskSlowMs)) continue;
                bool failing = silent || wait >= DiskFailingMs && disk.Moved5mMBPerSec < DiskFailingMBPerSec && disk.Requests5mPerSec < DiskFailingRequestsPerSec;
                var finding = failing ? HardlyAnswers(disk, silent) : Overloaded(x, disk, busy, wait!.Value);
                finding.Subject = subject;
                finding.Value = wait is { } ms ? Math.Round(ms, 1) : null;
                finding.Unit = "ms";
                found.Add(finding);
            }
            OkWhereAllAreFine(found, "disk-busy", fine);
        }

        private static Finding HardlyAnswers(DiskNow disk, bool silent) => new()
        {
            Kind = "disk-busy",
            Tone = HealthTone.Crit,
            // Without a length of time: the incident may have begun as an overloaded disk, hours ago.
            Title = $"{DiskAtStart(disk.Drives, disk.Name)} hardly answers",
            Detail = (silent ? $"For {Pct(disk.Silent5mPct!.Value)} of the time requests waited and next to none was finished."
                : $"Each request waited {Ms(disk.Wait5mMs!.Value)} on average, where under {DiskSlowMs:0} ms is normal, and next to nothing was read or written in that time.") + " That is not too much work: most likely the disk, its cable or its connection is failing.",
            Advice = $"First copy what matters on {(disk.Drives.Length > 0 ? Join(disk.Drives) : "it")} to somewhere else. Then check this disk's cable and its health.",
            Urgent = true,
        };

        private static Finding Overloaded(RuleInput x, DiskNow disk, double busy, double wait)
        {
            static double Moved(DiskNow d) => d.ReadMBPerSec + d.WriteMBPerSec;
            double traffic = x.Now.Disks.Sum(Moved);
            var programs = x.Now.Consumers.Where(c => c.IoMBPerSec > 0).OrderByDescending(c => c.IoMBPerSec).ToList();
            var causes = new List<IncidentCause>();
            string who = "", blame = "No other program stood out, so it was either Omnipotent or many small ones together.";
            // What a program moves is known for all disks together, so it says something only about the disk that had most of it.
            if (!(traffic > 0)) blame = "Hardly anything was read or written at that moment, so who keeps it busy is not known.";
            else if (100 * Moved(disk) / traffic < DiskBlamePct)
                blame = "Most of what was read and written then was on another disk, so who keeps this one busy is not known.";
            else if (programs.Count > 0 && 100 * programs[0].IoMBPerSec!.Value / traffic >= DiskBlamePct
                && (programs.Count == 1 || programs[0].IoMBPerSec >= DiskBlameTimes * programs[1].IoMBPerSec))
            {
                causes.Add(Cause(programs[0], Math.Min(100, 100 * programs[0].IoMBPerSec!.Value / traffic), null));
                who = $", with {InSentence(causes[0])} moving the most";
                blame = $"Of all programs {InSentence(causes[0])} moved by far the most then: {Rate(programs[0].IoMBPerSec!.Value)}, over all disks and the network.";
            }
            return new Finding
            {
                Kind = "disk-busy",
                Tone = wait >= DiskVerySlowMs ? HealthTone.Crit : HealthTone.Warn,
                Title = $"{DiskAtStart(disk.Drives, disk.Name)} has been overloaded {For("disk-busy")}{who}",
                Detail = $"It was busy {Pct(busy)} of the time and each request took {Ms(wait)} on average, where under {DiskSlowMs:0} ms is normal. At the last look it read {Rate(disk.ReadMBPerSec)} and wrote {Rate(disk.WriteMBPerSec)}. {blame}",
                Advice = causes.Count > 0 ? BusyAdvice(programs[0]) ?? $"Pause {programs[0].Name}, or move its files to another disk." : "Everything that reads or writes files waits for this. Move heavy work to a quiet hour, or its files to a faster disk.",
                Causes = causes,
            };
        }

        private static void DiskSpace(RuleInput x, List<Finding> found)
        {
            foreach (var volume in x.Now.Volumes)
            {
                if (!(volume.TotalGB >= SmallestVolumeGB) || volume.Drive.Length == 0) continue;
                double free = volume.FreeGB, freePct = 100 * free / volume.TotalGB;
                bool low = freePct < SpaceWarnFreePct && free < SpaceWarnFreeGB;
                bool lowest = low && (freePct < SpaceCritFreePct || free < SpaceCritFreeGB);
                bool filling = volume.FullInDays <= FullWarnDays, fast = volume.FullInDays <= FullCritDays;
                if (!low && !filling)
                {
                    if ((freePct >= SpaceOkFreePct || free >= SpaceOkFreeGB) && !(volume.FullInDays < FullOkDays)) Ok(found, "disk-space", volume.Drive);
                    continue;
                }
                string pace = volume.GrowthGBPerDay is { } growth && volume.FullInDays is { } days
                    ? $" It fills by {GB(growth)} a day, so it is full in {Days(days)}."
                    : volume.GrowthGBPerDay == null ? " How fast it fills is not known yet." : " It is not filling up at the moment.";
                bool crit = lowest || fast;
                found.Add(new Finding
                {
                    Kind = "disk-space",
                    Subject = volume.Drive,
                    Tone = crit ? HealthTone.Crit : HealthTone.Warn,
                    Title = low ? $"{volume.Drive} is almost full: {GB(free)} of {GB(volume.TotalGB)} left" : $"{volume.Drive} will be full in {Days(volume.FullInDays!.Value)}",
                    Detail = (low ? $"That is {Pct(freePct)} of the drive." : $"There is {GB(free)} of {GB(volume.TotalGB)} left.") + pace,
                    Advice = "Clear what is not needed. The storage list shows which folders are largest and which have grown.",
                    Value = Math.Round(free, 1),
                    Unit = "GB free",
                    Urgent = crit,
                });
            }
        }

        private static void DiskHealth(RuleInput x, List<Finding> found)
        {
            if (x.Hardware == null) return;
            var fine = new List<(string, bool)>();
            foreach (var disk in x.Hardware.Disks)
            {
                string subject = DiskSubject(disk.Drives, disk.Name, disk.Index), name = DiskAtStart(disk.Drives, disk.Name);
                string drives = disk.Drives.Length > 0 ? Join(disk.Drives) : "it";
                double errors = Probes.DiskHealth.Errors(disk);
                bool worn = disk.WearPct >= WearWarnPct;

                Finding? wrong = null;
                if (disk.Health is HealthTone.Warn or HealthTone.Crit)
                {
                    bool failing = disk.Health == HealthTone.Crit;
                    wrong = new Finding
                    {
                        Kind = "disk-health", Tone = disk.Health,
                        Title = failing ? $"{name} is failing" : $"{name} is showing signs of trouble",
                        Detail = disk.HealthDetail ?? "The disk reports this about itself. It gives no reason.",
                        Advice = failing ? $"Copy everything that matters from {drives} now and replace the disk." : $"Make sure there is a copy of everything on {drives}, and keep an eye on it.",
                    };
                }
                else if (worn)
                    wrong = new Finding
                    {
                        Kind = "disk-health", Tone = HealthTone.Warn,
                        Title = $"{name} is {(disk.WearPct >= 100 ? "past" : "near")} the end of its life: {Pct(disk.WearPct!.Value)} used up",
                        Detail = "An SSD can only be written so many times. Past its rated life it may still work, but not reliably.",
                        Advice = $"Plan a replacement, and make sure there is a copy of everything on {drives}.",
                    };

                // "Unknown" is not good news.
                fine.Add((subject, wrong == null && disk.Health == HealthTone.Ok));
                if (wrong == null) continue;
                wrong.Subject = subject;
                wrong.Urgent = true;
                // What tells whether it has become clearly worse since Klives was told.
                (wrong.Value, wrong.Unit) = errors > 0 ? (errors, "errors") : worn ? (disk.WearPct, "%") : (null, null);
                found.Add(wrong);
            }
            OkWhereAllAreFine(found, "disk-health", fine);
        }

        private static void DiskHeat(RuleInput x, List<Finding> found)
        {
            if (x.Hardware == null) return;
            var fine = new List<(string, bool)>();
            foreach (var disk in x.Hardware.Disks)
            {
                string subject = DiskSubject(disk.Drives, disk.Name, disk.Index);
                bool hardDisk = disk.Type?.Contains("Hard disk", StringComparison.OrdinalIgnoreCase) == true;
                // An NVMe disk raises an alarm of its own when it gets too hot.
                bool raisesAlarm = disk.Type?.Contains("NVMe", StringComparison.OrdinalIgnoreCase) == true;
                double? limit = disk.WarnAtC ?? (raisesAlarm ? null : hardDisk ? HardDiskHotC : SsdHotC);
                bool overLimit = disk.TemperatureC >= limit;
                if (!overLimit && !disk.SaysTooHot)
                {
                    // One just under its limit has not cooled down.
                    fine.Add((subject, disk.TemperatureC != null && !(disk.TemperatureC > limit - DiskCooledByC)));
                    continue;
                }
                fine.Add((subject, false));
                found.Add(new Finding
                {
                    Kind = "disk-heat",
                    Subject = subject,
                    Tone = HealthTone.Warn,
                    Title = $"{DiskAtStart(disk.Drives, disk.Name)} is too hot{(disk.TemperatureC is { } celsius ? $" at {celsius:0} °C" : "")}",
                    Detail = !overLimit ? "The disk itself raised the alarm. When it is too hot a disk slows down and wears out sooner."
                        : disk.WarnAtC != null ? $"Its own limit is {limit:0} °C. Above that a disk slows down and wears out sooner."
                        : $"{(hardDisk ? "Hard disks" : "SSDs")} are made for up to {limit:0} °C. Above that they slow down and wear out sooner.",
                    Advice = "Check that air can reach it and that the fans turn.",
                    Value = disk.TemperatureC,
                    Unit = disk.TemperatureC == null ? null : "°C",
                    Urgent = true,
                });
            }
            OkWhereAllAreFine(found, "disk-heat", fine);
        }

        // ───────────────────────── speed and heat ─────────────────────────

        private static void SpeedLimit(RuleInput x, List<Finding> found)
        {
            if (x.Window.Average(HealthMetric.CpuSpeedLimit, Lookback("speed-limit")) is not { } speed) return;
            if (speed >= SpeedOkPct) { Ok(found, "speed-limit"); return; }
            // An idle processor slows down to save power, as it should.
            if (speed >= SpeedWarnPct || !(x.Window.Average(HealthMetric.Cpu, Lookback("speed-limit")) > SpeedNeedsCpuPct)) return;

            double? heat = x.Window.Highest(HealthMetric.MachineTemperatureC, Lookback("speed-limit"));
            string? plan = x.Hardware?.PowerPlan;
            string planIs = plan == null ? "" : $" The power plan is \"{plan}\".";
            var (why, advice) = heat >= HotOkC ? ($"The warmest sensor read {heat:0} °C, so it is most likely protecting itself from heat.", "Clean the fans and make sure air can get in and out.")
                : x.Hardware?.OnBattery == true ? ("The machine was running on battery.", "Find out why it has no power from the mains.")
                : plan?.Contains("saver", StringComparison.OrdinalIgnoreCase) == true ? ($"The power plan is \"{plan}\", which does this on purpose.", "Choose the \"High performance\" power plan.")
                : heat != null ? ($"The warmest sensor read {heat:0} °C, so heat is not the reason.{planIs}", "Check the power plan and the power settings in the BIOS.")
                : ($"This machine does not report its processor's temperature, so whether heat is the reason is not known.{planIs}", "Check the fans first, then the power plan and the power settings in the BIOS.");
            found.Add(new Finding
            {
                Kind = "speed-limit",
                Tone = HealthTone.Warn,
                Title = $"The processor has been held to {Pct(speed)} of its speed {For("speed-limit")}",
                Detail = $"Windows would not let it run faster although there was work to do. {why}",
                Advice = advice,
                Value = Math.Round(speed, 1),
                Unit = "% of its speed",
            });
        }

        private static void Heat(RuleInput x, List<Finding> found)
        {
            if (x.Window.Average(HealthMetric.MachineTemperatureC, Lookback("heat")) is not { } heat) return;
            if (heat < HotWarnC)
            {
                if (heat < HotOkC) Ok(found, "heat");
                return;
            }
            string? sensor = x.Hardware?.Temperatures.Where(t => !t.IsDisk).MaxBy(t => t.Celsius)?.Name;
            found.Add(new Finding
            {
                Kind = "heat",
                Tone = heat >= HotCritC ? HealthTone.Crit : HealthTone.Warn,
                Title = $"The server has been running at {heat:0} °C {For("heat")}",
                Detail = $"Around 100 °C a processor slows itself down, and past that it switches off.{(string.IsNullOrWhiteSpace(sensor) ? "" : $" The warmest sensor is \"{sensor}\".")}",
                Advice = "Clean the fans and make sure air can get in and out.",
                Value = Math.Round(heat, 1),
                Unit = "°C",
            });
        }

        // ───────────────────────── growth that never stops ─────────────────────────

        private static void Leak(RuleInput x, List<Finding> found)
        {
            double total = x.Now.Memory.TotalMB;
            var memory = x.Window.Hourly(HealthMetric.OmnipotentMB, LeakHours[^1] + 1);
            if (total > 0)
            {
                if (Climb(memory, total * LeakShareOfMemoryPct / 100) is { } climb)
                {
                    double? left = x.Now.Memory.AvailableMB > 0 ? x.Now.Memory.AvailableMB / climb.PerHour : null;
                    found.Add(new Finding
                    {
                        Kind = "leak",
                        Tone = left < LeakCritHoursLeft ? HealthTone.Crit : HealthTone.Warn,
                        Title = $"Omnipotent's memory has been growing by {Size(climb.PerHour)} an hour for {climb.Hours} hours",
                        Detail = $"It went from {Size(climb.From)} to {Size(climb.To)} without levelling off, which usually means something is kept that should be let go. "
                            + (left is { } hours ? $"At this rate the server runs out of memory in {Hours(hours)}." : "When memory would run out is not known."),
                        Advice = left < LeakCritHoursLeft ? "Restart Omnipotent soon. The cause has to be found in the code." : "Restart Omnipotent at a quiet moment before then. The cause has to be found in the code.",
                        Value = Math.Round(climb.PerHour),
                        Unit = "MB an hour",
                    });
                }
                else if (Flat(memory, total * LeakFlatMemoryPct / 100)) Ok(found, "leak");
            }

            var handles = x.Window.Hourly(HealthMetric.OmnipotentHandles, LeakHours[^1] + 1);
            if (Climb(handles, LeakHandles) is { } opened)
                found.Add(new Finding
                {
                    Kind = "leak",
                    Subject = "handles",
                    Tone = HealthTone.Warn,
                    Title = $"Omnipotent has been opening {Whole(opened.PerHour)} more handles an hour than it closes for {opened.Hours} hours",
                    Detail = $"It went from {Whole(opened.From)} to {Whole(opened.To)} open files, connections and other handles. Something opens them and never lets them go.",
                    Advice = "A restart clears them. The cause has to be found in the code.",
                    Value = Math.Round(opened.PerHour),
                    Unit = "handles an hour",
                });
            else if (Flat(handles, LeakFlatHandles)) Ok(found, "leak", "handles");
        }

        private readonly record struct Climbing(int Hours, double PerHour, double From, double To);

        /// <summary>The shortest stretch up to now that rose nearly every hour, in a straight line, by enough, and still does.</summary>
        private static Climbing? Climb(IReadOnlyList<double> hourly, double atLeast)
        {
            foreach (int hours in LeakHours)
            {
                // One more value than hours: the rise over 8 hours lies between 9 averages.
                int count = hours + 1, start = hourly.Count - count;
                if (start < 0) return null;
                double first = hourly[start], last = hourly[^1];
                if (last - first < atLeast) continue;

                int rises = 0;
                double meanX = (count - 1) / 2.0, meanY = 0;
                for (int i = 0; i < count; i++) meanY += hourly[start + i] / count;
                double xy = 0, xx = 0, yy = 0;
                for (int i = 0; i < count; i++)
                {
                    double dx = i - meanX, dy = hourly[start + i] - meanY;
                    xy += dx * dy; xx += dx * dx; yy += dy * dy;
                    if (i > 0 && hourly[start + i] > hourly[start + i - 1]) rises++;
                }
                double slope = xy / xx, straightness = yy > 0 ? xy * xy / (xx * yy) : 0;
                double lately = (last - hourly[^3]) / 2;
                if (slope > 0 && straightness >= LeakStraightness && rises >= LeakRisingShare * hours && lately >= slope * LeakStillRising)
                    return new Climbing(hours, slope, first, last);
            }
            return null;
        }

        private static bool Flat(IReadOnlyList<double> hourly, double within) => hourly.Count >= 3 && hourly[^1] - hourly[^3] <= within;

        // ───────────────────────── waiting ─────────────────────────

        private static void Pool(RuleInput x, List<Finding> found)
        {
            var span = Lookback("pool");
            if (x.Window.Average(HealthMetric.PoolWaiting, span) is not { } waiting) return;
            if (waiting < PoolOkWaiting) { Ok(found, "pool"); return; }
            if (waiting < PoolWarnWaiting || x.Window.Average(HealthMetric.Cpu, span) is not { } cpu || cpu >= PoolCpuBelowPct) return;
            double? threads = x.Window.Average(HealthMetric.PoolThreads, span);
            found.Add(new Finding
            {
                Kind = "pool",
                Tone = HealthTone.Warn,
                Title = $"Omnipotent's workers are all stuck waiting, with {Whole(waiting)} jobs behind them",
                Detail = $"The processor was only {Pct(cpu)} busy, so speed was not the problem: {(threads is { } n ? $"all {Whole(n)} workers" : "the workers")} were waiting for something slow, such as a disk, another service or a website that did not answer. Every page and job waits behind them.",
                Advice = "Look at what was slow at the time. The usual cause is one service that keeps its workers while it waits.",
                Value = Math.Round(waiting),
                Unit = "jobs waiting",
            });
        }

        private static void Stall(RuleInput x, List<Finding> found)
        {
            if (x.Window.Highest(HealthMetric.StallMs, Minute) is not { } stall || stall < StallMs) return;
            double seconds = stall / 1000;
            // The monitor stops with everything else in Omnipotent while garbage is collected, and then only Omnipotent
            // stood still. The reading that came late covers the wait and one ordinary step.
            double collectingMs = (x.Window.Highest(HealthMetric.GcPausePct, Minute) ?? 0) / 100 * (stall + 1000 * x.Now.StepSeconds);
            bool collecting = collectingMs >= stall * 0.7;
            var causes = collecting ? new List<IncidentCause>()
                : x.Now.Consumers.Where(c => c.Cpu5mPct >= CauseAtLeastPct).OrderByDescending(c => c.Cpu5mPct).Take(MaxCauses).Select(c => Cause(c, c.Cpu5mPct, Standout(c, a => a.Cpu5mPct, c.Cpu5mPct))).ToList();
            double? cpu = x.Window.Average(HealthMetric.Cpu, 5 * Minute), wait = x.Window.Highest(HealthMetric.DiskLatencyMs, Minute);
            string around = collecting ? $"Garbage collection had it stopped for about {Seconds(Math.Min(collectingMs, stall) / 1000)}, and nothing in Omnipotent runs meanwhile. Other programs were not affected."
                : "Even the monitor, which goes before nearly everything else, got no turn."
                  + (wait >= 500 ? $" Requests to the busiest disk took {Ms(wait.Value)} each at the time." : "")
                  + (cpu is { } level && causes.Count > 0 ? $" The processor was {Pct(level)} in use, most of all by {InSentence(causes[0])} ({Pct(causes[0].Pct)})." : "");
            found.Add(new Finding
            {
                Kind = "stall",
                Tone = HealthTone.Warn,
                Title = collecting ? $"Omnipotent froze for {Seconds(seconds)} to collect garbage" : $"Everything on the server froze for {Seconds(seconds)}",
                Detail = around,
                Advice = collecting ? "Omnipotent holds too much memory at once for its collections to be quick." : wait >= 500 ? "Look at what was using the disk, and at the disk's health." : causes.Count > 0 ? $"Look at what {InSentence(causes[0])} did at the time." : null,
                Value = Math.Round(seconds, 1),
                Unit = "seconds",
                Causes = causes,
                HappenedMs = x.Now.AtMs,
            });
        }

        // ───────────────────────── what Windows wrote down ─────────────────────────

        private static void Events(RuleInput x, List<Finding> found)
        {
            if (x.Hardware == null) return;
            long since = x.Now.AtMs - (long)EventsFrom.TotalMilliseconds;
            // A blue screen is also a shutdown nobody asked for. The one that says why goes first.
            foreach (var e in x.Hardware.Events.Where(e => (e.BackMs ?? e.AtMs) >= since).OrderBy(e => e.Kind == "bluescreen" ? 0 : 1).ThenBy(e => e.AtMs))
            {
                string? kind = e.Kind switch
                {
                    "shutdown" or "bluescreen" => "shutdown",
                    "hardware" or "disk" => "hardware-error",
                    "memory" => "out-of-memory",
                    "omnipotent-crash" => "omnipotent-crash",
                    _ => null,
                };
                if (kind == null) continue;
                string tone = kind == "out-of-memory" || (kind != "omnipotent-crash" && e.Severity == HealthTone.Crit) ? HealthTone.Crit : HealthTone.Warn;
                found.Add(new Finding
                {
                    Kind = kind,
                    Subject = kind == "hardware-error" ? e.About ?? "" : "",
                    Tone = tone,
                    Title = e.Title,
                    Detail = string.Join(' ', new[] { WholeSentence(e.Detail), e.Count > 1 ? $"Windows wrote it down {Times(e.Count)} that day." : "" }.Where(text => text.Length > 0)),
                    Advice = e.Kind switch
                    {
                        "shutdown" => "If the power did not go off, check the power supply and the temperature.",
                        "bluescreen" => "One is bad luck. If it comes back, update the drivers and test the memory.",
                        "disk" => "Check the health of the disks, and that there is a copy of what matters.",
                        "memory" => "Look at who held the most, and restart it if it should not hold that much. More memory or a larger page file also helps.",
                        "omnipotent-crash" => "If it happens again, the cause has to be found in the code.",
                        _ => "If it comes back, test the memory and check that everything is seated properly.",
                    },
                    HappenedMs = e.AtMs,
                    OverMs = e.BackMs,
                    Urgent = kind == "shutdown" || tone == HealthTone.Crit,
                });
            }
        }

        // ───────────────────────── wording that changes with time ─────────────────────────

        /// <summary>How long something has already gone on by the time its rule can see it.</summary>
        internal static TimeSpan Lookback(string kind, string tone = HealthTone.Warn) => kind switch
        {
            "cpu" => tone == HealthTone.Crit ? 15 * Minute : 5 * Minute,
            "gc" or "disk-busy" or "speed-limit" or "heat" => 5 * Minute,
            "memory" or "commit" => 3 * Minute,
            "pool" => 2 * Minute,
            _ => TimeSpan.Zero,
        };

        private static string For(string kind, string tone = HealthTone.Warn) => "for " + Span(Lookback(kind, tone));

        /// <summary>A rule only sees the last few minutes. The incident knows how long it really lasted, whether it is over, and
        /// whether it went away now and then (<paramref name="onAndOff"/>).</summary>
        internal static string Reword(string title, string kind, string tone, TimeSpan lasted, bool over, bool onAndOff = false)
        {
            var seen = Lookback(kind, tone);
            if (seen > TimeSpan.Zero && lasted >= Minute)
            {
                string known = "for " + Span(seen);
                int at = title.IndexOf(known, StringComparison.Ordinal);
                if (at >= 0) title = title[..at] + (onAndOff ? "on and off for " : "for ") + Span(lasted) + title[(at + known.Length)..];
            }
            return over ? InThePast(title) : title;
        }

        private static readonly Regex FirstVerb = new(@"\b(has been|have been|has hardly|hardly answers|is|are|will be)\b", RegexOptions.CultureInvariant);

        /// <summary>"has been full" while it lasts, "was full" once it is over. The verb always comes before any name.</summary>
        internal static string InThePast(string title) => FirstVerb.Replace(title, verb => verb.Value switch
        {
            "have been" or "are" => "were",
            "will be" => "was going to be",
            "hardly answers" => "hardly answered",
            "has hardly" => "hardly",   // as saved by the first version
            _ => "was",
        }, 1);

        private static readonly Regex FrozeOnce = new(@"\bfroze (\d+ times, )?for (up to )?", RegexOptions.CultureInvariant);

        /// <summary>Several freezes shortly after one another are one incident.</summary>
        internal static string FrozeAgain(string title, int times) => times < 2 ? title : FrozeOnce.Replace(title, $"froze {times.ToString(CultureInfo.InvariantCulture)} times, for up to ", 1);

        /// <summary>How often it froze, from a title <see cref="FrozeAgain"/> wrote.</summary>
        internal static int TimesFroze(string title) =>
            FrozeOnce.Match(title).Groups[1] is { Success: true } times && int.TryParse(times.Value.Split(' ')[0], out int count) ? count : 1;

        /// <summary>Kinds for which the lowest value is the worst one.</summary>
        internal static bool LowerIsWorse(string kind) => kind is "disk-space" or "speed-limit";

        // ───────────────────────── words and figures ─────────────────────────

        private static void Ok(List<Finding> found, string kind, string subject = "") => found.Add(new Finding { Kind = kind, Subject = subject, Tone = HealthTone.Ok });

        /// <summary>A mirrored drive lies on two disks, which then go by the same letter: the good one must not close the incident of the other.</summary>
        private static void OkWhereAllAreFine(List<Finding> found, string kind, List<(string Subject, bool Fine)> disks)
        {
            foreach (var same in disks.GroupBy(disk => disk.Subject))
                if (same.All(disk => disk.Fine)) Ok(found, kind, same.Key);
        }

        private static IncidentCause Cause(Consumer c, double pct, string? activity) => new() { Key = c.Key, Name = c.Name, Kind = c.Kind, Pct = Math.Round(pct, 1), Activity = activity };

        /// <summary>The route or job that makes up over half of it. "Background work" says nothing, so it is not one.</summary>
        private static string? Standout(Consumer c, Func<ConsumerActivity, double> amount, double whole)
        {
            var top = c.Activities.MaxBy(amount);
            return top != null && whole > 0 && amount(top) > whole / 2 && top.Name.Length > 0 && top.Name != "Background work" ? top.Name : null;
        }

        private static bool IsOmnipotent(string kind) => kind is ConsumerKind.Service or ConsumerKind.Runtime;
        private static string AfterColon(string key) => key[(key.IndexOf(':') + 1)..];

        private static string InSentence(IncidentCause cause) => InSentence(cause.Key, cause.Name);
        private static string AtStart(IncidentCause cause) => AtStart(cause.Key, cause.Name);

        /// <summary>What to call someone within a sentence.</summary>
        internal static string InSentence(string key, string name) => key switch
        {
            "runtime:gc" => "Omnipotent's garbage collection",
            "runtime:jit" => "Omnipotent compiling its code",
            "runtime:unassigned" => "Omnipotent work that could not be put to a service",
            "system:short-lived" => "small programs that came and went",
            "system:interrupts" => "devices interrupting the processor",
            SmallPrograms => "many small programs",
            _ => name,
        };

        /// <summary>The same where a sentence begins. A program's own name stays as it is written: "ffmpeg", "qBittorrent".</summary>
        internal static string AtStart(string key, string name) => InSentence(key, name) is var said && said != name ? char.ToUpperInvariant(said[0]) + said[1..] : name;

        /// <summary>A drive letter where there is one: that is what a person knows it by.</summary>
        private static string DiskSubject(string[] drives, string name, int index) =>
            drives.Length > 0 ? string.Join(" ", drives) : $"{(name.Length > 0 ? name : "Disk")} ({(index + 1).ToString(CultureInfo.InvariantCulture)})";

        private static string DiskAtStart(string[] drives, string name) =>
            drives.Length > 0 ? $"The disk with {Join(drives)}{(name.Length > 0 ? $" ({name})" : "")}" : name.Length > 0 ? $"The {name}" : "A disk without a drive letter";

        private static string Join(IEnumerable<string> parts)
        {
            var list = parts.ToList();
            return list.Count switch { 0 => "", 1 => list[0], _ => $"{string.Join(", ", list.Take(list.Count - 1))} and {list[^1]}" };
        }

        private static string WholeSentence(string? text) => string.IsNullOrWhiteSpace(text) ? "" : text[^1] is '.' or '!' or '?' or '…' ? text : text + ".";
        private static string LowerFirst(string text) => text.Length < 2 || char.IsUpper(text[1]) ? text : char.ToLowerInvariant(text[0]) + text[1..];

        private static string Text(FormattableString text) => FormattableString.Invariant(text);
        private static string Whole(double value) => Text($"{value:N0}");
        private static string Pct(double value) => Text($"{(value < 10 ? Math.Round(value, 1) : Math.Round(value)):0.#}%");
        private static string Ms(double value) => value >= 1000 ? Seconds(value / 1000) : Text($"{value:0} ms");
        private static string Rate(double mbPerSec) => mbPerSec >= 10 ? Text($"{mbPerSec:0} MB a second") : Text($"{mbPerSec:0.#} MB a second");
        private static string Size(double mb) => mb >= 1024 ? GB(mb / 1024) : Text($"{mb:0} MB");
        private static string GB(double gb) => gb >= 1000 ? Text($"{gb / 1024:0.#} TB") : gb >= 10 ? Text($"{gb:0} GB") : gb >= 0.1 ? Text($"{gb:0.#} GB") : Text($"{gb * 1024:0} MB");
        internal static string Times(int count) => count == 1 ? "once" : count == 2 ? "twice" : Text($"{count:N0} times");
        internal static string Seconds(double seconds) => seconds < 100 ? Count(seconds, "second") : Span(TimeSpan.FromSeconds(seconds));
        private static string Hours(double hours) => hours < 1 ? "less than an hour" : "about " + (hours < 48 ? Count(hours, "hour") : Count(hours / 24, "day"));
        private static string Days(double days) => days < 1 ? "less than a day" : "about " + (days < 60 ? Count(days, "day") : Count(days / 30, "month"));

        private static string Count(double value, string unit)
        {
            double whole = Math.Max(1, Math.Round(value));
            return Text($"{whole:0} {unit}{(whole == 1 ? "" : "s")}");
        }

        internal static string Span(TimeSpan time) =>
            time.TotalMinutes < 1 ? Count(time.TotalSeconds, "second") : time.TotalMinutes < 100 ? Count(time.TotalMinutes, "minute") : time.TotalHours < 48 ? Count(time.TotalHours, "hour") : Count(time.TotalDays, "day");
    }
}
