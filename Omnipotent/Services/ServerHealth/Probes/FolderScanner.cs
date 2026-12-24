using System.Diagnostics;
using System.IO.Enumeration;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>How much space each folder under a root takes.</summary>
    internal static class FolderScanner
    {
        internal const string LooseFiles = "Loose files";
        private const double GB = 1024.0 * 1024 * 1024;

        /// <returns>Largest first. Skipped counts the folders that could not be opened.</returns>
        public static (List<FolderSize> Folders, double Seconds, int Skipped) Scan(string root, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            var folders = new List<FolderSize>();
            int skipped = 0;
            using (new QuietDisk())
            {
                foreach (var folder in new DirectoryInfo(root).EnumerateDirectories("*", Options(false)))
                {
                    ct.ThrowIfCancellationRequested();
                    using var walk = new Walk(folder.FullName, Options(true), ct);
                    walk.MoveNext();
                    skipped += walk.Skipped;
                    folders.Add(new FolderSize { Name = folder.Name, SizeGB = walk.Bytes / GB, Files = walk.Files });
                }
                using var loose = new Walk(root, Options(false), ct);
                loose.MoveNext();
                skipped += loose.Skipped;
                if (loose.Files > 0) folders.Add(new FolderSize { Name = LooseFiles, SizeGB = loose.Bytes / GB, Files = loose.Files });
            }
            folders.Sort((a, b) => b.SizeGB.CompareTo(a.SizeGB));
            return (folders, clock.Elapsed.TotalSeconds, skipped);
        }

        private static EnumerationOptions Options(bool deep) => new()
        {
            RecurseSubdirectories = deep,
            // Links lead to files that are counted where they really are, or in a circle.
            AttributesToSkip = FileAttributes.ReparsePoint,
            // Unreadable folders come to ContinueOnError instead, to be counted.
            IgnoreInaccessible = false,
            BufferSize = 64 * 1024,
        };

        /// <summary>Adds up as it goes and hands nothing back, so a million files need no memory: one MoveNext walks it all.</summary>
        private sealed class Walk(string folder, EnumerationOptions options, CancellationToken ct) : FileSystemEnumerator<bool>(folder, options)
        {
            /// <summary>The size in a folder's list is only brought up to date when the file is closed.</summary>
            private const long AskAgainFrom = 64 * 1024 * 1024;

            public long Bytes { get; private set; }
            public long Files { get; private set; }
            public int Skipped { get; private set; }

            protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsDirectory) return false;
                Files++;
                Bytes += entry.Length >= AskAgainFrom || StaysOpen(entry.FileName) ? TrueSize(entry.ToFullPath()) ?? entry.Length : entry.Length;
                return false;
            }

            protected override bool ContinueOnError(int error)
            {
                Skipped++;
                return true;
            }

            protected override bool TransformEntry(ref FileSystemEntry entry) => false;

            /// <summary>Databases and logs that a program holds open for weeks while they grow.</summary>
            private static bool StaysOpen(ReadOnlySpan<char> name)
            {
                foreach (string ending in (ReadOnlySpan<string>)[".db", ".db-wal", ".sqlite", ".sqlite-wal", ".duckdb", ".wal", ".log"])
                    if (name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }

            /// <summary>Space really taken, also for compressed files and those with holes.</summary>
            private static long? TrueSize(string path)
            {
                uint low = NativeMethods.GetCompressedFileSizeW(path, out uint high);
                return low == uint.MaxValue && System.Runtime.InteropServices.Marshal.GetLastWin32Error() != 0 ? null : ((long)high << 32) | low;
            }
        }

        /// <summary>
        /// Lets every other request to the disk go first. Only the disk: a garbage collection stops all of Omnipotent and
        /// waits for each thread, and on a full processor one of the lowest priority kept it waiting for over two
        /// seconds. Windows' ready-made "background mode" lowers that priority as well, and then hardly gets on.
        /// </summary>
        private sealed class QuietDisk : IDisposable
        {
            private const int IoPriority = 22, VeryLow = 0;
            private readonly int before = 2;
            private readonly bool changed;

            public QuietDisk()
            {
                // Both settings belong to the Windows thread, so nothing in between may await.
                NativeMethods.NtQueryInformationThread(NativeMethods.CurrentThread, IoPriority, ref before, sizeof(int), IntPtr.Zero);
                int wanted = VeryLow;
                changed = NativeMethods.NtSetInformationThread(NativeMethods.CurrentThread, IoPriority, ref wanted, sizeof(int)) == 0;
            }

            public void Dispose()
            {
                int back = before;
                if (changed) NativeMethods.NtSetInformationThread(NativeMethods.CurrentThread, IoPriority, ref back, sizeof(int));
            }
        }
    }
}
