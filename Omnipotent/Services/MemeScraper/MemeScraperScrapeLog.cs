using Newtonsoft.Json;

namespace Omnipotent.Services.MemeScraper
{
    /// <summary>
    /// Every scrape's report, kept across restarts as JSON lines so scrape reliability can be read over
    /// any date range. Before this the health route only knew the last 50 runs since the server started,
    /// so "is the scraper getting worse?" had no answer after a restart.
    ///
    /// Bounded: the newest <see cref="DefaultMaxEntries"/> (by default) stay in memory, and the file is rewritten down to them
    /// once it holds twice that many lines. A torn last line (crash mid-append) is skipped on load.
    ///
    /// It loads beside the rest of the scraper, which does not wait for it (<see cref="StartLoading"/>), so a scrape can
    /// end before the old lines are in memory. Until they are, the file is only ever added to: rewriting it from memory
    /// would lose them.
    /// </summary>
    public sealed class MemeScraperScrapeLog
    {
        public const int DefaultMaxEntries = 5000;

        private readonly string path;
        private readonly int maxEntries;
        private readonly object gate = new();
        private readonly SemaphoreSlim fileLock = new(1, 1);
        private List<MemeScraper.ScrapeReport> entries = new();
        private int linesOnDisk; // guarded by fileLock
        // Everything on disk is in memory (up to maxEntries). Set with fileLock held.
        private volatile bool loaded;
        private volatile Task? loading;
        private volatile string? loadError;

        public MemeScraperScrapeLog(string path, int maxEntries = DefaultMaxEntries)
        {
            this.path = path;
            this.maxEntries = Math.Max(1, maxEntries);
        }

        /// <summary>Oldest first. A copy, safe to enumerate while scrapes append.</summary>
        public List<MemeScraper.ScrapeReport> Snapshot()
        {
            lock (gate) return new List<MemeScraper.ScrapeReport>(entries);
        }

        public int Count
        {
            get { lock (gate) return entries.Count; }
        }

        /// <summary>Newest first, at most <paramref name="count"/>.</summary>
        public List<MemeScraper.ScrapeReport> Latest(int count)
        {
            lock (gate) return entries.Skip(Math.Max(0, entries.Count - count)).Reverse().ToList();
        }

        /// <summary>Whether the file's reports are in memory; until then <see cref="Snapshot"/> and <see cref="Latest"/> are short.</summary>
        public bool Loaded => loaded;

