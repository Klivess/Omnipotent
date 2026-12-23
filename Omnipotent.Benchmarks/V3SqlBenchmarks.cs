using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Knowledge;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Knowledge.Entities;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Ml.Encoders;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>The hourly clean-up of the kept model texts, when nothing is old or over the cap.</summary>
public sealed class LlmContentPruneBenchmark : IBenchmark
{
    private const int Rows = 4_000;
    private string path = "";
    private LlmContentStore store = null!;

    public string Name => "data/llm-content/prune-under-cap";
    public string DataSize => $"{Rows:N0} calls of 64 KB kept";
    public int WarmIterations => 20;

    public Task SetupAsync(string workDirectory)
    {
        path = Path.Combine(workDirectory, "content.db");
        store = new LlmContentStore(path);
        using var c = new SqliteConnection("Data Source=" + path);
        c.Open();
        c.Exec(null, $"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {Rows})
            INSERT INTO content(id, ts, service, lane, request, response, request_chars, response_chars, stored_bytes)
            SELECT i, $now - i, 'Demiurge', 'commander', randomblob(60000), randomblob(4000), 1, 1, 64000 FROM n
            """, ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return Task.CompletedTask;
    }

    public Task RunAsync(int iteration) { store.Prune(); return Task.CompletedTask; }

    public Task<string> OutputDigestAsync()
    {
        using var c = new SqliteConnection("Data Source=" + path);
        c.Open();
        return Task.FromResult(c.Scalar<long>(null, "SELECT COUNT(*) FROM content") + " kept");
    }

    public Task CleanupAsync() { SqliteConnection.ClearAllPools(); return Task.CompletedTask; }
}

/// <summary>An Omniscience v3 engine with no workers and no model behind it.</summary>
public abstract class V3EngineBenchmark : IBenchmark
{
    protected const long Now = 1_760_000_000_000;
    protected readonly FixedClock Clock = new(Now);
    protected V3Runtime Engine = null!;

    public abstract string Name { get; }
    public abstract string DataSize { get; }
    public abstract int WarmIterations { get; }
    protected abstract IReadOnlyList<IIntelModule> Modules { get; }
    protected abstract Task SeedAsync();
    public abstract Task RunAsync(int iteration);
    public abstract Task<string> OutputDigestAsync();

    public async Task SetupAsync(string workDirectory)
    {
        Engine = await V3Runtime.StartAsync(new V3RuntimeOptions
        {
            Paths = new StorePaths(workDirectory), Clock = Clock, LlmClient = new NoModel(), Log = _ => { }, LogError = (_, _) => { },
            Kernel = new KernelOptions { StartWorkers = false, StartLoop = false }, Modules = Modules,
        });
        await SeedAsync();
    }

    public async Task CleanupAsync() => await Engine.DisposeAsync();

    private sealed class NoModel : ILlmClient
    {
        public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) => throw new NotSupportedException();
        public void EndSession(string sessionKey) { }
    }
}

/// <summary>The rollups drain that runs every 30 seconds, with nothing to do and a week of rebuilt cells announced.</summary>
public sealed class RollupIdleDrainBenchmark : V3EngineBenchmark
{
    private const int Changes = 1_000_000;
    private readonly RollupModule rollups = new();

    public override string Name => "data/v3-rollups/idle-drain";
    public override string DataSize => $"{Changes:N0} rollup changes of the last week";
    public override int WarmIterations => 20;
    protected override IReadOnlyList<IIntelModule> Modules => new IIntelModule[] { new ClassificationModule(), rollups };

    protected override Task SeedAsync() => Engine.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, $"""
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {Changes})
        INSERT INTO rollup_changes(subject_kind, subject_id, day, at_ms) SELECT 'person', 'person-' || (i % 40000), '2025-10-01', {Now} - 600000000 + i * 600 FROM n
        """));

    public override Task RunAsync(int iteration) => rollups.ExecuteAsync(new JobContext(
        new JobRecord(1, RollupModule.ModuleId, "drain", "stream", "changes", null, 100, Lane.Cpu, JobStates.Leased, 1, 5, 0, "bench", null, null, null, null, null, null, Now, Now, null, null, null),
        Clock, CancellationToken.None, _ => Task.FromResult(true)));

    public override Task<string> OutputDigestAsync()
    {
        using var c = Engine.Stores.Intel.OpenRead();
        return Task.FromResult(c.Scalar<long>(null, "SELECT COUNT(*) FROM rollup_changes") + " changes kept");
    }
}
