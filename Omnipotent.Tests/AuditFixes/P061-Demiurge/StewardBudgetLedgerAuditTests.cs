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
                foreach (string file in Directory.GetFiles(dir, id + ".ledger.json*"))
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
            var fetcher = new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { });
            var ledger = new StewardBudgetLedger(store, new StewardEventLogStore(_ => { }), fetcher, _ => { });
            return (store, ledger, steward);
        }

        private static string LedgerPath(string stewardID) =>
            Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), stewardID + ".ledger.json");

        [Fact]
        public async Task UnreadableLedger_RefusesTurns_AndIsNeverSavedOver()
        {
            var (_, ledger, steward) = NewLedger();
            string path = LedgerPath(steward.StewardID);
            const string damaged = "{ \"TokenSpendUsd\": 9.5, \"MoneySpendUsd\": 40";
            File.WriteAllText(path, damaged);

            Assert.Null(await ledger.TryAcquireLlmTurnAsync(steward.StewardID));
            Assert.Contains("ledger", ledger.DescribeAdmissionRefusal(steward.StewardID));
            Assert.False(ledger.IsWithinTokenBudget(steward.StewardID));
            Assert.False(ledger.IsMoneySpendAutonomous(steward.StewardID, 1));
            Assert.False(ledger.NotifyBudgetChanged(steward.StewardID));
            // The pages that show spend still open, and say the figure is unknown.
            Assert.True(ledger.GetLedger(steward.StewardID).Unreadable);
            Assert.Equal(0, ledger.GetSpend(steward.StewardID).TokenSpendUsd);
            Assert.Contains("unreadable", ledger.DescribeState(steward.StewardID));

            await ledger.RecordTokenSpendAsync(steward.StewardID, 1000, 1000, actualCostUsd: 0.25);
            Assert.Throws<InvalidDataException>(() => ledger.RecordMoneySpend(steward.StewardID, 1, "domain"));

            Assert.Equal(damaged, File.ReadAllText(path));
        }

        [Fact]
        public async Task DamagedLedger_FallsBackToTheLastGoodCopy()
        {
            var (_, ledger, steward) = NewLedger();
            await ledger.RecordTokenSpendAsync(steward.StewardID, 10, 10, actualCostUsd: 1.5);
            await ledger.RecordTokenSpendAsync(steward.StewardID, 10, 10, actualCostUsd: 2.0);
            string path = LedgerPath(steward.StewardID);
            File.WriteAllText(path, "");

            var restored = ledger.GetLedger(steward.StewardID);
            Assert.Equal(1.5, restored.TokenSpendUsd, 6);
            Assert.True(File.Exists(path));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, steward.StewardID + ".ledger.json.corrupt-*"));

            await ledger.RecordTokenSpendAsync(steward.StewardID, 10, 10, actualCostUsd: 0.5);
            Assert.Equal(2.0, ledger.GetLedger(steward.StewardID).TokenSpendUsd, 6);
        }

        [Fact]
        public async Task LedgerMissingAfterAnInterruptedSave_ComesBackFromTheLastGoodCopy()
        {
            var (_, ledger, steward) = NewLedger();
            await ledger.RecordTokenSpendAsync(steward.StewardID, 10, 10, actualCostUsd: 1.5);
            await ledger.RecordTokenSpendAsync(steward.StewardID, 10, 10, actualCostUsd: 2.0);
            File.Delete(LedgerPath(steward.StewardID));

            Assert.Equal(1.5, ledger.GetLedger(steward.StewardID).TokenSpendUsd, 6);
            Assert.True(File.Exists(LedgerPath(steward.StewardID)));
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
