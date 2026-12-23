using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI.Telemetry;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>The ledger's faster reads answer exactly as reading the rows themselves does: router uptime from router_hours,
    /// and a lane's or the failed calls through their own indexes.</summary>
    public sealed class KliveLLMLedgerReadTests : IDisposable
    {
        private const long Hour = 3_600_000, Day = 24 * Hour;
        private readonly string dir = Directory.CreateTempSubdirectory("klivellm-reads-").FullName;
        private readonly List<IDisposable> owned = new();
        private readonly Random random = new(11);
        private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static long ThisHour => LlmTiers.Align(NowMs, LlmTier.H1);
        private string DbPath => Path.Combine(dir, "klivellm.db");

        public void Dispose()
        {
            foreach (var item in owned) item.Dispose();
            TestSqlitePools.ClearUnder(dir);
            try { Directory.Delete(dir, true); } catch { }
        }

        private LlmTelemetryDb NewDb()
        {
            var db = new LlmTelemetryDb(DbPath);
            db.Migrate();
            return db;
        }

        private static void Sql(LlmTelemetryDb db, string sql, params (string Name, object Value)[] parameters)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
            cmd.ExecuteNonQuery();
        }

        private static async Task Until(Func<bool> condition)
        {
            for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
            Assert.True(condition());
        }

        // ── router_hours ──

        private string HourJson(long ts)
        {
            var latency = new LogHistogram();
            for (int i = random.Next(5); i > 0; i--) latency.Add(random.Next(100, 90_000));
            int up = random.Next(40), degraded = random.Next(10), down = random.Next(10);
            return JsonConvert.SerializeObject(new LlmRouterHour
            {
                Ts = ts, Up = up, Degraded = degraded, Down = down, NoData = 60 - up - degraded - down, ProbeOk = random.Next(60), ProbeFail = random.Next(5),
                LatencyHist = latency.Count > 0 ? LlmRouterHealth.Encode(latency) : null, Gauges = { ["inFlight"] = random.Next(4) },
            });
        }

        /// <summary>As a build without router_hours writes it.</summary>
        private void WriteAsOldBuild(LlmTelemetryDb db, long ts, string router, string? json = null)
            => Sql(db, "INSERT OR REPLACE INTO router_1h(ts, router, payload) VALUES ($ts, $r, $p);", ("$ts", ts), ("$r", router), ("$p", json ?? HourJson(ts)));

        private void SeedOldBuild(LlmTelemetryDb db, int days, params string[] routers)
        {
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO router_1h(ts, router, payload) VALUES ($ts, $r, $p);";
            foreach (string name in new[] { "$ts", "$r", "$p" }) cmd.Parameters.Add(new SqliteParameter { ParameterName = name });
            long hour = ThisHour;
            for (int back = days * 24; back >= 0; back--)
                foreach (string router in routers)
                {
                    cmd.Parameters["$ts"].Value = hour - back * Hour;
                    cmd.Parameters["$r"].Value = router;
                    cmd.Parameters["$p"].Value = HourJson(hour - back * Hour);
                    cmd.ExecuteNonQuery();
                }
            tx.Commit();
        }

        private static void Write(LlmTelemetryDb db, params (long Ts, string Router, string Json)[] rows)
        {
            var batch = new LlmTelemetryDb.Batch();
            foreach (var (ts, router, json) in rows) batch.Routers.Add(("router_1h", ts, router, json));
            db.Write(batch);
        }

        private static List<LlmRouterHourCounts> FromFullHours(LlmTelemetryDb db, long from, string? router = null)
            => db.ReadRouterRows("router_1h", from, long.MaxValue, router).Select(r =>
            {
                var h = JsonConvert.DeserializeObject<LlmRouterHour>(r.Json)!;
                return new LlmRouterHourCounts(r.Ts, r.Router, h.Up, h.Degraded, h.Down, h.NoData, h.ProbeOk, h.ProbeFail);
            }).OrderBy(h => h.Router, StringComparer.Ordinal).ThenBy(h => h.Ts).ToList();

        private static void AssertInStep(LlmTelemetryDb db)
        {
            long from = LlmTiers.Align(NowMs - 90 * Day, LlmTier.H1);
            var counts = db.ReadRouterHours(from, long.MaxValue);
            Assert.NotNull(counts);
            var expected = FromFullHours(db, from);
            Assert.Equal(expected, counts!.OrderBy(h => h.Router, StringComparer.Ordinal).ThenBy(h => h.Ts));
            foreach (string router in expected.Select(h => h.Router).Distinct())
                Assert.Equal(expected.Where(h => h.Router == router), db.ReadRouterHours(from, long.MaxValue, router)!);
        }

        private async Task<LlmService> NewServiceAsync()
        {
            var protector = new OmniSettingsProtector(RandomNumberGenerator.GetBytes(32));
            owned.Add(protector);
            var settings = new OmniGlobalSettingsManager(Path.Combine(dir, "settings"), protector) { serviceID = "settings" };
            await settings.InitializeAsync();
            typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(settings, true);
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService> { settings };
            var doc = new LlmRoutingDocument { Routers = new() { new LlmRouterDefinition { Id = "alpha", Name = "alpha", BaseUrl = "https://alpha.test/v1" } } };
            var llm = new LlmService { serviceID = "11111111", Routing = LlmRoutingStore.InMemory(doc), RouterConfigurationOverride = _ => null };
            llm.ReplaceDataManager(manager);
            return llm;
        }

        private static async Task<string> RouteAsync(string method, params object[] arguments)
        {
            var view = typeof(KliveLLMRoutes).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!;
            var json = JObject.FromObject(await (Task<object>)view.Invoke(null, arguments)!);
            json.Remove("asOf");
            return json.ToString();
        }

        [Fact]
        public async Task RoutersListAndRouterPage_AreTheSame_FromTheCountsAndFromTheFullHours()
        {
            // Router ids compare without case: both spellings are one router to the list.
            SeedOldBuild(NewDb(), 95, "alpha", "airouter", "AIRouter", "deleted-router");
            var llm = await NewServiceAsync();
            await using var ledger = new LlmTelemetry(new LlmTelemetryDb(DbPath), new LlmTelemetryOptions { FlushInterval = TimeSpan.FromMilliseconds(40) });
            ledger.Start();
            llm.Ledger = ledger;
            long now = NowMs;
            ledger.Enqueue(new LlmCallRecord { Service = "Stratum", Lane = "engineer", Router = "alpha", Kind = "tool", Outcome = LlmOutcome.Ok, Flags = LlmCallFlags.Imported, StartedMs = now, EndedMs = now, Attempts = 1, PromptTokens = 900, CompletionTokens = 100 });
            await ledger.FlushAsync();
            await Until(() => ledger.Db.ReadRouterHours(now - 30 * Day, now) != null);
            AssertInStep(ledger.Db);

            var queries = new LlmQueryEngine(ledger.Db, () => LlmPriceBook.InMemory(), llm.BillingOf, llm.RouterNameOf);
            Task<string> Page() => RouteAsync("RouterDetail", llm, ledger, queries, llm.RouterById("alpha")!, new NameValueCollection { ["from"] = (now - Day).ToString(), ["to"] = now.ToString() });
            string list = await RouteAsync("RoutersView", llm), page = await Page();
            await llm.SaveOwnSettingAsync("KliveLLM_RouterHoursTable", "false", OmniSettingType.Bool, "Klives");
            Assert.Equal(await RouteAsync("RoutersView", llm), list);
            Assert.Equal(await Page(), page);

            var alpha = JObject.Parse(list)["routers"]!.Single(r => (string?)r["Id"] == "alpha");
            var month = FromFullHours(ledger.Db, now - 30 * Day, "alpha");
            Assert.Equal(month.Sum(h => h.Up), (int)alpha["uptime"]!["d30"]!["upMinutes"]!);
            Assert.Equal(month.Where(h => h.Ts >= LlmTiers.Align(now - Day, LlmTier.H1)).Sum(h => h.Down), (int)alpha["uptime"]!["h24"]!["downMinutes"]!);
            Assert.Equal(1, (long)alpha["traffic24h"]!["calls"]!);
            Assert.Equal(1000, (long)alpha["traffic24h"]!["tokens"]!);
            Assert.True(((JArray)JObject.Parse(page)["hours"]!).Count > 89 * 24);
        }

        [Theory]
        [InlineData("the settings service is down")]
        [InlineData("the settings cannot be read")]
        public async Task RoutersListAndRouterPage_StillAnswer_When(string what)
        {
            SeedOldBuild(NewDb(), 95, "alpha");
            var llm = await NewServiceAsync();
            await using var ledger = new LlmTelemetry(new LlmTelemetryDb(DbPath), new LlmTelemetryOptions { FlushInterval = TimeSpan.FromMilliseconds(40) });
            ledger.Start();
            llm.Ledger = ledger;
            long now = NowMs;
            await Until(() => ledger.Db.ReadRouterHours(now - 30 * Day, now) != null);
            var queries = new LlmQueryEngine(ledger.Db, () => LlmPriceBook.InMemory(), llm.BillingOf, llm.RouterNameOf);
            Task<string> Page() => RouteAsync("RouterDetail", llm, ledger, queries, llm.RouterById("alpha")!, new NameValueCollection { ["from"] = (now - Day).ToString(), ["to"] = now.ToString() });
            // The cards' keys and models do need the settings; what the ledger holds does not.
            async Task<List<string>> List() => JObject.Parse(await RouteAsync("RoutersView", llm))["routers"]!
                .Select(r => $"{r["Id"]} {r["uptime"]} {r["latency24h"]} {r["traffic24h"]}").ToList();
            var list = await List();
            string page = await Page();

            var active = typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!;
            if (what == "the settings service is down") active.SetValue(llm.GetActiveServices().Single(), false);
            else
            {
                string damaged = Path.Combine(dir, "damaged");
                Directory.CreateDirectory(damaged);
                File.WriteAllText(Path.Combine(damaged, "settings.json"), "{\"Settings\":");
                var protector = new OmniSettingsProtector(RandomNumberGenerator.GetBytes(32));
                owned.Add(protector);
                var settings = new OmniGlobalSettingsManager(damaged, protector) { serviceID = "settings" };
                await Assert.ThrowsAsync<InvalidDataException>(settings.InitializeAsync);
                active.SetValue(settings, true);
                llm.GetActiveServices()[0] = settings;
            }
            Assert.Equal(list, await List());
            Assert.Equal(page, await Page());
        }

        [Fact]
        public void EveryWrite_ShowsInTheNextRead_AndAFailedOneInNeither()
        {
            var db = NewDb();
            SeedOldBuild(db, 3, "alpha", "beta");
            Assert.Null(db.ReadRouterHours(NowMs - Day, NowMs));
            Assert.False(db.CheckRouterHours());
            Assert.Null(db.ReadRouterHours(NowMs - Day, NowMs));
            db.FillRouterHours(CancellationToken.None);
            AssertInStep(db);

            for (int i = 0; i < 5; i++)
            {
                // The open hour again with another minute, a new router, and an hour held through a fault.
                Write(db, (ThisHour, "alpha", HourJson(ThisHour)), (ThisHour, "gamma", HourJson(ThisHour)), (ThisHour - 2 * Day, "beta", HourJson(ThisHour - 2 * Day)));
                AssertInStep(db);
            }

            var before = FromFullHours(db, 0);
            var failing = new LlmTelemetryDb.Batch();
            failing.Routers.Add(("router_1h", ThisHour, "alpha", HourJson(ThisHour)));
            failing.Marks.Add((NowMs, null!, "no kind", null));
            Assert.ThrowsAny<Exception>(() => db.Write(failing));
            Assert.Equal(before, FromFullHours(db, 0));
            AssertInStep(db);

            Assert.True(db.Prune("router_1h", "ts", ThisHour - Day) > 0);
            AssertInStep(db);
            Assert.DoesNotContain(db.ReadRouterHours(NowMs - 90 * Day, long.MaxValue)!, h => h.Ts < ThisHour - Day);

            // Another start finds it complete; a longer window than it covers is not answered from it.
            var restarted = new LlmTelemetryDb(DbPath);
            Assert.True(restarted.CheckRouterHours());
            AssertInStep(restarted);
            Assert.Null(restarted.ReadRouterHours(NowMs - 200 * Day, NowMs));
        }

        [Theory]
        [InlineData("a newer hour")]
        [InlineData("the same hour")]
        [InlineData("a fill cut short")]
        [InlineData("dropped")]
        public void WhatHappenedWithoutThisBuild_IsFoundAtTheNextStart(string what)
        {
            var db = NewDb();
            SeedOldBuild(db, 3, "alpha", "beta");
            WriteAsOldBuild(db, ThisHour, "alpha", JsonConvert.SerializeObject(new LlmRouterHour { Ts = ThisHour, Up = 5 }));
            db.CheckRouterHours();
            db.FillRouterHours(CancellationToken.None);
            switch (what)
            {
                case "a newer hour":
                    WriteAsOldBuild(db, ThisHour + Hour, "alpha");
                    WriteAsOldBuild(db, ThisHour, "beta");
                    break;
                case "the same hour": WriteAsOldBuild(db, ThisHour, "alpha", JsonConvert.SerializeObject(new LlmRouterHour { Ts = ThisHour, Up = 6 })); break;
                case "a fill cut short": Sql(db, "DELETE FROM router_hours WHERE router = '' OR router = 'beta';"); break;
                default: Sql(db, "DROP TABLE router_hours;"); break;
            }
            var next = new LlmTelemetryDb(DbPath);
            Assert.False(next.CheckRouterHours());
            Assert.Null(next.ReadRouterHours(NowMs - Day, NowMs));
            next.FillRouterHours(CancellationToken.None);
            AssertInStep(next);
        }

        [Fact]
        public void AStartThatCouldNotCheckTheCounts_LeavesThemForTheNextOneToFill()
        {
            var db = NewDb();
            SeedOldBuild(db, 3, "alpha", "beta");
            db.CheckRouterHours();
            db.FillRouterHours(CancellationToken.None);
            long next = ThisHour + Hour;
            WriteAsOldBuild(db, next, "alpha");
            WriteAsOldBuild(db, next, "beta");

            // Finding the older build's hours, the check cannot empty the counts.
            Sql(db, "CREATE TRIGGER stuck BEFORE DELETE ON router_hours BEGIN SELECT RAISE(ABORT, 'the disk is full'); END;");
            var unchecked_ = new LlmTelemetryDb(DbPath);
            Assert.ThrowsAny<SqliteException>(() => unchecked_.CheckRouterHours());
            Sql(db, "DROP TRIGGER stuck;");
            Write(unchecked_, (next + Hour, "alpha", HourJson(next + Hour)), (next + Hour, "beta", HourJson(next + Hour)));
            Assert.Null(unchecked_.ReadRouterHours(NowMs - Day, NowMs));

            // The newest hour is in both tables by now; the older build's is not.
            var restarted = new LlmTelemetryDb(DbPath);
            Assert.False(restarted.CheckRouterHours());
            restarted.FillRouterHours(CancellationToken.None);
            AssertInStep(restarted);
        }

        [Fact]
        public async Task HoursWrittenDuringTheFill_AreKept()
        {
            var db = NewDb();
            SeedOldBuild(db, 90, "alpha", "beta");
            db.CheckRouterHours();
            var rows = Enumerable.Range(0, 300).Select(_ => LlmTiers.Align(NowMs - random.Next(89) * Day, LlmTier.H1)).Select(ts => (ts, "alpha", HourJson(ts))).ToArray();
            var writes = Task.Run(() => { foreach (var row in rows) Write(db, row); });
            db.FillRouterHours(CancellationToken.None);
            await writes;
            AssertInStep(db);
        }

        [Fact]
        public void ADamagedHour_KeepsTheCountsUnused()
        {
            var db = NewDb();
            SeedOldBuild(db, 3, "alpha");
            WriteAsOldBuild(db, ThisHour - Day, "alpha", "{\"Up\":");
            db.CheckRouterHours();
            Assert.ThrowsAny<JsonException>(() => db.FillRouterHours(CancellationToken.None));
            Assert.Null(db.ReadRouterHours(NowMs - Day, NowMs));

            // One written later takes back what was complete.
            WriteAsOldBuild(db, ThisHour - Day, "alpha");
            db.FillRouterHours(CancellationToken.None);
            AssertInStep(db);
            Write(db, (ThisHour, "alpha", "{\"Up\":"));
            Assert.Null(db.ReadRouterHours(NowMs - Day, NowMs));
            Assert.False(new LlmTelemetryDb(DbPath).CheckRouterHours());
        }

        [Fact]
        public void CallsAndTokens_ReadWhatTheWholeRowHolds()
        {
            var agg = new LlmAggregate();
            for (int i = 0; i < 50; i++)
                agg.Add(new LlmCallRecord { Outcome = LlmOutcome.Ok, Attempts = 1, PromptTokens = random.Next(1_000_000), CompletionTokens = random.Next(9_000), TotalMs = random.Next(60_000) });
            var whole = LlmAggregate.FromBytes(agg.ToBytes());
            Assert.Equal((whole.Calls, whole.TotalTokens), LlmAggregate.CallsAndTokens(agg.ToBytes()));
            Assert.Equal((0L, 0L), LlmAggregate.CallsAndTokens(Array.Empty<byte>()));
        }

        // ── the calls list ──

        private static readonly (string Service, string Lane)[] Lanes = { ("A", "busy"), ("A", "quiet"), ("B", "busy"), ("B", "x/y"), ("B/x", "y"), ("C", "") };

        private List<LlmCallRecord> Calls(int count, long firstId, long from, long to)
            => Enumerable.Range(0, count).Select(i =>
            {
                var (service, lane) = random.Next(100) < 80 ? Lanes[0] : Lanes[random.Next(Lanes.Length)];
                string outcome = random.Next(20) == 0 ? LlmOutcome.All[random.Next(1, LlmOutcome.All.Length)] : LlmOutcome.Ok;
                // Whole minutes, so many calls end at the same time and only the id orders them.
                long ended = LlmTiers.Align(from + random.NextInt64(to - from), LlmTier.M1);
                return new LlmCallRecord
                {
                    // Calls made without the ledger have ids below zero.
                    Id = i % 50 == 0 ? -(firstId + i) : firstId + i,
                    Service = service, Lane = lane, Router = random.Next(10) == 0 ? "alpha" : "airouter", Kind = "tool", Outcome = outcome, StartedMs = ended - 500, EndedMs = ended,
                    Attempts = 1, TotalMs = random.Next(1, 50), PromptTokens = random.Next(100),
                    AttemptLog = new() { new("airouter", outcome, 200, 0, 5) },
                };
            }).ToList();

        private static void WriteCalls(LlmTelemetryDb db, List<LlmCallRecord> calls)
        {
            var batch = new LlmTelemetryDb.Batch();
            batch.Calls.AddRange(calls);
            db.Write(batch);
        }

        /// <summary>Every combination of the filters the page sends, each read to its end a page at a time.</summary>
        private static List<string> EveryList(LlmTelemetryDb db, long from, long to)
        {
            var lists = new List<string>();
            foreach (string sort in new[] { "newest", "oldest", "slowest" })
                foreach (string[]? lanes in new[] { null, new[] { "A/busy" }, new[] { "A/quiet" }, new[] { "B/x/y" }, new[] { "C/" }, new[] { "none" }, new[] { "no/lane" }, new[] { "A/quiet", "B/busy" } })
                    foreach (bool failed in new[] { false, true })
                        foreach (var (services, routers) in new (string[]?, string[]?)[] { (null, null), (new[] { "A" }, null), (null, new[] { "alpha" }) })
                        {
                            var filter = new LlmCallFilter { FromMs = from, ToMs = to, Lanes = lanes, FailedOnly = failed, Services = services, Routers = routers, Sort = sort, Limit = 400 };
                            while (true)
                            {
                                var page = db.QueryCalls(filter, out _);
                                lists.Add(JsonConvert.SerializeObject(page));
                                if (page.Count < filter.Limit) break;
                                (filter.BeforeMs, filter.BeforeId, filter.Offset) = (page[^1].EndedMs, page[^1].Id, filter.Offset + page.Count);
                            }
                        }
            return lists;
        }

        [Fact]
        public void CallLists_AreTheSame_WithAndWithoutTheirIndexes()
        {
            var db = NewDb();
            long to = NowMs, from = to - Day;
            WriteCalls(db, Calls(2_000, 1, from, to));
            var before = EveryList(db, from + Hour, to - Hour);
            Assert.Equal(2, db.BuildCallIndexes(TimeSpan.FromMinutes(1), CancellationToken.None).Count);
            Assert.Equal(before, EveryList(db, from + Hour, to - Hour));
            Assert.Empty(db.BuildCallIndexes(TimeSpan.FromMinutes(1), CancellationToken.None));

            // The next read holds what was just written, and what was pruned is gone from it.
            var failed = Calls(1, 90_000, from, to)[0];
            (failed.Service, failed.Lane, failed.Outcome, failed.EndedMs) = ("A", "quiet", LlmOutcome.Timeout, to + 1);
            WriteCalls(db, new List<LlmCallRecord> { failed });
            var newest = new LlmCallFilter { FromMs = from, Lanes = new[] { "A/quiet" }, FailedOnly = true, Limit = 1 };
            Assert.Equal(failed.Id, db.QueryCalls(newest, out _).Single().Id);
            db.Prune("calls", "ended_ms", to + 2);
            Assert.Empty(db.QueryCalls(newest, out _));

            // An index somebody dropped is not asked for.
            Sql(db, "DROP INDEX ix_calls_failed; DROP INDEX ix_calls_lane;");
            Assert.Empty(db.QueryCalls(newest, out _));
        }

        [Fact]
        public void AListWithoutAttempts_DiffersInNothingElse()
        {
            var db = NewDb();
            WriteCalls(db, Calls(300, 1, NowMs - Day, NowMs));
            var with = db.QueryCalls(new LlmCallFilter { Limit = 300 }, out _);
            var without = db.QueryCalls(new LlmCallFilter { Limit = 300, WithAttemptLog = false }, out _);
            Assert.All(with, c => Assert.NotNull(c.AttemptLog));
            Assert.All(without, c => Assert.Null(c.AttemptLog));
            foreach (var call in with) call.AttemptLog = null;
            Assert.Equal(JsonConvert.SerializeObject(with), JsonConvert.SerializeObject(without));
        }

        [Fact]
        public async Task CallsRecordedWhileTheIndexesAreBuilt_AreAllThere_AndABuildCutShortLeavesNothing()
        {
            var db = NewDb();
            long to = NowMs, from = to - Day;
            WriteCalls(db, Calls(2_000, 1, from, to));

            // Too long a hold is undone. (On a fast machine it may be over before the limit is noticed.)
            var cut = Record.Exception(() => db.BuildCallIndexes(TimeSpan.Zero, CancellationToken.None));
            if (cut != null) Assert.IsType<SqliteException>(cut);
            Assert.Equal(1, db.WriteLock.CurrentCount);
            Assert.ThrowsAny<OperationCanceledException>(() => { Sql(db, "DROP INDEX IF EXISTS ix_calls_lane;"); db.BuildCallIndexes(TimeSpan.FromMinutes(1), new CancellationToken(true)); });

            var batches = Enumerable.Range(0, 40).Select(i => Calls(25, 20_000 + i * 25, from, to)).ToList();
            var writes = Task.Run(() => { foreach (var batch in batches) WriteCalls(db, batch); });
            db.BuildCallIndexes(TimeSpan.FromMinutes(1), CancellationToken.None);
            await writes;
            var indexed = EveryList(db, from, to);
            Sql(db, "DROP INDEX ix_calls_failed; DROP INDEX ix_calls_lane;");
            Assert.Equal(EveryList(db, from, to), indexed);
            Assert.Equal(3_000, Count(db, "SELECT COUNT(*) FROM calls;"));
        }

        [Fact]
        public async Task TheLedgersStart_BuildsTheIndexes()
        {
            await using var ledger = new LlmTelemetry(new LlmTelemetryDb(DbPath), new LlmTelemetryOptions { FlushInterval = TimeSpan.FromMilliseconds(40) });
            ledger.Start();
            await Until(() => Count(ledger.Db, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('ix_calls_lane', 'ix_calls_failed');") == 2);
        }

        private static long Count(LlmTelemetryDb db, string sql)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }
    }
}
