using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.Demiurge
{
    public class StewardArtifactStoreTests
    {
        private static string NewPid() => "test_" + Guid.NewGuid().ToString("N");

        [Fact]
        public void SaveAndGet_RoundTrips()
        {
            var store = new StewardArtifactStore(_ => { });
            string pid = NewPid();
            var art = store.Save(pid, new byte[] { 1, 2, 3 }, "image/jpeg", "a screenshot");
            Assert.Equal(new byte[] { 1, 2, 3 }, store.GetBytes(pid, art.ArtifactID));
            Assert.Equal("a screenshot", store.GetRecord(pid, art.ArtifactID)!.Description);
        }

        [Fact]
        public void RetentionSweep_DegradesOldArtifacts_KeepsDescription()
        {
            var store = new StewardArtifactStore(_ => { });
            string pid = NewPid();
            var art = store.Save(pid, new byte[] { 9, 9 }, "image/jpeg", "load-bearing description");

            // Age the record past 48h by rewriting its index entry (the layout is the store's contract).
            string indexPath = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Artifacts", pid + ".index.jsonl");
            var record0 = JsonConvert.DeserializeObject<StewardArtifactStore.ArtifactRecord>(File.ReadAllLines(indexPath)[0])!;
            record0.CapturedAt = DateTime.UtcNow - TimeSpan.FromHours(49);
            File.WriteAllText(indexPath, JsonConvert.SerializeObject(record0) + "\n");

            var freshStore = new StewardArtifactStore(_ => { });
            int degraded = freshStore.RunRetentionSweep();
            Assert.True(degraded >= 1);
            Assert.Null(freshStore.GetBytes(pid, art.ArtifactID));                              // raw gone
            var record = freshStore.GetRecord(pid, art.ArtifactID)!;
            Assert.True(record.Degraded);
            Assert.Equal("load-bearing description", record.Description);                       // permanent record survives
        }

        [Fact]
        public void FreshArtifacts_SurviveTheSweep()
        {
            var store = new StewardArtifactStore(_ => { });
            string pid = NewPid();
            var art = store.Save(pid, new byte[] { 5 }, "image/jpeg", "fresh");
            store.RunRetentionSweep();
            Assert.NotNull(store.GetBytes(pid, art.ArtifactID));
        }

        [Fact]
        public void ArtifactLifecycle_HashesValidatesAndPersistsProvenance()
        {
            string root = Path.Combine(Path.GetTempPath(), "omnipotent-artifact-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var store = new StewardArtifactStore(_ => { }, root);
                var art = store.Save("p", new byte[] { 1, 2, 3 }, "application/octet-stream", "result",
                    sourceWakeID: "wake-1", agentID: "agent-a", toolCallID: "call-9");

                Assert.Equal(3, art.SizeBytes);
                Assert.Equal(64, art.Sha256.Length);
                Assert.Equal(StewardArtifactStore.ArtifactLifecycleState.Captured, art.State);
                var validated = store.Validate("p", art.ArtifactID, true, "checked");
                Assert.Equal(StewardArtifactStore.ArtifactLifecycleState.Validated, validated!.State);
                Assert.Equal("wake-1", new StewardArtifactStore(_ => { }, root).GetRecord("p", art.ArtifactID)!.WakeID);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }

    [Collection("DemiurgeSerial")]
    public class StewardWorkToolsTests
    {
        private static (StewardCommanderTools tools, string pid) NewTools(StewardStatus status = StewardStatus.Active)
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var digests = new StewardDigestStore(_ => { });
            var subAgents = new StewardSubAgentManager(store, log);
            var gates = new StewardGateManager(log, _ => { });
            gates.GateOpened += gate => gates.ResolveGate(
                gate.StewardID,
                gate.GateID,
                new GateResolution(GateDecision.Approve, "Approved by the work-tool test fixture.", "test"));
            var fetcher = new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { });
            var budget = new StewardBudgetLedger(store, log, fetcher, _ => { });
            var vault = new StewardVault(_ => { });
            var p = store.CreateSteward("t", "goal", 100, 100, 10, 5);
            p.Status = status;
            store.SaveSteward(p);
            var tools = new StewardCommanderTools(p, log, digests, subAgents, gates, budget, vault, store, "commander", "wake1");
            return (tools, p.StewardID);
        }

        [Fact]
        public async Task WriteReadList_RoundTripOnStewardVolume()
        {
            var (tools, _) = NewTools();
            var w = await tools.DispatchAsync("write_file", JsonConvert.SerializeObject(new { path = "notes/plan.txt", content = "step one" }), CancellationToken.None);
            Assert.Contains("Wrote", w.ResultText);
            var r = await tools.DispatchAsync("read_file", JsonConvert.SerializeObject(new { path = "notes/plan.txt" }), CancellationToken.None);
            Assert.Equal("step one", r.ResultText);
            var l = await tools.DispatchAsync("list_files", JsonConvert.SerializeObject(new { path = "notes" }), CancellationToken.None);
            Assert.Contains("plan.txt", l.ResultText);
        }

        [Fact]
        public async Task PathTraversal_IsBlocked()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("read_file", JsonConvert.SerializeObject(new { path = "..\\..\\stewards.json" }), CancellationToken.None);
            Assert.Contains("escapes the Steward volume", r.ResultText);
        }

        [Fact]
        public async Task KliveMailBridgeUnavailable_IsAnExplicitToolFailure()
        {
            var (tools, _) = NewTools();

            var result = await tools.DispatchAsync("klivemail_create_mailbox",
                JsonConvert.SerializeObject(new { address = "steward-test" }), CancellationToken.None);

            Assert.False(result.Succeeded);
            Assert.Contains("KliveMail is unavailable", result.ResultText);
        }

        [Fact]
        public async Task RunScript_ReturnsOutputAndValue()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "Output(2 + 2); \"done\"" }), CancellationToken.None);
            Assert.Contains("4", r.ResultText);
            Assert.Contains("done", r.ResultText);
        }

        [Fact]
        public async Task RunScript_CompileError_IsReportedNotThrown()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "this is not C#" }), CancellationToken.None);
            Assert.Contains("compile error", r.ResultText, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task RunScript_CanUseVolumeFiles()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "WriteFile(\"from-script.txt\", \"hi\"); ReadFile(\"from-script.txt\")" }), CancellationToken.None);
            Assert.Contains("hi", r.ResultText);
        }

        [Fact]
        public async Task RunScript_OutputAwaitsAndUnwrapsTasks()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "Output(Task.FromResult(\"async-value\"));" }), CancellationToken.None);

            Assert.True(r.Succeeded);
            Assert.Contains("async-value", r.ResultText);
            Assert.DoesNotContain("Task`", r.ResultText);
        }

        [Fact]
        public async Task RunScript_ExplainsLanguageMismatchBeforeRoslynErrorFlood()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "import os\nprint(os.getcwd())" }), CancellationToken.None);

            Assert.False(r.Succeeded);
            Assert.Contains("looks like Python", r.ResultText);
            Assert.DoesNotContain("CS100", r.ResultText);
        }

        [Fact]
        public async Task RunScript_MapsContainerStewardPathToTheSharedWorkspace()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "WriteFile(\"/project/from-script-path.txt\", \"mapped\"); ReadFile(\"D:/project/from-script-path.txt\")" }), CancellationToken.None);

            Assert.True(r.Succeeded);
            Assert.Contains("mapped", r.ResultText);
        }

        [Fact]
        public async Task RunScript_GlobalsSelfReferenceCanInvokeStewardMethodsWithoutReflectionAmbiguity()
        {
            var (tools, _) = NewTools();
            var r = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "Globals.WriteFile(\"via-globals.txt\", \"dynamic\"); Globals.ReadStewardFile(\"via-globals.txt\")" }), CancellationToken.None);

            Assert.True(r.Succeeded);
            Assert.Contains("dynamic", r.ResultText);
        }

        [Fact]
        public async Task ExecuteCSharpAlias_ChainsLocalsLikeKliveAgent()
        {
            var (tools, _) = NewTools();
            var first = await tools.DispatchAsync("execute_csharp",
                JsonConvert.SerializeObject(new { code = "var persisted = 40; Output(persisted); persisted + 2" }), CancellationToken.None);
            Assert.Contains("40", first.ResultText);
            Assert.Contains("42", first.ResultText);

            var second = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "persisted * 2" }), CancellationToken.None);
            Assert.Contains("80", second.ResultText);
        }

        [WindowsFact]
        public async Task AllExecutionAliases_AreAvailableDuringPlanning()
        {
            var (tools, _) = NewTools(StewardStatus.Planning);

            var inspection = await tools.DispatchAsync("execute_csharp",
                JsonConvert.SerializeObject(new
                {
                    code = "var sample = new { Name = \"MemeScraper\" }; Output(GetObjectMembers(sample).Count);"
                }), CancellationToken.None);
            var executionAlias = await tools.DispatchAsync("run_script",
                JsonConvert.SerializeObject(new { code = "Output(\"script-available\");" }), CancellationToken.None);
            var hostShell = await tools.DispatchAsync("run_powershell",
                JsonConvert.SerializeObject(new { script = "Write-Output planning-available" }), CancellationToken.None);

            Assert.True(inspection.Succeeded, inspection.ResultText);
            Assert.True(executionAlias.Succeeded, executionAlias.ResultText);
            Assert.Contains("script-available", executionAlias.ResultText);
            Assert.True(hostShell.Succeeded, hostShell.ResultText);
        }

        [Fact]
        public void WorkScripts_ExposeTheFullKliveAgentGlobalsSurface()
        {
            var globals = typeof(StewardCommanderTools.WorkScriptGlobals);
            Assert.True(typeof(Omnipotent.Services.KliveAgent.ScriptGlobals).IsAssignableFrom(globals));
            foreach (var method in new[] { "ListServices", "GetService", "GetTypeSchema", "GetObjectMembers", "CallObjectMethod", "ExecuteServiceMethod", "ListAgentCapabilities", "GetGlobalPath", "SearchCode", "RunPowerShell", "SaveMemory", "ScheduleTask" })
                Assert.NotNull(globals.GetMethod(method));
            Assert.NotNull(globals.GetMethod("ReadStewardFile"));
            Assert.NotNull(globals.GetMethod("ReadCodeFile"));
        }

        [Fact]
        public async Task HookCrudTools_WorkAgainstTheStore()
        {
            var (tools, pid) = NewTools();
            var log = new StewardEventLogStore(_ => { });
            tools.HookStore = new StimulusHookStore(log);
            bool rearmed = false;
            tools.RearmAdapters = () => rearmed = true;

            var created = await tools.DispatchAsync("create_stimulus_hook",
                JsonConvert.SerializeObject(new { sourceKind = "timer", sourceSpec = new { intervalSeconds = 60 }, criterion = "always" }), CancellationToken.None);
            Assert.Contains("created", created.ResultText);
            Assert.True(rearmed);

            var list = await tools.DispatchAsync("list_stimulus_hooks", "{}", CancellationToken.None);
            Assert.Contains("timer", list.ResultText);

            string hookID = tools.HookStore.List(pid)[0].HookID;
            var deleted = await tools.DispatchAsync("delete_stimulus_hook",
                JsonConvert.SerializeObject(new { hookID }), CancellationToken.None);
            Assert.Contains("deleted", deleted.ResultText, StringComparison.OrdinalIgnoreCase);
        }

        // Before reply_to_klives, the only prose that reached Klives was a wake's CLOSING status —
        // and a wake has no wall-clock limit, so every question he asked read as silence until the
        // Commander ran out of work. These pin the mid-wake path that fixes that.
        [Fact]
        public async Task ReplyToKlives_ReachesHimMidWake_WithoutEndingIt()
        {
            var (tools, pid) = NewTools();
            string? mirrored = null;
            tools.ReplyToKlivesAsync = message => { mirrored = message; return Task.CompletedTask; };

            var r = await tools.DispatchAsync("reply_to_klives",
                JsonConvert.SerializeObject(new { message = "Still on it — the browser is mid-signup." }), CancellationToken.None);

            Assert.True(r.Succeeded, r.ResultText);
            Assert.False(r.EndWake); // the whole point: conversation costs the Commander no work time
            Assert.Equal("Still on it — the browser is mid-signup.", mirrored);
            var posted = new StewardEventLogStore(_ => { }).ReadSince(pid, 0)
                .Where(e => e.Type == StewardEventTypes.CommanderMessage).ToList();
            Assert.Single(posted);
            Assert.Equal("Still on it — the browser is mid-signup.", posted[0].Text);
        }

        [Fact]
        public async Task ReplyToKlives_RejectsAnEmptyMessage_WithoutPostingAnything()
        {
            var (tools, pid) = NewTools();
            var r = await tools.DispatchAsync("reply_to_klives",
                JsonConvert.SerializeObject(new { message = "   " }), CancellationToken.None);

            Assert.False(r.Succeeded);
            Assert.Empty(new StewardEventLogStore(_ => { }).ReadSince(pid, 0)
                .Where(e => e.Type == StewardEventTypes.CommanderMessage));
        }

        [Fact]
        public async Task ReplyToKlives_SurvivesADeadDiscordMirror()
        {
            // The website reads the event log, so a Discord outage must not turn a reply into a
            // tool failure the Commander then tries to "recover" from.
            var (tools, pid) = NewTools();
            tools.ReplyToKlivesAsync = _ => throw new InvalidOperationException("discord down");

            var r = await tools.DispatchAsync("reply_to_klives",
                JsonConvert.SerializeObject(new { message = "answering anyway" }), CancellationToken.None);

            Assert.True(r.Succeeded, r.ResultText);
            Assert.Contains("answering anyway", new StewardEventLogStore(_ => { }).ReadSince(pid, 0)
                .Where(e => e.Type == StewardEventTypes.CommanderMessage).Select(e => e.Text));
        }
    }

    public class StewardSettingsTests
    {
        private static string NewPid() => "test_" + Guid.NewGuid().ToString("N");

        [Fact]
        public void NewSteward_GetsDefaults_NotOmniSettings()
        {
            var store = new StewardSettingsStore();
            var s = store.Get(NewPid());
            Assert.Equal(StewardSettings.Defaults.DesktopImage, s.DesktopImage);
            Assert.True(s.ContainersEnabled); // every Steward agent owns a computer by default
            Assert.True(s.DesktopFirstWebsiteInteraction);
            Assert.True(s.VisionEnabled);
        }

        [Fact]
        public void PerStewardOverride_IsIsolated()
        {
            var store = new StewardSettingsStore();
            string p1 = NewPid(), p2 = NewPid();
            var s1 = store.Get(p1);
            s1.DesktopImage = "custom/desktop";
            s1.ContainersEnabled = true;
            store.Save(s1);
            // p2 keeps defaults — each Steward owns its own settings.
            var s2 = store.Get(p2);
            Assert.Equal(StewardSettings.Defaults.DesktopImage, s2.DesktopImage);
            Assert.True(s2.ContainersEnabled);
            // p1's override persists across a fresh store instance.
            Assert.Equal("custom/desktop", JsonConvert.DeserializeObject<StewardSettings>(JsonConvert.SerializeObject(s1))!.DesktopImage);
            Assert.Equal("custom/desktop", new StewardSettingsStore().Get(p1).DesktopImage);
        }

        [Fact]
        public void TrySet_AppliesKnownKeys_RejectsUnknown()
        {
            var s = new StewardSettings { StewardID = NewPid() };
            Assert.True(s.TrySet("desktopImage", "x/y"));
            Assert.Equal("x/y", s.DesktopImage);
            Assert.True(s.TrySet("containersEnabled", "true"));
            Assert.True(s.ContainersEnabled);
            Assert.True(s.TrySet("visionEnabled", "false"));
            Assert.False(s.VisionEnabled);
            Assert.False(s.TrySet("nonsenseKey", "z"));
        }

        /// <summary>The model is KliveLLM's routing for Demiurge, never a Steward's own setting.</summary>
        [Theory]
        [InlineData("commanderRoutes")]
        [InlineData("utilityRoutes")]
        [InlineData("councilRoutes")]
        [InlineData("tierTextRoutes")]
        [InlineData("triageFreeRoutes")]
        [InlineData("commanderModel")]
        [InlineData("commanderFallbackModel")]
        [InlineData("routeParameters")]
        public void AModelIsNotAStewardSetting(string key)
        {
            var s = new StewardSettings();
            string before = JsonConvert.SerializeObject(s);
            Assert.False(s.TrySet(key, JArray.Parse("[\"some/model\"]")));
            Assert.Equal(before, JsonConvert.SerializeObject(s));
        }

        [Fact]
        public void SettingsSavedWithModelLists_StillLoad_KeepTheRest_AndDropTheListsOnTheNextSave()
        {
            string pid = NewPid();
            string path = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Settings", pid + ".settings.json");
            try
            {
                new StewardSettingsStore().Update(pid, s => s.CouncilMaxPerDay = 7);
                var saved = JObject.Parse(File.ReadAllText(path));
                saved["CommanderRoutes"] = new JArray("Qwen3.8", "backup/model");
                saved["TierTextRoutes"] = new JArray("Qwen3.8");
                saved["CommanderModel"] = "older/model";
                saved["RouteParameters"] = new JObject { ["commander"] = new JObject { ["temperature"] = 0.4 } };
                File.WriteAllText(path, saved.ToString());

                var store = new StewardSettingsStore();
                Assert.Equal(7, store.Get(pid).CouncilMaxPerDay);
                store.Update(pid, s => s.VisionEnabled = false);

                string after = File.ReadAllText(path);
                Assert.DoesNotContain("Routes", after);
                Assert.DoesNotContain("CommanderModel", after);
                Assert.DoesNotContain("RouteParameters", after);
                Assert.DoesNotContain("Qwen3.8", after);
                var reread = new StewardSettingsStore().Get(pid);
                Assert.Equal((7, false), (reread.CouncilMaxPerDay, reread.VisionEnabled));
            }
            finally
            {
                File.Delete(path);
                File.Delete(path + ".bak");
            }
        }

        [Fact]
        public void MemoryTools_AreOfferedToEveryTier()
        {
            // Demiurge is part of KliveAgent — memory transfers, so all tiers can recall/save.
            var router = new StewardTierRouter(new StewardSettingsStore());
            foreach (var tier in Enum.GetValues<StewardAgentTier>())
            {
                Assert.True(router.IsToolAllowed(tier, "recall_memories"));
                Assert.True(router.IsToolAllowed(tier, "save_memory"));
            }
            var names = StewardCommanderAgent.BuildCoreToolDefinitions().Select(t => t.function.name).ToList();
            Assert.Contains("recall_memories", names);
            Assert.Contains("save_memory", names);
            Assert.Contains("execute_csharp", names);
            Assert.Contains("grep", names);
            Assert.Contains("get_global_path", names);
            Assert.Contains("save_shortcut", names);
        }
    }

    public class SubAgentToolGatingTests
    {
        [Fact]
        public void TextTierAgent_GetsWorkToolsAndStructuredComputerButNoCompletion()
        {
            var router = new StewardTierRouter(new StewardSettingsStore());
            var offered = StewardCommanderAgent.BuildCoreToolDefinitions()
                .Concat(StewardCommanderAgent.BuildComputerToolDefinitions())
                .Where(t => router.IsToolAllowed(StewardAgentTier.Text, t.function.name))
                .Select(t => t.function.name)
                .ToList();
            // Host code (in-process C#, host shell) is not a worker tool unless the Steward enables it.
            Assert.DoesNotContain("run_script", offered);
            Assert.DoesNotContain("execute_csharp", offered);
            Assert.DoesNotContain("run_powershell", offered);
            Assert.Contains("grep", offered);
            Assert.Contains("search_code", offered);
            Assert.Contains("http_request", offered);
            Assert.Contains("send_agent_message", offered);
            Assert.DoesNotContain("complete_steward", offered); // strategy stays with the Commander
            Assert.DoesNotContain("request_human", offered); // workers hand obstacles to the Commander
            Assert.Contains("computer_open_browser", offered);
            Assert.Contains("computer_browser_inspect", offered);
            Assert.Contains("computer_click_text", offered);
            Assert.Contains("computer_terminal", offered);
            Assert.Contains("ensure_desktop_ready", offered);
            Assert.DoesNotContain("computer_screenshot", offered); // raw pixels require an image tier
            Assert.Contains("computer_click", offered);            // coordinates can come from OCR/DOM bounds
        }

        [Fact]
        public void VideoTierAgent_GetsComputerTools()
        {
            var router = new StewardTierRouter(new StewardSettingsStore());
            var computer = StewardCommanderAgent.BuildComputerToolDefinitions()
                .Where(t => router.IsToolAllowed(StewardAgentTier.TextImageVideo, t.function.name))
                .ToList();
            Assert.NotEmpty(computer);
            Assert.Contains(computer, t => t.function.name == "computer_click");
        }
    }

    public class StimulusDestinationRoutingTests
    {
        [Fact]
        public async Task Enqueue_StampsDestinationOnTheEnvelope()
        {
            var q = new StimulusQueue(_ => { });
            var got = new TaskCompletionSource<StimulusEnvelope>();
            q.OnDeliver = e => { got.TrySetResult(e); return Task.CompletedTask; };
            string pid = "test_" + Guid.NewGuid().ToString("N");
            await q.EnqueueAsync(new StimulusEnvelope { StewardID = pid, HookID = "h", SourceKind = "inter-agent", Payload = "task for you" }, "agent42");
            var env = await got.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("agent42", env.DestinationAgentID);
        }
    }

    public class ScreenDiffGateTests
    {
        [Fact]
        public void IdenticalFrames_ProduceZeroChange()
        {
            var frame = MakeFrame(320, 200, 100);
            var g1 = ScreenDiffAdapter.DownscaleToGrid(frame, 320, 200);
            var g2 = ScreenDiffAdapter.DownscaleToGrid(frame, 320, 200);
            Assert.Equal(0.0, ScreenDiffAdapter.ChangedFraction(g1, g2));
        }

        [Fact]
        public void HalfChangedFrame_TripsThreshold()
        {
            var a = MakeFrame(320, 200, 30);
            var b = MakeFrame(320, 200, 30);
            // Repaint the top half much brighter.
            for (int y = 0; y < 100; y++)
                for (int x = 0; x < 320; x++)
                {
                    int i = (y * 320 + x) * 4;
                    b[i] = b[i + 1] = b[i + 2] = 220;
                }
            var g1 = ScreenDiffAdapter.DownscaleToGrid(a, 320, 200);
            var g2 = ScreenDiffAdapter.DownscaleToGrid(b, 320, 200);
            double changed = ScreenDiffAdapter.ChangedFraction(g1, g2);
            Assert.InRange(changed, 0.4, 0.6); // ~half the grid moved
        }

        [Fact]
        public void TinyNoise_StaysUnderDeadband()
        {
            var a = MakeFrame(320, 200, 100);
            var b = MakeFrame(320, 200, 103); // +3 luma everywhere — under the dead-band
            var g1 = ScreenDiffAdapter.DownscaleToGrid(a, 320, 200);
            var g2 = ScreenDiffAdapter.DownscaleToGrid(b, 320, 200);
            Assert.Equal(0.0, ScreenDiffAdapter.ChangedFraction(g1, g2));
        }

        private static byte[] MakeFrame(int w, int h, byte value)
        {
            var f = new byte[w * h * 4];
            for (int i = 0; i < f.Length; i += 4) { f[i] = f[i + 1] = f[i + 2] = value; f[i + 3] = 255; }
            return f;
        }
    }
}
