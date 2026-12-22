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
    /// at a truncated or all-NUL document. A damaged file is replaced by its .bak by
    /// <see cref="LoadOrRecover{T}"/>, with the damaged copy kept beside it; a file that is only locked
    /// is refused, never replaced. A live file that is gone while its .bak remains is a failed load
    /// too, not a fresh start.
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
        /// an error, and that must not pass for an empty store. With <paramref name="ensureBackup"/> a file
        /// that reads well and has no .bak gets one.</summary>
        public static T ReadJson<T>(string path, bool ensureBackup = false) where T : class
        {
            if (!File.Exists(path))
                throw new InvalidDataException($"the file is missing although its backup {Path.GetFileName(BackupPath(path))} exists");
            string text = File.ReadAllText(path);
            T document = JsonConvert.DeserializeObject<T>(text)
                ?? throw new InvalidDataException("the file holds no document (empty or zeroed)");
            if (ensureBackup) EnsureBackup(path, text);
            return document;
        }

        /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/>.
        /// With <paramref name="keepBackup"/> the same content is then written to <c>path.bak</c>, so
        /// recovering from it loses nothing: one save behind, a restored file could undo a pause or ask
        /// for an approval that was already given. The two writes never overlap, so a crash can damage
        /// at most one of them.</summary>
        public static void WriteAllText(string path, string content, bool keepBackup = false)
        {
            byte[] payload = Utf8NoBom.GetBytes(content);
            WriteAllBytes(path, payload);
            if (!keepBackup) return;
            try { WriteAllBytes(BackupPath(path), payload); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The save itself is committed; the older backup stays until the next one.
            }
        }

        /// <summary>Gives a file that has just been read successfully its first backup. Files last saved by
        /// a build that kept none would otherwise have nothing to be restored from until their next save.</summary>
        public static void EnsureBackup(string path, string content)
        {
            if (File.Exists(BackupPath(path))) return;
            try { WriteAllBytes(BackupPath(path), Utf8NoBom.GetBytes(content)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next read tries again */ }
        }

        /// <summary>
        /// Reads a document for which <see cref="Exists"/> is true. When its content is damaged, empty or
        /// gone, the damaged file is copied aside as <c>path.unreadable-&lt;utc&gt;</c>, the .bak (or, with no
        /// readable backup, what <paramref name="startOver"/> returns) becomes the live file, and
        /// <paramref name="recovered"/> says what happened. Throws, with nothing changed, when a file is
        /// only locked or refused, when the damaged file cannot be kept, or when there is no readable
        /// backup and no <paramref name="startOver"/>.
        /// </summary>
        public static T LoadOrRecover<T>(string path, string owner, Action<string> log, out string? recovered,
            Func<(T Document, string Note)>? startOver = null) where T : class
        {
            recovered = null;
            string? text = ReadIfPresent(path);
            if (TryParse<T>(text, out string failure) is { } live)
            {
                EnsureBackup(path, text!);
                return live;
            }

            string? backupText = ReadIfPresent(BackupPath(path));
            T? document = TryParse<T>(backupText, out string backupFailure);
            string outcome = "it was restored from its last backup";
            if (document == null)
            {
                if (startOver == null)
                    throw new InvalidDataException($"{failure}, and its backup {Path.GetFileName(BackupPath(path))} cannot be used either: {backupFailure}");
                (document, string note) = startOver();
                outcome = "it had no readable backup, so " + note;
                backupText = JsonConvert.SerializeObject(document, Formatting.Indented);
                SetAside(BackupPath(path));
            }
            string? kept = SetAside(path);
            WriteAllText(path, backupText!, keepBackup: true);
            recovered = $"{Path.GetFileName(path)} was damaged ({failure}); {outcome}."
                + (kept == null ? "" : $" The damaged file was kept as {kept}.");
            log($"{owner}: {recovered}");
            return document;
        }

        /// <summary>Writes a recovery to the Steward's event log, which its Commander reads at the next wake.
        /// Off the caller's thread: it holds a store lock, and appending runs the log's subscribers.</summary>
        public static void ReportRecovery(StewardEventLogStore? eventLog, string stewardID, string text, Action<string> log)
        {
            if (eventLog == null) return;
            _ = Task.Run(() =>
            {
                try
                {
                    eventLog.Append(new StewardEvent
                    {
                        StewardID = stewardID,
                        Type = StewardEventTypes.Status,
                        Author = "system",
                        Text = text,
                    });
                }
                catch (Exception ex) { log($"Recovery notice for {stewardID} could not be written: {ex.Message}"); }
            });
        }

        /// <summary>File text after a short retry for a passing lock; null when the file does not exist.</summary>
        private static string? ReadIfPresent(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                if (!File.Exists(path)) return null;
                try { return File.ReadAllText(path); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
                catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(50 * attempt); }
            }
        }

        private static T? TryParse<T>(string? text, out string failure) where T : class
        {
            failure = text == null ? "the file is missing" : "the file holds no document (empty or zeroed)";
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JsonConvert.DeserializeObject<T>(text); }
            catch (Exception ex) { failure = ex.Message; return null; }
        }

        /// <summary>Copies a damaged file beside itself and returns the copy's name; null when there is none.</summary>
        private static string? SetAside(string path)
        {
            if (!File.Exists(path)) return null;
            string copy = $"{path}.unreadable-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
            File.Copy(path, copy, overwrite: true);
            return Path.GetFileName(copy);
        }

        private static readonly ConcurrentDictionary<string, DateTime> refusalLogged = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Logs a file that could not be read, at most once every 15 minutes: some stores are read on every wake.</summary>
        public static void LogRefusal(string path, string owner, Exception ex, Action<string> log)
        {
            DateTime now = DateTime.UtcNow;
            if (refusalLogged.TryGetValue(path, out DateTime last) && now - last < TimeSpan.FromMinutes(15)) return;
            refusalLogged[path] = now;
            log($"{owner}: {path} could not be read ({ex.Message}); nothing in it can change until it can be.");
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
