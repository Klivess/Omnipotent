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
