using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;

namespace Omnipotent.Tests.OmniDefence
{
    /// <summary>
    /// The overview built from the running counts must be the overview built by walking the log, at every
    /// moment and whatever happened to the log in between.
    /// </summary>
    public sealed class OverviewRunningCountsTests : IDisposable
    {
        private const long Start = 1_794_001_234; // not on an hour boundary
        private const long DaySeconds = 86400;

        private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omnidefence-counts-" + Guid.NewGuid().ToString("N") + ".db");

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

        /// <summary>The body the page gets, without the two parts that are about the build itself.</summary>
        private static async Task<string> BuildAsync(OmniDefenceStore store, IpThreatTracker tracker, long now, bool running)
        {
            var body = JObject.Parse(await OmniDefenceRoutes.BuildOverviewJsonAsync(store, tracker, _ => { }, 0, () => 0, now, running));
            Assert.True(body.Remove("asOfUtc"));
            Assert.True(body.Remove("health"));
            return body.ToString(Formatting.None);
        }

        private static async Task AssertSameAsync(OmniDefenceStore store, IpThreatTracker tracker, long now, string after)
        {
            string running = await BuildAsync(store, tracker, now, running: true);
            string walked = await BuildAsync(store, tracker, now, running: false);
            Assert.True(running == walked, $"After {after}, at {now}:\nrunning {running}\nwalked  {walked}");
        }

