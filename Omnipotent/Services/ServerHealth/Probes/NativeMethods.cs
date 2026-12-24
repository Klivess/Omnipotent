using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Omnipotent.Services.ServerHealth.Probes
{
    internal static class NativeMethods
    {
        internal const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        internal static readonly IntPtr CurrentProcess = new(-1), CurrentThread = new(-2);

        /// <summary>5 = processes and threads, 8 = each core's times, 144 = page files.</summary>
        [DllImport("ntdll.dll")]
        internal static extern int NtQuerySystemInformation(int kind, IntPtr buffer, int length, out int needed);

        [DllImport("ntdll.dll")]
        internal static extern int NtQueryInformationThread(IntPtr thread, int kind, ref int value, int length, IntPtr returned);

        [DllImport("ntdll.dll")]
        internal static extern int NtSetInformationThread(IntPtr thread, int kind, ref int value, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool K32GetPerformanceInfo(IntPtr buffer, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetPhysicallyInstalledSystemMemory(out long kilobytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetLogicalProcessorInformation(byte[] buffer, ref int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetSystemPowerStatus(byte[] status);

        [DllImport("kernel32.dll")]
        internal static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

        [DllImport("kernel32.dll")]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        internal static extern int GetThreadDescription(IntPtr thread, out IntPtr description);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr LocalFree(IntPtr memory);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint GetCompressedFileSizeW(string path, out uint high);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputLength, byte[] output, int outputLength, out int returned, IntPtr overlapped);

        /// <summary>11 = each core's speed and the speed it is held to.</summary>
        [DllImport("powrprof.dll")]
        internal static extern int CallNtPowerInformation(int kind, IntPtr input, int inputLength, IntPtr output, int outputLength);

        [DllImport("powrprof.dll")]
        internal static extern int PowerGetActiveScheme(IntPtr root, out IntPtr scheme);

        [DllImport("powrprof.dll")]
        internal static extern int PowerReadFriendlyName(IntPtr root, IntPtr scheme, IntPtr subgroup, IntPtr setting, byte[] buffer, ref int length);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

        [DllImport("advapi32.dll")]
        internal static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool EnumServicesStatusExW(IntPtr manager, int level, int type, int state, IntPtr buffer, int length, out int needed, out int count, ref int resume, string? group);

        /// <summary>Opens a disk ("\\.\PhysicalDrive0") or volume ("\\.\C:") to ask about it, which needs no rights. Null if it is not there.</summary>
        internal static SafeFileHandle? OpenDevice(string path)
        {
            const uint shareReadWrite = 3, openExisting = 3;
            var handle = CreateFileW(path, 0, shareReadWrite, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            return null;
        }

        /// <summary>Bytes returned, or -1 when the device refused.</summary>
        internal static int Ask(SafeFileHandle device, uint code, byte[]? question, byte[] answer) =>
            DeviceIoControl(device, code, question, question?.Length ?? 0, answer, answer.Length, out int returned, IntPtr.Zero) ? returned : -1;
    }

    /// <summary>Fixed-size kernel structures, read out of a byte buffer by offset (64-bit Windows).</summary>
    internal static class Raw
    {
        internal static int I32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt32LittleEndian(s.Slice(at, 4));
        internal static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(at, 4));
        internal static long I64(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt64LittleEndian(s.Slice(at, 8));
        internal static short I16(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt16LittleEndian(s.Slice(at, 2));

        internal static string Ascii(ReadOnlySpan<byte> s, int at)
        {
            if (at <= 0 || at >= s.Length) return "";
            var rest = s[at..];
            int end = rest.IndexOf((byte)0);
            return Encoding.ASCII.GetString(end < 0 ? rest : rest[..end]).Trim();
        }
    }
}
