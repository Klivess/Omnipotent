using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

namespace Omnipotent.Tests.AuditFixes.P014_Demiurge
{
    /// <summary>Workers browse and read mail, so host code is theirs only when the Steward enables it.</summary>
    public class WorkerHostCodeGateTests
    {
        private static readonly string[] HostCode = { "execute_csharp", "run_script", "run_powershell", "run_bash" };

        [Fact]
        public void NewStewardSettings_KeepHostCodeFromWorkers_AndTheSwitchCanBeSet()
        {
            var settings = new StewardSettings();
            Assert.False(settings.AllowWorkerHostShell);
            Assert.True(settings.AllowHostShell); // the Commander's switch is unchanged
            Assert.True(settings.TrySet("allowWorkerHostShell", "true"));
            Assert.True(settings.AllowWorkerHostShell);
        }

        [Theory]
        [InlineData(StewardAgentTier.Text)]
        [InlineData(StewardAgentTier.TextImageVideo)]
        public void WorkerCatalog_OffersHostCodeOnlyWhenEnabled(StewardAgentTier tier)
        {
            var router = new StewardTierRouter(new StewardSettingsStore());
            var off = StewardAgentToolCatalog.BuildWorkerCanonical(router, tier, visionEnabled: false)
                .Select(t => t.function.name).ToHashSet(StringComparer.Ordinal);
            foreach (string tool in HostCode) Assert.DoesNotContain(tool, off);
            Assert.Contains("computer_terminal", off); // their own desktop's shell stays
            Assert.DoesNotContain("run_shell", StewardToolFacade.Fold(
                StewardAgentToolCatalog.BuildWorkerCanonical(router, tier, visionEnabled: false)).Select(t => t.function.name));

            var on = StewardAgentToolCatalog.BuildWorkerCanonical(router, tier, visionEnabled: false, hostCodeAllowed: true)
                .Select(t => t.function.name).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("execute_csharp", on);
            Assert.Contains("run_powershell", on);
        }

        [Fact]
        public void ScriptStimulusHooks_CountAsHostCode()
        {
            Assert.True(StewardTierRouter.RunsHostCode("create_stimulus_hook", "{\"sourceKind\":\" Script \",\"sourceSpec\":{}}"));
            Assert.False(StewardTierRouter.RunsHostCode("create_stimulus_hook", "{\"sourceKind\":\"timer\"}"));
            Assert.False(StewardTierRouter.RunsHostCode("create_stimulus_hook", "not json"));
            foreach (string tool in HostCode) Assert.True(StewardTierRouter.RunsHostCode(tool, "{}"));
            Assert.False(StewardTierRouter.RunsHostCode("computer_terminal", "{}"));
        }

        [Fact]
        public void WorkerPrompt_OffersHostCodeOnlyWhenEnabled_AndRoutesHumanHelpThroughTheCommander()
        {
            var steward = new Steward { StewardID = "p", Name = "t", Goal = "g" };
            var agent = new StewardAgentRecord { AgentID = "w1", StewardID = "p", Role = "researcher" };

            string off = StewardSubAgentRunner.BuildSystemPrompt(steward, agent, visionEnabled: false);
            Assert.DoesNotContain("execute_csharp tool runs inside Omnipotent", off);
            Assert.DoesNotContain("run_shell", off);
            Assert.Contains("desktop op=terminal", off);

            string on = StewardSubAgentRunner.BuildSystemPrompt(steward, agent, visionEnabled: false, hostCodeAllowed: true);
            Assert.Contains("execute_csharp tool runs inside Omnipotent", on);

            // request_human is Commander-only; the worker prompt must not tell workers to call it.
            Assert.DoesNotContain("or request_human on the same desktop", off);
            Assert.DoesNotContain("may also need request_human", off);
            Assert.Contains("only the commander can call request_human", off);
        }
    }

    public class ConvergenceEpochTests
    {
        [Theory]
        [InlineData("computer_browser_action")]
        [InlineData("computer_cdp")]
        [InlineData("http_request")]
        [InlineData("execute_csharp")]
        public void ActingToolsWithoutAnActionWord_AdvanceTheWorldEpoch(string tool) =>
            Assert.True(StewardToolCallConvergence.IsWorldChanging(tool));

