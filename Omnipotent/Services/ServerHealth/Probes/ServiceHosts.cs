using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// Which Windows service sits in which svchost process. "Windows services" is no answer to "what is using the
    /// processor"; "mostly Windows Update" is. Asked only when those processes are busy.
    /// </summary>
    internal sealed class ServiceHosts
    {
        private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);
        private readonly Dictionary<int, List<string>> byPid = new();
        private long listedAt;

        /// <summary>"Windows Update", or null when Windows would not say.</summary>
        public string? NameOf(int pid)
        {
            if (listedAt == 0 || Stopwatch.GetElapsedTime(listedAt) > MaxAge)
            {
                listedAt = Stopwatch.GetTimestamp();
                List();
            }
            return byPid.TryGetValue(pid, out var names) ? string.Join(" and ", names.Take(2)) : null;
        }

        private void List()
        {
            byPid.Clear();
            const uint enumerate = 0x0004;
            const int win32Services = 0x30, active = 1, entrySize = 56;
            IntPtr manager = NativeMethods.OpenSCManagerW(null, null, enumerate);
            if (manager == IntPtr.Zero) return;
            // The names come back as pointers into this buffer, so it must not move.
            byte[] buffer = GC.AllocateUninitializedArray<byte>(256 * 1024, pinned: true);
            try
            {
                int resume = 0;
                bool more = true;
                while (more)
                {
                    more = !NativeMethods.EnumServicesStatusExW(manager, 0, win32Services, active,
                        Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0), buffer.Length, out _, out int count, ref resume, null);
                    if (count == 0) break;
                    for (int i = 0; i < count; i++)
                    {
                        var entry = buffer.AsSpan(i * entrySize, entrySize);
                        int pid = Raw.I32(entry, 16 + 28);
                        string? name = Marshal.PtrToStringUni((IntPtr)Raw.I64(entry, 8));
                        if (pid == 0 || string.IsNullOrEmpty(name)) continue;
                        if (!byPid.TryGetValue(pid, out var names)) byPid[pid] = names = new List<string>(1);
                        names.Add(name);
                    }
                }
            }
            finally
            {
                NativeMethods.CloseServiceHandle(manager);
            }
        }
    }
}
