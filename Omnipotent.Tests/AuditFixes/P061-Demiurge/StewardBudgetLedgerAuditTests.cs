using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.AuditFixes.P061_Demiurge
{
    [Collection("DemiurgeSerial")]
    public class StewardBudgetLedgerAuditTests : IDisposable
    {
        private readonly string indexPath = Path.Combine(Path.GetTempPath(), "p061-ledger-tests", Guid.NewGuid().ToString("N"), "index.json");
        private readonly List<string> stewardIDs = new();

        public void Dispose()
        {
            string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory);
            foreach (string id in stewardIDs)
                foreach (string file in Directory.GetFiles(dir, id + ".*", SearchOption.AllDirectories))
                    try { File.Delete(file); } catch { }
            try { Directory.Delete(Path.GetDirectoryName(indexPath)!, recursive: true); } catch { }
        }

        private (StewardStore Store, StewardBudgetLedger Ledger, Steward Steward) NewLedger(double tokenBudgetUsd = 10)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
            var store = new StewardStore(_ => { }, indexPath);
            var steward = store.CreateSteward("Ledger test", "Keep the books", tokenBudgetUsd, 100, 5, 3);
            steward.Status = StewardStatus.Active;
            store.SaveSteward(steward);
            stewardIDs.Add(steward.StewardID);
            return (store, Restarted(store), steward);
        }

        /// <summary>A ledger with nothing in memory, as after a restart of the process.</summary>
        private static StewardBudgetLedger Restarted(StewardStore store) => new(store,
            new StewardEventLogStore(_ => { }),
            new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { },
            new StewardTokenUsageStore(_ => { }));

        private static List<StewardEvent> Events(string stewardID, string type) =>
            new StewardEventLogStore(_ => { }).EnumerateRange(stewardID, null, null).Where(e => e.Type == type).ToList();

        private static async Task AssertTurnsAdmitted(StewardBudgetLedger ledger, string stewardID)
        {
            // A refused turn ends the wake as deferred and its trigger starts the next one 15 s later, so
            // "never refused" is what keeps an unusable file from looping wakes.
            for (int i = 0; i < 20; i++)
            {
                var lease = await ledger.TryAcquireLlmTurnAsync(stewardID);
                Assert.NotNull(lease);
                await lease!.DisposeAsync();
            }
        }

        private static string LedgerPath(string stewardID) =>
            Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), stewardID + ".ledger.json");

        [Fact]
        public async Task DamagedLedgerWithoutBackup_IsRebuiltFromTheRecords_AndWorkContinues()
        {
            var (store, first, steward) = NewLedger();
            string id = steward.StewardID;
            await first.RecordTokenSpendAsync(id, 1000, 100, actualCostUsd: 2.5);
            await first.RecordTokenSpendAsync(id, 1_000_000, 0, generationId: "gen-priced"); // $3 provisional
            await first.RecordTokenSpendAsync(id, 1_000_000, 0, generationId: "gen-pending"); // $3 provisional
            // Let the first background lookups finish, so nothing but this test touches the file below.
            for (int i = 0; i < 100 && first.GetLedger(id).PendingReconcileInfo.Values.Any(p => p.Attempts == 0); i++) await Task.Delay(20);
            new StewardTokenUsageStore(_ => { }).TryAppend(new StewardTokenUsageRecord
            {
                RecordKind = "cost-adjustment",
                StewardID = id,
                CostUsd = -1,
                CostBasis = "reconciliation",
                GenerationID = "gen-priced",
            });
            first.RecordMoneySpend(id, 4, "domain");
            first.RecordMoneySpend(id, 3, "stamps");
            string path = LedgerPath(id);
            File.Delete(path + ".bak");
            const string damaged = "{ \"TokenSpendUsd\": 0.5, \"MoneySpendUsd\": 4";
            File.WriteAllText(path, damaged);

            var ledger = Restarted(store);
            await AssertTurnsAdmitted(ledger, id);
            Assert.True(ledger.IsWithinTokenBudget(id));

            var rebuilt = JsonConvert.DeserializeObject<StewardBudgetLedger.Ledger>(File.ReadAllText(path))!;
            Assert.Equal(7.5, rebuilt.TokenSpendUsd, 6);
            Assert.Equal(7, rebuilt.MoneySpendUsd, 6);
            Assert.Equal(2_001_000, rebuilt.PromptTokens);
            Assert.Equal("gen-pending", Assert.Single(rebuilt.PendingReconcile).Key);
            string kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, id + ".ledger.json.corrupt-*"));
            Assert.Equal(damaged, File.ReadAllText(kept));

            // Recorded once, and the budget still stops the Steward where it always did.
            for (int i = 0; i < 100 && Events(id, StewardEventTypes.Status).Count == 0; i++) await Task.Delay(50);
            Assert.Contains("rebuilt", Assert.Single(Events(id, StewardEventTypes.Status)).Text);
            await ledger.RecordTokenSpendAsync(id, 10, 10, actualCostUsd: 2.6);
            Assert.Equal(StewardStatus.BudgetPaused, store.GetSteward(id)!.Status);
            Assert.Null(await ledger.TryAcquireLlmTurnAsync(id));
        }

        [Fact]
        public void DamagedLedger_NeverTurnsASmallSpendIntoAnApproval()
        {
            var (store, first, steward) = NewLedger(); // money budget 100, threshold 5
            string id = steward.StewardID;
            steward.MoneyAutonomousThresholdUsd = 60;
            store.SaveSteward(steward);
            first.RecordMoneySpend(id, 50, "hosting");
            string path = LedgerPath(id);
            File.Delete(path + ".bak");
            File.WriteAllText(path, "");

            var ledger = Restarted(store);
            Assert.True(ledger.IsMoneySpendAutonomous(id, 5));
            Assert.False(ledger.IsMoneySpendAutonomous(id, 51)); // over what is left of the budget
            Assert.False(ledger.IsMoneySpendAutonomous(id, 61)); // over the threshold

            ledger.RecordMoneySpend(id, 5, "domain");
            Assert.Equal(55, ledger.GetLedger(id).MoneySpendUsd, 6);
            Assert.Equal(2, Events(id, StewardEventTypes.MoneySpent).Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // nothing in memory: the figures come from the records
        public async Task LedgerHeldOpen_KeepsBooking_AndFoldsTheSpendInOnce(bool restarted)
        {
            var (store, ledger, steward) = NewLedger();
            string id = steward.StewardID;
            await ledger.RecordTokenSpendAsync(id, 10, 10, actualCostUsd: 1.5);
            ledger.RecordMoneySpend(id, 40, "hosting");
            if (restarted) ledger = Restarted(store);
            string path = LedgerPath(id);
            string before = File.ReadAllText(path);

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await AssertTurnsAdmitted(ledger, id);
                Assert.True(ledger.IsMoneySpendAutonomous(id, 5));
                await ledger.RecordTokenSpendAsync(id, 10, 10, actualCostUsd: 0.5);
                ledger.RecordMoneySpend(id, 2, "domain");
                Assert.Equal(2.0, ledger.GetLedger(id).TokenSpendUsd, 6);
                Assert.Equal(42, ledger.GetSpend(id).MoneySpendUsd, 6);
            }
            Assert.Equal(before, File.ReadAllText(path));

            // The process may even restart before the file is readable again.
            foreach (var reader in new[] { Restarted(store), ledger, Restarted(store) })
            {
                Assert.Equal(2.0, reader.GetLedger(id).TokenSpendUsd, 6);
                Assert.Equal(42, reader.GetLedger(id).MoneySpendUsd, 6);
            }
            Assert.Equal(2, Events(id, StewardEventTypes.MoneySpent).Count);
            Assert.Empty(Events(id, StewardEventTypes.Status));
        }

        [Fact]
        public async Task RecordsUnreadableToo_StillAdmitsTurns_AndNothingIsSavedUntilTheyRead()
        {
            var (store, first, steward) = NewLedger();
            string id = steward.StewardID;
            await first.RecordTokenSpendAsync(id, 10, 10, actualCostUsd: 1.5);
            string path = LedgerPath(id);
            File.Delete(path + ".bak");
            File.WriteAllText(path, "{");
            string journal = Path.Combine(Path.GetDirectoryName(path)!, "AnalyticsUsage", id + ".usage.jsonl");

            var ledger = Restarted(store);
            using (new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await AssertTurnsAdmitted(ledger, id);
                ledger.RecordMoneySpend(id, 2, "domain");
                Assert.Equal(2, ledger.GetLedger(id).MoneySpendUsd, 6);
                Assert.Equal("{", File.ReadAllText(path));
            }

            var after = Restarted(store).GetLedger(id);
            Assert.Equal(1.5, after.TokenSpendUsd, 6);
            Assert.Equal(2, after.MoneySpendUsd, 6);
        }

        [Fact]
        public async Task DamagedLedger_ComesBackFromMemory_OrFromTheBackupRaisedToTheRecords()
        {
            var (store, ledger, steward) = NewLedger();
            string id = steward.StewardID;
            await ledger.RecordTokenSpendAsync(id, 10, 10, actualCostUsd: 1.5);
            await ledger.RecordTokenSpendAsync(id, 10, 10, actualCostUsd: 2.0);
            string path = LedgerPath(id);

            File.WriteAllText(path, "");
            Assert.Equal(3.5, ledger.GetLedger(id).TokenSpendUsd, 6);

            await ledger.RecordTokenSpendAsync(id, 10, 10, actualCostUsd: 0.5);
            File.WriteAllText(path, "");
            Assert.Equal(4.0, Restarted(store).GetLedger(id).TokenSpendUsd, 6);

            File.Delete(path);
            Assert.Equal(4.0, Restarted(store).GetLedger(id).TokenSpendUsd, 6);
            Assert.True(File.Exists(path));
        }

        [Fact]
        public void AutomaticStatusChange_NeverOverwritesAStatusSetInBetween()
        {
            var steward = new Steward { Status = StewardStatus.Paused };
            Assert.False(steward.TryChangeStatus(StewardStatus.Active, StewardStatus.BudgetPaused));
            Assert.Equal(StewardStatus.Paused, steward.Status);

            steward.Status = StewardStatus.Active;
            Assert.True(steward.TryChangeStatus(StewardStatus.Active, StewardStatus.BudgetPaused));
            Assert.Equal(StewardStatus.BudgetPaused,
                JsonConvert.DeserializeObject<Steward>(JsonConvert.SerializeObject(steward))!.Status);
        }

        [Fact]
        public async Task GenerationThatNeverReconciles_ExpiresWithItsProvisionalCostKept()
        {
            var (_, ledger, steward) = NewLedger();
            await ledger.RecordTokenSpendAsync(steward.StewardID, 1_000_000, 0, generationId: "gen-unknown");
            double provisional = ledger.GetLedger(steward.StewardID).TokenSpendUsd;
            Assert.True(provisional > 0);

            for (int i = 0; i < StewardBudgetLedger.MaxReconcileAttempts
                 && ledger.GetLedger(steward.StewardID).PendingReconcile.Count > 0; i++)
                await ledger.ReconcilePendingAsync();

            var after = ledger.GetLedger(steward.StewardID);
            Assert.Empty(after.PendingReconcile);
            Assert.Empty(after.PendingReconcileInfo);
            Assert.Equal(provisional, after.TokenSpendUsd, 9);
        }

        [Fact]
        public async Task OldEntryWithoutTrackingInfo_StillLoadsAndExpiresByAge()
        {
            var (_, ledger, steward) = NewLedger();
            File.WriteAllText(LedgerPath(steward.StewardID), JsonConvert.SerializeObject(new
            {
                StewardID = steward.StewardID,
                TokenSpendUsd = 1.0,
                PendingReconcile = new Dictionary<string, double> { ["gen-old"] = 1.0 },
            }));
            await ledger.ReconcilePendingAsync();
            var info = ledger.GetLedger(steward.StewardID).PendingReconcileInfo["gen-old"];
            Assert.Equal(1, info.Attempts);

            var aged = ledger.GetLedger(steward.StewardID);
            aged.PendingReconcileInfo["gen-old"].FirstSeenAt = DateTime.UtcNow - StewardBudgetLedger.MaxReconcileAge - TimeSpan.FromHours(1);
            File.WriteAllText(LedgerPath(steward.StewardID), JsonConvert.SerializeObject(aged));
            await ledger.ReconcilePendingAsync();
            Assert.Empty(ledger.GetLedger(steward.StewardID).PendingReconcile);
        }

        [Fact]
        public async Task BudgetExhaustedByConcurrentTurns_PausesOnce()
        {
            var (store, ledger, steward) = NewLedger(tokenBudgetUsd: 0.01);
            int raised = 0;
            ledger.BudgetPausedRaised += _ => Interlocked.Increment(ref raised);

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
                ledger.RecordTokenSpendAsync(steward.StewardID, 10, 10, actualCostUsd: 0.02))));

            Assert.Equal(1, raised);
            Assert.Equal(StewardStatus.BudgetPaused, store.GetSteward(steward.StewardID)!.Status);
        }
    }
}
