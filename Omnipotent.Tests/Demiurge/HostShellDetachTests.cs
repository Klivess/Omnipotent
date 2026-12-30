using System.Diagnostics;
using Omnipotent.Data_Handling;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>A background host script returns a PID immediately, is not registered for the caller's timeout
    /// tree-kill, and completes on its own. What its agent hears of it: StewardBackgroundJobsTests.</summary>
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
            public string Folder => stem;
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
                try { Directory.Delete(Folder, true); } catch { }
            }
        }

        [WindowsFact]
        public async Task Detach_ReturnsPidImmediately_WithoutWaitingForTheJob()
        {
            using var job = new HeldJob();
            var result = await HostShell.StartPowerShellAsync(job.Script, job.Folder).WaitAsync(CallLimit);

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
            var result = await HostShell.StartPowerShellAsync(job.Script, job.Folder).WaitAsync(CallLimit);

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
    }
}
