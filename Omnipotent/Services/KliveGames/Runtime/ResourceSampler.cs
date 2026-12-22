using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Omnipotent.Services.KliveGames.Runtime
{
    /// <summary>
    /// Computes CPU% and RAM for a server process and everything it started, keeping the previous sample
    /// so CPU can be derived from the delta of <see cref="Process.TotalProcessorTime"/> over wall-clock
    /// time. The tree matters: tModLoader runs as cmd.exe → dotnet, and the wrapper alone reads ~0% and a
    /// few MB. Exit-safe: returns zeros (never throws) once the process has exited.
    /// </summary>
    public sealed class ResourceSampler
    {
        private Dictionary<(int pid, DateTime started), TimeSpan> _lastCpu = new();
        private DateTime _lastSampleUtc;
        private bool _initialized;

        public (double cpuPercent, long ramBytes) Sample(Process? process)
        {
            if (process == null) return (0, 0);
            try
            {
                process.Refresh();
                if (process.HasExited) return (0, 0);

                DateTime rootStarted = process.StartTime;
                long ram = process.WorkingSet64;
                var cpuNow = new Dictionary<(int pid, DateTime started), TimeSpan>
                {
                    [(process.Id, rootStarted)] = process.TotalProcessorTime,
                };

                foreach (int childPid in DescendantPids(process.Id))
                {
                    try
                    {
                        using var child = Process.GetProcessById(childPid);
                        DateTime started = child.StartTime;
                        if (started < rootStarted) continue; // a recycled PID whose recorded parent is long gone
                        ram += child.WorkingSet64;
                        cpuNow[(childPid, started)] = child.TotalProcessorTime;
                    }
                    catch { /* exited between the snapshot and the read */ }
                }

                DateTime now = DateTime.UtcNow;
                double cpuPercent = 0;
                if (_initialized)
                {
                    double wallMs = (now - _lastSampleUtc).TotalMilliseconds;
                    // A process first seen now started after the last sample, so all its CPU time is new.
                    double cpuMs = cpuNow.Sum(kv => (kv.Value - (_lastCpu.TryGetValue(kv.Key, out var before) ? before : TimeSpan.Zero)).TotalMilliseconds);
                    if (wallMs > 0)
                    {
                        int cores = Math.Max(1, Environment.ProcessorCount);
                        cpuPercent = Math.Clamp(cpuMs / (wallMs * cores) * 100.0, 0, 100);
                    }
                }

                _lastCpu = cpuNow;
                _lastSampleUtc = now;
                _initialized = true;
                return (cpuPercent, ram);
            }
            catch
            {
                // Win32Exception / InvalidOperationException once the process is gone.
                return (0, 0);
            }
        }

        /// <summary>Every process below <paramref name="rootPid"/>, from one Toolhelp snapshot. Empty off Windows
        /// or when the snapshot fails, which leaves the sample at the root process alone.</summary>
        internal static List<int> DescendantPids(int rootPid)
        {
            var result = new List<int>();
            if (!OperatingSystem.IsWindows()) return result;

            var children = new Dictionary<int, List<int>>();
            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == INVALID_HANDLE_VALUE) return result;
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snapshot, ref entry)) return result;
                do
                {
                    int pid = (int)entry.th32ProcessID, parent = (int)entry.th32ParentProcessID;
                    if (pid != parent && pid != 0)
                    {
                        if (!children.TryGetValue(parent, out var list)) children[parent] = list = new List<int>();
                        list.Add(pid);
                    }
                } while (Process32NextW(snapshot, ref entry));
            }
            finally { CloseHandle(snapshot); }

            var seen = new HashSet<int> { rootPid };
            var queue = new Queue<int>();
            queue.Enqueue(rootPid);
            while (queue.Count > 0)
            {
                if (!children.TryGetValue(queue.Dequeue(), out var list)) continue;
                foreach (int child in list)
                {
                    if (!seen.Add(child)) continue;
                    result.Add(child);
                    queue.Enqueue(child);
                }
            }
            return result;
        }

        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
