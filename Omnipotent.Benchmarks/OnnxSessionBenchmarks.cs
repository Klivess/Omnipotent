using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Ml.Encoders;
using Omnipotent.Services.OmniscienceV3.Ml.Vision;
using Omnipotent.Services.OmniscienceV3.Temporal;
using SkiaSharp;

namespace Omnipotent.Benchmarks;

/// <summary>
/// One real model on the session its service builds: 200 single inputs with a 20 ms pause after each, or batches of 16
/// back to back. The harness times the pause too, so the run also prints the wall time of the model calls alone, and the
/// process CPU time per call with the pause included, because that is where helper threads busy-wait. The digest is every
/// vector's bytes. Without the model files it does nothing and says so; it never downloads.
/// </summary>
public abstract class OnnxSessionBenchmark(bool batch) : IBenchmark
{
    protected const int BatchSize = 16;
    private const int PauseMs = 20;
    private readonly IncrementalHash vectors = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly List<double> walls = [];
    private TimeSpan cpuAtFirstWarmCall;
    private string? skipped;

    protected abstract string Model { get; }
    /// <summary>Why the model cannot be used here, or null.</summary>
    protected abstract string? Missing();
    /// <summary>Opens the model from files already on disk.</summary>
    protected abstract Task LoadAsync();
    protected abstract Task<float[][]> EmbedAsync(int iteration, int count);
    protected abstract void Close();

    protected virtual string Input => "text";
    public string Name => $"resources/onnx/{Model}-" + (batch ? "batch-16" : "single-20ms-gap");
    public string DataSize => Missing() is string why ? "SKIPPED: " + why
        : batch ? $"batches of {BatchSize} {Input}s, no pause" : $"one {Input} at a time, {PauseMs} ms pause after each";
    public int WarmIterations => skipped != null ? 1 : batch ? 40 : 200;

    public async Task SetupAsync(string workDirectory)
    {
        skipped = Missing();
        if (skipped == null)
        {
            try { await LoadAsync(); }
            catch (ModelFileRefusedException ex) { skipped = ex.Message; }
        }
        if (skipped != null) Console.WriteLine($"{Name} SKIPPED: {skipped}");
    }

    public async Task RunAsync(int iteration)
    {
        if (skipped != null) return;
        if (iteration == 1) cpuAtFirstWarmCall = ProcessCpu();
        long start = Stopwatch.GetTimestamp();
        float[][] result = await EmbedAsync(iteration, batch ? BatchSize : 1);
        if (iteration > 0) walls.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        foreach (float[] vector in result) vectors.AppendData(MemoryMarshal.AsBytes(vector.AsSpan()));
        if (!batch) await Task.Delay(PauseMs);
    }

    public Task<string> OutputDigestAsync()
    {
        if (skipped != null) return Task.FromResult("skipped");
        double cpu = (ProcessCpu() - cpuAtFirstWarmCall).TotalMilliseconds;
        double[] sorted = walls.Order().ToArray();
        Console.WriteLine($"{Name}: model call wall p50 {Harness.Percentile(sorted, 0.5):F3} ms, p95 {Harness.Percentile(sorted, 0.95):F3} ms;"
            + $" process CPU {cpu / sorted.Length:F3} ms per call, {cpu:F0} ms in all over {sorted.Length} calls");
        return Task.FromResult(Convert.ToHexString(vectors.GetHashAndReset())[..16]);
    }

    public Task CleanupAsync()
    {
        Close();
        vectors.Dispose();
        return Task.CompletedTask;
    }

    private static TimeSpan ProcessCpu()
    {
        using var process = Process.GetCurrentProcess();
        return process.TotalProcessorTime;
    }

