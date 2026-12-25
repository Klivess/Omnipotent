using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;
using Omnipotent.Services.OmniDefence.Fingerprint;
using System.Reflection;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;

namespace Omnipotent.Tests.OmniDefence
{
    /// <summary>Long background reads leave the slots people read with free, and a beacon's answer does not wait for the disk.</summary>
    public sealed class BackgroundReadsTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "omnidefence-background-" + Guid.NewGuid().ToString("N"));
        private string DbPath => Path.Combine(dir, "od.db");

        public BackgroundReadsTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dir);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        private async Task<OmniDefenceStore> OpenAsync()
        {
            var store = new OmniDefenceStore(DbPath);
            await store.InitializeAsync();
            return store;
        }

        [Fact]
        public async Task ALongBackgroundRead_HoldsUpOtherBackgroundReads_ButNoReader()
        {
            var store = await OpenAsync();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> longRead = store.WithBackgroundReadAsync(_ => release.Task);

            var others = new Task[] { store.LoadFingerprintsAsync(), store.LoadIntelAsync(0), store.ReadProfileLinkRowsAsync(0, 10), store.ReadRequestChunkAsync(0, 10) };
            Assert.Empty(await store.QueryBoundedAsync("SELECT id FROM requests", new(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(0, await store.MaxRequestIdAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.All(others, read => Assert.False(read.IsCompleted));

            // Stopping the service ends the wait for the slot.
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.WithBackgroundReadAsync(_ => Task.FromResult(1), stop.Token));

            release.SetResult(true);
            Assert.True(await longRead);
            await Task.WhenAll(others).WaitAsync(TimeSpan.FromSeconds(10));
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task ARefusedRead_SaysSoWithATypeOfItsOwn_AndIsStillATimeout()
        {
            var store = await OpenAsync();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // At least as many as there are slots on any machine.
            var holders = Enumerable.Range(0, 6).Select(_ => store.WithReadAsync(conn => release.Task)).ToArray();
            try
            {
                var refused = await Assert.ThrowsAsync<OmniDefenceReadPoolBusyException>(
                    () => store.QueryBoundedAsync("SELECT 1", new(), CancellationToken.None));
                Assert.IsAssignableFrom<TimeoutException>(refused);
                Assert.Equal(1, store.ReadPoolTimeouts);
            }
            finally { release.SetResult(true); }
            await Task.WhenAll(holders);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task ABeacon_IsAnsweredWhileTheDatabaseIsBusy_AndItsDeviceIsStillSaved()
        {
            var store = await OpenAsync();
            var tracker = new IpThreatTracker(store);
            await tracker.LoadAsync();
            var defence = new DefenceService();
            defence.UseStoreForTests(store, tracker);
            typeof(DefenceService).GetField("fingerprints", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(defence, new FingerprintEngine(null));
            var payload = JObject.Parse("{\"env\":{\"canvas\":\"abc\",\"languages\":[\"en\"]}}");

            using (var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString()))
            {
                other.Open();
                using var cmd = other.CreateCommand();
                // Every write waits, on the thread that asked for it, until this is over.
                cmd.CommandText = "BEGIN IMMEDIATE";
                cmd.ExecuteNonQuery();
                try
                {
                    Assert.True(await Task.Run(() => defence.IngestBeacon("198.51.100.20", null, payload)).WaitAsync(TimeSpan.FromSeconds(10)));
                }
                finally
                {
                    cmd.CommandText = "ROLLBACK";
                    cmd.ExecuteNonQuery();
                }
            }

            for (int i = 0; i < 200 && (await store.DevicesForIpAsync("198.51.100.20")).Count == 0; i++) await Task.Delay(50);
            Assert.Equal(1L, Assert.Single(await store.DevicesForIpAsync("198.51.100.20"))["beacons"]);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task TwoBeaconsWrittenInTheOtherOrder_LeaveTheLaterOne()
        {
            var store = await OpenAsync();
            await store.UpsertDeviceAsync("device", "198.51.100.21", 200, "later");
            await store.UpsertDeviceAsync("device", "198.51.100.21", 100, "earlier");
            var row = Assert.Single(await store.DevicesForIpAsync("198.51.100.21"));
            Assert.Equal((200L, 2L, "later"), ((long)row["last_seen"]!, (long)row["beacons"]!, (string)row["beacon_json"]!));

            await store.UpsertDeviceAsync("device", "198.51.100.21", 200, "same second");
            row = Assert.Single(await store.DevicesForIpAsync("198.51.100.21"));
            Assert.Equal("same second", row["beacon_json"]);
            await store.ShutdownAsync();
        }
    }
}
