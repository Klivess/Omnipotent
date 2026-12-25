using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;

namespace Omnipotent.Tests.OmniDefence
{
    /// <summary>
    /// The overview's counts across a restart: a start carries the saved ones on, gives the numbers a walk of
    /// the log gives, and refuses a copy that does not fit the log.
    /// </summary>
    public sealed class OverviewSavedCountsTests : IDisposable
    {
        private const long Start = 1_794_001_234;
        private const long DaySeconds = 86400;

        private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omnidefence-saved-counts-" + Guid.NewGuid().ToString("N") + ".db");

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dbPath);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }

        private async Task<(OmniDefenceStore Store, IpThreatTracker Tracker)> OpenAsync()
        {
            var store = new OmniDefenceStore(dbPath);
            await store.InitializeAsync();
            var tracker = new IpThreatTracker(store);
            await tracker.LoadAsync();
            return (store, tracker);
        }

        private static async Task<string> BuildAsync(OmniDefenceStore store, IpThreatTracker tracker, long now, bool running)
        {
            var body = JObject.Parse(await OmniDefenceRoutes.BuildOverviewJsonAsync(store, tracker, _ => { }, 0, () => 0, now, running));
            Assert.True(body.Remove("asOfUtc"));
            Assert.True(body.Remove("health"));
            return body.ToString(Formatting.None);
        }

        private static async Task AssertSameAsync(OmniDefenceStore store, IpThreatTracker tracker, long now) =>
            Assert.Equal(await BuildAsync(store, tracker, now, running: false), await BuildAsync(store, tracker, now, running: true));

        private static Task ExecAsync(OmniDefenceStore store, string sql, params (string Name, object Value)[] parameters)
            => store.WithLockAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
                await cmd.ExecuteNonQueryAsync();
            });

        private static Task<long> SavedRowsAsync(OmniDefenceStore store) => store.ScalarLongAsync("SELECT COUNT(*) FROM overview_counts", new());

        private static async Task<string> SavedTextAsync(OmniDefenceStore store) =>
            (string)Assert.Single(await store.QueryAsync(OmniDefenceStore.SavedOverviewCountsSql, new()))["value"]!;

        private static RequestRow Row(long ts, string? route = "/a", int status = 200) => new()
        {
            UtcTimestamp = ts, Ip = "192.0.2.1", Method = "GET", Route = route!, StatusCode = status, MatchedRoute = true
        };

        // "$type" and "$ref" are routes anyone can ask for, and special names to a JSON reader.
        private static readonly string?[] Routes = { "/a", "/\u00fc", "/\U0001F600", "", null, "$type", "$ref", "/b" };

        /// <summary>Eight days, a request every ten minutes, and a few auth events.</summary>
        private static async Task SeedAsync(OmniDefenceStore store)
        {
            await store.InsertRequestsAsync(Enumerable.Range(0, 8 * 144).Reverse() // oldest first, as they arrive
                .Select(i => Row(Start - i * 600L, Routes[i % Routes.Length], i % 5 == 0 ? 404 : 200)).ToList());
            for (int i = 0; i < 6; i++)
                await store.InsertAuthEventAsync(new AuthEventRow { UtcTimestamp = Start - i * 20_000L, Ip = "192.0.2.1", Type = "UnauthRoute" });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStart_CarriesTheSavedCountsOn(bool stoppedCleanly)
        {
            var (first, firstTracker) = await OpenAsync();
            await SeedAsync(first);
            await AssertSameAsync(first, firstTracker, Start);
            // Not saved again within the hour: a killed process leaves the copy of the first build.
            await first.InsertRequestsAsync(new[] { Row(Start + 5, "/later"), Row(Start - 2 * DaySeconds, "/late") });
            await AssertSameAsync(first, firstTracker, Start + 15);
            if (stoppedCleanly) await first.ShutdownAsync();

            var (second, tracker) = await OpenAsync();
            await second.InsertRequestsAsync(new[] { Row(Start + 7000, "/new", 500) });
            // Three hours on: rows have left both windows, and auth events the last day.
            await AssertSameAsync(second, tracker, Start + 3 * 3600);

            Assert.Equal(0, second.OverviewCounts.FullCounts);
            Assert.InRange(second.OverviewCounts.LastRowsRead, 1, 60);
            second.OverviewCounts.RecountEvery = TimeSpan.Zero;
            await AssertSameAsync(second, tracker, Start + 3 * 3600 + 15);
            Assert.Equal(1, second.OverviewCounts.FullCounts);
            Assert.Equal(0, second.OverviewCounts.Differences);
            await second.ShutdownAsync();
            if (!stoppedCleanly) await first.ShutdownAsync();
        }

        [Theory]
        [InlineData("torn")]
        [InlineData("version")]
        [InlineData("too old")]
        [InlineData("from the future")]
        [InlineData("more requests than the log")]
        [InlineData("more auth events than the log")]
        [InlineData("oldest rows gone")]
        [InlineData("clock set back")]
        [InlineData("a part missing")]
        public async Task ASaveThatDoesNotFit_IsRefused_AndTheLogIsCounted(string wrong)
        {
            var (first, firstTracker) = await OpenAsync();
            await SeedAsync(first);
            await AssertSameAsync(first, firstTracker, Start);
            await first.ShutdownAsync();

            var (store, tracker) = await OpenAsync();
            var saved = JObject.Parse(await SavedTextAsync(store));
            saved["Requests7d"] = 999_999; // shows if the copy is used all the same
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            switch (wrong)
            {
                case "version": saved["Version"] = 2; break;
                case "too old": saved["CountedAtMs"] = now - 25 * 3_600_000L; break;
                case "from the future": saved["CountedAtMs"] = now + 3_600_000L; break;
                case "more requests than the log": saved["ThroughId"] = 1_000_000; break;
                case "more auth events than the log": saved["AuthThroughId"] = 1_000_000; break;
                case "oldest rows gone": saved["FirstId"] = 0; break;
                case "clock set back": saved["Week"] = Start; break;
                case "a part missing": saved["Hours"] = null; break;
            }
            string text = saved.ToString(Formatting.None);
            await ExecAsync(store, "UPDATE overview_counts SET value = $v", ("$v", wrong == "torn" ? text[..(text.Length / 2)] : text));

            await AssertSameAsync(store, tracker, Start + 60);

            Assert.Equal(1, store.OverviewCounts.FullCounts);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task ADeletePass_RemovesTheSaveWithItsFirstRows_AndTheCountsOutliveOnePastTheirWeek()
        {
            var (store, tracker) = await OpenAsync();
            await store.SetSettingAsync(OmniDefenceSettings.StorageKey, "{\"RequestRetentionDays\":7}");
            await SeedAsync(store);
            await AssertSameAsync(store, tracker, Start);
            Assert.Equal(1, await SavedRowsAsync(store));

            // The cut-off is exactly the first second of the counted week: only rows outside it go.
            await store.RunUpkeepAsync(Start, CancellationToken.None);
            Assert.True(store.RequestLogDeletes > 0);
            Assert.Equal(0, await SavedRowsAsync(store));
            await AssertSameAsync(store, tracker, Start);
            await AssertSameAsync(store, tracker, Start + 900);
            Assert.Equal(1, store.OverviewCounts.FullCounts);
            Assert.Equal(1, await SavedRowsAsync(store)); // written again once the pass was over

            // This one takes rows the counts still hold.
            await store.RunUpkeepAsync(Start + 7200, CancellationToken.None);
            await AssertSameAsync(store, tracker, Start + 7200);
            Assert.Equal(2, store.OverviewCounts.FullCounts);
            Assert.Equal(0, store.OverviewCounts.Differences);

            // Killed here, after a further pass: the start finds no copy and counts.
            await store.RunUpkeepAsync(Start + 20_000, CancellationToken.None);
            var (next, nextTracker) = await OpenAsync();
            await AssertSameAsync(next, nextTracker, Start + 20_000);
            Assert.Equal(1, next.OverviewCounts.FullCounts);
            await next.ShutdownAsync();
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task NothingIsSaved_OnceADeletePassHasBegun()
        {
            var (store, _) = await OpenAsync();
            Assert.False(await store.SaveOverviewCountsAsync("{}", 1)); // under way
            Assert.False(await store.SaveOverviewCountsAsync("{}", 2)); // another since
            Assert.Equal(0, await SavedRowsAsync(store));
            Assert.True(await store.SaveOverviewCountsAsync("{}", 0));
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task TheSettingsScrub_RemovesTheSave()
        {
            var (first, firstTracker) = await OpenAsync();
            await SeedAsync(first);
            // As an old build wrote it: its client page counts it as a website request until the scrub clears it.
            await ExecAsync(first, "INSERT INTO requests (utc_ts, route, status_code, body_text, client_page) VALUES ($ts, '/OmniGlobalSettings/set', 200, 'secret', '/settings')", ("$ts", Start));
            await AssertSameAsync(first, firstTracker, Start);
            Assert.Equal(1, await SavedRowsAsync(first));
            await first.ShutdownAsync();

            var (store, tracker) = await OpenAsync();
            Assert.True(store.SensitiveAuditMigrationChangedRows);
            Assert.Equal(0, await SavedRowsAsync(store));
            await AssertSameAsync(store, tracker, Start + 15);
            Assert.Equal(1, store.OverviewCounts.FullCounts);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task MoreRoutesThanAreSaved_AreCountedOnceAfterTheStart()
        {
            var (first, firstTracker) = await OpenAsync();
            first.OverviewCounts.MaxSavedBytes = 8000;
            await SeedAsync(first);
            await first.InsertRequestsAsync(Enumerable.Range(0, 1000).Select(i => Row(Start - i, "/a/long/made-up/path/" + i % 600)).ToList());
            await AssertSameAsync(first, firstTracker, Start);
            Assert.Equal(JTokenType.Null, JObject.Parse(await SavedTextAsync(first))["Routes"]!.Type);
            await first.ShutdownAsync();

            var (store, tracker) = await OpenAsync();
            await AssertSameAsync(store, tracker, Start + 600);
            await store.InsertRequestsAsync(new[] { Row(Start + 601, "/a/long/made-up/path/3") });
            await AssertSameAsync(store, tracker, Start + 615);
            Assert.Equal(0, store.OverviewCounts.FullCounts);
            store.OverviewCounts.RecountEvery = TimeSpan.Zero;
            await AssertSameAsync(store, tracker, Start + 630);
            Assert.Equal(0, store.OverviewCounts.Differences);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task Forget_IsTheWayBackToTheLog_EvenWithASave()
        {
            var (first, firstTracker) = await OpenAsync();
            await SeedAsync(first);
            await AssertSameAsync(first, firstTracker, Start);
            await first.ShutdownAsync();

            var (store, tracker) = await OpenAsync();
            store.OverviewCounts.Forget();
            await AssertSameAsync(store, tracker, Start + 15);
            Assert.Equal(1, store.OverviewCounts.FullCounts);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task AFullCount_WaitsForTheFingerprints_ACarriedOneDoesNot()
        {
            var fingerprints = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (first, _) = await OpenAsync();
            await SeedAsync(first);
            first.OverviewCounts.FullCountsAfter = fingerprints.Task;
            var counting = first.OverviewCounts.ReadAsync(Start - 7 * DaySeconds, Start - DaySeconds);
            await Task.Delay(200);
            Assert.False(counting.IsCompleted);
            fingerprints.SetResult();
            var counted = await counting.WaitAsync(TimeSpan.FromSeconds(30));
            await first.ShutdownAsync();

            var (second, _) = await OpenAsync();
            second.OverviewCounts.FullCountsAfter = new TaskCompletionSource().Task;
            var carried = await second.OverviewCounts.ReadAsync(Start - 7 * DaySeconds, Start - DaySeconds).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(counted.Window.Requests7d, carried.Window.Requests7d);
            await second.ShutdownAsync();
        }
    }
}
