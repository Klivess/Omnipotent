using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.AuditFixes.F3_Demiurge
{
    /// <summary>A damaged state file comes back from its backup without anybody repairing it.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class DamagedStoreRecoveryTests : IDisposable
    {
        private readonly string pid = "test_" + Guid.NewGuid().ToString("N");
        private readonly StewardEventLogStore log = new(_ => { });
        private readonly List<string> paths = new();

        public void Dispose()
        {
            foreach (string path in paths)
                foreach (string file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"))
                    try { File.Delete(file); } catch { }
        }

        private string PathOf(object store, string method)
        {
            string path = (string)store.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(store, new object[] { pid })!;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            paths.Add(path);
            return path;
        }

        private void AssertKeptAndReported(string path, string damaged, string noticeContains)
        {
            string kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".unreadable-*"));
            Assert.Equal(damaged, File.ReadAllText(kept));
            Assert.True(SpinWait.SpinUntil(() => log.ReadTail(pid, 50).Any(e => e.Type == StewardEventTypes.Status && e.Text.Contains(noticeContains)),
                TimeSpan.FromSeconds(10)), string.Join("\n", log.ReadTail(pid, 50).Select(e => e.Text)));
        }

        private static GrandPlanContent Plan(string mission) => new() { Mission = mission, Milestones = { new PlanMilestone { Title = "Scrape" } } };

        [Theory]
        [InlineData("{\"Versions\":[{\"Ver")]
        [InlineData("")]
        [InlineData("\0\0\0\0")]
        public void ADamagedGrandPlanKeepsItsApprovalAndProgress(string damaged)
        {
            var plans = new StewardGrandPlanStore(_ => { }) { EventLog = log };
            string path = PathOf(plans, "PathFor");
            plans.SubmitVersion(pid, Plan("Ship it"), "v1", null, material: true, "w");
            plans.MarkApproved(pid, 1, "g1", null);
            plans.UpdateMilestoneStatus(pid, "Scrape", MilestoneStatus.InProgress, ownerAgentID: "w1");
            File.WriteAllText(path, damaged);

            var current = plans.GetCurrentApproved(pid)!;

            Assert.Equal(1, current.Version);
            Assert.Equal(MilestoneStatus.InProgress, current.Content!.Milestones.Single().Status);
            AssertKeptAndReported(path, damaged, "Grand Plan file");
        }

        [Theory]
        [InlineData(100)]
        [InlineData(60_000)] // the event log cuts the payload off inside the structured content
        public void AGrandPlanWithNoBackupIsRebuiltFromWhatKlivesApproved(int padding)
        {
            var plans = new StewardGrandPlanStore(_ => { }) { EventLog = log };
            string path = PathOf(plans, "PathFor");
            void Asked(int version, string gate, string mission)
            {
                var content = Plan(mission);
                content.Milestones[0].Title += new string('x', version == 2 ? padding : 1);
                log.Append(new StewardEvent
                {
                    StewardID = pid, Type = StewardEventTypes.ApprovalRequested, Author = "commander", GateID = gate, Text = $"Grand Plan v{version}: {mission}",
                    PayloadJson = JsonConvert.SerializeObject(new { version, markdown = "# " + mission, content }),
                });
            }
            void Answered(string gate, string text) => log.Append(new StewardEvent
                { StewardID = pid, Type = StewardEventTypes.ApprovalResolved, Author = "klives", GateID = gate, Text = text });
            Asked(1, "g1", "first"); Answered("g1", "Approve: ok");
            Asked(2, "g2", "second"); Answered("g2", "Approve: ");
            Asked(3, "g3", "third"); Answered("g3", "Deny: too expensive");
            Asked(4, "g4", "fourth");
            log.Append(new StewardEvent { StewardID = pid, Type = StewardEventTypes.ApprovalRequested, Author = "commander", GateID = "g5", Text = "Buy: a domain", PayloadJson = "{\"amount\":3}" });
            File.WriteAllText(path, "{\"Versions\":");

            var current = plans.GetCurrentApproved(pid)!;

            Assert.Equal(2, current.Version);
            Assert.Contains("second", current.Markdown);
            Assert.Equal(padding < 1000, current.Content != null);
            Assert.Equal(new[] { GrandPlanVersionStatus.Superseded, GrandPlanVersionStatus.Approved, GrandPlanVersionStatus.Rejected, GrandPlanVersionStatus.PendingApproval },
                JsonConvert.DeserializeObject<GrandPlanDocument>(File.ReadAllText(path))!.Versions.OrderBy(v => v.Version).Select(v => v.Status));
            AssertKeptAndReported(path, "{\"Versions\":", "needs no new approval");
        }

        [Fact]
        public async Task ADamagedApprovalsFileKeepsThePendingApproval()
        {
            var gates = new StewardGateManager(log, _ => { });
            string path = PathOf(gates, "GatePath");
            using var wait = new CancellationTokenSource();
            var gate = new StewardGate { StewardID = pid, Title = "Spend", Description = "d" };
            var waiting = gates.OpenGateAndWaitAsync(gate, wait.Token);
            Assert.True(SpinWait.SpinUntil(() => gates.ListPending(pid).Count == 1, TimeSpan.FromSeconds(10)));
            File.WriteAllText(path, "[{");

            Assert.Equal(gate.GateID, Assert.Single(gates.ListPending(pid)).GateID);
            Assert.Equal(1, gates.CountPending(pid));
            AssertKeptAndReported(path, "[{", "approvals file");
            wait.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        [Fact]
        public void DamagedObservablesAndHooksComeBack()
        {
            var observables = new StewardObservableStore(_ => { }) { EventLog = log };
            string path = PathOf(observables, "PathFor");
            observables.Set(pid, "followers", 3, null, null, null, null, "commander");
            File.WriteAllText(path, "[{");
            observables.Set(pid, "revenue", 1, null, null, null, null, "commander");
            Assert.Equal(new[] { "followers", "revenue" }, observables.List(pid).Select(o => o.Name).Order());
            AssertKeptAndReported(path, "[{", "observables file");

            var hooks = new StimulusHookStore(log);
            string hooksPath = PathOf(hooks, "HooksPath");
            var first = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "webhook" });
            File.WriteAllText(hooksPath, "[{");
            var second = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "webhook" });
            Assert.Equal(new[] { first.HookID, second.HookID }, hooks.List(pid).Select(h => h.HookID));
            Assert.Equal(first.IngressToken, hooks.Get(pid, first.HookID)!.IngressToken);
            AssertKeptAndReported(hooksPath, "[{", "stimulus hooks file");

            using (new FileStream(hooksPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<InvalidOperationException>(() => hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "webhook" }));
            Assert.Equal(2, hooks.List(pid).Count);
        }

        [Fact]
        public void ADamagedFileWhoseBackupIsOnlyLockedIsNotStartedAgain()
        {
            var observables = new StewardObservableStore(_ => { });
            string path = PathOf(observables, "PathFor");
            observables.Set(pid, "followers", 3, null, null, null, null, "commander");
            File.WriteAllText(path, "[{");
            using (new FileStream(path + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<InvalidOperationException>(() => observables.Set(pid, "revenue", 1, null, null, null, null, "commander"));
            Assert.Equal("[{", File.ReadAllText(path));
            Assert.Equal("followers", Assert.Single(observables.List(pid)).Name);
        }

        [Fact]
        public void KlivesInstructionsSurviveADamagedFile_AndALockIsNotDamage()
        {
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-directives-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var store = new StewardDirectiveStore(_ => { }, dir);
                store.Create(pid, "Never buy domains.", StewardDirectiveKind.Rule, StewardDirectiveScope.AllAgents);
                File.WriteAllText(store.GetPath(pid), "[{");

                var restarted = new StewardDirectiveStore(_ => { }, dir);
                using (new FileStream(store.GetPath(pid), FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.Throws<InvalidOperationException>(() => restarted.List(pid));
                Assert.Equal("Never buy domains.", Assert.Single(restarted.List(pid)).Text);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void ADamagedStewardIndexIsRestoredWithTheStatusLastSaved()
        {
            string index = Path.Combine(Path.GetTempPath(), "f3-index-" + Guid.NewGuid().ToString("N"), "stewards.json");
            Directory.CreateDirectory(Path.GetDirectoryName(index)!);
            try
            {
                var store = new StewardStore(_ => { }, index);
                var steward = store.CreateSteward("s", "goal", 1, 1, 1, 1);
                steward.Status = StewardStatus.Paused;
                store.SaveSteward(steward);
                File.WriteAllText(index, "[{\"StewardID\":");

                var restarted = new StewardStore(_ => { }, index);
                Assert.Null(restarted.LoadError);
                Assert.Equal(StewardStatus.Paused, restarted.GetSteward(steward.StewardID)!.Status);
                Assert.Single(Directory.GetFiles(Path.GetDirectoryName(index)!, "stewards.json.unreadable-*"));
            }
            finally { Directory.Delete(Path.GetDirectoryName(index)!, recursive: true); }
        }
    }
}
