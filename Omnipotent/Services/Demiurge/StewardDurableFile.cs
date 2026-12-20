using System.Collections.Concurrent;
using System.Text;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Shared write and load-failure handling for the Demiurge JSON stores.
    ///
    /// Writes go to a unique temp file that is flushed to the disk (not just the page cache)
    /// before the rename commits, so a hard kill or power loss cannot leave the live path pointing
    /// at a truncated or all-NUL document. A store whose file fails to load must refuse writes
    /// rather than save an empty document over it; <see cref="PreserveUnreadable"/> keeps a copy of
    /// the unreadable file aside so nothing later can lose it.
    /// </summary>
    internal static class StewardDurableFile
    {
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        // path -> last-write time already copied aside, so a file that stays unreadable is copied once.
        private static readonly ConcurrentDictionary<string, DateTime> preserved = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/>.
        /// With <paramref name="keepBackup"/> the previous file is kept as <c>path.bak</c>.</summary>
        public static void WriteAllText(string path, string content, bool keepBackup = false)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] payload = Utf8NoBom.GetBytes(content);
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
                        if (keepBackup && File.Exists(path))
                            File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
                        else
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
        /// file) and returns the copy's name, or null when it could not be copied. The original stays
        /// in place: callers refuse writes until it loads again.
        /// </summary>
        public static string? PreserveUnreadable(string path, Action<string> log, string owner)
        {
            try
            {
                if (!File.Exists(path)) return null;
                DateTime written = File.GetLastWriteTimeUtc(path);
                if (preserved.TryGetValue(path, out var done) && done == written) return null;
                string copy = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Copy(path, copy, overwrite: true);
                preserved[path] = written;
                return Path.GetFileName(copy);
            }
            catch (Exception ex)
            {
                log($"{owner}: could not copy unreadable {path} aside: {ex.Message}");
                return null;
            }
        }
    }
}