        [Fact]
        public void InspectClickInspect_IsNotALoop()
        {
            var signatures = new Dictionary<string, int>(StringComparer.Ordinal);
            int epoch = 0;
            const string inspect = "{\"mode\":\"controls\"}";
            for (int i = 0; i < 4; i++)
            {
                Assert.Equal(1, StewardToolCallConvergence.RegisterCall(signatures, "computer_browser_inspect", inspect, epoch));
                Assert.False(StewardToolCallConvergence.IsWorldChanging("computer_browser_inspect"));
                // browser op=click unfolds to computer_browser_action
                StewardToolCallConvergence.RegisterCall(signatures, "computer_browser_action", "{\"op\":\"click\",\"ref\":\"e12\"}", epoch);
                if (StewardToolCallConvergence.IsWorldChanging("computer_browser_action")) epoch++;
            }
        }
    }

    public class ToolContractShapeTests
    {
        [Theory]
        [InlineData("{\"op\":\"wait\",\"waitFor\":{\"text\":\"Sign in\"}}")]
        [InlineData("{\"op\":\"wait\",\"condition\":{\"text\":\"Sign in\"}}")]
        [InlineData("{\"op\":\"wait\",\"waitFor\":[\"Sign in\"]}")]
        public void ObjectValuedWaitArguments_AreArgumentErrors_NotExceptions(string args)
        {
            var result = StewardToolContract.ValidateAndNormalize("computer_browser_action", args,
                StewardCommanderAgent.BuildComputerToolDefinitions());
            Assert.False(result.IsValid);
            Assert.StartsWith("TOOL_ARGUMENT_ERROR", result.ErrorText);
        }

        [Fact]
        public void StringWaitFor_IsStillNormalized()
        {
            var result = StewardToolContract.ValidateAndNormalize("computer_browser_action",
                "{\"op\":\"wait\",\"waitFor\":\"Sign in\"}", StewardCommanderAgent.BuildComputerToolDefinitions());
            Assert.True(result.IsValid, result.ErrorText);
            Assert.Contains("\"condition\":\"text\"", result.NormalizedArgumentsJson);
        }
    }

