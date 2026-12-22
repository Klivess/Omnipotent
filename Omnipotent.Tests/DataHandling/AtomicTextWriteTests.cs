using System.Reflection;
using System.Text;
using Omnipotent.Data_Handling;

namespace Omnipotent.Tests.DataHandling;

/// <summary>A saved file must hold the bytes the StreamWriter it replaced would have written.</summary>
public class AtomicTextWriteTests
{
    private const int Block = 1024 * 1024 / 3 - 1; // characters encoded at a time

    public static TheoryData<string, string> Texts()
    {
        string pair = char.ConvertFromUtf32(0x1F600);
        string high = ((char)0xD83D).ToString(), low = ((char)0xDE00).ToString();
        string euro = ((char)0x20AC).ToString();
        return new TheoryData<string, string>
        {
            { "empty", "" },
            { "one character", "x" },
            { "json", "{\"a\":1,\"b\":\"line\\nline\"}\r\n" },
            { "byte order mark in the text", (char)0xFEFF + "abc" },
            { "exactly one block", new string('a', Block) },
            { "one past a block", new string('a', Block + 1) },
            { "pair split between blocks", new string('a', Block - 1) + pair + "tail" },
            { "widest text over several blocks", string.Concat(Enumerable.Repeat(euro, Block * 2 + 7)) },
            { "lone high surrogate at the end", "abc" + high },
            { "lone high surrogate at the end of a block", new string('a', Block - 1) + high + "b" },
            { "lone high surrogate ending the last full block", new string('a', Block - 1) + high },
            { "lone low surrogate opening a block", new string('a', Block) + low + "b" },
            { "above the durable threshold", string.Concat(Enumerable.Repeat("0123456789" + pair, 400_000)) },
        };
    }

    private static byte[] OldWriter(string content)
    {
        using var stream = new MemoryStream();
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024 * 1024, leaveOpen: true))
        {
            writer.Write(content);
            writer.Flush();
        }
        return stream.ToArray();
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task SavedFile_HoldsTheSameBytesAsBefore(string description, string content)
    {
        string directory = Path.Combine(Path.GetTempPath(), "atomic-text-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var files = new DataUtil();
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        await Task.Run(() => typeof(DataUtil).GetMethod("ServiceMain", hidden)!.Invoke(files, null));
        var stop = (CancellationTokenSource)typeof(DataUtil).GetField("cancellationToken", hidden)!.GetValue(files)!;
        try
        {
            string path = Path.Combine(directory, "state.json");
            // A longer file is already there, so a short save must not leave its tail behind.
            await File.WriteAllTextAsync(path, new string('z', 5000));
            await files.WriteToFile(path, content);
            byte[] saved = await File.ReadAllBytesAsync(path);
            Assert.True(OldWriter(content).AsSpan().SequenceEqual(saved), description);
            Assert.Equal(new[] { path }, Directory.GetFiles(directory)); // no temp file left
        }
        finally
        {
            stop.Cancel();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SmallText_DoesNotAllocateAMegabyteBuffer()
    {
        string content = new('a', 4096);
        await DataUtil.EncodeToAsync(Stream.Null, content, default); // first use fills the pool
        long before = GC.GetAllocatedBytesForCurrentThread();
        Task write = DataUtil.EncodeToAsync(Stream.Null, content, default);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await write;
        Assert.InRange(allocated, 0, 64 * 1024);
    }

    [Theory]
    [InlineData("")]
    [InlineData("text")]
    public async Task CancelledSave_WritesNothing(string content)
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DataUtil.EncodeToAsync(stream, content, new CancellationToken(canceled: true)));
        Assert.Equal(0, stream.Length);
    }
}
