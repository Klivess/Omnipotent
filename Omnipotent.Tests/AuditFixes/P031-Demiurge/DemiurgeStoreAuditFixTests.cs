using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.P031_Demiurge
{
    [Collection("DemiurgeSerial")]
    public class DemiurgeStoreAuditFixTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "p031-" + Guid.NewGuid().ToString("N"));

        public DemiurgeStoreAuditFixTests() => Directory.CreateDirectory(root);

        public void Dispose()
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            GC.SuppressFinalize(this);
        }

        private static string NewStewardId() => "test_" + Guid.NewGuid().ToString("N");

        private static string PrivatePath(object store, string stewardID) =>
            (string)store.GetType().GetMethod("PathFor", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(store, new object[] { stewardID })!;

        // ── I0104 ──

        [Fact]
        public void AnUnreadableStewardIndexRefusesWritesAndIsNotOverwritten()
        {
            string index = Path.Combine(root, "stewards.json");
            const string torn = "[{\"StewardID\":\"a\",\"Name\":\"kept";
            File.WriteAllText(index, torn);

            var store = new StewardStore(_ => { }, index);

            Assert.NotNull(store.LoadError);
            Assert.Throws<InvalidOperationException>(() => store.CreateSteward("new", "goal", 1, 1, 1, 1));
            Assert.Equal(torn, File.ReadAllText(index));
            Assert.Contains(Directory.GetFiles(root), f => Path.GetFileName(f).StartsWith("stewards.json.unreadable-", StringComparison.Ordinal));

            // Once the file is restored the store picks it up and writes again, keeping the old file as .bak.
            File.WriteAllText(index, "[]");
            store.CreateSteward("first", "goal", 1, 1, 1, 1);
            store.CreateSteward("second", "goal", 1, 1, 1, 1);
            Assert.Null(store.LoadError);
            Assert.Equal(2, store.ListStewards().Count);
            Assert.True(File.Exists(index + ".bak"));
            Assert.Single(JsonConvert.DeserializeObject<List<Steward>>(File.ReadAllText(index + ".bak"))!);
        }

        // ── I0116 / I0142 ──

        [Fact]
        public void AnUnreadableGrandPlanRefusesASubmitAndKeepsTheFile()
        {
            var plans = new StewardGrandPlanStore(_ => { });
            string pid = NewStewardId();
            string path = PrivatePath(plans, pid);
            File.WriteAllText(path, "{\"Versions\":[{\"Version\":1,");
            try
            {
                Assert.False(plans.HasApprovedPlan(pid));
                Assert.Throws<InvalidOperationException>(() => plans.SubmitVersion(pid,
                    new GrandPlanContent { Mission = "replan" }, "s", null, material: true, "w"));
                Assert.Equal("{\"Versions\":[{\"Version\":1,", File.ReadAllText(path));
            }
            finally { CleanSiblings(path); }
        }

        [Fact]
        public void ApprovingAPendingVersionKeepsOwnershipReleasedWhileItWaited()
        {
            var plans = new StewardGrandPlanStore(_ => { });
            string pid = NewStewardId();
            try
            {
                plans.SubmitVersion(pid, new GrandPlanContent
                {
                    Mission = "Ship it",
                    Milestones = { new PlanMilestone { Title = "Scrape", Status = MilestoneStatus.InProgress, OwnerAgentID = "w1" } },
                }, "v1", null, material: true, "wake1");
                plans.MarkApproved(pid, 1, "gate1", null);

                // v2 is submitted while w1 still owns the milestone, so its snapshot carries w1.
                plans.SubmitVersion(pid, new GrandPlanContent
                {
                    Mission = "Ship it better",
                    Milestones = { new PlanMilestone { Title = "Scrape" }, new PlanMilestone { Title = "Publish" } },
                }, "v2", null, material: true, "wake2");
                Thread.Sleep(20);
                plans.ReleaseOwnership(pid, "w1");
                plans.MarkApproved(pid, 2, "gate2", null);

                var current = plans.GetCurrentApproved(pid)!;
                Assert.Equal(2, current.Version);
                var scrape = current.Content!.Milestones.Single(m => m.Title == "Scrape");
                Assert.Null(scrape.OwnerAgentID);
                Assert.Equal(MilestoneStatus.InProgress, scrape.Status);
            }
            finally { CleanSiblings(PrivatePath(plans, pid)); }
        }

        // ── I0117 ──

        [Fact]
        public void AnUnreadableObservablesFileRefusesASetAndKeepsTheFile()
        {
            var store = new StewardObservableStore(_ => { });
            string pid = NewStewardId();
            string path = PrivatePath(store, pid);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "[{\"Name\":\"revenue\"");
            try
            {
                Assert.Empty(store.List(pid));
                Assert.Throws<InvalidOperationException>(() => store.Set(pid, "followers", 3, null, null, null, null, "commander"));
                Assert.Equal("[{\"Name\":\"revenue\"", File.ReadAllText(path));
            }
            finally { CleanSiblings(path); }
        }

        // ── I0109 ──

        [Fact]
        public void AnUnreadableSettingsFileFallsBackToTheLastGoodCopyOrRestrictedDefaults()
        {
            var store = new StewardSettingsStore(_ => { });
            string pid = NewStewardId();
            string path = PrivatePath(store, pid);
            try
            {
                var restricted = store.Get(pid);
                restricted.AllowHostShell = false;
                restricted.BlockedDomains = new List<string> { "example.com" };
                store.Save(restricted);
                store.Save(store.Get(pid)); // second save rotates the good copy into .bak

                File.WriteAllText(path, "{\"AllowHostShell\":");
                var fromBackup = store.Get(pid);
                Assert.False(fromBackup.AllowHostShell);
                Assert.Contains("example.com", fromBackup.BlockedDomains);

                File.WriteAllText(path + ".bak", "not json");
                var fallback = store.Get(pid);
                Assert.False(fallback.AllowHostShell);
                Assert.False(fallback.AllowOutboundEmail);
                Assert.False(fallback.AllowAccountCreation);
            }
            finally { CleanSiblings(path); }
        }

        // ── I0141 ──

        [Fact]
        public void AnUnreadableGateFileRefusesNewApprovalsAndKeepsTheFile()
        {
            var gates = new StewardGateManager(new StewardEventLogStore(_ => { }), _ => { });
            string pid = NewStewardId();
            string path = (string)typeof(StewardGateManager).GetMethod("GatePath", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(gates, new object[] { pid })!;
            File.WriteAllText(path, "[{\"GateID\":\"g1\",");
            try
            {
                Assert.Empty(gates.ListPending(pid));
                var gate = new StewardGate { StewardID = pid, Title = "Spend", Description = "d" };
                Assert.Throws<InvalidOperationException>(() =>
                    gates.OpenGateAndWaitAsync(gate, CancellationToken.None).GetAwaiter().GetResult());
                Assert.Equal("[{\"GateID\":\"g1\",", File.ReadAllText(path));
            }
            finally { CleanSiblings(path); }
        }

        // ── I0121 ──

        [Theory]
        [InlineData("Request timed out after 14020 ms", RemoteLLMFailureKind.Timeout, null)]
        [InlineData("Connection refused on port 4010", RemoteLLMFailureKind.Network, null)]
        [InlineData("Stream ended unexpectedly at Foo.Bar() in Runner.cs:line 4012", RemoteLLMFailureKind.ProviderUnavailable, null)]
        [InlineData("Upstream timed out after 402 ms", RemoteLLMFailureKind.Timeout, null)]
        [InlineData("OpenRouter 402: this request requires more credits", RemoteLLMFailureKind.InsufficientProviderCredit, 402)]
        [InlineData("HTTP 429.", RemoteLLMFailureKind.RateLimited, 429)]
        [InlineData("status 401 from provider", RemoteLLMFailureKind.Authentication, 401)]
        public void ProviderFailuresReadOnlyRealStatusCodes(string detail, RemoteLLMFailureKind kind, int? status)
        {
            var ex = StewardProviderFailure.FromUnsuccessfulResponse(detail, "m");
            Assert.Equal(kind, ex.Kind);
            Assert.Equal(status, ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : null);
        }

        // ── I0120 ──

        [Fact]
        public void HostGuardReadsScriptFilesTheCommandRuns()
        {
            string steward = Path.Combine(root, "volume");
            Directory.CreateDirectory(Path.Combine(steward, "tools"));
            File.WriteAllText(Path.Combine(steward, "repair.ps1"), "Write-Host fixing\r\nwsl --update\r\n");
            File.WriteAllText(Path.Combine(steward, "tools", "outer.ps1"), "& /project/repair.ps1");
            File.WriteAllText(Path.Combine(steward, "ok.ps1"), "docker ps -a");

            string Ps(string script, string? wd = null) => JsonConvert.SerializeObject(new { script, workingDirectory = wd });
            Assert.NotNull(StewardHostInfrastructurePolicy.FindViolation("run_powershell", Ps("powershell -File repair.ps1"), steward));
            Assert.NotNull(StewardHostInfrastructurePolicy.FindViolation("run_powershell", Ps("& .\\outer.ps1", "/project/tools"), steward));
            Assert.NotNull(StewardHostInfrastructurePolicy.FindViolation("run_bash", Ps("bash /project/tools/outer.ps1"), steward));
            Assert.Null(StewardHostInfrastructurePolicy.FindViolation("run_powershell", Ps("powershell -File ok.ps1"), steward));
        }

        [Theory]
        [InlineData("run_powershell", "$t = 'ws' + 'l'; & $t --update")]
        [InlineData("run_powershell", "w`sl --shutdown")]
        [InlineData("run_bash", "w''sl --unregister docker-desktop-data")]
        public void HostGuardSeesNamesSplitIntoPieces(string tool, string script)
        {
            Assert.NotNull(StewardHostInfrastructurePolicy.FindViolation(tool, JsonConvert.SerializeObject(new { script })));
        }

        [Fact]
        public void HostGuardDecodesEncodedCommands()
        {
            string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes("wsl --update"));
            string script = "powershell -EncodedCommand " + encoded;
            Assert.NotNull(StewardHostInfrastructurePolicy.FindViolation("run_powershell", JsonConvert.SerializeObject(new { script })));
        }

        [Fact]
        public void HostGuardBlocksInProcessLaunchesOfInfrastructureTools()
        {
            string code = "var name = \"dock\" + \"er\"; System.Diagnostics.Process.Start(name, args);";
            Assert.NotNull(StewardHostInfrastructurePolicy.FindViolation("execute_csharp", JsonConvert.SerializeObject(new { code })));
            string psi = "var p = new ProcessStartInfo { FileName = tool }; // tool = \"wsl\"";
            Assert.NotNull(StewardHostInfrastructurePolicy.FindViolation("run_script", JsonConvert.SerializeObject(new { code = psi })));
            string ordinary = "System.Diagnostics.Process.Start(\"git\", \"status\");";
            Assert.Null(StewardHostInfrastructurePolicy.FindViolation("execute_csharp", JsonConvert.SerializeObject(new { code = ordinary })));
        }

        // ── I0122 / I0144 ──

        [Fact]
        public void PushIngestDoesNotWaitForTheIndexLock()
        {
            var log = new StewardEventLogStore(_ => { });
            var index = new StewardRetrievalIndex(log, Path.Combine(root, "retrieval.sqlite"));
            string pid = NewStewardId();
            var evt = log.Append(new StewardEvent { StewardID = pid, Type = StewardEventTypes.Status, Text = "quarterly pelican report" });
            object gate = typeof(StewardRetrievalIndex).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(index)!;
            Task ingest;
            lock (gate)
            {
                ingest = Task.Run(() => index.Ingest(evt));
                Assert.True(ingest.Wait(TimeSpan.FromSeconds(2)), "Ingest waited for the index lock.");
            }
            Assert.Single(index.Search(pid, "pelican"));
            Assert.Contains(index.SearchAll("pelican report"), h => h.StewardID == pid);
        }

        // ── I0123 ──

        [Fact]
        public void RetiredActorsSuccessHistoryIsBounded()
        {
            var store = new StewardRuntimeStateStore(_ => { }, Path.Combine(root, "runtime"));
            string pid = NewStewardId();
            for (int i = 0; i < StewardRuntimeStateStore.MaxTrackedActors + 20; i++)
            {
                store.TryRecordNovelSuccessfulAction(pid, "worker-" + i, new StewardActionCheckpoint
                {
                    Kind = "tool", Summary = "did it", Fingerprint = "fp-" + i, RecordedAt = DateTime.UtcNow.AddSeconds(i),
                });
            }
            store.TryRecordNovelSuccessfulAction(pid, "commander", new StewardActionCheckpoint { Kind = "tool", Summary = "c", Fingerprint = "c1" });
            var checkpoint = store.Get(pid).Checkpoint;
            Assert.True(checkpoint.RecentSuccessfulFingerprints.Count <= StewardRuntimeStateStore.MaxTrackedActors);
            Assert.True(checkpoint.AgentLastSuccessfulActions.Count <= StewardRuntimeStateStore.MaxTrackedActors);
            Assert.Contains("commander", checkpoint.RecentSuccessfulFingerprints.Keys);
            Assert.Contains("worker-" + (StewardRuntimeStateStore.MaxTrackedActors + 19), checkpoint.AgentLastSuccessfulActions.Keys);
            Assert.DoesNotContain("worker-0", checkpoint.AgentLastSuccessfulActions.Keys);
        }

        // ── I0143 ──

        [Fact]
        public void ARejectedPlaybookSaveChangesNothing()
        {
            var store = new StewardSitePlaybookStore(Path.Combine(root, "playbooks.json"));
            store.Save("example.com", "w1", "Log in through SSO", null, null, null, verified: false);

            Assert.Throws<InvalidOperationException>(() =>
                store.Save("example.com", "w2", "", new List<string>(), new List<string>(), null, verified: false));

            var kept = Assert.Single(store.List());
            Assert.Equal("Log in through SSO", kept.Summary);
            Assert.Equal(1, kept.Revisions);
        }

        private static void CleanSiblings(string path)
        {
            string dir = Path.GetDirectoryName(path)!;
            foreach (string f in Directory.GetFiles(dir, Path.GetFileName(path) + "*"))
                try { File.Delete(f); } catch { }
        }
    }
}
