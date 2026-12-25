using System.Text;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.Demiurge;

/// <summary>A stimulus journal rewritten in one piece has the bytes it had when it was written in small ones.</summary>
public sealed class StimulusJournalRewriteTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("stimulus-journal").FullName;
    private string Journal => Path.Combine(folder, "s__h.queue.jsonl");

    public void Dispose()
    {
        try { Directory.Delete(folder, recursive: true); } catch { }
    }

    private static byte[] OldBytes(IEnumerable<string> lines)
    {
        using var stream = new MemoryStream();
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true))
            foreach (string line in lines) writer.WriteLine(line);
        return stream.ToArray();
    }

    private static readonly string[][] Texts =
    {
        Array.Empty<string>(),
        new[] { "" },
        new[] { "{\"a\":1}", "", "torn {\"b\"" },
        new[] { "h\u00e9llo \u20ac \U0001F600", "lone \ud83d", "\ude00 lone" },
        // Longer than every buffer, with characters of several bytes across their edges.
        new[] { new string('x', 4095) + "\U0001F600", string.Concat(Enumerable.Repeat("\u20ac\U0001F600a", 20_000)), "end" },
    };

    // One test for all of them: a lone surrogate would not survive as a test parameter.
    [Fact]
    public void TheBytesAreTheSame()
    {
        foreach (string[] lines in Texts)
        {
            File.WriteAllText(Journal, "older and longer than some of the new texts");
            StimulusQueue.RewriteDurablyLocked(Journal, lines);
            Assert.Equal(OldBytes(lines), File.ReadAllBytes(Journal));
            Assert.Equal(Journal, Assert.Single(Directory.GetFiles(folder)));
        }
    }

    [Fact]
    public void WhenTheJournalCannotBeReplaced_ItKeepsWhatItHad()
    {
        File.WriteAllText(Journal, "kept");
        using (new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var thrown = Record.Exception(() => StimulusQueue.RewriteDurablyLocked(Journal, new[] { "new" }));
            Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.ToString() ?? "nothing thrown");
        }
        Assert.Equal("kept", File.ReadAllText(Journal));
        Assert.Equal(Journal, Assert.Single(Directory.GetFiles(folder)));
    }
}
