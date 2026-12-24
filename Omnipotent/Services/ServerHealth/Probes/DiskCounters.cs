using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>What each physical disk did since the call before.</summary>
    internal sealed class DiskCounters : IDisposable
    {
        private const uint IoctlDiskPerformance = 0x00070020;
        private static readonly TimeSpan ListEvery = TimeSpan.FromMinutes(1);
        private const double BusyWithFewPct = 50;

        internal sealed class Disk
        {
            public required DiskFacts Facts;
            /// <summary>Null for one that can be pulled out: Windows refuses to let go of a disk that anyone holds open.</summary>
            public SafeFileHandle? Handle;
            public string[] Drives = [];
            public Counters? Last;
            public FiveMinutes Lately = new();

            /// <summary>What it did since the look before. Null on the first.</summary>
            public DiskNow? Look(in Counters now, out double? wait)
            {
                wait = null;
                var reading = Last is { } before ? Compare(before, now, out wait) : null;
                if (reading != null)
                {
                    reading.Index = Facts.Index;
                    reading.Name = Facts.Name;
                    reading.Drives = Drives;
                    // A stick or card is slow whenever something is copied to it, and nothing else waits for that.
                    if (!Facts.IsStick) Lately.Add(Last!.Value, now, reading);
                }
                Last = now;
                return reading;
            }
        }

        /// <summary>
        /// The last five minutes of one disk. Every request counts once, so one that took nine seconds says little about a
        /// disk that answered thousands in a millisecond each.
        /// </summary>
        internal sealed class FiveMinutes
        {
            private const double Span = 300, Enough = 240, LongestLook = 60, SilentBelowPerSec = 1;
            private readonly record struct Look(double Seconds, double BusyPct, double MB, double Finished, double TookMs, bool Silent);

            private readonly Queue<Look> looks = new();
            private double seconds;
            /// <summary>How long those still waiting have waited, added up. Known only while none is finished.</summary>
            private double waitedMs;

            /// <summary>Fills the figures over five minutes once there is enough to go by.</summary>
            public void Add(in Counters before, in Counters now, DiskNow into)
            {
                double beat = (now.At - before.At) / 1e7;
                if (beat > LongestLook)
                {
                    // The machine slept or its clock was put right, and a request that was under way seems to have taken all that time.
                    looks.Clear();
                    seconds = waitedMs = 0;
                    return;
                }
                var (reads, readMs, writes, writeMs) = Finished(before, now);
                looks.Enqueue(new Look(beat, into.BusyPct, (into.ReadMBPerSec + into.WriteMBPerSec) * beat, reads + writes, readMs + writeMs, now.Queue > 0 && reads + writes < beat * SilentBelowPerSec));
                seconds += beat;
                while (looks.Count > 1 && seconds - looks.Peek().Seconds >= Span) seconds -= looks.Dequeue().Seconds;
                waitedMs = reads + writes > 0 ? 0 : waitedMs + Math.Max(0, before.Queue) * beat * 1000;
                if (seconds < Enough) return;

                double busy = looks.Sum(look => look.Seconds * look.BusyPct) / seconds;
                double requests = looks.Sum(look => look.Finished) + (waitedMs > 0 ? Math.Max(1, now.Queue) : 0);
                into.Busy5mPct = busy;
                into.Moved5mMBPerSec = looks.Sum(look => look.MB) / seconds;
                into.Requests5mPerSec = looks.Sum(look => look.Finished) / seconds;
                into.Silent5mPct = 100 * looks.Where(look => look.Silent).Sum(look => look.Seconds) / seconds;
                into.Wait5mMs = AreEnough(requests, busy, seconds) ? (looks.Sum(look => look.TookMs) + waitedMs) / requests : null;
            }
        }

        internal readonly record struct Counters(long BytesRead, long BytesWritten, long ReadTime, long WriteTime,
            long IdleTime, uint Reads, uint Writes, int Queue, long At);

        private readonly byte[] answer = new byte[128];
        private readonly Func<DiskFacts, bool> letGo;
        private List<Disk> disks = new();
        private long listedAt;

        public DiskCounters(Func<DiskFacts, bool>? letGo = null) => this.letGo = letGo ?? (facts => facts.CanBePulledOut);

        /// <summary>The disk that was busiest in the last read, and the milliseconds a request took on it, reads and writes together.</summary>
        public (DiskNow Disk, double? WaitMs)? Busiest { get; private set; }

        internal int HeldOpen => disks.Count(disk => disk.Handle != null);

        public List<DiskNow> Read()
        {
            Busiest = null;
            if (listedAt == 0 || Stopwatch.GetElapsedTime(listedAt) > ListEvery) List();
            var read = new List<(DiskNow Disk, double? WaitMs)>(disks.Count);
            foreach (var disk in disks)
            {
                if (!Answers(disk))
                {
                    disk.Last = null;
                    continue;
                }
                if (disk.Look(Parse(answer), out double? wait) is { } reading) read.Add((reading, wait));
            }
            Busiest = BusiestOf(read);
            return read.ConvertAll(r => r.Disk);
        }

        internal static (DiskNow Disk, double? WaitMs)? BusiestOf(List<(DiskNow Disk, double? WaitMs)> read) =>
            read.Count == 0 ? null : read.OrderByDescending(r => r.Disk.BusyPct).ThenByDescending(r => r.Disk.Queue).First();

        private bool Answers(Disk disk)
        {
            if (disk.Handle != null) return NativeMethods.Ask(disk.Handle, IoctlDiskPerformance, null, answer) >= 64;
            using var opened = NativeMethods.OpenDevice(DiskList.PathOf(disk.Facts.Index));
            // Pulled out. Another one can get its number, so look again at which disks there are.
            if (opened == null) listedAt = 0;
            return opened != null && NativeMethods.Ask(opened, IoctlDiskPerformance, null, answer) >= 64;
        }

        internal static Counters Parse(ReadOnlySpan<byte> s) => new(Raw.I64(s, 0), Raw.I64(s, 8), Raw.I64(s, 16), Raw.I64(s, 24),
            Raw.I64(s, 32), Raw.U32(s, 40), Raw.U32(s, 44), Raw.I32(s, 48), Raw.I64(s, 56));

        internal static DiskNow? Compare(in Counters before, in Counters now, out double? wait)
        {
            wait = null;
            double span = now.At - before.At;
            if (span <= 0) return null;
            double seconds = span / 1e7;
            var (reads, reading, writes, writing) = Finished(before, now);
            double busy = Math.Clamp(100 * (1 - (now.IdleTime - before.IdleTime) / span), 0, 100);
            double? Each(double ms, double requests) => AreEnough(requests, busy, seconds) ? ms / requests : null;
            wait = Each(reading + writing, reads + writes);
            // Busy all along and not one finished: they have waited at least this long.
            if (wait == null && busy >= BusyWithFewPct && now.Queue > 0) wait = seconds * 1000;
            return new DiskNow
            {
                BusyPct = busy,
                ReadMBPerSec = Math.Max(0, now.BytesRead - before.BytesRead) / seconds / (1024 * 1024),
                WriteMBPerSec = Math.Max(0, now.BytesWritten - before.BytesWritten) / seconds / (1024 * 1024),
                ReadLatencyMs = Each(reading, reads),
                WriteLatencyMs = Each(writing, writes),
                RequestsPerSec = (reads + writes) / seconds,
                Queue = Math.Max(0, now.Queue),
            };
        }

        /// <summary>The requests finished in between and how long they took. Windows' count of them wraps at four billion.</summary>
        private static (double Reads, double ReadMs, double Writes, double WriteMs) Finished(in Counters before, in Counters now) =>
            (unchecked(now.Reads - before.Reads), Math.Max(0, now.ReadTime - before.ReadTime) / 1e4,
             unchecked(now.Writes - before.Writes), Math.Max(0, now.WriteTime - before.WriteTime) / 1e4);

        /// <summary>A handful of requests says nothing about a disk with nothing to do, but everything about one that is busy with them.</summary>
        private static bool AreEnough(double requests, double busyPct, double seconds) => requests >= (busyPct < BusyWithFewPct ? seconds : 1);

        private void List()
        {
            listedAt = Stopwatch.GetTimestamp();
            var before = disks;
            var listed = new List<Disk>();
            var drives = DiskList.DrivesByDisk();
            foreach (int index in DiskList.Indexes(drives.Keys))
            {
                var handle = NativeMethods.OpenDevice(DiskList.PathOf(index));
                if (handle == null) continue;
                if (DiskList.Describe(index, handle) is not { } facts || facts.IsFile)
                {
                    handle.Dispose();
                    continue;
                }
                bool held = !letGo(facts);
                if (!held) handle.Dispose();
                // Another disk can turn up under the same number after one is pulled out.
                var same = before.Find(d => d.Facts == facts);
                listed.Add(new Disk
                {
                    Facts = facts,
                    Handle = held ? handle : null,
                    Drives = drives.GetValueOrDefault(index) ?? [],
                    Last = same?.Last,
                    Lately = same?.Lately ?? new FiveMinutes(),
                });
            }
            disks = listed;
            foreach (var disk in before) disk.Handle?.Dispose();
        }

        public void Dispose()
        {
            foreach (var disk in disks) disk.Handle?.Dispose();
            disks = new();
        }
    }

    /// <param name="IsFile">A disk image opened as a disk: its work is already counted on the disk the file is on.</param>
    /// <param name="CanBePulledOut">On USB.</param>
    /// <param name="IsStick">A USB stick or a memory card, as opposed to a whole disk on USB.</param>
    /// <param name="Bytes">0 when it was not asked for or not said.</param>
    internal sealed record DiskFacts(int Index, string Name, string? Type, bool IsNvme, bool IsFile, bool CanBePulledOut, bool IsStick, long Bytes);

    /// <summary>Which physical disks there are, what they are called and which drive letters are on them. Needs no rights.</summary>
    internal static class DiskList
    {
        private const uint IoctlStorageQueryProperty = 0x002D1400, IoctlDiskGeometry = 0x000700A0, IoctlVolumeExtents = 0x00560000;
        private const int BusUsb = 7, BusVirtual = 14, BusFile = 15, BusNvme = 17;

        public static string PathOf(int index) => $@"\\.\PhysicalDrive{index}";

        /// <summary>Disk numbers have gaps, so all low ones are tried.</summary>
        public static IEnumerable<int> Indexes(IEnumerable<int> alsoTry) => Enumerable.Range(0, 16).Union(alsoTry).Order();

        public static Dictionary<int, string[]> DrivesByDisk()
        {
            var found = new SortedDictionary<int, List<string>>();
            var answer = new byte[8 + 24 * 32];
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                string letter = drive.Name.TrimEnd('\\');
                using var volume = NativeMethods.OpenDevice(@"\\.\" + letter);
                if (volume == null || NativeMethods.Ask(volume, IoctlVolumeExtents, null, answer) < 8) continue;
                int extents = Math.Min(Raw.I32(answer, 0), 32);
                for (int i = 0; i < extents; i++)
                {
                    int disk = Raw.I32(answer, 8 + i * 24);
                    if (!found.TryGetValue(disk, out var letters)) found[disk] = letters = new();
                    if (!letters.Contains(letter)) letters.Add(letter);
                }
            }
            return found.ToDictionary(d => d.Key, d => d.Value.ToArray());
        }

        /// <param name="askSize">Everything else Windows knows by heart. For the size it asks a stick or card itself, and waits when that no longer answers.</param>
        public static DiskFacts? Describe(int index, SafeFileHandle disk, bool askSize = false)
        {
            var answer = new byte[1024];
            if (Query(disk, 0, answer) < 36) return null;
            int bus = Raw.I32(answer, 28);
            bool isStick = answer[10] != 0;
            string maker = Raw.Ascii(answer, Raw.I32(answer, 12)), model = Raw.Ascii(answer, Raw.I32(answer, 16));
            // These say how the disk is attached, not who made it.
            if (maker.Equals("NVMe", StringComparison.OrdinalIgnoreCase) || maker.Equals("ATA", StringComparison.OrdinalIgnoreCase)) maker = "";
            string name = string.Join(' ', $"{maker} {model}".Split(' ', StringSplitOptions.RemoveEmptyEntries));

            long bytes = askSize && NativeMethods.Ask(disk, IoctlDiskGeometry, null, answer) >= 32 ? Raw.I64(answer, 24) : 0;
            bool isVirtual = bus is BusVirtual or BusFile || name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
            const int seekPenalty = 7;
            string? type = isVirtual ? "Virtual disk"
                : bus == BusNvme ? "NVMe SSD"
                : Query(disk, seekPenalty, answer) < 9 ? null
                : answer[8] != 0 ? "Hard disk" : "SSD";
            return new DiskFacts(index, name.Length > 0 ? name : $"Disk {index}", type, bus == BusNvme, bus == BusFile, bus == BusUsb, isStick, bytes);
        }

        public static int Query(SafeFileHandle disk, int property, byte[] answer)
        {
            var question = new byte[12];
            question[0] = (byte)property;
            return NativeMethods.Ask(disk, IoctlStorageQueryProperty, question, answer);
        }

        /// <summary>The disk's own sensor and the temperature its maker warns at. Null when it reports none.</summary>
        public static (double Celsius, double? WarnAt)? Temperature(SafeFileHandle disk, bool isNvme)
        {
            const int deviceTemperature = 52;
            var answer = new byte[24 + 16 * 16];
            if (Query(disk, deviceTemperature, answer) >= 40 && Raw.I16(answer, 12) > 0)
            {
                // The first sensor is the one the disk judges itself by; others can sit on its hottest chip.
                double celsius = Raw.I16(answer, 26), warnAt = Raw.I16(answer, 10);
                if (Plausible(celsius)) return (celsius, Plausible(warnAt) ? warnAt : null);
            }
            return isNvme && NvmeLog(disk) is { TemperatureC: { } fromLog } ? (fromLog, null) : null;
        }

        public static bool Plausible(double celsius) => celsius is > 0 and <= 125;

        /// <param name="Warnings">The disk's own alarms: 1 spare space used up, 2 too hot, 4 no longer reliable, 8 can only be read, 16 power-loss protection failed.</param>
        /// <param name="WearPct">Of its rated life; goes past 100.</param>
        internal sealed record NvmeHealth(int Warnings, double? TemperatureC, double WearPct, double PowerOnHours, double Errors);

        /// <summary>
        /// The health page every NVMe disk keeps. Read from the disk itself because Windows' own verdict says "healthy"
        /// for a disk that has raised one of these alarms.
        /// </summary>
        public static NvmeHealth? NvmeLog(SafeFileHandle disk)
        {
            const int protocolSpecific = 50, header = 48, logLength = 512;
            var question = new byte[48];
            question[0] = protocolSpecific;
            question[8] = 3; // NVMe
            question[12] = 2; // a log page
            question[16] = 2; // the health one
            question[24] = 40;
            BitConverter.TryWriteBytes(question.AsSpan(28), logLength);
            var answer = new byte[header + logLength];
            if (NativeMethods.Ask(disk, IoctlStorageQueryProperty, question, answer) < header + logLength) return null;
            return ParseNvmeLog(answer.AsSpan(header));
        }

        internal static NvmeHealth ParseNvmeLog(ReadOnlySpan<byte> log)
        {
            double celsius = (ushort)Raw.I16(log, 1) - 273;
            return new NvmeHealth(log[0], Plausible(celsius) ? celsius : null, log[5], Raw.I64(log, 128), Raw.I64(log, 160));
        }
    }
}
