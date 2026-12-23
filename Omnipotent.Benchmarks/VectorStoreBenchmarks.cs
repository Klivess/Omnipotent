using System.Text;
using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>vectors.db with one million filed message vectors (the live corpus has about 5.7 million messages).</summary>
public abstract class VectorStoreBenchmark : IBenchmark
{
    protected const string Space = "message", Model = "m";
    private const int Rows = 1_000_000, Lists = 1_000, Dims = 48;
    private OmniscienceStores stores = null!;
    protected VectorStore Vectors = null!;

    public abstract string Name { get; }
    public string DataSize => $"{Rows:N0} vectors in {Lists:N0} lists, {Unfiled:N0} unfiled";
    public virtual int WarmIterations => 20;
    protected virtual int Unfiled => 0;

    public async Task SetupAsync(string workDirectory)
    {
        var clock = new FixedClock(1_700_000_000_000);
        stores = await OmniscienceStores.OpenAsync(new StorePaths(workDirectory), clock);
        Vectors = new VectorStore(stores.Vectors, clock);
        await Vectors.InitializeAsync();
        await stores.Vectors.WriteAsync((c, tx) =>
        {
            c.Exec(tx, $"""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {Rows - 1})
                INSERT INTO vectors(space, item_id, model, dims, quant, scale, vec, partition_key, source_version, created_at_ms)
                SELECT '{Space}', printf('discord:%019d', 1000000000000000000 + i), '{Model}', {Dims}, 'i8', 0.01, zeroblob({Dims}),
                       CASE WHEN i >= {Rows - Unfiled} THEN NULL ELSE 'ivf1:' || (i * 7919 % {Lists}) END, 1, 0 FROM n
                """);
            c.Exec(tx, "INSERT INTO vector_ivf(space, model, version, state, lists, dims, centroids, trained_on, trained_at_ms) VALUES($s,$m,1,'active',2,$d,$c,$n,0)",
                ("$s", Space), ("$m", Model), ("$d", Dims), ("$c", VectorMath.ToBytes(new float[Dims * 2])), ("$n", (long)Rows));
        });
    }

    public abstract Task RunAsync(int iteration);
    public abstract Task<string> OutputDigestAsync();
    public async Task CleanupAsync() => await stores.DisposeAsync();
}

/// <summary>The question asked every 30 seconds of a caught-up engine: is there index work to do?</summary>
public sealed class VectorIndexDueBenchmark : VectorStoreBenchmark
{
    private readonly HashSet<bool> answers = new();
    public override string Name => "data/v3-vectors/index-due-idle";
    public override Task RunAsync(int iteration) { answers.Add(Vectors.IndexDue(Space, Model, 50_000)); return Task.CompletedTask; }
    public override Task<string> OutputDigestAsync() => Task.FromResult(string.Join(",", answers) + " " + Vectors.Status(Space, Model));
}

/// <summary>Filing a few rows when the rest of a large space is already filed: the tail of every rebuild.</summary>
public sealed class VectorReassignBenchmark : VectorStoreBenchmark
{
    private int moved;
    public override string Name => "data/v3-vectors/reassign-step-at-the-end";
    public override int WarmIterations => 15;
    protected override int Unfiled => 2_000;
    public override async Task RunAsync(int iteration) => moved += await Vectors.ReassignStepAsync(Space, Model, 100);
    public override Task<string> OutputDigestAsync() => Task.FromResult($"{moved} moved, {Vectors.Status(Space, Model)!.UnassignedOrStale} left");
}
