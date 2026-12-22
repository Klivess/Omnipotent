using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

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
        public void KlivesInstructionsWithNoBackupAreRebuiltFromTheEventLog()
        {
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-directives-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var store = new StewardDirectiveStore(_ => { }, dir) { EventLog = log };
                static string Id(int n) => new((char)('a' + n), 32);
                void Event(string type, int id, string text, object? payload = null, string agent = "commander", string? stimulus = null) => log.Append(new StewardEvent
                    { StewardID = pid, Type = type, Author = "klives", AgentID = agent, WakeID = "w", StimulusID = stimulus, Text = text, PayloadJson = payload == null ? null : JsonConvert.SerializeObject(payload) });
                void Sent(int id, string text, string kind, string scope, string? key = null, string agent = "commander")
                {
                    Event(StewardEventTypes.KlivesMessage, id, text, new { directiveID = Id(id), directiveKind = kind, directiveScope = scope, expectedArtifactPaths = new[] { "report.pdf" } }, agent, Id(id));
                    Event(StewardEventTypes.DirectiveCreated, id, "created", new { directiveID = Id(id), Key = key, Kind = 0, Scope = 0 }, agent, Id(id));
                }
                Event(StewardEventTypes.KlivesMessage, 0, "from before directives existed");
                Sent(0, "Spend at most 5.", "Rule", "AllAgents", key: "spend");
                Sent(0, "Spend at most 9.", "Rule", "AllAgents", key: "spend");
                Event(StewardEventTypes.DirectiveDelivered, 0, "delivered", stimulus: Id(0));
                Sent(1, "Post daily.", "Rule", "AllAgents");
                Event(StewardEventTypes.DirectiveRevoked, 1, $"Directive {Id(1)} revoked by Klives.", stimulus: Id(1));
                Sent(2, "Write the report.", "Task", "Commander");
                Event(StewardEventTypes.DirectiveAcknowledged, 2, $"Directive {Id(2)} acknowledged by commander.");
                Event(StewardEventTypes.DirectiveCompleted, 2, "done", new { directiveID = Id(2), artifactPaths = new[] { "report.pdf" } }, stimulus: Id(2));
                Sent(3, "Why so slow?", "Steering", "Commander");
                Event(StewardEventTypes.DirectiveAcknowledged, 3, $"Directive {Id(3)} acknowledged by commander.");
                Sent(4, "Check the shop.", "Task", "SpecificAgents", agent: "w1");
                Sent(5, "Fix the login.", "Task", "SpecificAgents", agent: "w2");
                Event(StewardEventTypes.AgentHandover, 5, "retired", new { directives = new[] { Id(5) } }, agent: "w2");
                Sent(6, "Use plan A.", "Task", "Commander", key: "plan");
                Sent(7, "Use plan B.", "Task", "Commander", key: "plan");
                File.WriteAllText(store.GetPath(pid), "[{");

                var all = store.List(pid).ToDictionary(d => d.DirectiveID);

                Assert.Equal(8, all.Count);
                Assert.Equal((StewardDirectiveKind.Rule, "Spend at most 9.", StewardDirectiveScope.AllAgents, StewardDirectiveStatus.Active, "spend"),
                    (all[Id(0)].Kind, all[Id(0)].Text, all[Id(0)].Scope, all[Id(0)].Status, all[Id(0)].Key));
                Assert.Equal("commander", Assert.Single(all[Id(0)].Deliveries).AgentID);
                Assert.Equal(StewardDirectiveStatus.Revoked, all[Id(1)].Status);
                Assert.Equal((StewardDirectiveStatus.Completed, "report.pdf"), (all[Id(2)].Status, all[Id(2)].CompletionArtifactPaths.Single()));
                Assert.Equal((StewardDirectiveStatus.Acknowledged, "commander"), (all[Id(3)].Status, all[Id(3)].AcknowledgedBy));
                Assert.Equal("w1", all[Id(4)].TargetAgentIDs.Single());
                Assert.Equal("report.pdf", all[Id(4)].ExpectedArtifactPaths.Single());
                Assert.Equal(StewardDirectiveScope.Commander, all[Id(5)].Scope);
                Assert.Equal((Id(7), null), (all[Id(6)].SupersededBy, all[Id(7)].SupersededBy));
                AssertKeptAndReported(store.GetPath(pid), "[{", "1 standing rule(s) and 4 open message(s)");
                string added = store.Create(pid, "Never buy domains.", StewardDirectiveKind.Rule, StewardDirectiveScope.AllAgents).DirectiveID;
                Assert.Contains(new StewardDirectiveStore(_ => { }, dir).List(pid), d => d.DirectiveID == added);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void KlivesInstructionsAreNotStartedAgainWhileTheEventLogIsOnlyLocked()
        {
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-directives-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var store = new StewardDirectiveStore(_ => { }, dir) { EventLog = log };
                log.Append(new StewardEvent
                {
                    StewardID = pid, Type = StewardEventTypes.KlivesMessage, AgentID = "commander", Text = "Never buy domains.",
                    PayloadJson = JsonConvert.SerializeObject(new { directiveID = "d1", directiveKind = "Rule", directiveScope = "AllAgents" }),
                });
                File.WriteAllText(store.GetPath(pid), "");
                string logPath = (string)typeof(StewardEventLogStore).GetMethod("LogPath", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(log, new object[] { pid })!;

                using (new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.Throws<InvalidOperationException>(() => store.List(pid));
                Assert.Equal("", File.ReadAllText(store.GetPath(pid)));
                Assert.Equal("Never buy domains.", Assert.Single(store.List(pid)).Text);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        /// <summary>The builds before this one kept no backup; reading a healthy file once makes it.</summary>
        [Fact]
        public void AFileSavedByAnOlderBuildGetsItsBackupWhenItIsFirstRead()
        {
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-directives-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                string directives = new StewardDirectiveStore(_ => { }, dir).GetPath(pid);
                new StewardDirectiveStore(_ => { }, dir).Create(pid, "Never buy domains.", StewardDirectiveKind.Rule, StewardDirectiveScope.AllAgents);
                File.Delete(directives + ".bak");
                Assert.Single(new StewardDirectiveStore(_ => { }, dir).List(pid));
                File.WriteAllText(directives, "[{");
                Assert.Equal("Never buy domains.", Assert.Single(new StewardDirectiveStore(_ => { }, dir).List(pid)).Text);

                var hooks = new StimulusHookStore(log);
                string hooksPath = PathOf(hooks, "HooksPath");
                var hook = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "webhook" });
                File.Delete(hooksPath + ".bak");
                Assert.Single(hooks.List(pid));
                File.WriteAllText(hooksPath, "[{");
                Assert.Equal(hook.IngressToken, Assert.Single(hooks.List(pid)).IngressToken);

                string roster = PathOf(new StewardSubAgentManager(new StewardStore(_ => { }, Path.Combine(dir, "stewards.json")), log), "AgentsPath");
                StewardSubAgentManager Agents() => new(new StewardStore(_ => { }, Path.Combine(dir, "stewards.json")), log);
                Agents().EnsureCommander(pid);
                Assert.False(File.Exists(roster + ".bak"));
                Assert.Single(Agents().ListActive(pid));
                File.WriteAllText(roster, "[{");
                Assert.Equal("commander", Assert.Single(Agents().ListActive(pid)).AgentID);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        /// <summary>A settings store in its own folder: the system defaults file is shared by the whole test run.</summary>
        private static StewardSettingsStore SettingsIn(string dir)
        {
            var store = new StewardSettingsStore(_ => { });
            void Set(string field, string value) => typeof(StewardSettingsStore).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(store, value);
            Set("dir", dir);
            Set("systemDefaultsPath", Path.Combine(dir, "_system-defaults.json"));
            return store;
        }

        /// <summary>Damages a file the way a failing disk does: the time of its last save stays.</summary>
        private static void DamageInPlace(string path, string content)
        {
            DateTime saved = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, saved);
        }

        [Theory]
        [InlineData("{\"AllowHostShell\":")]
        [InlineData("")]
        [InlineData("\0\0\0\0")]
        public void SettingsSavedByAnOlderBuildSurviveDamageOnceTheyHaveBeenRead(string damaged)
        {
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-settings-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                static void Change(StewardSettings s)
                {
                    s.AllowHostShell = s.AllowOutboundEmail = s.AllowAccountCreation = true;
                    s.CommanderModel = "custom/commander";
                    s.BlockedDomains = new List<string> { "example.com" };
                    s.CouncilMaxPerDay = 7;
                }
                SettingsIn(dir).Update(pid, Change);
                SettingsIn(dir).UpdateSystemDefaults(Change);
                string own = Path.Combine(dir, pid + ".settings.json"), defaults = Path.Combine(dir, "_system-defaults.json");
                foreach (var (path, read) in new (string, Func<StewardSettings>)[]
                    { (own, () => SettingsIn(dir).Get(pid)), (defaults, () => SettingsIn(dir).GetSystemDefaults()) })
                {
                    File.Delete(path + ".bak");
                    string saved = File.ReadAllText(path);
                    read();
                    Assert.Equal(saved, File.ReadAllText(path + ".bak"));

                    DamageInPlace(path, damaged);
                    var settings = read();
                    Assert.True(settings.AllowHostShell && settings.AllowOutboundEmail && settings.AllowAccountCreation);
                    Assert.Equal(("custom/commander", 7), (settings.CommanderModel, settings.CouncilMaxPerDay));
                    Assert.Equal("example.com", Assert.Single(settings.BlockedDomains));
                    Assert.Equal(saved, File.ReadAllText(path + ".bak")); // reading a damaged file never touches its backup
                }
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void DamagedSettingsThatNeverHadABackupStayRestrictedAndMakeNone()
        {
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-settings-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                string path = Path.Combine(dir, pid + ".settings.json");
                File.WriteAllText(path, "{\"AllowHostShell\":");
                var settings = SettingsIn(dir).Get(pid);
                Assert.False(settings.AllowHostShell || settings.AllowOutboundEmail || settings.AllowAccountCreation);
                Assert.False(File.Exists(path + ".bak"));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void TheReadAtStartGivesTheSettingsOfAStewardTheirBackup()
        {
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-settings-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var svc = new DemiurgeService();
                void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);
                Set(nameof(DemiurgeService.Settings), SettingsIn(dir));
                Set(nameof(DemiurgeService.Directives), new StewardDirectiveStore(_ => { }, dir));
                Set(nameof(DemiurgeService.Hooks), new StimulusHookStore(log));
                Set(nameof(DemiurgeService.Gates), new StewardGateManager(log, _ => { }));
                Set(nameof(DemiurgeService.GrandPlans), new StewardGrandPlanStore(_ => { }));
                Set(nameof(DemiurgeService.Observables), new StewardObservableStore(_ => { }));
                Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(new StewardStore(_ => { }, Path.Combine(dir, "stewards.json")), log));
                svc.Settings.EnsureCreated(pid);
                string backup = Path.Combine(dir, pid + ".settings.json.bak");
                File.Delete(backup);

                typeof(DemiurgeService).GetMethod("LoadStewardStateFiles", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(svc, new object[] { pid });

                Assert.True(File.Exists(backup));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void HooksWhoseFileIsGoneAreArmedFromTheBackup()
        {
            var hooks = new StimulusHookStore(log);
            string path = PathOf(hooks, "HooksPath");
            var hook = hooks.Create(new StimulusHookRecord { StewardID = pid, SourceKind = "webhook" });

            foreach (Func<StimulusHookStore, StimulusHookRecord?> read in new Func<StimulusHookStore, StimulusHookRecord?>[]
                { s => s.AllHooks().SingleOrDefault(h => h.StewardID == pid), s => s.List(pid).SingleOrDefault(), s => s.GetReadable(pid, hook.HookID) })
            {
                File.Delete(path);
                Assert.Equal(hook.IngressToken, read(new StimulusHookStore(log))?.IngressToken);
                Assert.True(File.Exists(path));
            }
            Assert.True(SpinWait.SpinUntil(() => log.ReadTail(pid, 50).Any(e => e.Type == StewardEventTypes.Status && e.Text.Contains("restored from its last backup")),
                TimeSpan.FromSeconds(10)));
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
