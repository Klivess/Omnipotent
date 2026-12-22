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

                foreach (var (childPid, started) in Descendants(process.Id, rootStarted))
                {
                    try
                    {
                        using var child = Process.GetProcessById(childPid);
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

        /// <summary>Every process <paramref name="rootPid"/> started, directly or not, with its start time.</summary>
        internal static List<(int pid, DateTime started)> Descendants(int rootPid, DateTime rootStarted)
            => WalkDescendants(rootPid, rootStarted, ChildrenByParent(), pid =>
            {
                try { using var process = Process.GetProcessById(pid); return process.StartTime; }
                catch { return null; } // exited since the snapshot, or not ours to read
            });

        /// <summary>
        /// Windows keeps a dead parent's PID on its children, so once that PID is reused they look like
        /// children of the new process. A process older than its parent is such a leftover: it is left out
        /// together with everything below it, as is one whose start time cannot be read.
        /// </summary>
        internal static List<(int pid, DateTime started)> WalkDescendants(int rootPid, DateTime rootStarted,
            IReadOnlyDictionary<int, List<int>> children, Func<int, DateTime?> startedAt)
        {
            var result = new List<(int pid, DateTime started)>();
            var seen = new HashSet<int> { rootPid };
            var queue = new Queue<(int pid, DateTime started)>();
            queue.Enqueue((rootPid, rootStarted));
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                if (!children.TryGetValue(parent.pid, out var list)) continue;
                foreach (int child in list)
                {
                    if (!seen.Add(child)) continue;
                    if (startedAt(child) is not DateTime started || started < parent.started) continue;
                    result.Add((child, started));
                    queue.Enqueue((child, started));
                }
            }
            return result;
        }

        /// <summary>Parent PID to child PIDs, from one Toolhelp snapshot. Empty off Windows or when the
        /// snapshot fails, which leaves the sample at the root process alone.</summary>
        private static Dictionary<int, List<int>> ChildrenByParent()
        {
            var children = new Dictionary<int, List<int>>();
            if (!OperatingSystem.IsWindows()) return children;

            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == INVALID_HANDLE_VALUE) return children;
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snapshot, ref entry)) return children;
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
            return children;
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
