using System.Diagnostics;
using System.Text;
using FFMpegCore;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveCloud;

namespace Omnipotent.Benchmarks;

/// <summary>
/// Thumbnails with a stand-in for ffmpeg: a small program, compiled at setup, that waits 150 ms and then
/// writes a fixed picture, or says the input is invalid when it starts with "bad". The number of times it
/// was started goes to stderr, not into the digest: that is what a change may lower.
/// </summary>
public abstract class CloudPreviewBenchmark : IBenchmark
{
    private const string FakeFfmpeg = """
        using System; using System.IO; using System.Threading;
        static class P {
            static int Main(string[] a) {
                if (Array.IndexOf(a, "-version") >= 0) return 0;
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Guid.NewGuid().ToString("N") + ".run"), "");
                Thread.Sleep(150);
                string input = a[Array.IndexOf(a, "-i") + 1], output = null;
                foreach (string s in a) if (!s.StartsWith("-")) output = s;
                if (File.ReadAllText(input).StartsWith("bad")) {
                    Console.Error.WriteLine("Error opening input: Invalid data found when processing input");
                    return 1;
                }
                File.WriteAllText(output, "picture");
                return 0;
            }
        }
        """;

    protected readonly KliveCloud Cloud = new();
    private readonly string area = "bench-" + Guid.NewGuid().ToString("N");
    private readonly StringBuilder output = new();
    private string binaries = "", storage = "", thumbnails = "";

    public abstract string Name { get; }
    public abstract string DataSize { get; }
    public abstract int WarmIterations { get; }
    protected abstract void AddPhotos();
    public abstract Task RunAsync(int iteration);

    public async Task SetupAsync(string workDirectory)
    {
        binaries = Path.Combine(workDirectory, "ffmpeg");
        Directory.CreateDirectory(binaries);
        string source = Path.Combine(binaries, "fake.cs");
        File.WriteAllText(source, FakeFfmpeg);
        string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using (var csc = Process.Start(new ProcessStartInfo(compiler, $"/nologo \"/out:{Path.Combine(binaries, "ffmpeg.exe")}\" \"{source}\"") { UseShellExecute = false })!)
        {
            await csc.WaitForExitAsync();
            if (csc.ExitCode != 0) throw new InvalidOperationException("The stand-in for ffmpeg did not compile.");
        }
        GlobalFFOptions.Configure(new FFOptions { BinaryFolder = binaries, WorkingDirectory = workDirectory });

        storage = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudStorageDirectory), area);
        thumbnails = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudThumbnailsDirectory);
        Directory.CreateDirectory(storage);
        Directory.CreateDirectory(thumbnails);
        AddPhotos();
    }

    protected CloudItem Photo(int i, string content)
    {
        string name = i + ".jpg";
        File.WriteAllText(Path.Combine(storage, name), content);
        return new CloudItem
        {
            ItemID = area + i, Name = name, RelativePath = Path.Combine(area, name), ParentFolderID = "",
            ItemType = CloudItem.CloudItemType.File, FileSizeBytes = content.Length,
        };
    }

    protected void Note(byte[]? preview) => output.Append(preview == null ? "none" : Encoding.UTF8.GetString(preview)).Append('\n');

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(output.ToString())));

    public Task CleanupAsync()
    {
        if (Directory.Exists(binaries)) Console.Error.WriteLine($"{Name}: ffmpeg started {Directory.GetFiles(binaries, "*.run").Length} times");
        try { Directory.Delete(storage, true); } catch (IOException) { }
        if (Directory.Exists(thumbnails)) foreach (string file in Directory.GetFiles(thumbnails, area + "*")) File.Delete(file);
        return Task.CompletedTask;
    }
}

/// <summary>The first view (cold) and every later one (warm) of a photo ffmpeg can't read.</summary>
public sealed class CloudUnreadablePreviewBenchmark : CloudPreviewBenchmark
{
    private CloudItem photo = null!;

    public override string Name => "cloud/preview/unreadable-again";
    public override string DataSize => "one unreadable photo viewed 21 times, 150 ms stand-in for ffmpeg";
    public override int WarmIterations => 20;
    protected override void AddPhotos() => photo = Photo(0, "bad");
    public override async Task RunAsync(int iteration) => Note((await Cloud.GetPreviewAsync(photo, 320, 320)).Data);
}

