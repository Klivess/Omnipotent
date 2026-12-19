using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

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
        private static string RosterPath(string stewardID) =>
            Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Agents", stewardID + ".agents.json");

        [Fact]
        public void UnreadableRoster_IsNeverReplacedByACommanderOnlyRoster()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var steward = store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            var mgr = new StewardSubAgentManager(store, log);
            mgr.EnsureCommander(steward.StewardID);
            mgr.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");

            string path = RosterPath(steward.StewardID);
            File.Delete(path + ".bak");
            File.WriteAllText(path, "[{\"AgentID\":\"comm");
            byte[] before = File.ReadAllBytes(path);

            var restarted = new StewardSubAgentManager(store, log);
            Assert.Throws<InvalidOperationException>(() => restarted.EnsureCommander(steward.StewardID));
            Assert.Equal(before, File.ReadAllBytes(path));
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