    /// <summary>Chat-sized messages of 4 to 40 words, the same ones in every run.</summary>
    protected static string[] Texts(int iteration, int count)
    {
        string[] words = ["the", "server", "is", "still", "slow", "tonight", "can", "you", "check", "what", "happened", "to",
            "my", "order", "before", "we", "leave", "for", "harbour", "tomorrow", "morning", "because", "nobody", "answered",
            "phone", "yesterday", "and", "meeting", "moved", "again", "price", "looks", "wrong", "please", "send", "photos"];
        var random = new Random(1000 + iteration);
        return Enumerable.Range(0, count)
            .Select(_ => string.Join(' ', Enumerable.Range(0, random.Next(4, 41)).Select(_ => words[random.Next(words.Length)])))
            .ToArray();
    }

    /// <summary>A client that refuses every request: a benchmark never fetches a model.</summary>
    protected static HttpClient Offline() => new(new RefusingHandler());

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new ModelFileRefusedException("the model file on disk is not the pinned one, and a benchmark does not download it");
    }

    protected sealed class ModelFileRefusedException(string message) : Exception(message);
}

/// <summary>KliveRAG's embedder. Its files are looked for in OMNIPOTENT_BENCH_MINILM, then in this program's own SavedData,
/// then in the SavedData of any Omnipotent or Omnipotent.Tests build in a folder above this one.</summary>
public sealed class KliveRAGEmbedderSessionBenchmark(bool batch) : OnnxSessionBenchmark(batch)
{
    private ReplicaEmbedder? embedder;

    protected override string Model => "kliverag-minilm";

    protected override string? Missing() => Folder() != null ? null
        : "all-MiniLM-L6-v2.onnx and its vocab.txt are not on this PC; set OMNIPOTENT_BENCH_MINILM to the folder that holds them";

    private static string? Folder()
    {
        string relative = OmniPaths.GlobalPaths.OmniscienceReplicaModelsDirectory;
        var folders = new List<string>();
        if (Environment.GetEnvironmentVariable("OMNIPOTENT_BENCH_MINILM") is { Length: > 0 } chosen) folders.Add(Path.GetFullPath(chosen));
        folders.Add(OmniPaths.GetPath(relative));
        for (DirectoryInfo? above = new(AppContext.BaseDirectory); above != null; above = above.Parent)
            foreach (string project in new[] { "Omnipotent", "Omnipotent.Tests" })
                foreach (string build in new[] { "Release", "Debug" })
                    folders.Add(Path.Combine(above.FullName, project, "bin", build, "net9.0", relative));
        return folders.FirstOrDefault(f => File.Exists(Path.Combine(f, "all-MiniLM-L6-v2.onnx"))
            && File.Exists(Path.Combine(f, "all-MiniLM-L6-v2.vocab.txt")));
    }

    protected override async Task LoadAsync()
    {
        // The embedder takes its folder from this path once, in its constructor.
        string configured = OmniPaths.GlobalPaths.OmniscienceReplicaModelsDirectory;
        string folder = Folder()!;
        try
        {
            OmniPaths.GlobalPaths.OmniscienceReplicaModelsDirectory = folder;
            embedder = new ReplicaEmbedder(Offline());
        }
        finally { OmniPaths.GlobalPaths.OmniscienceReplicaModelsDirectory = configured; }
        await embedder.EnsureReadyAsync(CancellationToken.None);
    }

    protected override Task<float[][]> EmbedAsync(int iteration, int count)
        => embedder!.EmbedBatchAsync(Texts(iteration, count), CancellationToken.None);

    protected override void Close() => embedder?.Dispose();
}

/// <summary>A model of Omniscience's hub, from the folder its opt-in model tests fill (OMNISCIENCE_MODEL_CACHE, or
/// omniscience-v3-test-models in the local application data), on two threads as both services default to.</summary>
public abstract class OmniscienceSessionBenchmark(bool batch) : OnnxSessionBenchmark(batch)
{
    protected const int Threads = 2;

    protected abstract IReadOnlyList<ModelArtifact> Files { get; }

