using Newtonsoft.Json;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using System.Collections.Specialized;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>The ledger's newest summary rows in memory answer exactly as its file does, whatever happens to either; and
    /// an index build that failed is not repeated at every start.</summary>
    public sealed class KliveLLMRecentRowsTests : IDisposable
    {
        private const long Minute = 60_000, Hour = 60 * Minute, Day = 24 * Hour;
        private readonly string dir = Directory.CreateTempSubdirectory("klivellm-recent-").FullName;
        private readonly Random random = new(5);
        private readonly List<string> said = new();
        private readonly LlmTelemetryDb db;
        /// <summary>The same file, read without anything in memory.</summary>
        private readonly LlmTelemetryDb file;
        private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public KliveLLMRecentRowsTests()
        {
            string path = Path.Combine(dir, "klivellm.db");
            db = new LlmTelemetryDb(path);
            db.Migrate();
            db.CheckRouterHours();
            db.FillRouterHours(CancellationToken.None);
            long hour = LlmTiers.Align(NowMs, LlmTier.H1);
            var first = new LlmTelemetryDb.Batch();
            first.Routers.Add(("router_1h", hour, "alpha", JsonConvert.SerializeObject(new LlmRouterHour { Ts = hour, Up = 1 })));
            db.Write(first);
            db.Recent.Log = message => { lock (said) said.Add(message); };
            db.Recent.Enabled = true;
            file = new LlmTelemetryDb(path);
            // An empty router_1h counts as one that was never copied, so there is an hour in it.
            Assert.True(file.CheckRouterHours());
        }

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dir);
            try { Directory.Delete(dir, true); } catch { }
        }

        private void Sql(string sql)
        {
            using var conn = file.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static readonly string[] Routers = { "airouter", "alpha", "Beta", "" };
        private static readonly (string Service, string Lane)[] Lanes = { ("A", "busy"), ("A", "Quiet"), ("B", "x/y"), ("B/x", "y"), ("a", "busy"), ("é", "") };

        private LlmAggregate Agg(int calls)
        {
            var agg = new LlmAggregate();
            for (int i = 0; i < calls; i++)
                agg.Add(new LlmCallRecord
                {
                    Outcome = random.Next(9) == 0 ? LlmOutcome.Timeout : LlmOutcome.Ok, Attempts = 1, TotalMs = random.Next(1, 60_000), ProviderMs = random.Next(1, 50_000),
                    PromptTokens = random.Next(100_000), CompletionTokens = random.Next(9_000), CostUsd = random.NextDouble() / 7, CacheMetrics = true,
                });
            return agg;
        }

        private LlmTelemetryDb.Batch RandomBatch(int rows, long now)
        {
            var batch = new LlmTelemetryDb.Batch();
            for (int i = 0; i < rows; i++)
            {
                var tier = LlmTiers.All[random.Next(3)];
                long back = tier switch { LlmTier.M1 => random.NextInt64(55 * Hour), LlmTier.H1 => random.NextInt64(35 * Day), _ => random.NextInt64(200 * Day) };
                var (service, lane) = Lanes[random.Next(Lanes.Length)];
                batch.Aggregates.Add((new LlmAggKey(tier, LlmTiers.Align(now - back, tier), service, lane, Routers[random.Next(Routers.Length)],
                    random.Next(2) == 0 ? "" : "host", "model-" + random.Next(4), random.Next(2) == 0 ? "tool" : "chat"), Agg(random.Next(1, 4))));
            }
            for (int i = 0; i < 6; i++)
            {
                long hour = LlmTiers.Align(now - random.NextInt64(40 * Day) * random.Next(2), LlmTier.H1);
                batch.Routers.Add(("router_1h", hour, Routers[random.Next(3)], JsonConvert.SerializeObject(new LlmRouterHour { Ts = hour, Up = random.Next(60), ProbeOk = random.Next(60) })));
                // Several at the same time: only the id orders them.
                batch.Marks.Add((LlmTiers.Align(now - random.NextInt64(3 * Day), LlmTier.H1), "routing", "mark " + random.Next(1000) + " \U0001F600", random.Next(2) == 0 ? null : "why"));
            }
            return batch;
        }

        /// <summary>Everything the page reads, as the JSON it would be sent.</summary>
        private static List<string> Everything(LlmTelemetryDb from, long now)
        {
            var book = LlmPriceBook.InMemory();
            var queries = new LlmQueryEngine(from, () => book, _ => LlmBilling.PerToken, id => id);
            var answers = new List<string>();
            void Add(object? answer) => answers.Add(JsonConvert.SerializeObject(answer));
            foreach (string range in new[] { "24h", "7d", "30d" })
                foreach (string filter in new[] { "", "lane=B/x/y", "service=A&router=alpha", "model=model-1,model-2", "service=none" })
                {
                    var parameters = System.Web.HttpUtility.ParseQueryString(filter);
                    parameters["range"] = range;
                    parameters["groupBy"] = "lane";
                    parameters["compare"] = "1";
                    Assert.True(LlmQuerySpec.TryParse(new NameValueCollection(parameters), now, now - 200 * Day, new LlmTelemetryOptions(), out var spec, out string? error, "24h"), error);
                    Add(queries.Overview(spec));
                    Add(queries.Series(spec));
                    Add(queries.Breakdown(spec, "calls"));
                    Add(queries.Simulator(spec));
                }
            foreach (var tier in LlmTiers.All)
            {
                Add(from.ReadTraffic(tier, now - Day, now + Hour));
                foreach (long back in new[] { Hour, 48 * Hour, 60 * Hour, 32 * Day, 190 * Day })
                    Add(from.ReadAggregates(tier, now - back, now).Select(r => new { r.Ts, r.Service, r.Lane, r.Router, r.Provider, r.Model, r.Kind, Bytes = r.Agg.ToBytes() }));
            }
            foreach (string? router in new[] { null, "alpha", "Beta", "beta", "" })
                foreach (long back in new[] { Day, 30 * Day, 60 * Day })
                {
                    Add(from.ReadRouterHours(now - back, now + Hour, router));
                    Add(from.ReadRouterRows("router_1h", now - back, now + Hour, router));
                }
            foreach (int limit in new[] { 1, 7, 300 }) Add(from.ReadMarks(now - 2 * Day, now, limit));
            return answers;
        }

        private void AssertSame()
        {
            long now = NowMs;
            Assert.Equal(Everything(file, now), Everything(db, now));
        }

        private static readonly string[] Kept = { "agg_1m", "agg_1h", "agg_1d", "router_1h", "router_hours", "marks" };

        [Fact]
        public void EveryAnswer_IsTheSameAsTheFiles_BeforeAndAfterEveryWrite()
        {
            db.Write(RandomBatch(400, NowMs));
            AssertSame();
            Assert.All(Kept, t => Assert.True(db.Recent.IsLoaded(t), t));
            for (int i = 0; i < 4; i++)
            {
                db.Write(RandomBatch(60, NowMs));
                AssertSame();
            }
            foreach (string table in new[] { "agg_1m", "agg_1h", "agg_1d", "router_1h", "marks" })
            {
                db.Prune(table, "ts", NowMs - 20 * Hour);
                AssertSame();
            }
            Assert.All(Kept, t => Assert.True(db.Recent.IsLoaded(t), t));
        }

        [Fact]
        public void AWindowThatIsKept_IsNotReadFromTheFileAgain_ExceptForBudgets_OrSwitchedOff()
        {
            long now = NowMs;
            db.Write(RandomBatch(200, now));
            int rows = db.ReadAggregates(LlmTier.D1, now - 30 * Day, now).Count;
            Assert.True(rows > 0);
            Sql("DELETE FROM agg_1d;");
            Assert.Equal(rows, db.ReadAggregates(LlmTier.D1, now - 30 * Day, now).Count);
            Assert.Empty(db.ReadAggregatesFromFile(LlmTier.D1, now - 30 * Day, now));
            db.Recent.Enabled = false;
            Assert.Empty(db.ReadAggregates(LlmTier.D1, now - 30 * Day, now));
        }

        [Fact]
        public void ARowReadFromMemory_IsTheReadersOwn()
        {
            long now = NowMs;
            db.Write(RandomBatch(100, now));
            foreach (var row in db.ReadAggregates(LlmTier.D1, now - 100 * Day, now)) row.Agg.Calls += 1000;
            AssertSame();
        }

        [Fact]
        public void WhatIsWrittenAndPrunedWhileATableIsRead_IsInTheResult()
        {
            long now = NowMs;
            db.Write(RandomBatch(300, now));
            var during = new HashSet<string>();
            db.Recent.RowsRead = table =>
            {
                during.Add(table);
                db.Write(RandomBatch(60, now));
                if (table.StartsWith("agg_") || table is "router_1h" or "marks") db.Prune(table, "ts", now - 10 * Hour);
                if (table == "router_hours") db.Prune("router_1h", "ts", now - 20 * Day);
                // Rows older than the cut-off, written after it: a call that was held back.
                db.Write(RandomBatch(60, now));
            };
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            db.Recent.RowsRead = null;
            Assert.Equal(Kept.Order(), during.Order());
            Assert.All(Kept, t => Assert.True(db.Recent.IsLoaded(t), t));
            AssertSame();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ACommitThatFails_LeavesNothingInMemoryThatIsNotInTheFile(bool whileLoading)
        {
            long now = NowMs;
            db.Write(RandomBatch(200, now));
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            // The broken reference is only looked at by the commit itself.
            Sql("CREATE TABLE parent(id INTEGER PRIMARY KEY); CREATE TABLE child(id INTEGER REFERENCES parent(id) DEFERRABLE INITIALLY DEFERRED); " +
                "CREATE TRIGGER broken AFTER INSERT ON marks BEGIN INSERT INTO child VALUES (1); END;");
            var batch = RandomBatch(100, now);
            if (whileLoading)
            {
                db.Recent.Drop(new[] { "agg_1m" });
                db.Recent.RowsRead = _ => Assert.ThrowsAny<Exception>(() => db.Write(batch));
                db.ReadAggregates(LlmTier.M1, now - Hour, now);
                db.Recent.RowsRead = null;
            }
            else Assert.ThrowsAny<Exception>(() => db.Write(batch));
            Assert.All(Kept, t => Assert.False(db.Recent.IsLoaded(t), t));
            Assert.Equal(1, db.WriteLock.CurrentCount);
            Sql("DROP TRIGGER broken;");
            AssertSame();
            db.Write(batch);
            AssertSame();
        }

        [Fact]
        public void AWriteThatFailsBeforeItsCommit_ChangesNothing()
        {
            long now = NowMs;
            db.Write(RandomBatch(200, now));
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            var batch = RandomBatch(50, now);
            batch.Marks.Add((now, null!, "no kind", null));
            Assert.ThrowsAny<Exception>(() => db.Write(batch));
            Assert.All(Kept, t => Assert.True(db.Recent.IsLoaded(t), t));
            AssertSame();
        }

        [Fact]
        public async Task ABatch_IsSeenWholeOrNotAtAll_AndLoadsRaceWithWrites()
        {
            long now = NowMs, minute = LlmTiers.Align(now, LlmTier.M1);
            void WritePair(int calls)
            {
                var agg = new LlmAggregate { Calls = calls };
                var batch = new LlmTelemetryDb.Batch();
                foreach (string lane in new[] { "one", "two" }) batch.Aggregates.Add((new LlmAggKey(LlmTier.M1, minute, "S", lane, "r", "", "m", "tool"), agg));
                db.Write(batch);
            }
            WritePair(1);
            using var done = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                long last = 0;
                while (!done.IsCancellationRequested)
                {
                    var rows = db.ReadAggregates(LlmTier.M1, now - Hour, now + Hour);
                    Assert.Equal(2, rows.Count);
                    Assert.Equal(rows[0].Agg.Calls, rows[1].Agg.Calls);
                    last = Math.Max(last, rows[0].Agg.Calls);
                }
                return last;
            })).ToArray();
            for (int i = 2; i <= 200; i++)
            {
                WritePair(i);
                // What a write returned from is in the next read, also when the table is being loaded again.
                if (i % 10 == 0) db.Recent.Drop(new[] { "agg_1m" });
                Assert.Equal(i, db.ReadAggregates(LlmTier.M1, now - Hour, now + Hour)[0].Agg.Calls);
            }
            done.Cancel();
            await Task.WhenAll(readers);
        }

        [Fact]
        public void AfterADay_TheFileIsReadAgain_AndItsRowsWin()
        {
            long now = NowMs;
            db.Write(RandomBatch(300, now));
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            Sql("DELETE FROM agg_1d WHERE service = 'A';");
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            Assert.Contains(db.ReadAggregates(LlmTier.D1, now - 100 * Day, now), r => r.Service == "A");

            // An unreadable file does not take away what is there.
            db.Recent.UtcNow = () => DateTime.UtcNow.AddHours(25);
            db.Recent.RowsRead = _ => throw new IOException("the disk is gone");
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            Assert.True(db.Recent.IsLoaded("agg_1d"));
            Assert.Contains(db.ReadAggregates(LlmTier.D1, now - 100 * Day, now), r => r.Service == "A");

            db.Recent.RowsRead = null;
            db.Recent.UtcNow = () => DateTime.UtcNow.AddHours(26);
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            Assert.DoesNotContain(db.ReadAggregates(LlmTier.D1, now - 100 * Day, now), r => r.Service == "A");
            Assert.Contains(said, m => m.Contains("rows of agg_1d in memory were not as in the file"));
            Assert.DoesNotContain(said, m => m.Contains("rows of agg_1h in memory were not as in the file"));
            Assert.Equal(1, db.WriteLock.CurrentCount);
        }

        [Fact]
        public void ACopyThatCannotBeReadAgainForTwoDays_IsNotUsedAnyLonger()
        {
            db.Write(RandomBatch(100, NowMs));
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            db.Recent.UtcNow = () => DateTime.UtcNow.AddHours(49);
            db.Recent.RowsRead = _ => throw new IOException("the disk is gone");
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            Assert.All(Kept, t => Assert.False(db.Recent.IsLoaded(t), t));
            AssertSame();
        }

        [Fact]
        public void ANameTheFileSortsDifferently_LeavesItsTableToTheFile()
        {
            long now = NowMs;
            db.Write(RandomBatch(100, now));
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            var odd = new LlmTelemetryDb.Batch();
            foreach (string model in new[] { "\U0001F600", "\uFF21", "half \uD83D" })
                odd.Aggregates.Add((new LlmAggKey(LlmTier.M1, LlmTiers.Align(now, LlmTier.M1), "A", "busy", "alpha", "", model, "tool"), Agg(1)));
            db.Write(odd);
            Assert.False(db.Recent.IsLoaded("agg_1m"));
            Assert.True(db.Recent.IsLoaded("agg_1d"));
            AssertSame();
        }

        [Fact]
        public void MoreThanTheLimit_LetsTheOldestHoursGoToTheFileFirst()
        {
            db.Write(RandomBatch(900, NowMs));
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            db.Recent.MaxBytes = db.Recent.Bytes - 10_000;
            db.Write(RandomBatch(1, NowMs));
            Assert.True(db.Recent.Bytes <= db.Recent.MaxBytes);
            Assert.All(Kept, t => Assert.True(db.Recent.IsLoaded(t), t));
            AssertSame();
            // Far too little, also for a single table while it is read.
            db.Recent.MaxBytes = 5_000;
            db.Recent.DropAll();
            db.Recent.LoadMissingOrOld(CancellationToken.None);
            Assert.True(db.Recent.Bytes <= 5_000);
            AssertSame();
        }

        [Fact]
        public void ALoadThatIsStopped_LeavesTheReadToTheFile()
        {
            db.Write(RandomBatch(100, NowMs));
            db.Recent.Stopping = new CancellationToken(true);
            AssertSame();
            Assert.All(Kept, t => Assert.False(db.Recent.IsLoaded(t), t));
            Assert.ThrowsAny<OperationCanceledException>(() => db.Recent.LoadMissingOrOld(new CancellationToken(true)));
        }

        [Fact]
        public async Task ALedgerWithItsRowsInMemory_AnswersLikeItsFile_AndSoDoesTheNextStart()
        {
            for (int start = 1; start <= 2; start++)
            {
                var own = new LlmTelemetryDb(db.Path);
                own.Recent.Enabled = true;
                await using var ledger = new LlmTelemetry(own, new LlmTelemetryOptions { FlushInterval = TimeSpan.FromMilliseconds(40) }) { RecentLoadDelay = TimeSpan.Zero };
                ledger.Start();
                for (int i = 0; i < 300; i++)
                    ledger.Enqueue(new LlmCallRecord { Service = "A", Lane = "busy", Router = "alpha", Kind = "tool", Outcome = LlmOutcome.Ok, StartedMs = NowMs, EndedMs = NowMs, Attempts = 1, PromptTokens = i });
                long now = NowMs;
                for (int i = 0; i < 500 && ledger.Db.ReadAggregates(LlmTier.D1, now - 2 * Day, now + Day).Sum(r => r.Agg.Calls) < 300 * start; i++) await Task.Delay(20);
                Assert.Equal(300 * start, ledger.Db.ReadAggregates(LlmTier.D1, now - 2 * Day, now + Day).Sum(r => r.Agg.Calls));
                Assert.Equal(300 * start, ledger.Db.ReadAggregatesFromFile(LlmTier.D1, now - 2 * Day, now + Day).Sum(r => r.Agg.Calls));
                Assert.True(own.Recent.IsLoaded("agg_1d"));
            }
        }

        // ── the calls' indexes ──

        [Fact]
        public void ABuildThatFailed_IsNotRepeatedAtTheNextStart_ButLater()
        {
            const string stuck = "ix_calls_failed", other = "ix_calls_lane";
            Sql($"CREATE TABLE {stuck}(x);"); // no index can have a table's name
            List<(string Index, TimeSpan Held, string? Error)> Start() => new LlmTelemetryDb(db.Path).BuildCallIndexes(TimeSpan.FromMinutes(1), CancellationToken.None, skipFailed: true);
            void NoteAsOf(TimeSpan ago, int tries) => db.SetMeta(LlmTelemetryDb.IndexAttemptKey(stuck),
                JsonConvert.SerializeObject(new LlmTelemetryDb.IndexAttempt { Utc = DateTime.UtcNow - ago, Tries = tries, Error = "interrupted" }));

            Assert.Equal(new[] { stuck, other }, Start().Select(t => t.Index));
            var noted = db.ReadIndexAttempt(stuck)!;
            Assert.Equal(1, noted.Tries);
            Assert.NotNull(noted.Error);
            Assert.Null(db.ReadIndexAttempt(other));
            Assert.Empty(Start());

            NoteAsOf(TimeSpan.FromHours(25), 2);
            Assert.Equal(stuck, Start().Single().Index);
            Assert.Equal(3, db.ReadIndexAttempt(stuck)!.Tries);
            NoteAsOf(TimeSpan.FromDays(6), 3);
            Assert.Empty(Start());

            // Unreadable, or from a clock that was ahead: tried.
            db.SetMeta(LlmTelemetryDb.IndexAttemptKey(stuck), "{\"Utc\":");
            Assert.NotNull(Start().Single().Error);
            NoteAsOf(-TimeSpan.FromDays(400), 3);
            Assert.NotNull(Start().Single().Error);

            Sql($"DROP TABLE {stuck};");
            NoteAsOf(TimeSpan.FromDays(8), 3);
            Assert.Null(Start().Single().Error);
            Assert.Null(db.ReadIndexAttempt(stuck));

            // The index itself is asked for, not the note.
            Sql($"DROP INDEX {stuck};");
            Assert.Null(Start().Single().Error);
        }

        [Fact]
        public void TheWholeFileIsRead_BesideAWriter()
        {
            if (!OperatingSystem.IsWindows()) return;
            db.Write(RandomBatch(300, NowMs));
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO meta(key, value) VALUES ('open', 'yes');";
            cmd.ExecuteNonQuery();
            long size = new[] { "", "-wal" }.Sum(suffix =>
            {
                using var part = new FileStream(db.Path + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return part.Length;
            });
            Assert.Equal(size, db.ReadIntoFileCache(CancellationToken.None).Bytes);
            tx.Commit();
            Assert.Equal("yes", db.GetMeta("open"));
            Assert.ThrowsAny<OperationCanceledException>(() => db.ReadIntoFileCache(new CancellationToken(true)));
        }

        [Fact]
        public async Task ALedgerThatWaitsWithItsIndexes_StopsAtOnce()
        {
            var ledger = new LlmTelemetry(new LlmTelemetryDb(db.Path)) { IndexBuildDelay = TimeSpan.FromMinutes(30) };
            ledger.Start();
            await Task.Delay(200);
            var stopping = System.Diagnostics.Stopwatch.StartNew();
            await ledger.DisposeAsync();
            Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(8), $"It took {stopping.Elapsed}.");
            Assert.Equal(2, db.BuildCallIndexes(TimeSpan.FromMinutes(1), CancellationToken.None).Count);
        }
    }
}
