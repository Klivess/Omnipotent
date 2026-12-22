using System.Text;

namespace Omnipotent.Services.Stratum
{
    /// <summary>Crash-safe whole-file writes for Stratum's small JSON files.</summary>
    internal static class StratumFiles
    {
        /// <summary>
        /// Writes <paramref name="path"/> through a flushed .tmp beside it, so a crash leaves the old file or the
        /// new one, never neither. With <paramref name="backupPath"/> the previous version is kept there.
        /// </summary>
        public static void WriteAllTextAtomic(string path, string text, string? backupPath = null)
        {
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(Encoding.UTF8.GetBytes(text));
                fs.Flush(flushToDisk: true);
            }
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (backupPath != null && File.Exists(path)) File.Replace(tmp, path, backupPath, ignoreMetadataErrors: true);
                    else File.Move(tmp, path, overwrite: true);
                    return;
                }
                // A backup or antivirus scan can hold the file for a moment.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
                {
                    Thread.Sleep(40 * attempt);
                }
            }
        }

        /// <summary>Best-effort delete: a file that is still open is logged and left.</summary>
        public static void TryDelete(string path, Action<string> log)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"Could not delete '{path}': {ex.Message}");
            }
        }
    }
}
