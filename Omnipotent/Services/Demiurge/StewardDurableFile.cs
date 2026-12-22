using System.Collections.Concurrent;
using System.Text;
using Newtonsoft.Json;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Shared write and load-failure handling for the Demiurge JSON stores.
    ///
    /// Writes go to a unique temp file that is flushed to the disk (not just the page cache)
    /// before the rename commits, so a hard kill or power loss cannot leave the live path pointing
    /// at a truncated or all-NUL document. A store whose file fails to load must refuse writes
    /// rather than save an empty document over it; <see cref="PreserveUnreadable"/> keeps a copy of
    /// the unreadable file aside so nothing later can lose it. A live file that is gone while its
    /// .bak remains is a failed load too, not a fresh start.
    /// </summary>
    internal static class StewardDurableFile
    {
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        // path -> last-write time already copied aside, so a file that stays unreadable is copied once.
        private static readonly ConcurrentDictionary<string, DateTime> preserved = new(StringComparer.OrdinalIgnoreCase);

        public static string BackupPath(string path) => path + ".bak";

        /// <summary>True when the store has been written before: its live file or its .bak is there.</summary>
        public static bool Exists(string path) => File.Exists(path) || File.Exists(BackupPath(path));

        /// <summary>Reads a document for which <see cref="Exists"/> is true. Throws when the live file is
        /// missing or holds no document: Newtonsoft reads a zero-length or all-NUL file as null without
        /// an error, and that must not pass for an empty store.</summary>
        public static T ReadJson<T>(string path) where T : class
        {
            if (!File.Exists(path))
                throw new InvalidDataException($"the file is missing although its backup {Path.GetFileName(BackupPath(path))} exists");
            return JsonConvert.DeserializeObject<T>(File.ReadAllText(path))
                ?? throw new InvalidDataException("the file holds no document (empty or zeroed)");
        }

        /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/>.
        /// With <paramref name="keepBackup"/> the previous content is first copied to <c>path.bak</c>;
        /// the live path itself only ever changes in one rename, so no crash leaves it missing.</summary>
        public static void WriteAllText(string path, string content, bool keepBackup = false)
        {
            if (keepBackup && File.Exists(path))
            {
                byte[] previous = File.ReadAllBytes(path);
                // Never rotate a zeroed file over a good backup.
                if (previous.Length > 0 && previous[0] != 0) WriteAllBytes(BackupPath(path), previous);
            }
            WriteAllBytes(path, Utf8NoBom.GetBytes(content));
        }

        private static void WriteAllBytes(string path, byte[] payload)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 4096, FileOptions.WriteThrough))
                {
                    fs.Write(payload, 0, payload.Length);
                    fs.Flush(flushToDisk: true);
                }
                // Retry the replace: on Windows a concurrent reader or move can briefly lock the destination.
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(tmp, path, overwrite: true);
                        break;
                    }
                    catch (Exception ex) when (attempt < 5 && (ex is IOException || ex is UnauthorizedAccessException))
                    {
                        Thread.Sleep(15 * (attempt + 1));
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>
        /// Copies an unreadable file aside as <c>path.unreadable-&lt;utc&gt;</c> (once per version of the
        /// file) and returns what was kept, for the caller's log line, or null when this version was
        /// already reported or could not be copied. The original stays in place: callers refuse writes
        /// until it loads again.
        /// </summary>
        public static string? PreserveUnreadable(string path, Action<string> log, string owner)
        {
            try
            {
                bool missing = !File.Exists(path);
                DateTime written = missing ? DateTime.MinValue : File.GetLastWriteTimeUtc(path);
                if (preserved.TryGetValue(path, out var done) && done == written) return null;
                if (missing)
                {
                    preserved[path] = written;
                    return $"only its backup {Path.GetFileName(BackupPath(path))} is left";
                }
                string copy = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Copy(path, copy, overwrite: true);
                preserved[path] = written;
                return $"a copy was kept as {Path.GetFileName(copy)}";
            }
            catch (Exception ex)
            {
                log($"{owner}: could not copy unreadable {path} aside: {ex.Message}");
                return null;
            }
        }
    }
}
