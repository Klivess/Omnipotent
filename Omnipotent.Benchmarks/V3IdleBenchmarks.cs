using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>v3's queue as it stands after months: a million finished jobs, and a few hundred that wait for a later time.</summary>
internal static class V3IdleData
{
    public const int Modules = 28, Finished = 1_000_000, DelayedPerModuleAndLane = 5;
    public const string Size = "28 modules, 1,000,000 finished jobs, 700 jobs waiting for a later time";

    public static string ModuleId(int i) => $"module.m{i:00}";

    public static async Task<OmniscienceStores> OpenAsync(string workDirectory, IClock clock)
    {
        var stores = await OmniscienceStores.OpenAsync(new StorePaths(workDirectory), clock);
        var queue = new JobQueue(stores.Intel, clock);
        long now = clock.NowMs;
        await stores.Intel.WriteAsync((c, tx) =>
        {
            // The counters are filled in one go below, not a million times by the trigger.
            string trigger = c.Scalar<string>(tx, "SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_jobs_count_insert'")!;
            c.Exec(tx, "DROP TRIGGER trg_jobs_count_insert");
            c.Exec(tx, $"""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {Finished - 1})
                INSERT INTO jobs(module_id, kind, priority, lane, state, attempts, max_attempts, not_before_ms, created_at_ms, started_at_ms, finished_at_ms)
                SELECT printf('module.m%02d', i % {Modules}), 'kind-' || (i % 3), 100,
                    CASE i % 5 WHEN 0 THEN 'Cpu' WHEN 1 THEN 'Io' WHEN 2 THEN 'LlmBackground' WHEN 3 THEN 'LlmInteractive' ELSE 'Coordinator' END,
                    'succeeded', 1, 5, 0, {now} - {Finished} + i, {now} - {Finished} + i, {now} - {Finished} + i FROM n
                """);
            c.Exec(tx, trigger);
        });
        await queue.RecountAsync();
        await stores.Intel.WriteAsync((c, tx) =>
        {
            for (int m = 0; m < Modules; m++)
                foreach (var lane in Enum.GetValues<Lane>())
                    for (int i = 0; i < DelayedPerModuleAndLane; i++)
                        queue.EnqueueCore(c, tx, new JobRequest { ModuleId = ModuleId(m), Kind = "later", Lane = lane, Priority = 100 + i, NotBeforeMs = now + 365L * 86_400_000 });
        });
        stores.Intel.CheckpointPassive();
        return stores;
    }

    public static string States(JobQueue queue) =>
        string.Join(";", queue.Counts().OrderBy(c => c.Lane).ThenBy(c => c.State, StringComparer.Ordinal).Select(c => c.ToString()));
}

/// <summary>What the kernel loop does in a second in which nothing changed: one look for changes and one planning pass.</summary>
public sealed class V3IdleKernelPassBenchmark : IBenchmark
{
    private readonly FixedClock clock = new(1_760_000_000_000);
    private OmniscienceStores stores = null!;
    private ModuleHost host = null!;
    private int planned;

    public string Name => "cpu/v3-kernel/idle-pass";
    public string DataSize => V3IdleData.Size;
    public int WarmIterations => 200;

    public async Task SetupAsync(string workDirectory)
    {
        stores = await V3IdleData.OpenAsync(workDirectory, clock);
        host = new ModuleHost(stores, clock, new KernelOptions { StartWorkers = false, StartLoop = false }, _ => { }, (m, ex) => Console.Error.WriteLine(m + " " + ex));
        for (int i = 0; i < V3IdleData.Modules; i++) host.Register(new QuietModule(V3IdleData.ModuleId(i)));
        await host.StartAsync();
        await host.PlanOnceAsync(); // the first plan of each module and its schedules' first due times
    }

    public async Task RunAsync(int iteration)
    {
        clock.Advance(TimeSpan.FromSeconds(1));
        planned += await host.PumpChangesOnceAsync();
        planned += await host.PlanOnceAsync();
    }

    public Task<string> OutputDigestAsync() => Task.FromResult($"{planned} planned; {V3IdleData.States(host.Jobs)}");

    public async Task CleanupAsync()
    {
        await host.DisposeAsync();
        await stores.DisposeAsync();
    }

    private sealed class QuietModule : IntelModuleBase
    {
        public QuietModule(string id) => Manifest = new ModuleManifest
        {
            Id = id, Version = 1, Title = id,
            Schedules = new[] { new ScheduleTrigger("daily", Every: TimeSpan.FromDays(300)), new ScheduleTrigger("sweep", Every: TimeSpan.FromDays(301)) },
        };

        public override ModuleManifest Manifest { get; }
        public override Task<string?> ExecuteAsync(JobContext job) => Task.FromResult<string?>(null);
    }
}

