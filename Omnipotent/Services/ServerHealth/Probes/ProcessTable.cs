using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// Every process and its use since the call before, from one kernel call. Unlike opening each process it also
    /// sees the protected ones (Defender, "Secure System", the WSL machine).
    /// </summary>
    internal sealed class ProcessTable
    {
        internal sealed class Entry
        {
            public int Pid, Parent;
            public long Created;
            public string Key = "";
            public ProgramName Program = null!;
            public bool OwnedByUs;
            public long CpuTime, CpuDelta;
            public long IoBytes, IoDelta;
            public uint Faults;
            public long PrivateWorkingSet, PrivateBytes, WorkingSet;
            public int Threads, Handles;
            internal int Seen;
            internal bool ParentChecked;
        }

        private const int ProcessHeader = 0x100, ThreadSize = 0x50;
        private const int StateReady = 1, StateDeferredReady = 7;

        private readonly Dictionary<int, Entry> byPid = new();
        private readonly List<int> gone = new();
        private readonly ThreadRoles roles = new();
        private readonly int ownPid = Environment.ProcessId;
        private byte[] buffer = GC.AllocateUninitializedArray<byte>(512 * 1024, pinned: true);
        private long lastRead;
        private int beat;

        public Dictionary<int, Entry>.ValueCollection Entries => byPid.Values;
        public Entry? Own { get; private set; }
        /// <summary>Time since the read before; 0 on the first.</summary>
        public double Seconds { get; private set; }
        public int WaitingThreads { get; private set; }
        public double HardFaultsPerSec { get; private set; }
        /// <summary>Processor time of Omnipotent's garbage collection and compiling threads, in 100 ns.</summary>
        public long GcCpu => roles.GcCpu;
        public long JitCpu => roles.JitCpu;
        public int ProcessCount => byPid.Count;
        public int ThreadCount { get; private set; }

        public void Read()
        {
            int length = Fill();
            long now = Stopwatch.GetTimestamp();
            // A process that is new to us but older than the last read (the very first read, or one that was
            // missed) has an unknown share of its time in this interval.
            long before = lastRead == 0 ? long.MaxValue : DateTime.UtcNow.ToFileTimeUtc() - (long)(Stopwatch.GetElapsedTime(lastRead, now).TotalSeconds * 1e7);
            Seconds = lastRead == 0 ? 0 : Stopwatch.GetElapsedTime(lastRead, now).TotalSeconds;
            lastRead = now;
            beat++;

            Parse(buffer.AsSpan(0, length), Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0), before);

            foreach (var entry in byPid.Values)
                if (entry.Seen != beat) gone.Add(entry.Pid);
            foreach (int pid in gone) byPid.Remove(pid);
            gone.Clear();
            foreach (var entry in byPid.Values) CheckParent(entry);
        }

        private int Fill()
        {
            while (true)
            {
                int status = NativeMethods.NtQuerySystemInformation(5, Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0), buffer.Length, out int needed);
                if (status == 0) return needed;
                if (status != NativeMethods.StatusInfoLengthMismatch || needed > 256 * 1024 * 1024)
                    throw new InvalidOperationException($"Windows would not list the processes (0x{status:X8}).");
                buffer = GC.AllocateUninitializedArray<byte>(Math.Max(needed, buffer.Length) + 128 * 1024, pinned: true);
            }
        }

        private void Parse(ReadOnlySpan<byte> all, IntPtr start, long before)
        {
            int waiting = 0, threads = 0;
            long faults = 0;
            for (int at = 0; ;)
            {
                var p = all[at..];
                int next = Raw.I32(p, 0), threadCount = Raw.I32(p, 0x04), pid = (int)Raw.I64(p, 0x50);
                if (pid != 0)
                {
                    var entry = Update(p, pid, threadCount, all, start, before, ref faults);
                    var list = p.Slice(ProcessHeader, threadCount * ThreadSize);
                    for (int i = 0; i < list.Length; i += ThreadSize)
                    {
                        int state = Raw.I32(list, i + 0x44);
                        if (state is StateReady or StateDeferredReady) waiting++;
                    }
                    threads += threadCount;
                    if (pid == ownPid)
                    {
                        Own = entry;
                        roles.Read(list, before);
                    }
                }
                if (next == 0) break;
                at += next;
            }
            WaitingThreads = waiting;
            ThreadCount = threads;
            HardFaultsPerSec = Seconds > 0 ? faults / Seconds : 0;
        }

        private Entry Update(ReadOnlySpan<byte> p, int pid, int threads, ReadOnlySpan<byte> all, IntPtr start, long before, ref long faults)
        {
            long created = Raw.I64(p, 0x20);
            long cpu = Raw.I64(p, 0x28) + Raw.I64(p, 0x30);
            long io = Raw.I64(p, 0xE8) + Raw.I64(p, 0xF0) + Raw.I64(p, 0xF8);
            uint faulted = Raw.U32(p, 0x10);

            // The same pid with another start time is another process.
            if (!byPid.TryGetValue(pid, out var entry) || entry.Created != created)
            {
                bool startedSince = created >= before;
                var program = ProgramNames.For(ImageName(p, all, start));
                entry = new Entry
                {
                    Pid = pid,
                    Created = created,
                    Parent = (int)Raw.I64(p, 0x58),
                    Program = program,
                    Key = program.Key,
                    CpuTime = startedSince ? 0 : cpu,
                    IoBytes = startedSince ? 0 : io,
                    Faults = startedSince ? 0 : faulted,
                };
                byPid[pid] = entry;
            }

            entry.CpuDelta = Math.Max(0, cpu - entry.CpuTime);
            entry.IoDelta = Math.Max(0, io - entry.IoBytes);
            faults += Math.Max(0, unchecked((int)(faulted - entry.Faults)));
            entry.CpuTime = cpu;
            entry.IoBytes = io;
            entry.Faults = faulted;
            entry.PrivateWorkingSet = Raw.I64(p, 0x08);
            entry.WorkingSet = Raw.I64(p, 0x90);
            entry.PrivateBytes = Raw.I64(p, 0xC8);
            entry.Handles = Raw.I32(p, 0x60);
            entry.Threads = threads;
            entry.Seen = beat;
            return entry;
        }

        private static string ImageName(ReadOnlySpan<byte> p, ReadOnlySpan<byte> all, IntPtr start)
        {
            int bytes = (ushort)Raw.I16(p, 0x38);
            long offset = Raw.I64(p, 0x40) - start;
            return bytes == 0 || offset < 0 || offset + bytes > all.Length
                ? ""
                : new string(MemoryMarshal.Cast<byte, char>(all.Slice((int)offset, bytes)));
        }

        /// <summary>
        /// Decided once, while the parent is still there to ask: chromedriver may be gone long before the browser it started.
        /// </summary>
        private void CheckParent(Entry entry)
        {
            if (entry.ParentChecked) return;
            entry.ParentChecked = true;
            // A parent younger than its child is a later process that was given the same number.
            if (entry.Pid == ownPid || !byPid.TryGetValue(entry.Parent, out var parent) || parent.Created > entry.Created) return;
            CheckParent(parent);
            entry.OwnedByUs = parent.Pid == ownPid || parent.OwnedByUs;
        }

        /// <summary>Which of Omnipotent's own threads collect garbage and which compile, by the name the runtime gave them.</summary>
        private sealed class ThreadRoles
        {
            private enum Role : byte { Unnamed, Other, Gc, Jit }
            private sealed class Known
            {
                public long Created, CpuTime;
                public Role Role;
                public int Seen, Asked;
            }

            private readonly Dictionary<uint, Known> byId = new();
            private readonly List<uint> gone = new();
            private int beat;
            public long GcCpu { get; private set; }
            public long JitCpu { get; private set; }

            public void Read(ReadOnlySpan<byte> threads, long before)
            {
                beat++;
                GcCpu = JitCpu = 0;
                for (int i = 0; i < threads.Length; i += ThreadSize)
                {
                    long cpu = Raw.I64(threads, i) + Raw.I64(threads, i + 8), created = Raw.I64(threads, i + 0x10);
                    uint id = Raw.U32(threads, i + 0x30);
                    if (!byId.TryGetValue(id, out var known) || known.Created != created)
                        byId[id] = known = new Known { Created = created, CpuTime = created >= before ? 0 : cpu };
                    known.Seen = beat;
                    // The runtime names a thread just after starting it, so one caught too early is asked again.
                    if (known.Role == Role.Unnamed && known.Asked < 3)
                    {
                        known.Asked++;
                        known.Role = RoleOf(NameOf(id));
                    }
                    long used = cpu - known.CpuTime;
                    known.CpuTime = cpu;
                    if (known.Role == Role.Gc) GcCpu += used;
                    else if (known.Role == Role.Jit) JitCpu += used;
                }
                foreach (var (id, known) in byId)
                    if (known.Seen != beat) gone.Add(id);
                foreach (uint id in gone) byId.Remove(id);
                gone.Clear();
            }

            private static Role RoleOf(string? name) =>
                string.IsNullOrEmpty(name) ? Role.Unnamed
                : IsGc(name) ? Role.Gc
                : IsJit(name) ? Role.Jit
                : Role.Other;
        }

        internal static bool IsGc(string threadName) =>
            threadName.StartsWith(".NET ", StringComparison.Ordinal) && threadName.Contains("GC", StringComparison.Ordinal);

        internal static bool IsJit(string threadName) => threadName.StartsWith(".NET Tiered", StringComparison.Ordinal);

        internal static string? NameOf(uint threadId)
        {
            const uint queryLimited = 0x0800;
            IntPtr thread = NativeMethods.OpenThread(queryLimited, false, threadId);
            if (thread == IntPtr.Zero) return null;
            try
            {
                if (NativeMethods.GetThreadDescription(thread, out IntPtr text) < 0 || text == IntPtr.Zero) return null;
                string? name = Marshal.PtrToStringUni(text);
                NativeMethods.LocalFree(text);
                return name;
            }
            finally
            {
                NativeMethods.CloseHandle(thread);
            }
        }
    }
}