        private static Task ExecAsync(OmniDefenceStore store, string sql, params (string Name, object Value)[] parameters)
            => store.WithLockAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
                await cmd.ExecuteNonQueryAsync();
            });

        // Names that sort and group differently by UTF-16 and by UTF-8, or by case, and none at all.
        private static readonly string?[] Routes =
            { "/a", "/A", "/b", "/ab", "", null, "/\u00fc", "/\uE000", "/\U0001F600", "/c", "/d", "/e", "/f", "/OmniGlobalSettings", "/batch" };
        private static readonly string?[] Origins = { null, null, "", "WebsiteProfile", "WebsiteInvalidProfile", "DirectApi" };
        private static readonly string[] AuthTypes = { "UnauthRoute", "InvalidPassword", "LoginSuccess", "WebsiteNoProfile", "Suspended" };

        private static RequestRow Row(long ts, string? route = "/a", int status = 200) => new()
        {
            UtcTimestamp = ts, Ip = "192.0.2.1", Method = "GET", Route = route!, StatusCode = status, MatchedRoute = true
        };

        private static RequestRow RandomRow(Random random, long now)
        {
            long age = random.Next(10) switch
            {
                < 6 => random.Next(0, 60),                                  // as it happens
                < 8 => random.Next(0, 2 * (int)DaySeconds),                 // late
                8 => random.Next(6 * (int)DaySeconds, 9 * (int)DaySeconds), // about a week late, or already out
                _ => -random.Next(0, 7200),                                 // from a clock that ran ahead
            };
            var row = Row(now - age, Routes[random.Next(Routes.Length)], new[] { 200, 200, 304, 404, 500 }[random.Next(5)]);
            row.DenyReason = random.Next(5) == 0 ? "IPBlocked" : null;
            row.RequestOrigin = Origins[random.Next(Origins.Length)];
            row.ClientPage = random.Next(3) == 0 ? "/home" : null;
            row.ProfileId = random.Next(3) == 0 ? "p1" : null;
            row.Query = random.Next(6) == 0 ? "?token=secret" : null;
            row.BodyText = random.Next(6) == 0 ? "{\"password\":\"x\"}" : null;
            return row;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task RunningCounts_AndTheWalk_GiveTheSameOverview_OverThousandsOfRandomSteps(int seed)
        {
            const int steps = 1200;
            var random = new Random(seed);
            var (store, tracker) = await OpenAsync();
            await store.SetSettingAsync(OmniDefenceSettings.StorageKey, "{\"RequestRetentionDays\":7,\"RequestBodyRetentionDays\":7}");
            long now = Start, fullCounts = 0, scrubs = 0, deletePasses = 0;

            for (int step = 0; step < steps; step++)
            {
                string did;
                int pick = random.Next(1000);
                if (pick < 600)
                {
                    did = "inserts";
                    await store.InsertRequestsAsync(Enumerable.Range(0, random.Next(1, 7)).Select(_ => RandomRow(random, now)).ToList());
                }
                else if (pick < 750)
                {
                    did = "an auth event";
                    await store.InsertAuthEventAsync(new AuthEventRow
                    {
                        UtcTimestamp = now - (random.Next(3) == 0 ? random.Next(0, 2 * (int)DaySeconds) : 0),
                        Ip = "192.0.2.1", Type = AuthTypes[random.Next(AuthTypes.Length)]
                    });
                }
                else if (pick < 780)
                {
                    // As an old build wrote it: the next start scrubs it, client page and all.
                    did = "an unscrubbed settings row";
                    await ExecAsync(store, "INSERT INTO requests (utc_ts, route, status_code, body_text, client_page) VALUES ($ts, '/OmniGlobalSettings/set', 200, 'secret', '/settings')", ("$ts", now));
                }
                else if (pick < 795)
                {
                    did = "upkeep";
                    long before = store.RequestLogDeletes;
                    await store.RunUpkeepAsync(now, CancellationToken.None);
                    if (store.RequestLogDeletes != before) deletePasses++;
                }
                else if (pick < 805)
                {
                    did = "a restart";
                    Assert.Equal(0, store.OverviewCounts.Differences);
                    fullCounts += store.OverviewCounts.FullCounts;
                    await store.ShutdownAsync();
                    (store, tracker) = await OpenAsync();
                    if (store.SensitiveAuditMigrationChangedRows) scrubs++;
                }
                else if (pick < 815)
                {
                    did = "the newest rows deleted from outside";
                    await ExecAsync(store, "DELETE FROM requests WHERE id > (SELECT MAX(id) - 3 FROM requests)");
                }
                else if (pick < 835)
                {
                    did = "a due recount";
                    store.OverviewCounts.RecountEvery = TimeSpan.Zero;
                }
                else did = "nothing";

                int clock = random.Next(1000);
                now += clock < 10 ? -random.Next(1, 7200)
                    : clock < 15 ? random.Next(10 * 3600, 3 * (int)DaySeconds)
                    : clock < 500 ? 15
                    : random.Next(0, 2000);

                await AssertSameAsync(store, tracker, now, $"step {step} of seed {seed} ({did})");
                store.OverviewCounts.RecountEvery = TimeSpan.FromHours(3);
            }

            // Not one of the compared recounts found anything, and most builds really were carried.
            Assert.Equal(0, store.OverviewCounts.Differences);
            fullCounts += store.OverviewCounts.FullCounts;
            Assert.True(fullCounts < steps / 5, $"{fullCounts} of {steps} builds counted in full");
            Assert.True(scrubs > 0 && deletePasses > 0, $"{scrubs} scrubs, {deletePasses} delete passes");
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task ABuild_ReadsOnlyTheNewRowsAndThoseThatLeftAWindow()
        {
            var (store, tracker) = await OpenAsync();
            // One row a minute for eight days.
            await store.InsertRequestsAsync(Enumerable.Range(0, 8 * 1440).Select(i => Row(Start - i * 60L)).ToList());
            await AssertSameAsync(store, tracker, Start, "the first build");
            await store.InsertRequestsAsync(Enumerable.Range(0, 20).Select(i => Row(Start + i)).ToList());

            await AssertSameAsync(store, tracker, Start + 600, "ten minutes and twenty rows");

            Assert.Equal(1, store.OverviewCounts.FullCounts);
            // Twenty new, ten out of the day, ten out of the week.
            Assert.Equal(40, store.OverviewCounts.LastRowsRead);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task TheReads_SearchTheirRange_AndNeverScan()
        {
            var (store, _) = await OpenAsync();
            foreach (var (sql, expected) in new[]
            {
                (OmniDefenceOverviewCounts.AddedRequestsSql, "SEARCH requests USING INTEGER PRIMARY KEY (rowid>?)"),
                (OmniDefenceOverviewCounts.LeftTheDaySql, "SEARCH requests USING INDEX ix_requests_ts (utc_ts>? AND utc_ts<?)"),
                (OmniDefenceOverviewCounts.LeftTheWeekSql, "SEARCH requests USING INDEX ix_requests_ts (utc_ts>? AND utc_ts<?)"),
                (OmniDefenceOverviewCounts.AddedAuthSql, "SEARCH auth_events USING INTEGER PRIMARY KEY (rowid>?)"),
                (OmniDefenceOverviewCounts.AuthLeftTheDaySql, "SEARCH auth_events USING INDEX ix_auth_ts (utc_ts>? AND utc_ts<?)"),
            })
            {
                var parameters = new[] { "$after", "$from", "$to", "$through", "$day" }.Where(name => sql.Contains(name)).ToDictionary(name => name, _ => (object?)1L);
                var plan = await store.QueryAsync("EXPLAIN QUERY PLAN " + sql, parameters);
                Assert.Equal(expected, (string?)Assert.Single(plan)["detail"]);
            }
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task AChangeFromOutside_IsFoundAndCorrectedByTheFullCount()
        {
            var (store, tracker) = await OpenAsync();
            await store.InsertRequestsAsync(Enumerable.Range(0, 50).Select(i => Row(Start - i * 600L, "/r" + i % 4, i % 3 == 0 ? 404 : 200)).ToList());
            await AssertSameAsync(store, tracker, Start, "the first build");
            await ExecAsync(store, "DELETE FROM requests WHERE id = 10");
            await BuildAsync(store, tracker, Start, running: true);
            Assert.Equal(0, store.OverviewCounts.Differences); // nothing says so yet

            store.OverviewCounts.RecountEvery = TimeSpan.Zero;
            await AssertSameAsync(store, tracker, Start, "the recount");

            Assert.Equal(1, store.OverviewCounts.Differences);
            Assert.Contains("requests in 7 days 50, counted 49", store.OverviewCounts.LastDifference);
            store.OverviewCounts.RecountEvery = TimeSpan.FromHours(3);
            await store.InsertRequestsAsync(new[] { Row(Start + 5) });
            await AssertSameAsync(store, tracker, Start + 15, "carrying on from the recount");
            Assert.Equal(1, store.OverviewCounts.Differences);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task TooManyRoutes_OrOneWithANul_AreReadFromTheLog_AndTheRestIsStillCarried()
        {
            var (store, tracker) = await OpenAsync();
            store.OverviewCounts.RouteLimit = 5;
            await store.InsertRequestsAsync(Enumerable.Range(0, 5).Select(i => Row(Start - i, "/r" + i)).ToList());
            await AssertSameAsync(store, tracker, Start, "as many routes as are kept");
            for (int i = 0; i < 20; i++)
            {
                await store.InsertRequestsAsync(new[] { Row(Start + i, "/more" + i % 9) });
                await AssertSameAsync(store, tracker, Start + i, "more routes than are kept");
            }
            Assert.Equal(1, store.OverviewCounts.FullCounts);

            store.OverviewCounts.RouteLimit = 1000;
            store.OverviewCounts.Forget();
            await AssertSameAsync(store, tracker, Start + 30, "a higher limit");
            await ExecAsync(store, "INSERT INTO requests (utc_ts, route, status_code) VALUES ($ts, 'a' || char(0) || 'b', 200), ($ts, 'a', 200)", ("$ts", Start + 30));
            await AssertSameAsync(store, tracker, Start + 31, "a route with a NUL");
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task BuildsDuringADeletePassAndInserts_LeaveTheCountsRight()
        {
            var (store, tracker) = await OpenAsync();
            await store.SetSettingAsync(OmniDefenceSettings.StorageKey, "{\"RequestRetentionDays\":7}");
            await store.InsertRequestsAsync(Enumerable.Range(0, 12_000).Select(i => Row(Start - 7 * DaySeconds - 6000 + i)).ToList());
            // Counted just before the pass, with 6,000 rows in the week that the pass then deletes.
            await AssertSameAsync(store, tracker, Start - 6000, "the first build");

            Task upkeep = store.RunUpkeepAsync(Start, CancellationToken.None);
            int builds = 0;
            while (!upkeep.IsCompleted || builds == 0)
            {
                await store.InsertRequestsAsync(new[] { Row(Start + builds) });
                await BuildAsync(store, tracker, Start + builds++, running: true);
            }
            await upkeep;

            await AssertSameAsync(store, tracker, Start + builds, "the pass");
            Assert.Equal(0, store.RequestLogDeletes % 2);
            Assert.True(store.RequestLogDeletes > 0);
            Assert.Equal(0, store.OverviewCounts.Differences);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task AFailedRead_IsThrown_AndTheNextOneCountsInFull()
        {
            var (store, tracker) = await OpenAsync();
            await store.InsertRequestsAsync(new[] { Row(Start), Row(Start - 10, "/b", 404) });
            await AssertSameAsync(store, tracker, Start, "the first build");
            await ExecAsync(store, "ALTER TABLE requests RENAME TO requests_gone");
            await Assert.ThrowsAsync<SqliteException>(() => BuildAsync(store, tracker, Start, running: true));
            await ExecAsync(store, "ALTER TABLE requests_gone RENAME TO requests");
            await store.InsertRequestsAsync(new[] { Row(Start + 1) });

            await AssertSameAsync(store, tracker, Start + 2, "the failure");

            Assert.Equal(2, store.OverviewCounts.FullCounts);
            await store.ShutdownAsync();
        }
    }
}