/// <summary>Twenty looks for work by an idle worker in each of the five lanes, none of which finds any (a hundred in all).</summary>
public sealed class V3EmptyLeaseBenchmark : IBenchmark
{
    private const int Looks = 20;
    private readonly FixedClock clock = new(1_760_000_000_000);
    private readonly Turnstile gate = new();
    private OmniscienceStores stores = null!;
    private JobQueue queue = null!;
    private LaneWorkers workers = null!;

    public string Name => "cpu/v3-kernel/empty-lease-every-lane";
    public string DataSize => V3IdleData.Size + "; 20 looks in each of 5 lanes";
    public int WarmIterations => 50;

    public async Task SetupAsync(string workDirectory)
    {
        stores = await V3IdleData.OpenAsync(workDirectory, clock);
        queue = new JobQueue(stores.Intel, clock);
        // No wait between two looks: how often they come is the gate's business.
        var lanes = Enum.GetValues<Lane>().Select(l => new LaneOptions(l, 1, TimeSpan.FromMinutes(5), TimeSpan.Zero)).ToList();
        workers = new LaneWorkers(queue, new NoWork(), clock, lanes, (m, ex) => Console.Error.WriteLine(m + " " + ex), gate);
        var atTheGate = gate.Expect(lanes.Count);
        workers.Start();
        await atTheGate;
        await gate.LetThroughAsync(1); // a worker's first look after its start
    }

    public Task RunAsync(int iteration) => gate.LetThroughAsync(Looks);

    public Task<string> OutputDigestAsync() => Task.FromResult($"{workers.Processed} run; {V3IdleData.States(queue)}");

    public async Task CleanupAsync()
    {
        await workers.DisposeAsync();
        await stores.DisposeAsync();
    }

    private sealed class NoWork : IJobDispatcher
    {
        public JobHandler? Resolve(string moduleId, string kind) => null;
    }

    /// <summary>Lets each lane's one worker look a given number of times, and tells when all are back.</summary>
    private sealed class Turnstile : ILaneGate
    {
        private readonly Dictionary<Lane, SemaphoreSlim> permits = Enum.GetValues<Lane>().ToDictionary(l => l, _ => new SemaphoreSlim(0));
        private TaskCompletionSource back = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int left;

        public Task Expect(int arrivals)
        {
            back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref left, arrivals);
            return back.Task;
        }

        public Task LetThroughAsync(int looks)
        {
            var done = Expect(looks * permits.Count);
            foreach (var lane in permits.Values) lane.Release(looks);
            return done;
        }

        public Task WaitAsync(Lane lane, CancellationToken ct)
        {
            if (Interlocked.Decrement(ref left) == 0) back.TrySetResult();
            return permits[lane].WaitAsync(ct);
        }
    }
}

/// <summary>
/// From asking for a job to its handler starting, on idle workers. Told: through the queue, which wakes the lane. Not told:
/// inside another transaction, as the planner does it; a worker finds it on its next look, which here is 20 ms apart.
/// </summary>
public sealed class V3JobStartBenchmark : IBenchmark, IJobDispatcher
{
    private readonly bool told;
    private readonly FixedClock clock = new(1_760_000_000_000);
    private OmniscienceStores stores = null!;
    private JobQueue queue = null!;
    private LaneWorkers workers = null!;
    private TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public V3JobStartBenchmark(bool told) => this.told = told;

    public string Name => told ? "latency/v3-kernel/enqueue-to-start" : "latency/v3-kernel/enqueue-to-start-unannounced";
    public string DataSize => V3IdleData.Size + (told ? "" : "; workers look every 20 ms");
    public int WarmIterations => 200;

    public async Task SetupAsync(string workDirectory)
    {
        stores = await V3IdleData.OpenAsync(workDirectory, clock);
        queue = new JobQueue(stores.Intel, clock);
        var lanes = KernelOptions.DefaultLanes(4).Select(l => told ? l : l with { IdlePoll = TimeSpan.FromMilliseconds(20) }).ToList();
        workers = new LaneWorkers(queue, this, clock, lanes, (m, ex) => Console.Error.WriteLine(m + " " + ex));
        workers.Start();
        await Task.Delay(500);
    }

    public JobHandler? Resolve(string moduleId, string kind) => _ =>
    {
        started.TrySetResult();
        return Task.FromResult<string?>(null);
    };

    public async Task RunAsync(int iteration)
    {
        started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new JobRequest { ModuleId = V3IdleData.ModuleId(iteration % V3IdleData.Modules), Kind = "now", Lane = Lane.LlmInteractive };
        if (told) await queue.EnqueueAsync(request);
        else await stores.Intel.WriteAsync((c, tx) => queue.EnqueueCore(c, tx, request));
        await started.Task;
    }

    public async Task<string> OutputDigestAsync()
    {
        // The last job's completion is written after its handler has returned.
        for (int i = 0; i < 200 && queue.Counts().Any(c => c.State == JobStates.Leased); i++) await Task.Delay(10);
        return V3IdleData.States(queue);
    }

    public async Task CleanupAsync()
    {
        await workers.DisposeAsync();
        await stores.DisposeAsync();
    }
}
