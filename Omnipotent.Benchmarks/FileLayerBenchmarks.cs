using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Benchmarks;

/// <summary>The shared file queue, hosted the way the live service is: its loop started off the caller's context.</summary>
public abstract class FileLayerBenchmark : IBenchmark
{
    protected DataUtil Files = null!;
    protected string Work = "";
    private CancellationTokenSource stop = null!;

    public abstract string Name { get; }
    public abstract string DataSize { get; }
    public virtual int WarmIterations => 200;

    public virtual async Task SetupAsync(string workDirectory)
    {
        Work = workDirectory;
        Files = new DataUtil();
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        await Task.Run(() => typeof(DataUtil).GetMethod("ServiceMain", hidden)!.Invoke(Files, null));
        stop = (CancellationTokenSource)typeof(DataUtil).GetField("cancellationToken", hidden)!.GetValue(Files)!;
    }

    public abstract Task RunAsync(int iteration);

    public virtual Task<string> OutputDigestAsync()
    {
        using var all = new MemoryStream();
        foreach (string file in Directory.GetFiles(Work).Order(StringComparer.Ordinal)) all.Write(File.ReadAllBytes(file));
        return Task.FromResult(Harness.Digest(all.ToArray()));
    }

    public Task CleanupAsync()
    {
        stop.Cancel();
        return Task.CompletedTask;
    }

    protected static string Payload(int bytes, int seed)
        => JsonConvert.SerializeObject(new { seed, text = new string((char)('a' + seed % 26), bytes) });
}

public sealed class FileReadBenchmark(int bytes) : FileLayerBenchmark
{
    public override string Name => $"data/files/read-{bytes / 1024}KB";
    public override string DataSize => $"one {bytes / 1024} KB file, read repeatedly";

    public override async Task SetupAsync(string workDirectory)
    {
        await base.SetupAsync(workDirectory);
        await File.WriteAllTextAsync(Path.Combine(Work, "a.json"), Payload(bytes, 1));
    }

    public override async Task RunAsync(int iteration) => await Files.ReadDataFromFile(Path.Combine(Work, "a.json"));
}

public sealed class FileWriteBenchmark : FileLayerBenchmark
{
    public override string Name => "data/files/write-4KB";
    public override string DataSize => "4 KB durable replace of one file";
    public override Task RunAsync(int iteration) => Files.WriteToFile(Path.Combine(Work, "a.json"), Payload(4096, iteration));
}

/// <summary>Many callers saving the same state file at once, as busy services do.</summary>
public sealed class FileWriteBurstBenchmark : FileLayerBenchmark
{
    public override string Name => "data/files/write-burst-50";
    public override string DataSize => "50 concurrent 4 KB replaces of one file";
    public override int WarmIterations => 20;
    public override Task RunAsync(int iteration) => Task.WhenAll(Enumerable.Range(0, 50)
        .Select(i => Files.WriteToFile(Path.Combine(Work, "a.json"), Payload(4096, i))));
}