    private static string Folder => Environment.GetEnvironmentVariable("OMNISCIENCE_MODEL_CACHE")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "omniscience-v3-test-models");

    // The hub creates its folder, so it is only made once the folder is known to be there.
    private static ModelHub Hub() => new(Folder, Offline(), SystemClock.Instance, _ => { });

    protected override string? Missing()
    {
        if (!Directory.Exists(Folder)) return $"there is no model folder {Folder}; set OMNISCIENCE_MODEL_CACHE to the one that holds them";
        ModelHub hub = Hub();
        ModelArtifact? absent = Files.FirstOrDefault(f => !File.Exists(hub.LocalPath(f)));
        return absent == null ? null : $"{hub.LocalPath(absent)} is not on this PC";
    }

    protected override async Task LoadAsync()
    {
        ModelHub hub = Hub();
        // The hub deletes a file that fails its check before fetching it again, so check first: nothing here is ours to delete.
        foreach (ModelArtifact file in Files)
            if (!string.Equals(await ModelHub.HashFileAsync(hub.LocalPath(file)), file.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new ModelFileRefusedException($"{hub.LocalPath(file)} is not the pinned file");
        await OpenAsync(hub, new OnnxRuntimeHost(Threads, preferDirectML: false, _ => { }));
    }

    protected abstract Task OpenAsync(ModelHub hub, OnnxRuntimeHost host);
}

/// <summary>Omniscience's shared text encoder, the default int8 build.</summary>
public sealed class OmniscienceTextSessionBenchmark(bool batch) : OmniscienceSessionBenchmark(batch)
{
    private OnnxRuntimeHost? host;
    private E5TextEncoder? encoder;

    protected override string Model => "omniscience-e5";
    protected override IReadOnlyList<ModelArtifact> Files => [EncoderCatalog.Int8.Graph, EncoderCatalog.Int8.SentencePiece];

    protected override async Task OpenAsync(ModelHub hub, OnnxRuntimeHost onnx)
    {
        host = onnx;
        encoder = await E5TextEncoder.CreateAsync(hub, onnx, EncoderCatalog.Int8);
    }

    protected override Task<float[][]> EmbedAsync(int iteration, int count)
        => encoder!.EmbedAsync(Texts(iteration, count), CancellationToken.None);

    protected override void Close() => host?.Dispose();
}

/// <summary>Omniscience's picture model, one picture per run as its backlog of jobs does, with the pause between them.
/// The timed call includes scaling the picture.</summary>
public sealed class OmnisciencePictureSessionBenchmark() : OmniscienceSessionBenchmark(batch: false)
{
    private readonly List<SKBitmap> pictures = [];
    private ClipEncoder? clip;

    protected override string Model => "omniscience-clip-picture";
    protected override string Input => "picture";
    protected override IReadOnlyList<ModelArtifact> Files => ClipCatalog.All;

    protected override async Task OpenAsync(ModelHub hub, OnnxRuntimeHost onnx)
    {
        clip = new ClipEncoder(hub, onnx, ownsHost: true);
        for (int i = 0; i < 8; i++)
        {
            var picture = new SKBitmap(640, 480, SKColorType.Rgba8888, SKAlphaType.Premul);
            pictures.Add(picture);
            using var canvas = new SKCanvas(picture);
            using var paint = new SKPaint { Color = new SKColor((byte)(30 * i), (byte)(255 - 30 * i), 90) };
            canvas.Clear(new SKColor(90, (byte)(25 * i), (byte)(200 - 20 * i)));
            canvas.DrawRect(new SKRect(40 * i, 60, 40 * i + 260, 400), paint);
        }
        await clip.EmbedTextsAsync(["load both towers"], CancellationToken.None);
    }

    protected override Task<float[][]> EmbedAsync(int iteration, int count)
        => clip!.EmbedImagesAsync([pictures[iteration % pictures.Count]], CancellationToken.None);

    protected override void Close()
    {
        clip?.Dispose();
        foreach (SKBitmap picture in pictures) picture.Dispose();
    }
}