        /// <summary>
        /// Loads the file in the background, and once more after <paramref name="retryAfter"/> if that fails.
        /// <paramref name="onLoaded"/> hears the unreadable lines and the milliseconds it took, <paramref name="onFailed"/>
        /// each failure and whether another try follows. Once <paramref name="stop"/> is cancelled (the service was quit,
        /// and perhaps started again since) it says and changes nothing more.
        /// </summary>
        public Task StartLoading(TimeSpan retryAfter, Action<int, long> onLoaded, Action<Exception, bool> onFailed, CancellationToken stop)
        {
            loadError = null;
            var run = Task.Run(async () =>
            {
                for (bool firstTry = true; ; firstTry = false)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        int unreadable = await LoadAsync(stop);
                        if (!stop.IsCancellationRequested) onLoaded(unreadable, clock.ElapsedMilliseconds);
                        return;
                    }
                    catch (Exception) when (stop.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        if (!firstTry) loadError = ex.Message;
                        onFailed(ex, firstTry);
                        if (!firstTry) return;
                    }
                    try { await Task.Delay(retryAfter, stop); }
                    catch (OperationCanceledException) { return; }
                }
            });
            loading = run;
            return run;
        }

        /// <summary>
        /// Waits at most <paramref name="atMost"/> for the load. Null when the history is all here, otherwise what to tell
        /// whoever asked: a short history must never be shown as the whole one.
        /// </summary>
        public async Task<string?> WaitLoadedAsync(TimeSpan atMost)
        {
            if (loaded) return null;
            if (loading is { IsCompleted: false } run && atMost > TimeSpan.Zero) await Task.WhenAny(run, Task.Delay(atMost));
            if (loaded) return null;
            return loadError is { } why
                ? "MemeScraper failed to load its scrape history: " + why
                : "MemeScraper is still loading its data; try again in a moment.";
        }

        /// <summary>
        /// Reads the file; returns how many lines could not be parsed. Reports already in memory (scrapes that ended before
        /// or during the load, or everything when the service is started again) are kept, each once.
        /// </summary>
        public async Task<int> LoadAsync(CancellationToken ct = default)
        {
            // Held to the end: an append must not write beside the read, nor count its line before the total is known.
            await fileLock.WaitAsync(ct);
            try { return await LoadLockedAsync(ct); }
            finally { fileLock.Release(); }
        }

        private async Task<int> LoadLockedAsync(CancellationToken ct)
        {
            if (!File.Exists(path))
            {
                linesOnDisk = 0;
                loaded = true;
                return 0;
            }
            var read = new List<MemeScraper.ScrapeReport>();
            int lines = 0, unreadable = 0;
            foreach (var line in await File.ReadAllLinesAsync(path, ct))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                lines++;
                try
                {
                    var report = JsonConvert.DeserializeObject<MemeScraper.ScrapeReport>(line);
                    if (report != null) read.Add(report);
                    else unreadable++;
                }
                catch (JsonException)
                {
                    unreadable++;
                }
            }
            lock (gate)
            {
                // A report joins the list before its line is written, so one in memory may or may not be in the file.
                var all = read.Concat(NotAmong(read, entries)).OrderBy(e => e.StartedUtc).ToList();
                if (all.Count > maxEntries) all.RemoveRange(0, all.Count - maxEntries);
                entries = all;
            }
            linesOnDisk = lines;
            loaded = true;
            return unreadable;
        }

        /// <summary>The reports of <paramref name="held"/> that <paramref name="read"/> does not have, compared as the lines they are written as.</summary>
        private static List<MemeScraper.ScrapeReport> NotAmong(List<MemeScraper.ScrapeReport> read, List<MemeScraper.ScrapeReport> held)
        {
            if (held.Count == 0) return held;
            var starts = held.Select(e => e.StartedUtc).ToHashSet();
            var lines = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var report in read.Where(e => starts.Contains(e.StartedUtc)))
            {
                string line = JsonConvert.SerializeObject(report, Formatting.None);
                lines[line] = lines.GetValueOrDefault(line) + 1;
            }
            var missing = new List<MemeScraper.ScrapeReport>();
            foreach (var report in held)
            {
                string line = JsonConvert.SerializeObject(report, Formatting.None);
                if (lines.GetValueOrDefault(line) > 0) lines[line]--;
                else missing.Add(report);
            }
            return missing;
        }

        public async Task AppendAsync(MemeScraper.ScrapeReport report)
        {
            lock (gate)
            {
                entries.Add(report);
                if (entries.Count > maxEntries) entries.RemoveRange(0, entries.Count - maxEntries);
            }
            string line = JsonConvert.SerializeObject(report, Formatting.None);
            await fileLock.WaitAsync();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!loaded && !File.Exists(path)) loaded = true; // nothing on disk that memory lacks
                // A crash mid-append leaves a torn line with no newline; start on a fresh line so this report isn't glued to it.
                await File.AppendAllTextAsync(path, (EndsMidLine(path) ? "\n" : "") + line + "\n");
                if (++linesOnDisk > maxEntries * 2 && loaded) await CompactLockedAsync();
            }
            finally
            {
                fileLock.Release();
            }
        }

        private static bool EndsMidLine(string file)
        {
            if (!File.Exists(file)) return false;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length == 0) return false;
            stream.Seek(-1, SeekOrigin.End);
            return stream.ReadByte() != '\n';
        }

        private async Task CompactLockedAsync()
        {
            var keep = Snapshot();
            string temp = path + ".tmp";
            await File.WriteAllLinesAsync(temp, keep.Select(e => JsonConvert.SerializeObject(e, Formatting.None)));
            File.Move(temp, path, overwrite: true);
            linesOnDisk = keep.Count;
        }
    }
}
