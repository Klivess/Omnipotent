using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Ingest.Media;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Ml.Vision;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using SkiaSharp;

namespace Omnipotent.Benchmarks;

/// <summary>A runtime with nothing running by itself: a benchmark calls one job of one module.</summary>
internal static class QuietRuntime
{
    private sealed class NoLlm : ILlmClient
    {
        public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) => throw new InvalidOperationException("No LLM in a benchmark.");
        public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) => Task.FromResult(new ModelContextInfo("none", "none", 64_000, 4_096, "bench", null, 0, null));
        public void EndSession(string sessionKey) { }
    }

    public static Task<V3Runtime> StartAsync(string directory, IClock clock, params IIntelModule[] modules) => V3Runtime.StartAsync(new V3RuntimeOptions
    {
        Paths = new StorePaths(Path.Combine(directory, "v3")), Clock = clock, LlmClient = new NoLlm(), Log = _ => { }, LogError = (_, _) => { },
        Kernel = new KernelOptions { StartWorkers = false, StartLoop = false }, Modules = modules,
    });

    public static Task<string?> RunJobAsync(V3Runtime runtime, IClock clock, string moduleId, string kind)
    {
        var job = new JobRecord(1, moduleId, kind, null, null, null, 200, Lane.Io, JobStates.Leased, 1, 2, 0, "bench", null, null, null, null, null, null, clock.NowMs, clock.NowMs, null, null, null);
        return runtime.Host.Resolve(moduleId, kind)!(new JobContext(job, clock, CancellationToken.None, _ => Task.FromResult(true)));
    }
}

/// <summary>One media sweep over an archive in which everything is done: the walk that repeats every ten to thirty minutes for good.</summary>
public abstract class MediaSweepBenchmark : IBenchmark
{
    protected const int Rows = 100_000;
    protected const string ImageModel = "bench.1";
    private readonly FixedClock clock = new(1_760_000_000_000);
    private readonly HashSet<string> results = new();
    protected V3Runtime Runtime = null!;

    public abstract string Name { get; }
    public string DataSize => $"{Rows:N0} attachments, {Images}, all done";
    protected virtual string Images => "four in five images";
    /// <summary>Which rows n(i) are images.</summary>
    protected virtual string IsImage => "i % 5 <> 4";
    public int WarmIterations => 10;
    protected abstract string ModuleId { get; }
    protected virtual IIntelModule[] Modules => new IIntelModule[] { new MediaModule() };
    /// <summary>Marks every image as done for the module that is measured.</summary>
    protected abstract Task SettleAsync();

    protected const string Numbers = "WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 99999)";
    /// <summary>Ids are not in the order the rows were added, as after a backfill.</summary>
    protected const string AttachmentId = "printf('discord:%019d#0', 1000000000000000000 + (i * 7919 % 100000) * 4096)";

    public async Task SetupAsync(string workDirectory)
    {
        Runtime = await QuietRuntime.StartAsync(workDirectory, clock, Modules);
        await Runtime.Stores.Corpus.WriteAsync((c, tx) =>
        {
            c.Exec(tx, $"""
                {Numbers}
                INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                    first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                SELECT 'discord:m' || i, 'discord', 'm' || i, 'discord:c' || (i % 200), 'discord:u' || (i % 500), i, 0, i, 1, printf('%.*c', 150, 'x'), 'live', 'bench', 0, i, i FROM n
                """);
            c.Exec(tx, $"""
                {Numbers}
                INSERT INTO attachments(attachment_id, message_id, idx, filename, mime, media_kind, size_bytes, source_url, cas_sha256, download_state, created_at_ms)
                SELECT {AttachmentId}, 'discord:m' || i, 0, 'picture.png', 'image/png', CASE WHEN {IsImage} THEN 'image' ELSE 'file' END, 1000, printf('%.*c', 250, 'u'), printf('%064d', i), 'done', i FROM n
                """);
        });
        await SettleAsync();
    }

    public async Task RunAsync(int iteration) => results.Add(await QuietRuntime.RunJobAsync(Runtime, clock, ModuleId, "sweep") ?? "");

    public Task<string> OutputDigestAsync()
    {
        using var c = Runtime.Stores.Intel.OpenRead();
        return Task.FromResult(string.Join(";", results) + " jobs " + c.Scalar<long>(null, "SELECT COUNT(*) FROM jobs WHERE module_id=$m", ("$m", ModuleId)));
    }

    public async Task CleanupAsync() => await Runtime.DisposeAsync();
}

/// <summary>Visual search: every image has its 512-dimension vector.</summary>
public class MediaVisualSweepBenchmark : MediaSweepBenchmark
{
    private sealed class Embedder : IImageTextEmbedder
    {
        public string ModelVersion => ImageModel;
        public Task<float[][]> EmbedImagesAsync(IReadOnlyList<SKBitmap> images, CancellationToken ct) => throw new NotSupportedException();
        public Task<float[][]> EmbedTextsAsync(IReadOnlyList<string> texts, CancellationToken ct) => throw new NotSupportedException();
    }

    public override string Name => "data/v3-media/sweep-all-done-visual";
    protected override string ModuleId => MediaVisualModule.ModuleId;
    protected override IIntelModule[] Modules => new IIntelModule[] { new MediaModule(), new MediaVisualModule(new Embedder()) };
    protected override Task SettleAsync() => Runtime.Stores.Vectors.WriteAsync((c, tx) =>
    {
        c.Exec(tx, $"""
            {Numbers}
            INSERT INTO vectors(space, item_id, model, dims, quant, scale, vec, partition_key, source_version, created_at_ms)
            SELECT 'image', {AttachmentId}, '{ImageModel}', 512, 'i8', 0.01, zeroblob(512), 'ivf1:0', 1, 0 FROM n WHERE {IsImage}
            """);
        // Filed already, so that the sweep finds no index work either.
        c.Exec(tx, "INSERT INTO vector_ivf(space, model, version, state, lists, dims, centroids, trained_on, trained_at_ms) VALUES('image',$m,1,'active',1,512,$c,$n,0)",
            ("$m", ImageModel), ("$c", new byte[512 * 4]), ("$n", (long)Rows));
    });
}

/// <summary>The same where one attachment in a hundred is an image.</summary>
public sealed class MediaVisualFewImagesSweepBenchmark : MediaVisualSweepBenchmark
{
    public override string Name => "data/v3-media/sweep-all-done-visual-few-images";
    protected override string Images => "one in a hundred an image";
    protected override string IsImage => "i % 100 = 0";
}