    public class VaultPersistenceTests
    {
        private static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "p014-vault-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        [Fact]
        public void CorruptVaultWithoutBackup_RefusesTheWrite_AndLeavesTheFile()
        {
            string dir = TempDir();
            try
            {
                var vault = new StewardVault(_ => { }, dir);
                vault.Save("s1", "First", "one");
                string path = Path.Combine(dir, "s1.vault.json");
                File.WriteAllText(path, "{\"Entries\":[{\"Na");
                byte[] before = File.ReadAllBytes(path);

                Assert.Throws<InvalidOperationException>(() => vault.Save("s1", "Second", "two"));
                Assert.Equal(before, File.ReadAllBytes(path));
                Assert.NotEmpty(Directory.GetFiles(dir, "s1.vault.json.corrupt-*"));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void CorruptVault_RecoversFromThePreviousSave()
        {
            string dir = TempDir();
            try
            {
                var vault = new StewardVault(_ => { }, dir);
                vault.Save("s1", "First", "one");
                vault.Save("s1", "Second", "two"); // the .bak now holds First
                File.WriteAllText(Path.Combine(dir, "s1.vault.json"), "");

                vault.Save("s1", "Third", "three");
                Assert.Equal(new[] { "First", "Third" }, vault.ListNames("s1"));
                Assert.Equal("one", vault.GetDecrypted("s1", "First"));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void MissingVaultBesideABackup_IsRecovered_NotTakenForEmpty()
        {
            string dir = TempDir();
            try
            {
                var vault = new StewardVault(_ => { }, dir);
                vault.Save("s1", "First", "one");
                vault.Save("s1", "Second", "two"); // the .bak now holds First
                // What an interrupted File.Replace leaves: the backup made, the new file not in place.
                File.Delete(Path.Combine(dir, "s1.vault.json"));

                Assert.Equal("one", vault.GetDecrypted("s1", "First"));
                vault.Save("s1", "Third", "three");
                vault.Save("s1", "Fourth", "four");
                Assert.Equal(new[] { "First", "Fourth", "Third" }, vault.ListNames("s1"));
                Assert.Equal("one", vault.GetDecrypted("s1", "First"));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void MissingVaultBesideAnUnreadableBackup_RefusesTheWrite()
        {
            string dir = TempDir();
            try
            {
                var vault = new StewardVault(_ => { }, dir);
                vault.Save("s1", "First", "one");
                vault.Save("s1", "Second", "two");
                string path = Path.Combine(dir, "s1.vault.json");
                File.Delete(path);
                File.WriteAllText(path + ".bak", "{\"Entries\":[{\"Na");

                Assert.Throws<InvalidOperationException>(() => vault.Save("s1", "Third", "three"));
                Assert.False(File.Exists(path));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void LockedVault_RefusesTheWrite_AndKeepsEverySecret()
        {
            string dir = TempDir();
            try
            {
                var vault = new StewardVault(_ => { }, dir);
                vault.Save("s1", "First", "one");
                vault.Save("s1", "Second", "two");
                using (new FileStream(Path.Combine(dir, "s1.vault.json"), FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.Throws<InvalidOperationException>(() => vault.Save("s1", "Third", "three"));
                Assert.Equal(new[] { "First", "Second" }, vault.ListNames("s1"));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }

    [Collection("DemiurgeSerial")]
    public class RosterPersistenceTests
    {
        // Creates the directory: a test may write a file before any manager exists to do it.
        private static string RosterPath(string stewardID) => Path.Combine(Directory.CreateDirectory(
            Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Agents")).FullName, stewardID + ".agents.json");

        [Fact]
        public void LockedRoster_IsNeverReplacedByACommanderOnlyRoster()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            var mgr = new StewardSubAgentManager(store, log);
            mgr.EnsureCommander(steward.StewardID);
            mgr.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");

            string path = RosterPath(steward.StewardID);
            byte[] before = File.ReadAllBytes(path);

            var restarted = new StewardSubAgentManager(store, log);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<InvalidOperationException>(() => restarted.EnsureCommander(steward.StewardID));
            Assert.Equal(before, File.ReadAllBytes(path));
        }

        // Refusing here left the Steward without a task force until someone repaired the file by hand.
        [Fact]
        public void DamagedRosterWithNoBackup_StartsAgain_KeepsTheDamagedCopy_AndTellsTheSteward()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            new StewardSubAgentManager(store, log).EnsureCommander(steward.StewardID);
            string path = RosterPath(steward.StewardID);
            File.Delete(path + ".bak");
            File.WriteAllText(path, "[{\"AgentID\":\"comm");

            var restarted = new StewardSubAgentManager(store, log);
            restarted.EnsureCommander(steward.StewardID);
            restarted.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");

            string kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt-*"));
            Assert.Equal("[{\"AgentID\":\"comm", File.ReadAllText(kept));
            Assert.True(SpinWait.SpinUntil(() => log.ReadTail(steward.StewardID, 20).Any(e =>
                e.Type == StewardEventTypes.Status && e.Text.Contains("roster file was damaged")), TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public void CorruptRoster_RecoversWorkersFromThePreviousSave()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            var mgr = new StewardSubAgentManager(store, log);
            mgr.EnsureCommander(steward.StewardID);
            var worker = mgr.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");
            mgr.UpdateWorkState(steward.StewardID, worker.AgentID, StewardAgentWorkStatus.Running, "page 3");
            File.WriteAllText(RosterPath(steward.StewardID), "");

            var restarted = new StewardSubAgentManager(store, log);
            restarted.EnsureCommander(steward.StewardID);
            Assert.Contains(restarted.ListActive(steward.StewardID), a => a.AgentID == worker.AgentID);
        }

        [Fact]
        public void MissingRosterBesideABackup_KeepsTheWorkers()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            var mgr = new StewardSubAgentManager(store, log);
            mgr.EnsureCommander(steward.StewardID);
            var worker = mgr.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");
            mgr.UpdateWorkState(steward.StewardID, worker.AgentID, StewardAgentWorkStatus.Running, "page 3");
            string path = RosterPath(steward.StewardID);
            File.Delete(path); // what an interrupted File.Replace leaves: only the .bak

            var restarted = new StewardSubAgentManager(store, log);
            restarted.EnsureCommander(steward.StewardID);
            Assert.Contains(restarted.ListActive(steward.StewardID), a => a.AgentID == worker.AgentID);
            Assert.Contains(worker.AgentID, File.ReadAllText(path));
        }

        [Fact]
        public void MissingRosterBesideALockedBackup_IsAnError()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            string path = RosterPath(steward.StewardID);
            File.WriteAllText(path + ".bak", "[]");

            var mgr = new StewardSubAgentManager(store, log);
            using (new FileStream(path + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<InvalidOperationException>(() => mgr.EnsureCommander(steward.StewardID));
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void CostSimulator_StillPricesTheFleet_WhenOneRosterIsUnreadable()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var usage = new StewardTokenUsageStore(_ => { });
            var mgr = new StewardSubAgentManager(store, log);
            var broken = store.CreateSteward("broken", "goal", 100, 100, 10, subAgentCap: 4);
            var healthy = store.CreateSteward("healthy", "goal", 100, 100, 10, subAgentCap: 4);
            mgr.EnsureCommander(broken.StewardID);
            mgr.EnsureCommander(healthy.StewardID);
            var worker = mgr.Spawn(healthy.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");
            foreach (var (id, agentID) in new[] { (broken.StewardID, "w1"), (healthy.StewardID, worker.AgentID) })
                usage.TryAppend(new StewardTokenUsageRecord
                {
                    StewardID = id, AgentID = agentID, OccurredAt = DateTime.UtcNow, PromptTokens = 10, CompletionTokens = 5,
                });
            using var locked = new FileStream(RosterPath(broken.StewardID), FileMode.Open, FileAccess.Read, FileShare.None);

            var restarted = new StewardSubAgentManager(store, log);
            Assert.Throws<InvalidOperationException>(() => restarted.ListActive(broken.StewardID));
            var simulator = new StewardCostSimulatorService(store, usage, restarted);
            var now = DateTime.UtcNow;
            foreach (var snapshot in new[]
            {
                simulator.BuildDefaultSnapshots()[StewardCostSimulatorMaterializer.Key("all", true)],
                simulator.BuildCustom(StewardAnalyticsCalculator.ResolveRange("24h", now.Date, now.AddMinutes(1)), includeArchived: true),
            })
            {
                Assert.Equal(15, snapshot.Stewards.Single(s => s.StewardID == broken.StewardID).TotalTokens);
                var row = snapshot.Stewards.Single(s => s.StewardID == healthy.StewardID);
                Assert.Equal("scraper", row.Agents.Single(x => x.AgentID == worker.AgentID).Label);
            }
        }

        [Fact]
        public void ReturnedRecords_AreCopies_AndWritesFromAnotherManagerAreSeen()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            var mgr = new StewardSubAgentManager(store, log);
            mgr.EnsureCommander(steward.StewardID);
            var worker = mgr.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");

            mgr.ListActive(steward.StewardID).Single(a => a.AgentID == worker.AgentID).Objective = "tampered";
            Assert.Equal("scrape", mgr.Get(steward.StewardID, worker.AgentID)!.Objective);

            var other = new StewardSubAgentManager(store, log);
            other.AssignObjective(steward.StewardID, worker.AgentID, "re-tasked", Array.Empty<string>());
            Assert.Equal("re-tasked", mgr.Get(steward.StewardID, worker.AgentID)!.Objective);
        }

        [Fact]
        public void WorkerWokenAfterAQuietSpell_IsNotFlaggedSilent()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            var mgr = new StewardSubAgentManager(store, log);
            mgr.EnsureCommander(steward.StewardID);
            var worker = mgr.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");
            mgr.MarkWakeStarted(steward.StewardID, worker.AgentID);
            mgr.UpdateWorkState(steward.StewardID, worker.AgentID, StewardAgentWorkStatus.Assigned, "page 3 done");
            DateTime later = DateTime.UtcNow.AddMinutes(45);

            Assert.Contains("SILENT", mgr.DescribeTaskForce(steward.StewardID, 4, nowUtc: later));
            mgr.MarkWakeStarted(steward.StewardID, worker.AgentID, later.AddMinutes(-1));
            Assert.DoesNotContain("SILENT", mgr.DescribeTaskForce(steward.StewardID, 4, nowUtc: later));
        }
    }

    public class RetirementRankTests
    {
        [Fact]
        public void WorkerMidWakeWithAnOldReport_IsNotRankedAsStalled()
        {
            DateTime now = new(2026, 9, 12, 12, 0, 0, DateTimeKind.Utc);
            StewardAgentRecord Worker(int wokeMinutesAgo) => new()
            {
                AgentID = "w", Role = "scraper", ParentAgentID = "commander", Objective = "scrape",
                MissionKind = StewardAgentMissionKind.Task, WorkStatus = StewardAgentWorkStatus.Running,
                CreatedAt = now.AddHours(-3), LastReportAt = now.AddHours(-1), LastWakeAt = now.AddMinutes(-wokeMinutesAgo),
            };
            Assert.Equal(5, StewardAgentRetirementPolicy.DisruptionRank(Worker(2), now));
            Assert.Equal(4, StewardAgentRetirementPolicy.DisruptionRank(Worker(90), now));
        }
    }

    /// <summary>An unreadable roster is an error, so every path that reads one mid-wake must still settle
    /// what it holds: leases, permits, queued messages and claimed stimuli.</summary>
    [Collection("DemiurgeSerial")]
    public class UnreadableRosterWakeTests : IDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly string tempDirectory = Path.Combine(Path.GetTempPath(), "p014-wake-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true); } catch { }
        }

        private DemiurgeService NewService(bool halted)
        {
            var svc = new DemiurgeService();
            void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);
            Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
            Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
            Set(nameof(DemiurgeService.Digests), new StewardDigestStore(_ => { }));
            // Its own folder: restart recovery scans all of it, and must not free leases other tests hold.
            Set(nameof(DemiurgeService.RuntimeState), new StewardRuntimeStateStore(_ => { }, Path.Combine(tempDirectory, "runtime")));
            Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
            Set(nameof(DemiurgeService.Activity), new StewardAgentActivityTracker());
            // Its own folder too: acknowledging a wake reads every queue file in it.
            var stimuli = new StimulusQueue(_ => { });
            string stimulusDirectory = Path.Combine(tempDirectory, "stimulus");
            Directory.CreateDirectory(stimulusDirectory);
            typeof(StimulusQueue).GetField("dir", Private)!.SetValue(stimuli, stimulusDirectory);
            Set(nameof(DemiurgeService.StimulusQueue), stimuli);
            Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(svc.Store, svc.EventLog));
            Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => 3));
            Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
            Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));
            Directory.CreateDirectory(tempDirectory);
            File.WriteAllText(Path.Combine(tempDirectory, "cache-halt.json"), JsonConvert.SerializeObject(new StewardCacheHaltState
            {
                Engaged = halted, EngagedAt = DateTime.UtcNow, ObservedHitRatePct = 57, ThresholdPct = 80, WindowMinutes = 60,
            }));
            Set(nameof(DemiurgeService.CacheHealth), new StewardCacheHealthMonitor(tempDirectory));
            return svc;
        }

        private static Steward NewSteward(DemiurgeService svc)
        {
            var steward = svc.Store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            steward.Status = StewardStatus.Active;
            svc.Store.SaveSteward(steward);
            svc.SubAgents.EnsureCommander(steward.StewardID);
            return steward;
        }

        private static StewardAgentRecord NewWorker(DemiurgeService svc, Steward steward, string role = "scraper") =>
            svc.SubAgents.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, role, "work on " + role);

        /// <summary>Makes the roster unreadable until disposed. By a lock: a damaged one is recovered at once.</summary>
        private static IDisposable BreakRoster(Steward steward)
        {
            string path = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Agents", steward.StewardID + ".agents.json");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5)); // or the manager answers from memory
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }

        [Fact]
        public void RestartRecovery_FreesEveryLease_AndReachesTheStewardsAfterABrokenOne()
        {
            var svc = NewService(halted: true); // a halted fleet holds the resumed wakes, leaving a note each
            // The scan runs in file-name order, so the broken Steward is the one that comes first.
            var pair = new[] { NewSteward(svc), NewSteward(svc) }.OrderBy(s => s.StewardID, StringComparer.OrdinalIgnoreCase).ToArray();
            Steward broken = pair[0], healthy = pair[1];
            var a = NewWorker(svc, broken, "one");
            var b = NewWorker(svc, broken, "two");
            var c = NewWorker(svc, healthy);
            foreach (var (steward, agent) in new[] { (broken, a), (broken, b), (healthy, c) })
                Assert.True(svc.RuntimeState.TryAcquireAgentWakeLease(steward.StewardID, agent.AgentID, "wake-" + agent.AgentID).Acquired);
            using var unreadable = BreakRoster(broken);

            svc.SubAgentRunner.RecoverInterruptedWakes();

            Assert.Empty(svc.RuntimeState.Get(broken.StewardID).ActiveAgentWakeLeases);
            Assert.Empty(svc.RuntimeState.Get(healthy.StewardID).ActiveAgentWakeLeases);
            Assert.Contains(svc.EventLog.ReadTail(healthy.StewardID, 20),
                e => e.Type == StewardEventTypes.WakeWaiting && e.AgentID == c.AgentID); // its worker was resumed
        }

        [Fact]
        public void FollowUpWakeThatThrows_GivesBackThePermit_AndKeepsTheMessages()
        {
            var svc = NewService(halted: false);
            var steward = NewSteward(svc);
            var agent = NewWorker(svc, steward);
            var runner = svc.SubAgentRunner;
            string key = StewardWakeAdmission.Key(steward.StewardID, agent.AgentID);

            // A finishing wake: it holds the lease and the permit, and two messages missed its last turn.
            var lease = svc.RuntimeState.TryAcquireAgentWakeLease(steward.StewardID, agent.AgentID, "finishing").Lease!;
            Assert.True(svc.WakeAdmission.TryAdmit(steward.StewardID, agent.AgentID, "t", out _));
            var activeType = typeof(StewardSubAgentRunner).GetNestedType("ActiveWake", BindingFlags.NonPublic)!;
            object active = Activator.CreateInstance(activeType, "finishing", lease.Generation, new CancellationTokenSource())!;
            var activeWakes = (IDictionary)typeof(StewardSubAgentRunner).GetField("activeWakes", Private)!.GetValue(runner)!;
            var steerQueue = (ConcurrentDictionary<string, ConcurrentQueue<string>>)
                typeof(StewardSubAgentRunner).GetField("steerQueue", Private)!.GetValue(runner)!;
            activeWakes[key] = active;
            steerQueue[key] = new ConcurrentQueue<string>(new[] { "first", "second" });
            using var unreadable = BreakRoster(steward);

            typeof(StewardSubAgentRunner).GetMethod("FinishWake", Private)!
                .Invoke(runner, new object[] { steward, agent, key, active, true });

            Assert.Empty(svc.WakeAdmission.Describe().LiveKeys);
            Assert.False(runner.IsAwake(steward.StewardID, agent.AgentID));
            Assert.Equal(new[] { "first", "second" }, steerQueue[key]);
        }

        [Fact]
        public async Task WakeEndingOnAnUnreadableRoster_StillSettlesItsStimuli_AndTheBackoff()
        {
            var svc = NewService(halted: false);
            var steward = NewSteward(svc);
            var agent = NewWorker(svc, steward);
            var lease = svc.RuntimeState.TryAcquireAgentWakeLease(steward.StewardID, agent.AgentID, "w-fin").Lease!;

            var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int deliveries = 0;
            svc.StimulusQueue.OnClaim = _ =>
            {
                bool first = Interlocked.Increment(ref deliveries) == 1;
                (first ? claimed : redelivered).TrySetResult();
                return Task.FromResult<string?>(first ? "w-fin" : StimulusQueue.DiscardReceipt);
            };
            await svc.StimulusQueue.EnqueueAsync(new StimulusEnvelope
            {
                StewardID = steward.StewardID, HookID = "hook", SourceKind = "test",
                Durability = StimulusDurability.Standard, Payload = "directed",
            }, agent.AgentID);
            await claimed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var unreadable = BreakRoster(steward);

            // No KliveLLM here, so the wake fails at once and goes straight through its closing block.
            var run = (Task)typeof(StewardSubAgentRunner).GetMethod("ExecuteWakeAsync", Private)!.Invoke(svc.SubAgentRunner,
                new object?[] { steward, agent, "w-fin", lease.Generation, "go", new CancellationTokenSource(), null })!;
            await run.WaitAsync(TimeSpan.FromSeconds(30));

            await redelivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, svc.SubAgentRunner.UnproductiveStreak(steward.StewardID, agent.AgentID));
        }
    }

    [Collection("DemiurgeSerial")]
    public class UsageCutoverTests
    {
        [Fact]
        public void CutoverIsTheFirstJournalledCharge_EvenWhenAChargeIsBookedFirstAfterARestart()
        {
            string stewardID = "test_" + Guid.NewGuid().ToString("N");
            DateTime first = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
            new StewardTokenUsageStore(_ => { }).TryAppend(new StewardTokenUsageRecord
            {
                StewardID = stewardID, OccurredAt = first, PromptTokens = 10, CompletionTokens = 5,
            });

            var restarted = new StewardTokenUsageStore(_ => { });
            restarted.TryAppend(new StewardTokenUsageRecord
            {
                StewardID = stewardID, OccurredAt = DateTime.UtcNow, PromptTokens = 10, CompletionTokens = 5,
            });
            Assert.Equal(first, restarted.GetCutoverUtc(stewardID));
        }
    }

    [Collection("DemiurgeSerial")]
    public class BatchedWakeRecoveryTests
    {
        [Fact]
        public void SeveralOrphanedWakes_AreSettledFromOneRead()
        {
            string pid = "test_" + Guid.NewGuid().ToString("N");
            var events = new StewardEventLogStore(_ => { });
            events.Append(new StewardEvent { StewardID = pid, WakeID = "done", AgentID = "a", Type = StewardEventTypes.WakeCompleted });
            events.Append(new StewardEvent { StewardID = pid, WakeID = "cut", AgentID = "b",
                Type = StewardEventTypes.ToolCall, ToolName = "publish", ToolCallId = "call" });
            events.Append(new StewardEvent { StewardID = pid, WakeID = "cut", AgentID = "b",
                Type = StewardEventTypes.ToolCall, ToolName = "publish", ToolCallId = "answered" });
            events.Append(new StewardEvent { StewardID = pid, WakeID = "cut", AgentID = "b",
                Type = StewardEventTypes.ToolResult, ToolName = "publish", ToolCallId = "answered" });

            var outcomes = StewardWakeRecovery.RecordInterruptions(events, pid,
                new List<(string, string?)> { ("done", "a"), ("cut", "b") });

            Assert.Equal(StewardEventTypes.WakeCompleted, outcomes["done"]);
            Assert.Equal(StewardEventTypes.WakeCancelled, outcomes["cut"]);
            var history = events.ReadTail(pid, 20);
            Assert.Single(history, e => e.Type == StewardEventTypes.ToolResult
                && e.ToolCallId == "call" && e.Text.StartsWith(StewardToolCallJournal.InterruptedResultPrefix));
            Assert.Single(history, e => e.Type == StewardEventTypes.WakeCancelled && e.WakeID == "cut");
            Assert.DoesNotContain(history, e => e.Type == StewardEventTypes.WakeCancelled && e.WakeID == "done");
        }
    }
}
