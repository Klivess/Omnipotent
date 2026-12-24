using System.Text;
using System.Text.RegularExpressions;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>grep reads several files at a time and still answers as if it read them one after another.</summary>
public sealed class StewardFileSearchTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-file-search", Guid.NewGuid().ToString("N"));

    public StewardFileSearchTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    /// <summary>The search as it was: one file after another.</summary>
    private static (List<string> Matches, int Scanned, int Skipped) OneByOne(IEnumerable<string> files, Func<string, bool> isMatch,
        string root, int maxResults)
    {
        var matches = new List<string>();
        int scanned = 0, skipped = 0;
        foreach (string file in files)
        {
            try
            {
                if (new FileInfo(file).Length > 8L * 1024 * 1024) { skipped++; continue; }
                scanned++;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
                int number = 0;
                while (reader.ReadLine() is { } line)
                {
                    number++;
                    if (!isMatch(line)) continue;
                    matches.Add($"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{number}: {(line.Length <= 600 ? line : line[..599] + "…")}");
                    if (matches.Count >= maxResults) break;
                }
            }
            catch (DecoderFallbackException) { skipped++; }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
            if (matches.Count >= maxResults) break;
        }
        return (matches, scanned, skipped);
    }

    private List<string> Tree()
    {
        var files = new List<string>();
        for (int i = 0; i < 120; i++)
        {
            string path = Path.Combine(root, $"d{i % 7}", $"file{i:000}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var text = new StringBuilder();
            for (int line = 0; line < 40 + i * 3; line++)
                text.Append(line % 9 == i % 9 ? "a Needle in line " : "nothing in line ").Append(line).Append(line % 50 == 0 ? new string('x', 700) : "").Append("\r\n");
            byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
            // Some stop being text half way, some are not text at all, some start with a byte order mark.
            if (i % 10 == 3) bytes[bytes.Length / 2] = 0xFF;
            if (i % 10 == 4) bytes = Enumerable.Range(0, 3000).Select(x => (byte)(x * 37 + i)).ToArray();
            if (i % 10 == 5) bytes = [.. Encoding.UTF8.Preamble, .. bytes];
            if (i % 10 == 6) bytes = [];
            File.WriteAllBytes(path, bytes);
            files.Add(path);
        }
        string big = Path.Combine(root, "big.txt");
        using (var stream = File.Create(big)) stream.SetLength(8L * 1024 * 1024 + 1);
        files.Insert(20, big);
        files.Insert(30, Path.Combine(root, "gone.txt"));
        return files;
    }

    [Theory]
    [InlineData("needle", 1)]
    [InlineData("needle", 5)]
    [InlineData("needle", 37)]
    [InlineData("needle", 200)]
    [InlineData("needle", 100_000)]
    [InlineData("line 7[0-9]$", 60)]
    [InlineData("not there", 50)]
    public async Task TheAnswerIsThatOfReadingOneByOne(string pattern, int maxResults)
    {
        var files = Tree();
        using var held = new FileStream(files[10], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(30));
        var expected = OneByOne(files, regex.IsMatch, root, maxResults);

        // Several at once share the helpers and do not change each other's answer.
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            Task.Run(() => StewardFileSearch.RunAsync(files, regex.IsMatch, root, maxResults, CancellationToken.None))));

        foreach (var found in answers)
        {
            Assert.Equal(expected.Matches, found.Matches);
            Assert.Equal((expected.Scanned, expected.Skipped, false), (found.FilesScanned, found.FilesSkipped, found.RegexTimedOut));
        }
    }

    [Fact]
    public async Task ATimeout_CountsOnlyWhenTheSearchGetsThere()
    {
        var files = Tree();
        string slow = Path.Combine(root, "slow.txt");
        File.WriteAllText(slow, "a needle\nslow\nneedle");
        files.Insert(1, slow);
        int before = OneByOne(files.Take(1), Matches, root, 1000).Matches.Count;
        static bool Matches(string line) => line == "slow"
            ? throw new RegexMatchTimeoutException() : line.Contains("needle", StringComparison.OrdinalIgnoreCase);

        Assert.False((await StewardFileSearch.RunAsync(files, Matches, root, before + 1, CancellationToken.None)).RegexTimedOut);
        Assert.True((await StewardFileSearch.RunAsync(files, Matches, root, before + 2, CancellationToken.None)).RegexTimedOut);
    }

    /// <summary>A pattern too slow for these files fails the search at its first file. The other readers stop as soon as
    /// one of them has seen it, so few of the files that wait are read for nothing.</summary>
    [Fact]
    public async Task AfterATimeout_TheOtherReadersTakeNoMoreFiles()
    {
        var files = Tree().Where(File.Exists).Where(f => new FileInfo(f).Length is > 0 and < 1_000_000).ToList();
        int asked = 0;
        bool Slow(string line)
        {
            Interlocked.Increment(ref asked);
            Thread.Sleep(50);
            throw new RegexMatchTimeoutException();
        }

        for (int i = 0; i < 10; i++)
        {
            asked = 0;
            Assert.True((await StewardFileSearch.RunAsync(files, Slow, root, 100, CancellationToken.None)).RegexTimedOut);
            // One file for each of the four readers, and the first file once more, alone.
            Assert.InRange(asked, 1, 5);
        }
    }

    [Fact]
    public async Task ATimeoutThatDoesNotComeBack_IsForgiven()
    {
        var files = Tree();
        static bool Needle(string line) => line.Contains("needle", StringComparison.OrdinalIgnoreCase);
        var threads = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
        using var second = new ManualResetEventSlim();
        int waited = 0, thrown = 0;
        bool Matches(string line)
        {
            threads[Environment.CurrentManagedThreadId] = true;
            // Only a search with a helper looks twice, so the first reader waits for one, and the timeout comes after.
            if (threads.Count > 1) second.Set();
            else if (Interlocked.Exchange(ref waited, 1) == 0) second.Wait(TimeSpan.FromSeconds(20));
            if (threads.Count > 1 && Interlocked.Exchange(ref thrown, 1) == 0) throw new RegexMatchTimeoutException();
            return Needle(line);
        }

        var found = await StewardFileSearch.RunAsync(files, Matches, root, 100_000, CancellationToken.None);

        Assert.Equal(1, thrown);
        Assert.False(found.RegexTimedOut);
        var expected = OneByOne(files, Needle, root, 100_000);
        Assert.Equal(expected.Matches, found.Matches);
        Assert.Equal((expected.Scanned, expected.Skipped), (found.FilesScanned, found.FilesSkipped));
    }

    [Fact]
    public async Task AFailedListing_FailsTheSearch_ButNotOneThatEndsBefore()
    {
        var files = Tree();
        IEnumerable<string> Listing()
        {
            foreach (string file in files.Take(3)) yield return file;
            throw new InvalidOperationException("listing");
        }
        static bool Needle(string line) => line.Contains("needle", StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => StewardFileSearch.RunAsync(Listing(), Needle, root, 100_000, CancellationToken.None));
        Assert.Single((await StewardFileSearch.RunAsync(Listing(), Needle, root, 1, CancellationToken.None)).Matches);
    }

    [Fact]
    public async Task ACancelledSearch_Stops_AndLeavesTheHelpersFree()
    {
        var files = Tree();
        for (int i = 0; i < 8; i++)
        {
            using var cts = new CancellationTokenSource();
            bool CancelsItself(string line)
            {
                if (line.EndsWith(" 30")) cts.Cancel();
                return false;
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StewardFileSearch.RunAsync(files, CancelsItself, root, 10, cts.Token));
        }

        // The first reader waits for a second one to turn up.
        var threads = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
        using var second = new ManualResetEventSlim();
        await StewardFileSearch.RunAsync(files, line =>
        {
            threads[Environment.CurrentManagedThreadId] = true;
            if (threads.Count > 1) second.Set(); else second.Wait(TimeSpan.FromSeconds(20));
            return false;
        }, root, 10, CancellationToken.None);
        Assert.InRange(threads.Count, 2, 200);
    }
}
