using System.Diagnostics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>Feature #3: run_shell detach mode — a detached host job returns a PID immediately, is not
    /// registered for the caller's timeout tree-kill, and completes on its own (sentinel-file contract).</summary>
    [Collection("DemiurgeSerial")]
    public class HostShellDetachTests
    {
        // How long a call may take to come back. Generous, since a loaded machine can be slow to start
        // PowerShell; a call that waited for the job would never come back, because the job is held.
        private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(60);

        /// <summary>A job that runs until the test releases it, then writes its sentinel file.</summary>
        private sealed class HeldJob : IDisposable
        {
            private readonly string stem = Path.Combine(Path.GetTempPath(), "omni-detach-test-" + Guid.NewGuid().ToString("N"));
            private string ReleaseFile => stem + ".release";
            public string Sentinel => stem + ".done";

            // Gives up after five minutes, so a test run that dies cannot leave it running for good.
            public string Script =>
                "$ErrorActionPreference = 'Stop'\n$until = (Get-Date).AddMinutes(5)\n" +
                "while (-not (Test-Path -LiteralPath '" + ReleaseFile + "') -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 200 }\n" +
                "Set-Content -LiteralPath '" + Sentinel + "' -Value done\n";

            public void Release() => File.WriteAllText(ReleaseFile, "");

            public void Dispose()
            {
                // A job that has not finished still needs its release file to end.
                if (!File.Exists(Sentinel)) { try { Release(); } catch { } return; }
                TryDelete(Sentinel);
                TryDelete(ReleaseFile);
            }
        }

        [WindowsFact]
        public async Task Detach_ReturnsPidImmediately_WithoutWaitingForTheJob()
        {
            using var job = new HeldJob();
            var result = await HostShell.RunPowerShellDetachedAsync(job.Script).WaitAsync(CallLimit);

            Assert.True(result.Pid > 0);
            Assert.Equal("powershell", result.Interpreter);

            // The child is actually running and will be reaped by its own completion (sentinel), not by us.
            using (var proc = Process.GetProcessById(result.Pid))
            {
                Assert.False(proc.HasExited);
            }

            job.Release();
            Assert.True(await WaitForFileAsync(job.Sentinel, TimeSpan.FromSeconds(120)), "sentinel file never appeared");
        }

        [WindowsFact]
        public async Task Detach_ChildIsNotSubjectToCallerTimeout_AndCompletesOnItsOwn()
        {
            using var job = new HeldJob();
            var result = await HostShell.RunPowerShellDetachedAsync(job.Script).WaitAsync(CallLimit);

            // The parent call has already RETURNED; a caller-side timeout (any duration) would fire now.
            // The detached child was never registered for a kill, so it must still be alive and
            // must complete the job on its own.
            await Task.Delay(TimeSpan.FromSeconds(3));
            bool stillAlive;
            try
            {
                using var proc = Process.GetProcessById(result.Pid);
                stillAlive = !proc.HasExited;
            }
            catch (ArgumentException) { stillAlive = false; }
            Assert.True(stillAlive, $"detached child (pid {result.Pid}) died before completing its own job");

            job.Release();
            Assert.True(await WaitForFileAsync(job.Sentinel, TimeSpan.FromSeconds(120)), "sentinel file never appeared");

            // And it must have exited cleanly afterwards (job finished, nobody killed it mid-run).
            for (int i = 0; i < 20; i++)
            {
                try { using var p2 = Process.GetProcessById(result.Pid); if (p2.HasExited) break; }
                catch (ArgumentException) { break; }
                await Task.Delay(250);
            }
        }

        [WindowsFact]
        public async Task RunPowershellTool_DetachMode_ReturnsPidImmediately()
        {
            var (tools, _) = NewTools();
            using var job = new HeldJob();
            var r = await tools.DispatchAsync("run_powershell",
                JsonConvert.SerializeObject(new { script = job.Script, detach = true }),
                CancellationToken.None).WaitAsync(CallLimit);

            Assert.True(r.Succeeded, r.ResultText);
            Assert.Contains("DETACHED", r.ResultText);
            var m = Regex.Match(r.ResultText, @"pid (\d+)");
            Assert.True(m.Success, r.ResultText);
            int pid = int.Parse(m.Groups[1].Value);

            using (var proc = Process.GetProcessById(pid))
            {
                Assert.False(proc.HasExited);
            }

            job.Release();
            Assert.True(await WaitForFileAsync(job.Sentinel, TimeSpan.FromSeconds(120)), "sentinel file never appeared");
        }

        [Fact]
        public void DetachedResultFormat_ExplainsTheReapContract()
        {
            var text = new HostShell.DetachedShellResult(4242, "powershell").Format();
            Assert.Contains("DETACHED", text);
            Assert.Contains("4242", text);
            Assert.Contains("sentinel-file contract", text);
        }

        // ---- helpers ----

        private static async Task<bool> WaitForFileAsync(string path, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(path)) return true;
                await Task.Delay(250);
            }
            return File.Exists(path);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }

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
                new GateResolution(GateDecision.Approve, "Approved by the detach test fixture.", "test"));
            var fetcher = new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { });
            var budget = new StewardBudgetLedger(store, log, fetcher, _ => { });
            var vault = new StewardVault(_ => { });
            var p = store.CreateSteward("t", "goal", 100, 100, 10, 5);
            p.Status = status;
            store.SaveSteward(p);
            var tools = new StewardCommanderTools(p, log, digests, subAgents, gates, budget, vault, store, "commander", "wake1");
            return (tools, p.StewardID);
        }
    }
}