/// <summary>Eight simultaneous views of a photo that has no thumbnail yet; a new photo each time.</summary>
public sealed class CloudSharedPreviewBenchmark : CloudPreviewBenchmark
{
    private CloudItem[] photos = null!;

    public override string Name => "cloud/preview/eight-views-of-a-new-one";
    public override string DataSize => "8 simultaneous views of one new photo, 150 ms stand-in for ffmpeg";
    public override int WarmIterations => 20;
    protected override void AddPhotos() => photos = Enumerable.Range(0, WarmIterations + 1).Select(i => Photo(i, "good")).ToArray();

    public override async Task RunAsync(int iteration)
    {
        foreach (var view in await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Cloud.GetPreviewAsync(photos[iteration], 320, 320)))))
            Note(view.Data);
    }
}

/// <summary>A batch of small uploads as the page sends them, three at a time, each saved into a large index on disk.</summary>
public sealed class CloudUploadBatchBenchmark : FileLayerBenchmark, IBenchmark
{
    private const int Items = 20_000, Uploads = 30, AtOnce = 3;
    private readonly KliveCloud cloud = new();
    private readonly string area = "bench-" + Guid.NewGuid().ToString("N");
    private readonly byte[] body = new byte[64 * 1024];
    private string index = "", storage = "";
    private int saves;

    public override string Name => "cloud/upload/thirty-three-at-a-time";
    public override string DataSize => "30 uploads of 64 KB, 3 at a time, into an index of 20,000 items";
    public override int WarmIterations => 5;

    public override async Task SetupAsync(string workDirectory)
    {
        await base.SetupAsync(workDirectory);
        index = Path.Combine(Work, "cloud_metadata.json");
        storage = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudStorageDirectory), area);
        Directory.CreateDirectory(storage);
        cloud.PersistForTests = (_, json) =>
        {
            Interlocked.Increment(ref saves);
            return Files.WriteToFile(index, json);
        };
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var items = new List<CloudItem>
        {
            new() { ItemID = area, Name = area, RelativePath = area, ParentFolderID = "", ItemType = CloudItem.CloudItemType.Folder },
        };
        for (int i = 0; i < Items; i++)
        {
            items.Add(new CloudItem
            {
                ItemID = "bench" + i, Name = $"IMG_{i:00000}.jpg", RelativePath = Path.Combine("Photos", (i / 200).ToString(), $"IMG_{i:00000}.jpg"),
                ParentFolderID = "folder" + i / 200, CreatedDate = at, ModifiedDate = at, CreatedByUserID = "bench",
                ItemType = CloudItem.CloudItemType.File, FileSizeBytes = 4_000_000 + i,
                Access = new CloudAccess { Entries = { new CloudAccessEntry { ProfileId = "bench", Level = CloudAccessLevel.Editor, AddedById = "bench", AddedUtc = at } } },
            });
        }
        cloud.SetItemsForTests(items);
    }

    public override Task RunAsync(int iteration)
    {
        int next = -1;
        return Task.WhenAll(Enumerable.Range(0, AtOnce).Select(_ => Task.Run(async () =>
        {
            for (int i = Interlocked.Increment(ref next); i < Uploads; i = Interlocked.Increment(ref next))
                await cloud.UploadFileFromStream($"upload-{iteration}-{i}.bin", new MemoryStream(body), body.Length, area, "bench");
        })));
    }

    /// <summary>The names and sizes in the index on disk; ids and times differ from run to run.</summary>
    public override async Task<string> OutputDigestAsync()
    {
        var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<CloudItem>>(await File.ReadAllTextAsync(index))!;
        var lines = saved.Where(i => i.Name != area).Select(i => i.Name + " " + i.FileSizeBytes).Order(StringComparer.Ordinal);
        return Harness.Digest(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
    }

    public new async Task CleanupAsync()
    {
        Console.Error.WriteLine($"{Name}: {saves} index saves for {(WarmIterations + 1) * Uploads} uploads");
        await base.CleanupAsync();
        try { Directory.Delete(storage, true); } catch (IOException) { }
    }
}
