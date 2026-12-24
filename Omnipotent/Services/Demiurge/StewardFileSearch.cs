using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Reads the files of one grep a few at a time and gives the answer that reading them one after another
    /// gives: matches in the order the files are listed, the same limit and the same counts.
    ///
    /// The caller always reads the next file it needs itself unless a helper already has it, so a search never
    /// waits for another search. The helpers are shared by the whole process; when none is free it goes on alone.
    /// </summary>
    internal static class StewardFileSearch
    {
        private const int HelperReaders = 3;
        private const int FilesAhead = 16;
        private const long MaxFileBytes = 8L * 1024 * 1024;
        private static readonly SemaphoreSlim Helpers = new(HelperReaders, HelperReaders);

        internal sealed record Found(List<string> Matches, int FilesScanned, int FilesSkipped, bool RegexTimedOut);

        private sealed class FileRead(string path)
        {
            private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int claimed;
            public readonly string Path = path;
            public List<string> Matches = new();
            public bool Scanned, Skipped, RegexTimedOut;
            public ExceptionDispatchInfo? Error;

            public Task Done => done.Task;

            /// <summary>Reads the file, or returns false when someone else has taken it.</summary>
            public bool TryRead(Func<string, bool> isMatch, string root, int maxResults, CancellationToken ct)
            {
                if (Interlocked.Exchange(ref claimed, 1) != 0) return false;
                Read(isMatch, root, maxResults, ct);
                done.SetResult();
                return true;
            }

            public void Read(Func<string, bool> isMatch, string root, int maxResults, CancellationToken ct)
            {
                Matches = new();
                Scanned = Skipped = RegexTimedOut = false;
                Error = null;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (new FileInfo(Path).Length > MaxFileBytes) { Skipped = true; return; }
                    Scanned = true;
                    using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                        64 * 1024, FileOptions.SequentialScan);
                    using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
                    string? relative = null;
                    int lineNumber = 0;
                    while (reader.ReadLine() is { } line)
                    {
                        ct.ThrowIfCancellationRequested();
                        lineNumber++;
                        if (!isMatch(line)) continue;
                        relative ??= System.IO.Path.GetRelativePath(root, Path).Replace('\\', '/');
                        string excerpt = line.Length <= 600 ? line : line[..599] + "…";
                        Matches.Add($"{relative}:{lineNumber}: {excerpt}");
                        if (Matches.Count >= maxResults) break;
                    }
                }
                // What was found before the file could not be read any further stays, as does its place in both counts.
                catch (DecoderFallbackException) { Skipped = true; }
                catch (RegexMatchTimeoutException) { RegexTimedOut = true; }
                catch (IOException) { Skipped = true; }
                catch (UnauthorizedAccessException) { Skipped = true; }
                catch (Exception ex) { Error = ExceptionDispatchInfo.Capture(ex); }
            }
        }

        /// <summary><paramref name="isMatch"/> is called from several threads at once.</summary>
        internal static async Task<Found> RunAsync(IEnumerable<string> files, Func<string, bool> isMatch, string root,
            int maxResults, CancellationToken ct)
        {
            var matches = new List<string>();
            int scanned = 0, skipped = 0;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var listing = files.GetEnumerator();
            var ahead = new Queue<FileRead>();
            var unread = new ConcurrentQueue<FileRead>();
            var helpers = new List<Task>();
            bool more = true, helped = false;
            int slowRegex = 0; // set at the first timeout: from then on the search goes on alone, as its answer is most likely that timeout
            ExceptionDispatchInfo? listingError = null;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    while (more && ahead.Count < FilesAhead)
                    {
                        // A listing that fails does so only once the files before it have had their turn.
                        try { more = listing.MoveNext(); }
                        catch (Exception ex) { listingError = ExceptionDispatchInfo.Capture(ex); more = false; }
                        if (!more) break;
                        var next = new FileRead(listing.Current);
                        ahead.Enqueue(next);
                        unread.Enqueue(next);
                    }
                    if (ahead.Count == 0)
                    {
                        listingError?.Throw();
                        break;
                    }
                    helpers.RemoveAll(x => x.IsCompleted);
                    while (Volatile.Read(ref slowRegex) == 0 && ahead.Count - 1 > helpers.Count && helpers.Count < HelperReaders && !unread.IsEmpty && Helpers.Wait(0))
                    {
                        helped = true;
                        helpers.Add(Task.Run(() =>
                        {
                            try
                            {
                                while (!stop.IsCancellationRequested && Volatile.Read(ref slowRegex) == 0 && unread.TryDequeue(out var file))
                                    if (file.TryRead(isMatch, root, maxResults, stop.Token) && file.RegexTimedOut) Volatile.Write(ref slowRegex, 1);
                            }
                            finally { Helpers.Release(); }
                        }));
                    }

                    var head = ahead.Dequeue();
                    if (!head.TryRead(isMatch, root, maxResults, ct)) await head.Done;
                    ct.ThrowIfCancellationRequested();
                    if (head.RegexTimedOut) Volatile.Write(ref slowRegex, 1);

                    int room = maxResults - matches.Count;
                    if (head.RegexTimedOut && head.Matches.Count < room && helped)
                    {
                        // The time limit is on the clock, and the other readers may have taken the processor. Once more, alone.
                        await Task.WhenAll(helpers);
                        head.Read(isMatch, root, maxResults, ct);
                    }
                    if (head.Matches.Count < room) head.Error?.Throw();
                    if (head.Scanned) scanned++;
                    matches.AddRange(head.Matches.Take(room));
                    // With the last match it wanted, a search stops: what came after it in the file does not count.
                    if (head.Matches.Count >= room) break;
                    if (head.RegexTimedOut) return new(matches, scanned, skipped, true);
                    if (head.Skipped) skipped++;
                }
                return new(matches, scanned, skipped, false);
            }
            finally
            {
                stop.Cancel();
                await Task.WhenAll(helpers);
            }
        }
    }
}
