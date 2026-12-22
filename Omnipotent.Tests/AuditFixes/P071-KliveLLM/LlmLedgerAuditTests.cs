using System.Collections.Specialized;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.P071KliveLLM
{
    /// <summary>The ledger through database faults and restarts, a resumed import, unpriced spend and bucket widths.</summary>
    public class LlmLedgerAuditTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "klivellm-audit-" + Guid.NewGuid().ToString("N"));
        private readonly LlmPriceBook book = LlmPriceBook.InMemory();
        private string DbPath => Path.Combine(dir, "klivellm.db");
        private string SpoolPath => DbPath + ".unwritten.jsonl";
        private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public LlmLedgerAuditTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }

        private LlmTelemetry Start(int heldCalls = 20_000)
        {
            var ledger = new LlmTelemetry(new LlmTelemetryDb(DbPath), new LlmTelemetryOptions { FlushInterval = TimeSpan.FromMilliseconds(40), HeldCalls = heldCalls }, () => book);
            ledger.Start();
            return ledger;
        }

        private void Sql(string sql)
        {
            using var conn = new LlmTelemetryDb(DbPath).Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static LlmCallRecord Call(string service = "Stratum", string lane = "engineer", string model = "mystery-1", double? cost = null) => new()
        {
            StartedMs = NowMs - 1_000, EndedMs = NowMs, Service = service, Lane = lane, Subject = "s1", Kind = "tool", Router = "added", ModelServed = model,
            Attempts = 1, PromptTokens = 900_000, CompletionTokens = 100_000, CostUsd = cost, Billing = "per_token", TotalMs = 1_000, ProviderMs = 900,
        };

        private static async Task Until(Func<bool> condition)
        {
            for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
            Assert.True(condition());
        }

        private static (long Rows, long Counted, long Subjects) Totals(LlmTelemetry ledger)
        {
            long now = NowMs;
            return (ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = now + 60_000, Limit = 500 }, out _).Count,
                ledger.Db.ReadAggregates(LlmTier.D1, 0, now + 86_400_000).Sum(r => r.Agg.Calls),
                ledger.Db.ReadSubjects(0, now + 86_400_000, null).Sum(r => r.Agg.Calls));
        }

        [Fact]
        public async Task CallsKeptThroughAFault_SurviveFailedReads_AndAreCountedOnce()
        {
            await using var ledger = Start();
            ledger.Enqueue(Call());
            await ledger.FlushAsync();

            // First only the write fails, then the reads of new aggregates do too, while calls are held.
            Sql("ALTER TABLE calls RENAME TO calls_away;");
            ledger.Enqueue(Call());
            await Until(() => ledger.Backlog == 1);
            Sql("ALTER TABLE agg_1h RENAME TO agg_1h_away;");
            ledger.Enqueue(Call(lane: "summary"));
            ledger.Enqueue(Call(lane: "summary"));
            await Until(() => ledger.Backlog == 3);
            Assert.True(File.Exists(SpoolPath));
            // Budgets keep counting while the database is away.
            Assert.Equal(4_000_000, ledger.Usage("Stratum").DayTokens);

            Sql("ALTER TABLE agg_1h_away RENAME TO agg_1h; ALTER TABLE calls_away RENAME TO calls;");
            await Until(() => ledger.Backlog == 0);
            Assert.Equal((4, 4, 4), Totals(ledger));
            Assert.False(File.Exists(SpoolPath));
            Assert.Equal(4_000_000, ledger.Usage("Stratum").DayTokens);
        }

        [Fact]
        public async Task CallsHeldWhenTheProcessStops_AreCountedByTheNextStart()
        {
            var first = Start();
            first.Enqueue(Call(cost: 1));
            await first.FlushAsync();
            Sql("ALTER TABLE calls RENAME TO calls_away;");
            for (int i = 0; i < 5; i++) first.Enqueue(Call(cost: 2));
            await Until(() => first.Backlog == 5);
            await first.DisposeAsync();
            Sql("ALTER TABLE calls_away RENAME TO calls;");
            // A process killed while appending leaves half a line.
            File.AppendAllText(SpoolPath, "{\"Id\":17,\"Serv");

            await using (var second = Start())
            {
                await Until(() => !File.Exists(SpoolPath));
                Assert.Equal((6, 6, 6), Totals(second));
                Assert.Equal(11, second.Usage("Stratum/engineer").DayCostUsd, 6);
            }
            await using var third = Start();
            Assert.Equal(11, third.Usage("Stratum").MonthCostUsd, 6);
        }

        [Fact]
        public async Task ALongFault_KeepsCountingEveryCall_AndLosesNoneAboveTheHeldLimit()
        {
            var first = Start(heldCalls: 5);
            Sql("ALTER TABLE calls RENAME TO calls_away;");
            for (int i = 0; i < 23; i++) first.Enqueue(Call(cost: 2));
            // Counted as each call ends, not when the writer gets to it.
            Assert.Equal(46, first.Usage("Stratum").DayCostUsd, 6);
            await Until(() => first.Backlog == 23);
            for (int i = 0; i < 4; i++) first.Enqueue(Call(cost: 2));
            await Until(() => first.Backlog == 27);
            Assert.Equal(54, first.Usage("Stratum").DayCostUsd, 6);
            // What a killed process would leave: every call, also those above the limit.
            Assert.Equal(27, File.ReadAllLines(SpoolPath).Count(l => l.Length > 0));

            // The same ledger writes them all once the database is back.
            Sql("ALTER TABLE calls_away RENAME TO calls;");
            await Until(() => first.Backlog == 0);
            Assert.Equal((27, 27, 27), Totals(first));
            Assert.False(File.Exists(SpoolPath));

            // And so does the next start, when the process ended during the fault.
            Sql("ALTER TABLE calls RENAME TO calls_away;");
            for (int i = 0; i < 12; i++) first.Enqueue(Call(cost: 2));
            await Until(() => first.Backlog == 12);
            await first.DisposeAsync();
            Sql("ALTER TABLE calls_away RENAME TO calls;");
            await using var second = Start(heldCalls: 5);
            Assert.Equal(78, second.Usage("Stratum").DayCostUsd, 6);
            await Until(() => second.Backlog == 0 && !File.Exists(SpoolPath));
            Assert.Equal((39, 39, 39), Totals(second));
            Assert.Equal(78, second.Usage("Stratum").DayCostUsd, 6);
        }

        [Fact]
        public async Task AFullChannel_CountsItsDrops_AndTheirSpend()
        {
            // Not started: nothing empties the channel.
            var ledger = new LlmTelemetry(new LlmTelemetryDb(DbPath), new LlmTelemetryOptions { Capacity = 100 }, () => book);
            for (int i = 0; i < 130; i++) ledger.Enqueue(Call(cost: 1));
            var stats = Newtonsoft.Json.Linq.JObject.FromObject(ledger.Stats());
            Assert.Equal(100, (int)stats["enqueued"]!);
            Assert.Equal(30, (int)stats["dropped"]!);
            Assert.Equal(130, ledger.Usage("Stratum").DayCostUsd, 6);
            await ledger.DisposeAsync();
        }

        [Fact]
        public async Task ACallRunningWhileTheServiceRestarts_IsRecordedOnceWithItsRealUsage()
        {
            using var http = new HttpClient();
            var service = new LlmService(http);
            var price = new LlmPriceEntry { InputPerMTok = 3, OutputPerMTok = 15 };
            var before = service.StartLedger(dir, 90, 3, price);
            try
            {
                var across = service.BeginCall(LlmConsumerCatalog.Callers.StratumEngineer, "tool", "s-1", null, false);
                across.Trace.SetRoute("added", "Added", "mystery-1", "per_token");
                across.Trace.SetState(LlmCallState.Streaming);

                var after = service.StartLedger(dir, 30, 2, price);
                Assert.Equal(30, after.Options.CallRetentionDays);
                Assert.Same(across.Trace, Assert.Single(after.InFlight()));
                across.Succeed(new HFWrapper.HFLLMInferenceResponse { usage = new() { prompt_tokens = 700, completion_tokens = 50, cost = 0.25 } });
                await after.FlushAsync();
                await Until(() => Totals(after).Rows > 0);

                Assert.Empty(after.InFlight());
                Assert.Equal((1, 1, 0), Totals(after));
                var row = Assert.Single(after.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = NowMs + 60_000 }, out _));
                Assert.Equal((LlmOutcome.Ok, 700L, 50L), (row.Outcome, row.PromptTokens, row.CompletionTokens));
                Assert.Equal(0.25, after.Usage("Stratum").DayCostUsd, 6);
                Assert.Equal(750, after.Usage("Stratum").DayTokens);
            }
            finally { await before.DisposeAsync(); }
        }

        [Fact]
        public async Task ASpoolLeftBehindAfterItsCallsWereWritten_IsNotCountedAgain()
        {
            var call = Call(cost: 2);
            await using (var first = Start())
            {
                first.Enqueue(call);
                await first.FlushAsync();
            }
            File.WriteAllText(SpoolPath, JsonConvert.SerializeObject(call) + Environment.NewLine);
            await using var second = Start();
            await Until(() => !File.Exists(SpoolPath));
            Assert.Equal((1, 1, 1), Totals(second));
            Assert.Equal(2, second.Usage("Stratum").DayCostUsd, 6);
        }

        [Fact]
        public async Task CallsStillRunningAtShutdown_AreRecordedOnce()
        {
            var ledger = Start();
            var trace = ledger.Begin(LlmConsumerCatalog.Callers.StratumEngineer, "tool");
            trace.SetRoute("added", "Added", "mystery-1", "per_token");
            trace.SetState(LlmCallState.Streaming);
            trace.NoteStreamed(4_000);
            await ledger.DisposeAsync();
            ledger.End(trace, trace.Finish(LlmOutcome.Ok, null));

            var row = Assert.Single(ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = NowMs + 60_000 }, out _));
            Assert.Equal(LlmOutcome.Cancelled, row.Outcome);
            Assert.Equal(1_000, row.CompletionTokens);
            Assert.True(row.Has(LlmCallFlags.Estimated));
        }

        [Fact]
        public async Task SpendNoRouterReportedAndNoPriceCovers_StillReachesAUsdBudget()
        {
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(new LlmRouterDefinition { Id = "added", Name = "Added", BaseUrl = "https://added.test/v1", Billing = LlmBilling.PerToken });
            doc.Services["Stratum"] = new LlmRoutePolicy { Router = "added", Budget = new LlmBudget { DailyUsd = 5, Action = "block" } };
            doc.Normalize();
            LlmRouteDecision Route(LlmTelemetry l) => LlmRouteResolver.Resolve(doc, LlmRouterRegistry.Merge(doc.Routers), LlmRouterIds.AIRouter,
                LlmConsumerCatalog.Callers.StratumEngineer, false, DateTime.UtcNow, l.Usage);

            await using (var ledger = Start())
            {
                ledger.Enqueue(Call());
                await ledger.FlushAsync();
                // 0.9M in and 0.1M out at the assumed $3 and $15.
                Assert.Equal(4.2, ledger.Usage("Stratum").DayCostUsd, 6);
                Assert.Equal(4.2, ledger.Usage("Stratum").DayAssumedUsd, 6);
                Assert.False(Route(ledger).IsBlocked);
                Assert.Contains(Route(ledger).Warnings, w => w.Contains("no price"));
                ledger.Enqueue(Call());
                await ledger.FlushAsync();
                Assert.Equal(RemoteLLMFailureKind.BudgetExceeded, Route(ledger).Block);
                // The ledger's own figure is not a guess.
                Assert.Null(ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = NowMs + 60_000 }, out _)[0].EstimatedCostUsd);
            }

            await using var restarted = Start();
            Assert.Equal(RemoteLLMFailureKind.BudgetExceeded, Route(restarted).Block);
            // Adding the real price releases the lane without a restart.
            book.Save(new[] { new LlmPriceEntry { Router = "added", Model = "mystery-1", InputPerMTok = 0.5, OutputPerMTok = 1 } });
            Assert.Equal(1.1, restarted.Usage("Stratum").DayCostUsd, 6);
            Assert.Equal(0, restarted.Usage("Stratum").DayUnpricedTokens);
            Assert.False(Route(restarted).IsBlocked);
        }

        [Fact]
        public async Task FlatFeeTokens_AreNeverGivenAnAssumedPrice()
        {
            await using (var ledger = Start())
            {
                var call = Call();
                call.Billing = "flat";
                call.Router = LlmRouterIds.AIRouter;
                ledger.Enqueue(call);
                await ledger.FlushAsync();
                Assert.Equal(0, ledger.Usage("Stratum").DayCostUsd);
            }
            await using var restarted = Start();
            Assert.Equal(0, restarted.Usage("Stratum").DayCostUsd);
            Assert.Equal(1_000_000, restarted.Usage("Stratum").DayTokens);
        }

        [Fact]
        public async Task AnInterruptedImport_GoesOnWhereItStopped()
        {
            string journals = Path.Combine(dir, "journals");
            Directory.CreateDirectory(journals);
            string Turn(string id, int day) => JsonConvert.SerializeObject(new StewardTokenUsageRecord
            {
                UsageID = id, StewardID = "p1", Source = "commander", Provider = "OpenRouter", Model = "m", PromptTokens = 100, CompletionTokens = 10,
                CostUsd = 1, CostBasis = "actual", OccurredAt = DateTime.UtcNow.AddDays(-day),
            });
            // The older file holds turns the ledger's call retention has already pruned by the second run.
            File.WriteAllLines(Path.Combine(journals, "a.usage.jsonl"), new[] { Turn("1", 200), Turn("2", 201) });
            File.WriteAllLines(Path.Combine(journals, "b.usage.jsonl"), new[] { Turn("1", 3), Turn("2", 4) });

            await using (var ledger = Start())
            {
                using (new FileStream(Path.Combine(journals, "b.usage.jsonl"), FileMode.Open, FileAccess.Read, FileShare.None))
                    await Assert.ThrowsAsync<InvalidOperationException>(() => LlmDemiurgeImport.RunAsync(ledger, journals, _ => { }));
                Assert.Null(ledger.Db.GetMeta(LlmDemiurgeImport.MetaKey));
                Assert.Equal(2, Totals(ledger).Counted);
                Sql("DELETE FROM calls;");
            }
            await using (var ledger = Start())
            {
                Assert.Equal(4, await LlmDemiurgeImport.RunAsync(ledger, journals, _ => { }));
                Assert.NotNull(ledger.Db.GetMeta(LlmDemiurgeImport.MetaKey));
                Assert.Equal((2, 4, 4), Totals(ledger));
                Assert.Equal(0, await LlmDemiurgeImport.RunAsync(ledger, journals, _ => { }));
            }
        }

        [Theory]
        [InlineData("30d", "90m", 7_200_000, LlmTier.H1)]
        [InlineData("7d", "90m", 5_400_000, LlmTier.M1)]
        [InlineData("30d", "5h", 18_000_000, LlmTier.H1)]
        [InlineData("30d", "10m", 3_600_000, LlmTier.H1)]
        [InlineData("all", "36h", 172_800_000, LlmTier.D1)]
        [InlineData("90d", "36h", 129_600_000, LlmTier.H1)]
        [InlineData("24h", "10m", 600_000, LlmTier.M1)]
        public void ACustomBucket_IsReadFromATierThatStillHoldsTheWindow(string range, string bucket, long width, LlmTier tier)
        {
            long now = 1_762_862_400_000;
            Assert.True(LlmQuerySpec.TryParse(new NameValueCollection { ["range"] = range, ["bucket"] = bucket }, now, now - 500 * 86_400_000L,
                new LlmTelemetryOptions(), out var spec, out string? error), error);
            Assert.Equal(width, spec.BucketMs);
            Assert.Equal(tier, spec.Tier);
            Assert.Equal(0, spec.BucketMs % LlmTiers.WidthMs(spec.Tier));
        }

        [Fact]
        public void ARouterMinuteWhoseHourCannotBeRead_IsRolledAgainWhole()
        {
            var health = new LlmRouterHealth();
            long t = LlmTiers.Align(NowMs, LlmTier.M1);
            health.Roll(t, (_, _) => null);
            foreach (string router in new[] { "alpha", "beta" })
                health.NoteAttempts(new LlmCallRecord { EndedMs = t, Router = router, AttemptLog = new() { new(router, LlmOutcome.Ok, 200, 0, 100) } });
            Assert.Throws<IOException>(() => health.Roll(t + 61_000, (_, router) => router == "beta" ? throw new IOException("disk") : null));
            var hours = health.Roll(t + 62_000, (_, _) => null).Where(r => r.Table == "router_1h").Select(r => JsonConvert.DeserializeObject<LlmRouterHour>(r.Json)!).ToList();
            Assert.Equal(2, hours.Count);
            Assert.All(hours, h => Assert.Equal(1, h.Up));

            // A damaged stored hour must not hold the ledger up for good.
            var damaged = new LlmRouterHealth();
            damaged.Roll(t, (_, _) => null);
            damaged.NoteAttempts(new LlmCallRecord { EndedMs = t, Router = "alpha", AttemptLog = new() { new("alpha", LlmOutcome.Ok, 200, 0, 100) } });
            Assert.Equal(2, damaged.Roll(t + 61_000, (_, _) => "{\"Up\":").Count);
        }
    }
}
