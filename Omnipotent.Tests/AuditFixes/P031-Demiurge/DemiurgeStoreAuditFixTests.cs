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

            // Once the file is restored the store picks it up and writes again, with a current .bak.
            File.WriteAllText(index, "[]");
            store.CreateSteward("first", "goal", 1, 1, 1, 1);
            store.CreateSteward("second", "goal", 1, 1, 1, 1);
            Assert.Null(store.LoadError);
            Assert.Equal(2, store.ListStewards().Count);
            Assert.True(File.Exists(index + ".bak"));
            Assert.Equal(File.ReadAllText(index), File.ReadAllText(index + ".bak"));
        }

        /// <summary>What a power loss leaves: Newtonsoft reads both as null without an error.</summary>
        public static TheoryData<string> ZeroedFiles => new() { "", new string('\0', 4096) };

        [Theory]
        [MemberData(nameof(ZeroedFiles))]
        public void AZeroedStewardIndexRefusesWritesAndIsNotOverwritten(string content)
        {
            string index = Path.Combine(root, "stewards.json");
            File.WriteAllText(index, content);
            var store = new StewardStore(_ => { }, index);
            Assert.NotNull(store.LoadError);
            Assert.Throws<InvalidOperationException>(() => store.CreateSteward("new", "goal", 1, 1, 1, 1));
            Assert.Equal(content, File.ReadAllText(index));
        }

        [Fact]
        public void AMissingStewardIndexIsRestoredFromItsBackup()
        {
            string index = Path.Combine(root, "stewards.json");
            var store = new StewardStore(_ => { }, index);
            store.CreateSteward("first", "goal", 1, 1, 1, 1);
            store.CreateSteward("second", "goal", 1, 1, 1, 1);
            File.Delete(index);

            var reloaded = new StewardStore(_ => { }, index);
            Assert.Null(reloaded.LoadError);
            reloaded.CreateSteward("third", "goal", 1, 1, 1, 1);
            Assert.Equal(new[] { "first", "second", "third" }, reloaded.ListStewards().Select(s => s.Name));
        }

        [Fact]
        public void TheBackupHoldsTheLastSaveNotTheOneBefore()
        {
            string path = Path.Combine(root, "doc.json");
            StewardDurableFile.WriteAllText(path, "[1]", keepBackup: true);
            StewardDurableFile.WriteAllText(path, "[2]", keepBackup: true);
            Assert.Equal("[2]", File.ReadAllText(path + ".bak"));
            File.WriteAllText(path, new string('\0', 64));
            StewardDurableFile.WriteAllText(path, "[3]", keepBackup: true);
            Assert.Equal("[3]", File.ReadAllText(path + ".bak"));
            Assert.Equal("[3]", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }

        // ── I0116 / I0142 ──

        [Theory]
        [MemberData(nameof(ZeroedFiles))]
        public void AZeroedPlanObservablesOrGateFileWithoutABackupIsKeptAsideAndStartedAgain(string content)
        {
            string pid = NewStewardId();
            var plans = new StewardGrandPlanStore(_ => { });
            var observables = new StewardObservableStore(_ => { });
            var gates = new StewardGateManager(new StewardEventLogStore(_ => { }), _ => { });
            string planPath = PrivatePath(plans, pid), observablePath = PrivatePath(observables, pid), gatePath = GatePath(gates, pid);
            try
            {
                foreach (string path in new[] { planPath, observablePath, gatePath })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, content);
                }
                plans.SubmitVersion(pid, new GrandPlanContent { Mission = "replan" }, "s", null, material: true, "w");
                observables.Set(pid, "followers", 3, null, null, null, null, "commander");
                using var wait = new CancellationTokenSource();
                var gate = gates.OpenGateAndWaitAsync(new StewardGate { StewardID = pid, Title = "Spend", Description = "d" }, wait.Token);
                Assert.Single(gates.ListPending(pid));
                wait.Cancel();
                Assert.ThrowsAny<OperationCanceledException>(() => gate.GetAwaiter().GetResult());
                foreach (string path in new[] { planPath, observablePath, gatePath })
                {
                    string kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".unreadable-*"));
                    Assert.Equal(content, File.ReadAllText(kept));
                }
            }
            finally { CleanSiblings(planPath); CleanSiblings(observablePath); CleanSiblings(gatePath); }
        }

        [Fact]
        public void ApprovingAPendingVersionKeepsWhatItSetItself()
        {
            var plans = new StewardGrandPlanStore(_ => { });
            string pid = NewStewardId();
            try
            {
                plans.SubmitVersion(pid, new GrandPlanContent
                {
                    Mission = "Ship it",
                    Milestones =
                    {
                        new PlanMilestone { Title = "Scrape", OwnerAgentID = "w1" },
                        new PlanMilestone { Title = "Publish" },
                        new PlanMilestone { Title = "Measure", OwnerAgentID = "w3" },
                    },
                }, "v1", null, material: true, "wake1");
                plans.MarkApproved(pid, 1, "gate1", null);

                // v2 hands Scrape to w2 and starts it, and gives Publish to w1.
                plans.SubmitVersion(pid, new GrandPlanContent
                {
                    Mission = "Ship it better",
                    Milestones =
                    {
                        new PlanMilestone { Title = "Scrape", OwnerAgentID = "w2", Status = MilestoneStatus.InProgress },
                        new PlanMilestone { Title = "Publish", OwnerAgentID = "w1" },
                        new PlanMilestone { Title = "Measure" },
                    },
                }, "v2", null, material: true, "wake2");
                Thread.Sleep(20);
                Assert.Equal(new[] { "m1" }, plans.ReleaseOwnership(pid, "w1"));
                plans.UpdateMilestoneStatus(pid, "Measure", MilestoneStatus.InProgress, ownerAgentID: "w4");
                plans.MarkApproved(pid, 2, "gate2", null);

                var approved = plans.GetCurrentApproved(pid)!;
                PlanMilestone M(string title) => approved.Content!.Milestones.Single(m => m.Title == title);
                Assert.Equal("w2", M("Scrape").OwnerAgentID);
                Assert.Equal(MilestoneStatus.InProgress, M("Scrape").Status);
                Assert.Null(M("Publish").OwnerAgentID); // w1 is retired; it must not come back
                Assert.Equal("w4", M("Measure").OwnerAgentID);
                Assert.Equal(MilestoneStatus.InProgress, M("Measure").Status);
                Assert.Null(approved.LiveAtSubmit);
            }
            finally { CleanSiblings(PrivatePath(plans, pid)); }
        }

        [Fact]
        public void ALockedGrandPlanRefusesASubmitAndKeepsTheFile()
        {
            var plans = new StewardGrandPlanStore(_ => { });
            string pid = NewStewardId();
            string path = PrivatePath(plans, pid);
            File.WriteAllText(path, "{\"Versions\":[{\"Version\":1,");
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert.False(plans.HasApprovedPlan(pid));
                    Assert.Throws<InvalidOperationException>(() => plans.SubmitVersion(pid,
                        new GrandPlanContent { Mission = "replan" }, "s", null, material: true, "w"));
                }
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
        public void ALockedObservablesFileRefusesASetAndKeepsTheFile()
        {
            var store = new StewardObservableStore(_ => { });
            string pid = NewStewardId();
            string path = PrivatePath(store, pid);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "[{\"Name\":\"revenue\"");
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert.Empty(store.List(pid));
                    Assert.Throws<InvalidOperationException>(() => store.Set(pid, "followers", 3, null, null, null, null, "commander"));
                }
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
                var restricted = store.EnsureCreated(pid); // the permissive defaults are the first save
                Assert.True(restricted.AllowHostShell);
                restricted.AllowHostShell = false;
                restricted.BlockedDomains = new List<string> { "example.com" };
                store.Save(restricted);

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

        [Fact]
        public void SettingsWhoseLiveFileIsGoneComeFromTheBackup()
        {
            var store = new StewardSettingsStore(_ => { });
            string pid = NewStewardId();
            string path = PrivatePath(store, pid);
            try
            {
                var settings = store.EnsureCreated(pid);
                settings.AllowHostShell = false;
                store.Save(settings);
                File.Delete(path);
                Assert.False(store.Get(pid).AllowHostShell);
                Assert.True(store.Get(pid).AllowOutboundEmail);
            }
            finally { CleanSiblings(path); }
        }

        [Fact]
        public void ASettingsBackupOlderThanTheLiveFileGrantsNothing()
        {
            var store = new StewardSettingsStore(_ => { });
            string pid = NewStewardId();
            string path = PrivatePath(store, pid);
            try
            {
                store.EnsureCreated(pid);
                File.WriteAllText(path, "");
                File.SetLastWriteTimeUtc(path + ".bak", DateTime.UtcNow.AddMinutes(-5));
                var settings = store.Get(pid);
                Assert.False(settings.AllowHostShell);
                Assert.False(settings.AllowOutboundEmail);
                Assert.False(settings.AllowAccountCreation);
            }
            finally { CleanSiblings(path); }
        }

        // ── I0141 ──

        private static string GatePath(StewardGateManager gates, string stewardID) =>
            (string)typeof(StewardGateManager).GetMethod("GatePath", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(gates, new object[] { stewardID })!;

        [Fact]
        public void ALockedGateFileRefusesNewApprovalsAndKeepsTheFile()
        {
            var gates = new StewardGateManager(new StewardEventLogStore(_ => { }), _ => { });
            string pid = NewStewardId();
            string path = GatePath(gates, pid);
            File.WriteAllText(path, "[{\"GateID\":\"g1\",");
            try
            {
                var gate = new StewardGate { StewardID = pid, Title = "Spend", Description = "d" };
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert.Empty(gates.ListPending(pid));
                    Assert.Throws<InvalidOperationException>(() =>
                        gates.OpenGateAndWaitAsync(gate, CancellationToken.None).GetAwaiter().GetResult());
                }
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
        [InlineData("Unexpected token at character 402.", RemoteLLMFailureKind.ProviderUnavailable, null)]
        [InlineData("you requested 429 tokens", RemoteLLMFailureKind.ProviderUnavailable, null)]
        [InlineData("max_tokens 450 rejected: 429 too many requests", RemoteLLMFailureKind.RateLimited, 429)]
        [InlineData("limit 450 rejected: 429 too many requests", RemoteLLMFailureKind.RateLimited, 429)]
        [InlineData("connection refused localhost:443", RemoteLLMFailureKind.Network, null)]
        [InlineData("tried 500 candidates, HTTP 404 from upstream", RemoteLLMFailureKind.ProviderUnavailable, 404)]
        [InlineData("{\"error\":{\"code\":429}}", RemoteLLMFailureKind.RateLimited, 429)]
        [InlineData("Response status code does not indicate success: 401 (x).", RemoteLLMFailureKind.Authentication, 401)]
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

        private static string? Check(string tool, string script, string? stewardRoot = null) =>
            StewardHostInfrastructurePolicy.FindViolation(tool,
                tool is "execute_csharp" or "run_script" ? JsonConvert.SerializeObject(new { code = script }) : JsonConvert.SerializeObject(new { script }),
                stewardRoot);

        [Fact]
        public void HostGuardCountsOnlyFilesItReads()
        {
            string steward = Path.Combine(root, "volume");
            Directory.CreateDirectory(steward);
            File.WriteAllText(Path.Combine(steward, "a.py"), "print('fine')");
            File.WriteAllText(Path.Combine(steward, "outer.py"), "import os\nos.system('powershell -File repair.ps1')");
            File.WriteAllText(Path.Combine(steward, "repair.ps1"), "wsl --update");
            string missing = string.Join("; ", Enumerable.Range(0, 40).Select(i => $"python missing{i}.py"));
            Assert.NotNull(Check("run_powershell", missing + "; python a.py; powershell -File repair.ps1", steward));
            Assert.NotNull(Check("run_powershell", missing + "; python a.py; python outer.py", steward));
            Assert.Null(Check("run_powershell", missing + "; python a.py", steward));
        }

        [Fact]
        public void HostGuardReadsOnlyTheActingStewardsVolume()
        {
            string volumes = Omnipotent.Data_Handling.OmniPaths.GetPath(Omnipotent.Data_Handling.OmniPaths.GlobalPaths.DemiurgeVolumesDirectory);
            var ids = Enumerable.Range(0, 18).Select(_ => NewStewardId()).ToList();
            try
            {
                foreach (string id in ids)
                {
                    Directory.CreateDirectory(Path.Combine(volumes, id));
                    File.WriteAllText(Path.Combine(volumes, id, "main.py"), "import os\nos.system('docker restart x')");
                    File.WriteAllText(Path.Combine(volumes, id, "a.py"), "print('fine')");
                }
                string own = Path.Combine(volumes, ids[9]);
                File.WriteAllText(Path.Combine(own, "main.py"), "print('fine')");
                File.WriteAllText(Path.Combine(own, "repair.ps1"), "wsl --update");
                File.WriteAllText(Path.Combine(own, "outer.ps1"), "& .\\repair.ps1");

                Assert.Null(Check("run_powershell", "python main.py; python a.py", own));
                Assert.Null(Check("run_powershell", "python main.py"));
                Assert.NotNull(Check("run_powershell", "python a.py; powershell -File repair.ps1", own));
                Assert.NotNull(Check("run_powershell", "python a.py; powershell -File outer.ps1", own));
            }
            finally
            {
                foreach (string id in ids) try { Directory.Delete(Path.Combine(volumes, id), true); } catch { }
            }
        }

        [Theory]
        [InlineData("subprocess.run([\"docker\",\"restart\",\"x\"])", false)]
        [InlineData("subprocess.run([\n    'docker',\n    'restart',\n    name,\n], check=True)", false)]
        [InlineData("subprocess.run(['wsl', '--shutdown'])", false)]
        [InlineData("subprocess.run(['ws' + 'l', '--shutdown'])", false)]
        [InlineData("spawn('docker', ['rm', '-f', id])", false)]
        [InlineData("subprocess.run([\"sc\", \"stop\", \"vmcompute\"])", false)]
        [InlineData("subprocess.run([\"docker\",\"ps\"])", true)]
        [InlineData("subprocess.run([\"docker\", \"logs\", \"x\"])", true)]
        [InlineData("engine = \"docker\"\nrestart(engine)", true)]
        public void HostGuardReadsArgumentListsInScriptFiles(string content, bool allowed)
        {
            File.WriteAllText(Path.Combine(root, "main.py"), content);
            Assert.Equal(allowed, Check("run_powershell", "python main.py", root) == null);
        }

        [Theory]
        [InlineData("& 'docker' restart x")]
        [InlineData("Start-Process docker -ArgumentList 'restart x'")]
        [InlineData("Start-Process -FilePath docker -NoNewWindow -Wait -ArgumentList @('restart','x')")]
        [InlineData("& \"C:\\Program Files\\Docker\\Docker\\resources\\bin\\docker.exe\" kill x")]
        [InlineData("docker `\r\n  restart x")]
        [InlineData("kill (Get-Process com.docker.backend).Id")]
        public void HostGuardReadsQuotedProgramsAndArgumentLists(string script) =>
            Assert.NotNull(Check("run_powershell", script));

        [Fact]
        public void HostGuardLetsInProcessCodeUseOrdinaryIdentifiers()
        {
            Assert.Null(Check("execute_csharp", "Process.Start(\"ffmpeg\", args); socket.Shutdown(SocketShutdown.Both); // not docker"));
            Assert.NotNull(Check("execute_csharp", "Process.Start(@\"C:\\Windows\\System32\\shutdown.exe\", \"/r\");"));
            Assert.NotNull(Check("execute_csharp", "new ServiceController(\"vmcompute\").Stop();"));
        }

        [Theory]
        [InlineData("a=>b(c,\"d\"),")]                        // nothing to find
        [InlineData("a=>b(c,\"docker\",p.kill(1)),x.shutdown,")] // names everywhere, no command
        [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]       // one unbroken token
        public void HostGuardChecksALargeMinifiedScriptQuickly(string unit)
        {
            string text = string.Concat(Enumerable.Repeat(unit, 1024 * 1024 / unit.Length));
            File.WriteAllText(Path.Combine(root, "bundle.js"), text);
            File.WriteAllText(Path.Combine(root, "small.js"), "1");
            Check("run_powershell", "node small.js", root); // build the patterns outside the measurement
            // Best of three, so a busy machine does not fail it; a quadratic scan takes tens of seconds every time.
            var best = TimeSpan.MaxValue;
            for (int i = 0; i < 3; i++)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.Null(Check("run_powershell", "node bundle.js", root));
                if (watch.Elapsed < best) best = watch.Elapsed;
            }
            Assert.True(best < TimeSpan.FromSeconds(1), $"took {best.TotalMilliseconds:0} ms");
        }

        [Fact]
        public void HostGuardFindsACommandInsideAMinifiedLine()
        {
            string filler = string.Concat(Enumerable.Repeat("a=>b(c,\"d\"),", 40_000));
            File.WriteAllText(Path.Combine(root, "bundle.js"), filler + "spawn(\"docker\",[\"restart\",x])," + filler);
            Assert.NotNull(Check("run_powershell", "node bundle.js", root));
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

        [Fact]
        public void RetiringAWorkerRemovesItsSuccessHistory()
        {
            var store = new StewardRuntimeStateStore(_ => { }, Path.Combine(root, "runtime"));
            string pid = NewStewardId();
            foreach (string actor in new[] { "commander", "w1", "w2" })
                store.TryRecordNovelSuccessfulAction(pid, actor, new StewardActionCheckpoint { Kind = "tool", Summary = "s", Fingerprint = "fp-" + actor });

            // A finished resume action does not retire the worker; the call without an action ID does.
            store.ClearAgentResumeAction(pid, "w1", "some-action");
            Assert.Contains("w1", store.Get(pid).Checkpoint.RecentSuccessfulFingerprints.Keys);

            store.ClearAgentResumeAction(pid, "w1");
            var checkpoint = store.Get(pid).Checkpoint;
            Assert.Equal(new[] { "commander", "w2" }, checkpoint.RecentSuccessfulFingerprints.Keys.OrderBy(x => x));
            Assert.Equal(new[] { "w2" }, checkpoint.AgentLastSuccessfulActions.Keys);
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
