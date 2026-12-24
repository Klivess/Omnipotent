using System.Runtime.InteropServices;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>How busy each core was since the call before, in % of that core.</summary>
    internal sealed class ProcessorCounters
    {
        private const int Size = 48;
        private readonly int cores = Environment.ProcessorCount;
        private readonly byte[] buffer = GC.AllocateUninitializedArray<byte>(Size * Environment.ProcessorCount, pinned: true);
        private readonly byte[] speeds = GC.AllocateUninitializedArray<byte>(24 * Environment.ProcessorCount, pinned: true);
        private (long Idle, long Kernel, long User, long Interrupt)[]? last;

        public double Pct { get; private set; }
        /// <summary>Within <see cref="Pct"/>: Windows itself, interrupts included.</summary>
        public double KernelPct { get; private set; }
        public double InterruptPct { get; private set; }
        public double[] CorePct { get; private set; } = [];

        /// <summary>False on the first call: there is nothing to compare with yet.</summary>
        public bool Read()
        {
            int status = NativeMethods.NtQuerySystemInformation(8, Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0), buffer.Length, out int length);
            if (status != 0) throw new InvalidOperationException($"Windows would not give the processor times (0x{status:X8}).");
            var now = new (long Idle, long Kernel, long User, long Interrupt)[Math.Min(cores, length / Size)];
            for (int i = 0; i < now.Length; i++)
            {
                var core = buffer.AsSpan(i * Size, Size);
                now[i] = (Raw.I64(core, 0), Raw.I64(core, 8), Raw.I64(core, 16), Raw.I64(core, 24) + Raw.I64(core, 32));
            }
            var before = last;
            last = now;
            if (before == null || before.Length != now.Length) return false;

            double total = 0, idle = 0, kernel = 0, interrupt = 0;
            var perCore = new double[now.Length];
            for (int i = 0; i < now.Length; i++)
            {
                // Windows counts idle time inside kernel time.
                long coreIdle = now[i].Idle - before[i].Idle;
                long coreKernel = now[i].Kernel - before[i].Kernel;
                long coreTotal = coreKernel + now[i].User - before[i].User;
                perCore[i] = coreTotal > 0 ? Math.Clamp(100.0 * (coreTotal - coreIdle) / coreTotal, 0, 100) : double.NaN;
                total += coreTotal;
                idle += coreIdle;
                kernel += coreKernel - coreIdle;
                interrupt += now[i].Interrupt - before[i].Interrupt;
            }
            if (total <= 0) return false;
            Pct = Math.Clamp(100 * (total - idle) / total, 0, 100);
            KernelPct = Math.Clamp(100 * kernel / total, 0, 100);
            InterruptPct = Math.Clamp(100 * interrupt / total, 0, 100);
            CorePct = perCore;
            return true;
        }

        /// <summary>The speed Windows and the firmware allow, against the rated speed. Null where the machine gives no sensible answer, as some virtual ones do.</summary>
        public (double? LimitPct, double? MaxMHz) ReadSpeed()
        {
            if (NativeMethods.CallNtPowerInformation(11, IntPtr.Zero, 0, Marshal.UnsafeAddrOfPinnedArrayElement(speeds, 0), speeds.Length) != 0) return (null, null);
            double max = 0, limit = 0;
            for (int i = 0; i < cores; i++)
            {
                uint coreMax = Raw.U32(speeds, i * 24 + 4), coreLimit = Raw.U32(speeds, i * 24 + 12);
                if (coreMax is < 200 or > 20000 || coreLimit == 0 || coreLimit > coreMax * 1.05) return (null, null);
                max += coreMax;
                limit += coreLimit;
            }
            return (Math.Min(100, 100 * limit / max), max / cores);
        }
    }

    internal static class MemoryCounters
    {
        private const double MB = 1024 * 1024;
        private static readonly byte[] buffer = GC.AllocateUninitializedArray<byte>(104, pinned: true);

        /// <summary>Fills everything but the hard faults and Omnipotent's share, which come from the process table, and how far the page file may grow.</summary>
        public static void Read(MemoryNow into)
        {
            lock (buffer)
            {
                if (!NativeMethods.K32GetPerformanceInfo(Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0), buffer.Length))
                    throw new InvalidOperationException($"Windows would not give the memory figures (error {Marshal.GetLastWin32Error()}).");
                double page = Raw.I64(buffer, 80) / MB;
                into.CommitMB = Raw.I64(buffer, 8) * page;
                into.CommitLimitMB = Raw.I64(buffer, 16) * page;
                into.TotalMB = Raw.I64(buffer, 32) * page;
                into.AvailableMB = Raw.I64(buffer, 40) * page;
                into.CacheMB = Raw.I64(buffer, 48) * page;
                into.KernelMB = Raw.I64(buffer, 56) * page;
                into.UsedPct = 100 * (into.TotalMB - into.AvailableMB) / into.TotalMB;
            }
        }
    }

    /// <summary>
    /// The page files and how much larger they may still become. Windows starts enlarging them when 90% of what it can hand
    /// out now is taken, so that is not yet a shortage.
    /// </summary>
    internal static class PageFiles
    {
        private const double MB = 1024 * 1024;

        /// <param name="Path">"\??\C:\pagefile.sys"</param>
        /// <param name="MostMB">What Windows lets it become: the size someone set, or its own choice where it manages the file.</param>
        internal sealed record PageFile(string Path, double SizeMB, double MostMB)
        {
            public string? Drive => Path.IndexOf(':') is > 0 and var colon ? Path.Substring(colon - 1, 2) : null;
        }

        /// <summary>From Windows itself rather than its settings: those can be meant for the next start, and do not say what "managed by Windows" comes to.</summary>
        public static List<PageFile> Read()
        {
            var buffer = GC.AllocateUninitializedArray<byte>(16 * 1024, pinned: true);
            IntPtr start = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
            int status = NativeMethods.NtQuerySystemInformation(144, start, buffer.Length, out int length);
            if (status != 0) throw new InvalidOperationException($"Windows would not say which page files there are (0x{status:X8}).");
            var files = new List<PageFile>();
            double page = Environment.SystemPageSize / MB;
            for (int at = 0; at + 40 <= length;)
            {
                var file = buffer.AsSpan(at);
                string path = Marshal.PtrToStringUni((IntPtr)Raw.I64(file, 24), (ushort)Raw.I16(file, 16) / 2);
                files.Add(new PageFile(path, Raw.U32(file, 4) * page, Raw.U32(file, 36) * page));
                int next = Raw.I32(file, 0);
                if (next <= 0) break;
                at += next;
            }
            return files;
        }

        /// <param name="freeMB">The room on a drive, 0 when that is not known.</param>
        internal static double CanGrowMB(IEnumerable<PageFile> files, Func<string, double> freeMB) => files
            .GroupBy(file => file.Drive)
            .Sum(drive => drive.Key == null ? 0 : Math.Min(drive.Sum(file => Math.Max(0, file.MostMB - file.SizeMB)), freeMB(drive.Key)));
    }
}
