using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.Kernel
{
    /// <summary>
    /// An engine with nothing to do leaves intel.db's one writer alone: every idle worker used to ask for a lease through it
    /// on each look, about sixteen times a second. These tests hold the look that comes first to the same answer as the
    /// lease, and to missing nothing.
    /// </summary>
    [Collection(nameof(EngineKnobsCollection))]
    public class KernelIdleTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_idle_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)));
        private readonly ConcurrentQueue<string> logs = new();
        private OmniscienceStores stores = null!;
        private JobQueue queue = null!;

        public async Task InitializeAsync()
        {
            stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock);
            queue = new JobQueue(stores.Intel, clock);
        }

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        private void Log(string m, Exception? e = null) => logs.Enqueue(e == null ? m : m + " " + e.Message);

        private static JobRequest Req(string module = "m", string kind = "k", int priority = 100, Lane lane = Lane.Cpu, long notBefore = 0) =>
            new() { ModuleId = module, Kind = kind, Priority = priority, Lane = lane, MaxAttempts = 3, NotBeforeMs = notBefore };

        private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 15_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met in time.");
                await Task.Delay(10);
            }
        }

        /// <summary>The writer's commits so far, once it has nothing left to do.</summary>
        private async Task<long> SettledBatchesAsync()
        {
            await WaitUntil(() => !stores.Intel.HasPendingWrites);
            await Task.Delay(50); // a batch is counted just after its callers are told
            return stores.Intel.GetHealth().CommittedBatches;
        }

        private sealed class CountingGate : ILaneGate
        {
            public readonly ConcurrentDictionary<Lane, int> Looks = new();
            public Task WaitAsync(Lane lane, CancellationToken ct)
            {
                Looks.AddOrUpdate(lane, 1, (_, n) => n + 1);
                return Task.CompletedTask;
            }
        }

        private sealed class Dispatcher : IJobDispatcher
        {
            public readonly ConcurrentQueue<long> Ran = new();
            public JobHandler? Resolve(string moduleId, string kind) => ctx =>
            {
                Ran.Enqueue(ctx.Job.JobId);
                return Task.FromResult<string?>(null);
            };
        }

        private static LaneOptions[] AllLanes() => Enum.GetValues<Lane>()
            .Select(l => new LaneOptions(l, 2, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(10)) { Express = 1 }).ToArray();

        // ── the look and the lease agree ─────────────────────────────────────────

        /// <summary>Queues of every shape, made at random: whenever the look says no the lease finds nothing, and the other
        /// way round, for ordinary and express workers.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task TheLook_SaysWhatTheLeaseFinds(int seed)
        {
            var rng = new Random(seed);
            string[] modules = { "a", "b", "c" }, kinds = { "x", "y" };
            if (seed == 3) // one module is working through a backlog, half of it not due yet
                await stores.Intel.WriteAsync((c, tx) =>
                {
                    for (int i = 0; i < JobQueue.BacklogJobs + 20; i++) queue.EnqueueCore(c, tx, Req("a", "x", 200, notBefore: i % 2 == 0 ? clock.NowMs + 60_000 : 0));
                });
            var leased = new List<long>();
            int yes = 0, no = 0;
            for (int step = 0; step < 300; step++)
            {
                switch (rng.Next(6))
                {
                    case 0 or 1:
                        await queue.EnqueueAsync(Req(modules[rng.Next(3)], kinds[rng.Next(2)], 50 + 50 * rng.Next(3), notBefore: rng.Next(2) == 0 ? 0 : clock.NowMs + rng.Next(30_000)));
                        break;
                    case 2 when leased.Count > 0:
                        await queue.CompleteAsync(leased[0], "w", null);
                        leased.RemoveAt(0);
                        break;
                    case 3 when leased.Count > 0:
                        await queue.FailAsync(leased[0], "w", ErrorClass.Transient, "again"); // backs off
                        leased.RemoveAt(0);
                        break;
                    case 4:
                        clock.Advance(TimeSpan.FromMilliseconds(rng.Next(-2_000, 5_000))); // a clock may be set back
                        break;
                }
                int perModule = 1 + rng.Next(3), perBacklog = 1;
                (string, string)[]? only = rng.Next(3) switch { 0 => new[] { ("a", "x"), ("b", "y") }, 1 when rng.Next(4) == 0 => Array.Empty<(string, string)>(), _ => null };
                await WaitUntil(() => !stores.Intel.HasPendingWrites);
                bool look = queue.AnyReady(Lane.Cpu, perModule, perBacklog, only);
                var job = await queue.LeaseNextAsync(Lane.Cpu, "w", TimeSpan.FromHours(1), default, perModule, perBacklog, only: only);
                Assert.Equal(job != null, look);
                if (job == null) no++;
                else
                {
                    yes++;
                    leased.Add(job.JobId);
                }
            }
            Assert.True(yes > 10 && no > 10, $"{yes} found, {no} not");
        }

        [Fact]
        public async Task WhileAWriteIsUnderWay_TheLookLeavesItToTheLease()
        {
            Assert.False(queue.AnyReady(Lane.Cpu));
            using var hold = new ManualResetEventSlim();
            // The job is in a transaction that has not ended: a read cannot see it, a lease asked for now will.
            var write = stores.Intel.WriteAsync((c, tx) =>
            {
                long id = queue.EnqueueCore(c, tx, Req());
                hold.Wait(TimeSpan.FromSeconds(10));
                return id;
            });
            Assert.True(queue.AnyReady(Lane.Cpu));
            var lease = queue.LeaseNextAsync(Lane.Cpu, "w", TimeSpan.FromMinutes(1));
            hold.Set();
            Assert.Equal(await write, (await lease)!.JobId);
        }

        [Fact]
        public async Task ALookThatFails_LeavesItToTheLease()
        {
            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "ALTER TABLE job_counts RENAME TO job_counts_away"));
            await SettledBatchesAsync();
            Assert.True(queue.AnyReady(Lane.Cpu));
            await Assert.ThrowsAsync<SqliteException>(() => queue.LeaseNextAsync(Lane.Cpu, "w", TimeSpan.FromMinutes(1)));
        }

        // ── workers ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task IdleWorkers_AskTheWriterForNothing_AndStillStartWhatComesDue()
        {
            long later = await queue.EnqueueAsync(Req(notBefore: clock.NowMs + 60_000));
            var gate = new CountingGate();
            var d = new Dispatcher();
            await using var w = new LaneWorkers(queue, d, clock, AllLanes(), Log, gate);
            w.Start();
            await WaitUntil(() => Enum.GetValues<Lane>().All(l => gate.Looks.GetValueOrDefault(l) > 60)); // past every worker's first lease

            long batches = await SettledBatchesAsync();
            var looks = gate.Looks.ToDictionary(kv => kv.Key, kv => kv.Value);
            await WaitUntil(() => looks.All(l => gate.Looks[l.Key] > l.Value + 20));
            Assert.Equal(batches, stores.Intel.GetHealth().CommittedBatches);
            Assert.Empty(d.Ran);

            clock.Advance(TimeSpan.FromMinutes(2)); // nobody says that it is due now
            await WaitUntil(() => queue.Get(later)!.State == JobStates.Succeeded);

            // Queued through the queue: the workers are woken.
            long told = await queue.EnqueueAsync(Req(lane: Lane.Io));
            await WaitUntil(() => queue.Get(told)!.State == JobStates.Succeeded);

            // Queued inside somebody's own transaction, and by another connection altogether: nobody is told.
            long inside = await stores.Intel.WriteAsync((c, tx) => queue.EnqueueCore(c, tx, Req(lane: Lane.Coordinator)));
            await WaitUntil(() => queue.Get(inside)!.State == JobStates.Succeeded);
            long outside;
            using (var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = stores.Intel.Path, Pooling = false }.ToString()))
            {
                other.Open();
                other.Exec(null, "PRAGMA busy_timeout=10000");
                other.Exec(null, "INSERT INTO jobs(module_id, kind, priority, lane, state, attempts, max_attempts, not_before_ms, created_at_ms) VALUES('m','k',1,'LlmBackground','queued',0,3,0,0)");
                outside = other.Scalar<long>(null, "SELECT last_insert_rowid()");
            }
            await WaitUntil(() => queue.Get(outside)!.State == JobStates.Succeeded);
            Assert.Equal(new[] { later, told, inside, outside }, d.Ran.ToArray());
            Assert.Empty(logs);
        }

        [Fact]
        public async Task ExpiredLeases_AreReclaimed_AndLookingForThemWritesNothing()
        {
            long id = await queue.EnqueueAsync(Req());
            Assert.NotNull(await queue.LeaseNextAsync(Lane.Cpu, "gone", TimeSpan.FromSeconds(30)));
            long batches = await SettledBatchesAsync();
            Assert.Equal(0, await queue.ReclaimExpiredAsync());
            await Task.Delay(50);
            Assert.Equal(batches, stores.Intel.GetHealth().CommittedBatches);

            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(0, await queue.ReclaimExpiredAsync(new[] { id })); // its handler runs here
            Assert.Equal(1, await queue.ReclaimExpiredAsync());
            Assert.Equal(JobStates.Queued, queue.Get(id)!.State);
        }

        // ── the kernel loop ──────────────────────────────────────────────────────

        private sealed class Planner : IntelModuleBase
        {
            public Planner(string id) => Manifest = new ModuleManifest
            {
                Id = id, Version = 1, Title = id, Schedules = new[] { new ScheduleTrigger("hourly", Every: TimeSpan.FromHours(1)) },
            };

            public override ModuleManifest Manifest { get; }
            public readonly List<PlanContext> Plans = new();

            public override IEnumerable<JobRequest> Plan(PlanContext context)
            {
                Plans.Add(context);
                return context.Dirty.Select(d => Job("work", d.Kind, d.Id)).ToList();
            }

            public override Task<string?> ExecuteAsync(JobContext job) => Task.FromResult<string?>(null);
        }

        private Task DirtyAsync(string module, string id) => stores.Intel.WriteAsync((c, tx) =>
            c.Exec(tx, "INSERT INTO module_dirty(module_id, subject_kind, subject_id, dirty_since_seq, dirty_at_ms) VALUES($m,'person',$i,0,0)", ("$m", module), ("$i", id)));

        [Fact]
        public async Task AnIdlePass_WritesNothingAndPlansNothing_AndDirtyRowsAndSchedulesAreFoundOnTheNext()
        {
            var modules = Enumerable.Range(0, 5).Select(i => new Planner("plan.m" + i)).ToList();
            await using var host = new ModuleHost(stores, clock, new KernelOptions { StartWorkers = false, StartLoop = false }, m => logs.Enqueue(m), Log);
            foreach (var m in modules) host.Register(m);
            await host.StartAsync();
            await host.PlanOnceAsync(); // the first plan of a new version, and the schedules' first due times
            Assert.All(modules, m => Assert.Single(m.Plans));

            long batches = await SettledBatchesAsync();
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(0, await host.PumpChangesOnceAsync());
                Assert.Equal(0, await host.PlanOnceAsync());
            }
            await Task.Delay(50);
            Assert.Equal(batches, stores.Intel.GetHealth().CommittedBatches);
            Assert.All(modules, m => Assert.Single(m.Plans));

            await DirtyAsync("plan.m3", "p1");
            await DirtyAsync("plan.m1", "p2");
            await host.SetEnabledAsync("plan.m1", false);
            Assert.Equal(1, await host.PlanOnceAsync());
            Assert.Equal(new DirtySubject("person", "p1"), Assert.Single(modules[3].Plans[1].Dirty));
            Assert.Single(modules[1].Plans); // switched off: its rows wait
            await host.SetEnabledAsync("plan.m1", true);
            Assert.Equal(1, await host.PlanOnceAsync());
            Assert.Equal(new DirtySubject("person", "p2"), Assert.Single(modules[1].Plans[1].Dirty));

            clock.Advance(TimeSpan.FromHours(1));
            await host.PlanOnceAsync();
            Assert.All(modules, m => Assert.Equal("hourly", Assert.Single(m.Plans[^1].DueSchedules).Name));
        }
    }
}
