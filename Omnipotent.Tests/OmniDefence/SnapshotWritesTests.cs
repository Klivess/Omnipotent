using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;

namespace Omnipotent.Tests.OmniDefence
{
    /// <summary>What the overview and the default request list write to disk, and how a busy read pool is reported.</summary>
    public sealed class SnapshotWritesTests : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "omnidefence-writes-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); } catch { }
        }

        [Fact]
        public async Task TheOverviewFile_IsWrittenAfterTheFirstBuild_ThenEveryFiveMinutes_AndWhenTheServiceStops()
        {
            string path = Path.Combine(directory, "overview.snapshot.json");
            DateTimeOffset now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
            int build = 0;
            var snapshot = new OmniDefenceOverviewSnapshot(path, () => Task.FromResult("{\"build\":" + ++build + "}"), utcNow: () => now);
            int InFile() => (int)JObject.Parse((string)JObject.Parse(File.ReadAllText(path))["Json"]!)["build"]!;

            await snapshot.RefreshOnceAsync();
            Assert.Equal(1, InFile());
            now = now.AddSeconds(15);
            await snapshot.RefreshOnceAsync();
            Assert.Equal(1, InFile());
            Assert.Equal("{\"build\":2}", snapshot.CurrentJson); // memory is as current as ever
            now = now.AddMinutes(5);
            await snapshot.RefreshOnceAsync();
            Assert.Equal(3, InFile());
            now = now.AddSeconds(15);
            await snapshot.RefreshOnceAsync();
            Assert.Equal(3, InFile());

            snapshot.SaveOnStop();

            Assert.Equal(4, InFile());
            File.Delete(path);
            snapshot.SaveOnStop(); // nothing newer to write
            Assert.False(File.Exists(path));
        }

        [Fact]
        public async Task AFailedWriteOfTheOverviewFile_IsTriedAgainAfterTheNextBuild()
        {
            Directory.CreateDirectory(directory);
            string folder = Path.Combine(directory, "defence");
            File.WriteAllText(folder, "a file where the folder belongs");
            string path = Path.Combine(folder, "overview.snapshot.json");
            DateTimeOffset now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
            var errors = new List<Exception>();
            var snapshot = new OmniDefenceOverviewSnapshot(path, () => Task.FromResult("{\"a\":1}"), errors.Add, () => now);

            await snapshot.RefreshOnceAsync();
            Assert.Single(errors);
            Assert.Equal("{\"a\":1}", snapshot.CurrentJson);

            File.Delete(folder);
            now = now.AddSeconds(15);
            await snapshot.RefreshOnceAsync();
            Assert.True(File.Exists(path));
            Assert.Single(errors);
        }

        [Fact]
        public async Task ABusyReadPool_IsOneLineAtItsStartAndOneAtItsEnd_NoError_AndTheListIsNeverWrittenToDisk()
        {
            using var stop = new CancellationTokenSource();
            var errors = new List<Exception>();
            var lines = new List<string>();
            var cache = new OmniDefenceReadSnapshotCache(directory, ex => { lock (errors) errors.Add(ex); }, line => { lock (lines) lines.Add(line); });
            cache.Start(stop.Token);
            int attempts = 0;
            Task<string> Build(CancellationToken _) =>
                Interlocked.Increment(ref attempts) == 1 ? throw new OmniDefenceReadPoolBusyException() : Task.FromResult("[]");
            try
            {
                Assert.Equal(ReadSnapshotState.Pending, cache.GetOrQueue("requests:busy", false, Build, pinned: true).State);
                for (int i = 0; i < 300 && cache.GetOrQueue("requests:busy", false, Build, pinned: true).State != ReadSnapshotState.Ready; i++) await Task.Delay(100);

                Assert.Equal(ReadSnapshotState.Ready, cache.GetOrQueue("requests:busy", false, Build, pinned: true).State);
                lock (errors) Assert.Empty(errors);
                lock (lines)
                {
                    Assert.Equal(2, lines.Count);
                    Assert.Contains("all busy", lines[0]);
                    Assert.Contains("1 background refresh had to wait", lines[1]);
                }
                Assert.False(Directory.Exists(directory));
            }
            finally { stop.Cancel(); }
        }

        [Fact]
        public async Task AnyOtherTimeout_IsStillAnError()
        {
            using var stop = new CancellationTokenSource();
            var error = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cache = new OmniDefenceReadSnapshotCache(directory, ex => error.TrySetResult(ex));
            cache.Start(stop.Token);
            try
            {
                cache.GetOrQueue("requests:slow", false, _ => throw new TimeoutException("too slow"));
                Assert.Equal("too slow", (await error.Task.WaitAsync(TimeSpan.FromSeconds(10))).Message);
            }
            finally { stop.Cancel(); }
        }

        [Fact]
        public void RetriesSlowDown_OnlyWhileNobodyAsks_AndTheDefaultListStaysReady()
        {
            static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
            var unused = TimeSpan.FromMinutes(3);
            var delay = S(5);
            var seen = new List<double>();
            for (int i = 0; i < 6; i++)
            {
                delay = OmniDefenceReadSnapshotCache.RetryAfterBusy(delay, unused);
                seen.Add(delay.TotalSeconds);
            }
            Assert.Equal(new double[] { 10, 20, 40, 60, 60, 60 }, seen);
            Assert.Equal(S(5), OmniDefenceReadSnapshotCache.RetryAfterBusy(S(60), S(1)));

            Assert.Equal(S(5), OmniDefenceReadSnapshotCache.RefreshAfter(pinned: true, S(1)));
            Assert.Equal(S(25), OmniDefenceReadSnapshotCache.RefreshAfter(pinned: false, S(1)));
            // With a 5 s tick and the longest read, 12 s, still inside the 45 s an answer counts as ready.
            Assert.True(OmniDefenceReadSnapshotCache.RefreshAfter(pinned: true, unused) + S(5) + S(12) < S(45));
        }
    }
}
