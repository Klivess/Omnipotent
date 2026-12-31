using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge;

/// <summary>
/// A command left running used to give its agent a process id and nothing more. These run real scripts on this
/// machine; the computer's side runs its real supervisor script in the local bash.
/// </summary>
[Collection("DemiurgeSerial")]
public sealed class StewardBackgroundJobsTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
    private readonly string folder = Path.Combine(Path.GetTempPath(), "omni-jobs-" + Guid.NewGuid().ToString("N"));
    private readonly StewardCommanderTools tools;
    private readonly string steward;
    private readonly ConcurrentQueue<(string Ending, string Report, BackgroundJob Job)> told = new();
    private readonly List<StewardBackgroundJobs> managers = new();

    public StewardBackgroundJobsTests() => (tools, steward) = StewardToolOutputTests.NewTools();

    private StewardBackgroundJobs NewManager(Func<BackgroundJob, Task>? deliver = null)
    {
        var manager = new StewardBackgroundJobs(folder, deliver ?? (job => { told.Enqueue((job.Ending!, job.Report!, job)); return Task.CompletedTask; }),
            _ => { }, every: TimeSpan.FromMilliseconds(100));
        managers.Add(manager);
        return manager;
    }

    public void Dispose()
    {
        foreach (var manager in managers)
        {
            manager.Dispose();
            foreach (var job in manager.List(steward, "commander").Where(j => !j.OnComputer)) HostShell.Stop(job.Pid, job.ProcessStartedUtc);
        }
        for (int i = 0; i < 20 && Directory.Exists(folder); i++)
            try { Directory.Delete(folder, true); } catch { Thread.Sleep(100); }
    }

    private async Task<(string Ending, string Report, BackgroundJob Job)> ToldAsync()
    {
        (string, string, BackgroundJob) one = default;
        await UntilAsync(() => told.TryDequeue(out one), "the agent was never told");
        return one;
    }

    private static async Task UntilAsync(Func<bool> done, string otherwise)
    {
        for (var watch = Stopwatch.StartNew(); !done(); await Task.Delay(50))
            Assert.True(watch.Elapsed < Limit, otherwise);
    }

    // ── host ──

    [WindowsFact]
    public async Task PowerShell_ThatFinishes_WakesItsAgentOnce_WithExitCodeAndOutput()
    {
        var jobs = NewManager();
        string script = "Write-Output 'grüße aus dem Skript'\n[Console]::Error.WriteLine('a warning')\nWrite-Output 'done'";
        var job = await jobs.StartOnHostAsync(steward, "worker-1", "worker-1", "powershell", script, null, default);
        Assert.Contains("grüße", job.Command);

        var (ending, report, about) = await ToldAsync();
        Assert.StartsWith("finished with exit code 0 after ", ending);
        Assert.Equal("worker-1", about.AgentID);
        Assert.Contains("grüße aus dem Skript", report);
        Assert.Contains("a warning", report);
        Assert.Contains("done", report);

        await Task.Delay(500);
        Assert.Empty(told);
        Assert.False(Directory.Exists(Path.Combine(folder, job.JobID)), "the record and the raw output are gone");
        Assert.NotNull(Assert.Single(jobs.List(steward, "worker-1")).EndedUtc);
        Assert.Empty(jobs.List(steward, "worker-2"));
    }

    [WindowsFact]
    public async Task PowerShell_ThatFails_SaysSo()
    {
        var jobs = NewManager();
        foreach (var (last, expected) in new[] { ("exit 3", "FAILED with exit code 3"), ("throw 'it broke'", "FAILED with exit code 1") })
        {
            await jobs.StartOnHostAsync(steward, "commander", "commander", "powershell", "Write-Output 'before'\n" + last, null, default);
            var (ending, report, _) = await ToldAsync();
            Assert.StartsWith(expected, ending);
            Assert.Contains("before", report);
            if (last.StartsWith("throw")) Assert.Contains("it broke", report);
        }
    }

    [WindowsFact]
    public async Task Bash_RunsInTheWorkingDirectory_AndReportsItsExitCode()
    {
        string work = Directory.CreateDirectory(Path.Combine(folder, "a dir & more")).FullName;
        await File.WriteAllTextAsync(Path.Combine(work, "here.txt"), "found it");
        await NewManager().StartOnHostAsync(steward, "commander", "commander", "bash", "cat here.txt\r\necho\r\necho \"100% of $((1+1))\"\r\nexit 7", work, default);
        var (ending, report, _) = await ToldAsync();
        Assert.StartsWith("FAILED with exit code 7", ending);
        Assert.Contains("found it", report);
        Assert.Contains("100% of 2", report);
    }

    [WindowsFact]
    public async Task MuchOutput_IsShownAsStartAndEnd_AndTheWholeOfItIsAFile()
    {
        await NewManager().StartOnHostAsync(steward, "commander", "commander", "powershell",
            "1..6000 | ForEach-Object { \"row $_ of the export\" }", null, default);
        var (_, report, _) = await ToldAsync();
        Assert.Contains("row 1 of the export", report);
        Assert.Contains("row 6000 of the export", report);
        Assert.True(DemiurgeContextBudget.EstimateTokens(report) < DemiurgeContextBudget.StimulusBudget / 2);
        string saved = Assert.Single(Directory.GetFiles(StewardAgentRuntime.HostPath(steward, "commander", "tool-output")));
        Assert.Contains("/agent-runtime/tool-output/" + Path.GetFileName(saved), report);
        Assert.Equal(6000, (await File.ReadAllTextAsync(saved)).TrimEnd().Split('\n').Length);
    }

    [WindowsFact]
    public async Task AFloodOfOutput_KeepsTheFileBounded_AndTheScriptGoesOn()
    {
        string release = Path.Combine(Path.GetTempPath(), "omni-release-" + Guid.NewGuid().ToString("N"));
        var jobs = NewManager();
        foreach (var (interpreter, script) in new[]
        {
            ("powershell", "[Console]::Out.WriteLine('the very start')\n$line = 'x' * 1000\nforeach ($i in 1..20000) { [Console]::Out.WriteLine($line) }\n"
                + $"$until = (Get-Date).AddMinutes(3)\nwhile (-not (Test-Path '{release}') -and (Get-Date) -lt $until) {{ Start-Sleep -Milliseconds 100 }}\n"
                + "[Console]::Out.WriteLine('the very end')"),
            ("bash", "echo the very start\nhead -c 20000000 /dev/zero | tr '\\0' 'x' | fold -w 1000\n"
                + $"for i in $(seq 900); do [ -e '{release.Replace('\\', '/')}' ] && break; sleep 0.2; done\necho the very end"),
        })
        {
            File.Delete(release);
            try
            {
                var job = await jobs.StartOnHostAsync(steward, "commander", "commander", interpreter, script, null, default);
                string log = Path.Combine(folder, job.JobID, "output.log");
                await UntilAsync(() => File.Exists(log) && ReadShared(log).Contains("dropped here"), interpreter + ": the output was never cut");
                await UntilAsync(() => new FileInfo(log).Length <= StewardBackgroundJobs.MaxOutputBytes, interpreter + ": the file stayed too long");
                Assert.StartsWith("Still", (await Tools(jobs).DispatchAsync("background_jobs",
                    JsonConvert.SerializeObject(new { action = "output", job = job.JobID }), default)).ResultText);
                File.WriteAllText(release, "");
                var (ending, report, _) = await ToldAsync();
                Assert.StartsWith("finished with exit code 0", ending);
                Assert.Contains("the very start", report);
                Assert.Contains("the very end", report);
                Assert.False(report.Contains('\0'), "the cut left a hole");
            }
            finally { File.Delete(release); }
        }
    }

    [WindowsFact]
    public async Task ARestart_LosesNothing_NeitherARunningScriptNorOneThatEndedMeanwhile()
    {
        string release = Path.Combine(Path.GetTempPath(), "omni-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = NewManager();
            string held = $"$until = (Get-Date).AddMinutes(3)\nwhile (-not (Test-Path '{release}') -and (Get-Date) -lt $until) {{ Start-Sleep -Milliseconds 100 }}\n'released'";
            var running = await first.StartOnHostAsync(steward, "commander", "commander", "powershell", held, null, default);
            var ended = await first.StartOnHostAsync(steward, "worker-1", "worker-1", "powershell", "'quick'", null, default);
            first.Dispose();
            await UntilAsync(() => File.Exists(Path.Combine(folder, ended.JobID, "exit")), "the script did not end without its manager");

            var second = NewManager();
            second.Resume();
            var (_, report, about) = await ToldAsync();
            Assert.Equal("worker-1", about.AgentID);
            Assert.Contains("quick", report);
            Assert.Null(second.Find(steward, "commander", running.JobID)!.EndedUtc);

            File.WriteAllText(release, "");
            (_, report, about) = await ToldAsync();
            Assert.Equal(running.JobID, about.JobID);
            Assert.Contains("released", report);
        }
        finally { File.Delete(release); }
    }

    [WindowsFact]
    public async Task Stopping_EndsTheScriptAndWhatItStarted()
    {
        var jobs = NewManager();
        var job = await jobs.StartOnHostAsync(steward, "commander", "commander", "powershell",
            "$child = Start-Process powershell -ArgumentList '-NoProfile','-Command','Start-Sleep 170' -PassThru -WindowStyle Hidden\n\"child $($child.Id)\"\nStart-Sleep 170", null, default);
        string log = Path.Combine(folder, job.JobID, "output.log");
        int child = 0;
        await UntilAsync(() => File.Exists(log) && System.Text.RegularExpressions.Regex.Match(ReadShared(log), @"child (\d+)") is { Success: true } m
            && int.TryParse(m.Groups[1].Value, out child), "the script did not start its child");
        Tools(jobs);
        Assert.Contains("running for", (await tools.DispatchAsync("background_jobs", "{}", default)).ResultText);
        var stopped = await tools.DispatchAsync("background_jobs", JsonConvert.SerializeObject(new { action = "stop", job = job.JobID }), default);
        Assert.True(stopped.Succeeded, stopped.ResultText);
        Assert.StartsWith("was stopped after", (await ToldAsync()).Ending);
        await UntilAsync(() => HostShell.StartTimeOf(child) == null, "what the script started is still running");
    }

    [WindowsFact]
    public async Task AFailedReport_IsTriedAgain_UntilItArrives()
    {
        int tries = 0;
        var jobs = NewManager(job =>
        {
            if (Interlocked.Increment(ref tries) < 3) throw new IOException("queue is not writable");
            told.Enqueue((job.Ending!, job.Report!, job));
            return Task.CompletedTask;
        });
        await jobs.StartOnHostAsync(steward, "commander", "commander", "powershell", "'x'", null, default);
        Assert.Contains("exit code 0", (await ToldAsync()).Ending);
        Assert.Equal(3, tries);
    }

    [WindowsFact]
    public async Task TheToolCall_ComesBackAtOnce_AndAFifthCommandIsRefused()
    {
        var jobs = NewManager();
        Tools(jobs);
        string args = JsonConvert.SerializeObject(new { script = "Start-Sleep 60", detach = true });
        for (int i = 0; i < StewardBackgroundJobs.MaxRunningPerAgent; i++)
        {
            var started = await tools.DispatchAsync("run_powershell", args, default).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(started.Succeeded, started.ResultText);
            Assert.Contains("You are woken when it ends", started.ResultText);
        }
        var refused = await tools.DispatchAsync("run_powershell", args, default);
        Assert.False(refused.Succeeded);
        Assert.Contains("background_jobs", refused.ResultText);
    }

    // ── computer ──

    /// <summary>Starts the real supervisor, the way the launch command does in a computer, against the local bash.</summary>
    private Process Supervise(string command, int seconds, out string host, string workDir = "/tmp", long limit = StewardBackgroundJobs.MaxOutputBytes, string? into = null)
    {
        host = into ?? Directory.CreateDirectory(Path.Combine(folder, "box", Guid.NewGuid().ToString("N")[..8])).FullName;
        Directory.CreateDirectory(host);
        File.WriteAllText(Path.Combine(host, "command.sh"), command);
        File.WriteAllText(Path.Combine(host, "run.sh"), StewardBackgroundJobs.Supervisor.Replace("\r\n", "\n"));
        File.WriteAllText(Path.Combine(host, "keep.py"), StewardBackgroundJobs.OutputKeeper.Replace("\r\n", "\n"));
        var info = new ProcessStartInfo(GitBash!) { UseShellExecute = false, CreateNoWindow = true };
        string unix = host.Replace('\\', '/');
        foreach (string argument in new[] { "--login", unix + "/run.sh", unix, seconds.ToString(), workDir, limit.ToString() }) info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }

    private static readonly string? GitBash = new[] { @"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files\Git\usr\bin\bash.exe" }.FirstOrDefault(File.Exists);

    [WindowsFact]
    public async Task Supervisor_KeepsOutputAndExitCode_AndHoldsTheTimeLimit()
    {
        if (GitBash == null) return;
        using var fails = Supervise("echo out; echo err >&2; exit 5", 150, out string a);
        using var tooLong = Supervise("echo started; sleep 120; echo never", 30, out string b);
        using var floods = Supervise("echo first; for i in $(seq 3000); do echo \"line $i 0123456789012345678901234567890123456789\"; done; echo last", 60, out string c, limit: 40_000);
        using var nowhere = Supervise("pwd", 150, out string d, workDir: "/no/such/place");
        await UntilAsync(() => new[] { a, b, c, d }.All(x => File.Exists(Path.Combine(x, "exit"))), "a supervisor did not finish");
        string Read(string where, string file) => File.ReadAllText(Path.Combine(where, file)).Trim();

        Assert.Equal("5", Read(a, "exit"));
        Assert.Contains("out", Read(a, "output.log"));
        Assert.Contains("err", Read(a, "output.log"));
        // 137: Git Bash passes the polite signal on late, and the hard one follows ten seconds later.
        Assert.True(Read(b, "exit") is "124" or "137", Read(b, "exit"));
        Assert.Equal("started", Read(b, "output.log"));
        Assert.Equal("0", Read(c, "exit"));
        Assert.StartsWith("first", Read(c, "output.log"));
        Assert.EndsWith("last", Read(c, "output.log"));
        Assert.InRange(new FileInfo(Path.Combine(c, "output.log")).Length, 1, 120_000);
        Assert.Contains("/no/such/place does not exist", Read(d, "output.log"));
        Assert.True(long.TryParse(Read(a, "beat"), out _));
    }

    private BackgroundJob InComputer(StewardBackgroundJobs jobs, string command, int seconds, string container, out string host)
    {
        var (job, launch) = jobs.PrepareInComputer(steward, "commander", "commander", container, command, null, seconds);
        Assert.Contains($"/agent-runtime/jobs/{job.JobID}", launch);
        host = StewardAgentRuntime.HostPath(steward, "commander", "jobs", job.JobID);
        return job;
    }

    [WindowsFact]
    public async Task AComputersCommand_PinsItsComputer_AndItsEndWakesTheAgent()
    {
        if (GitBash == null) return;
        var jobs = NewManager();
        string container = "box-" + steward;
        var job = InComputer(jobs, "x", 60, container, out string host);
        using var supervisor = Supervise("echo building; sleep 2; echo built; exit 0", 60, out _, into: host);
        await UntilAsync(() => File.Exists(Path.Combine(host, "beat")), "the supervisor did not start");
        jobs.StartedInComputer(job);
        Assert.True(ComputerBackgroundJobs.IsRunning(container));
        Assert.False(ComputerBackgroundJobs.IsRunning("another"));

        // A restart while it runs keeps the computer pinned.
        jobs.Dispose();
        ComputerBackgroundJobs.End(container, job.JobID);
        var next = NewManager();
        next.Resume();
        Assert.True(ComputerBackgroundJobs.IsRunning(container));

        var (ending, report, _) = await ToldAsync();
        Assert.StartsWith("finished with exit code 0", ending);
        Assert.Contains("building\nbuilt", report);
        Assert.Contains("in your computer", report);
        Assert.False(ComputerBackgroundJobs.IsRunning(container));
    }

    [WindowsFact]
    public async Task StoppingAComputersCommand_EndsIt()
    {
        if (GitBash == null) return;
        var jobs = NewManager();
        var job = InComputer(jobs, "x", 120, "box2-" + steward, out string host);
        using var supervisor = Supervise("echo waiting; sleep 100", 120, out _, into: host);
        await UntilAsync(() => File.Exists(Path.Combine(host, "output.log")) && ReadShared(Path.Combine(host, "output.log")).Contains("waiting"), "it did not start");
        jobs.StartedInComputer(job);
        jobs.Stop(job);
        Assert.StartsWith("was stopped after", (await ToldAsync()).Ending);
    }

    [Fact]
    public async Task AComputerThatDied_IsNoticed_AndAPinEndsByItself()
    {
        var jobs = NewManager();
        string container = "box3-" + steward;
        var job = InComputer(jobs, "sleep 1000", 3600, container, out string host);
        Directory.CreateDirectory(host);
        await File.WriteAllTextAsync(Path.Combine(host, "beat"), "1");
        await File.WriteAllTextAsync(Path.Combine(host, "output.log"), "half of it");
        jobs.StartedInComputer(job);
        var (ending, report, _) = await ToldAsync();
        Assert.Contains("ended without an exit code", ending);
        Assert.Contains("computer was stopped or restarted", ending);
        Assert.Contains("half of it", report);

        ComputerBackgroundJobs.Begin(container, "forgotten", DateTime.UtcNow.AddMinutes(1));
        Assert.True(ComputerBackgroundJobs.IsRunning(container));
        Assert.False(ComputerBackgroundJobs.IsRunning(container, DateTime.UtcNow.AddMinutes(2)));
        ComputerBackgroundJobs.End(container, "forgotten");
    }

    [Fact]
    public void Launch_CarriesAnyCommandUnchanged_AndKeepsToTheLimits()
    {
        var jobs = NewManager();
        string command = "echo 'it''s \"quoted\" $HOME'\r\ncat <<'EOF'\r\nü\r\nEOF";
        var (job, launch) = jobs.PrepareInComputer(steward, "commander", "commander", "box", command, "/project/a b", 999_999);
        Assert.DoesNotContain('\r', launch);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(command.Replace("\r\n", "\n"))), launch);
        Assert.Contains("'/project/a b'", launch);
        Assert.Equal(TimeSpan.FromHours(12), job.EndsByUtc!.Value - job.StartedUtc);
        Assert.Throws<ArgumentException>(() => jobs.PrepareInComputer(steward, "commander", "commander", "box", "ls", "/etc", 60));
        Assert.Throws<InvalidOperationException>(() => jobs.PrepareInComputer(steward, "commander", "commander", "box", new string('x', 60_000), null, 60));
    }

    // ── a launch nobody can be sure of ──

    [WindowsFact]
    public async Task ACommandWhoseAnswerWasLost_IsWatchedAllTheSame()
    {
        if (GitBash == null) return;
        var jobs = NewManager();
        string container = "box4-" + steward;
        var job = InComputer(jobs, "x", 60, container, out string host);
        jobs.Launching(job);
        Assert.True(ComputerBackgroundJobs.IsRunning(container)); // before anything is sent
        using var supervisor = Supervise("echo here; sleep 1; exit 3", 60, out _, into: host);
        Assert.Equal(StewardBackgroundJobs.Start.Running, await jobs.ConfirmStartAsync(job, saidSo: false, patience: Limit));
        Assert.StartsWith("FAILED with exit code 3", (await ToldAsync()).Ending);
        Assert.False(ComputerBackgroundJobs.IsRunning(container));
    }

    [WindowsFact]
    public async Task ACommandThatWasCalledOff_DoesNotStartLater()
    {
        if (GitBash == null) return;
        var jobs = NewManager();
        string container = "box5-" + steward;
        var job = InComputer(jobs, "x", 60, container, out string host);
        jobs.Launching(job);
        Assert.Equal(StewardBackgroundJobs.Start.NotRunning, await jobs.ConfirmStartAsync(job, saidSo: false, patience: TimeSpan.FromMilliseconds(300)));
        Assert.False(ComputerBackgroundJobs.IsRunning(container));
        Assert.Empty(jobs.List(steward, "commander"));

        // The computer was only slow, and gets to it now.
        using var late = Supervise("echo ordered > ordered.txt; echo ran", 60, out _, workDir: host.Replace('\\', '/'), into: host);
        await UntilAsync(() => File.Exists(Path.Combine(host, "exit")), "the supervisor did not end");
        Assert.Equal("143", File.ReadAllText(Path.Combine(host, "exit")).Trim());
        await Task.Delay(500);
        Assert.False(File.Exists(Path.Combine(host, "ordered.txt")));
        Assert.Empty(told);
    }

    [WindowsFact]
    public async Task ALaunchThatIsSentTwice_StartsOneCommand()
    {
        if (GitBash == null) return;
        var jobs = NewManager();
        string box = Directory.CreateDirectory(Path.Combine(folder, "twice")).FullName.Replace('\\', '/');
        var (job, launch) = jobs.PrepareInComputer(steward, "commander", "commander", "box", $"echo run >> '{box}/runs'; sleep 2", null, 60);
        // Git Bash has no setsid; what matters here is how often it is called.
        string script = Path.Combine(folder, "launch.sh");
        await File.WriteAllTextAsync(script, "setsid() { shift; \"$@\" & }\n" + launch.Replace(StewardAgentRuntime.ContainerRoot, box).Replace("'/project'", "/tmp"));
        async Task<string> LaunchAsync()
        {
            var info = new ProcessStartInfo(GitBash) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (string argument in new[] { "--login", script.Replace('\\', '/') }) info.ArgumentList.Add(argument);
            using var bash = Process.Start(info)!;
            return await bash.StandardOutput.ReadToEndAsync().WaitAsync(Limit);
        }
        string exit = Path.Combine(box, "jobs", job.JobID, "exit"), first = await LaunchAsync();
        Assert.Contains(StewardBackgroundJobs.StartedMarker, first);
        await UntilAsync(() => File.Exists(exit), "it did not end");
        File.Delete(exit);
        Assert.Contains(StewardBackgroundJobs.StartedMarker, await LaunchAsync());
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < TimeSpan.FromSeconds(8) && !File.Exists(exit);) await Task.Delay(100);
        Assert.False(File.Exists(exit));
        Assert.Single(File.ReadAllLines(Path.Combine(box, "runs")));
    }

    [Fact]
    public async Task ALaunchCutOffByARestart_IsWatchedIfItStarted_AndForgottenIfNot()
    {
        var before = NewManager();
        var started = InComputer(before, "x", 60, "box6-" + steward, out string host);
        var never = InComputer(before, "x", 60, "box7-" + steward, out _);
        before.Launching(started);
        before.Launching(never);
        before.Dispose();
        ComputerBackgroundJobs.End("box6-" + steward, started.JobID);
        ComputerBackgroundJobs.End("box7-" + steward, never.JobID);
        Directory.CreateDirectory(host);
        await File.WriteAllTextAsync(Path.Combine(host, "beat"), DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());

        var next = NewManager();
        next.LaunchTakesAtMost = TimeSpan.Zero;
        next.Resume();
        await UntilAsync(() => next.List(steward, "commander") is [var only] && only.JobID == started.JobID && !only.Starting, "the two were not told apart");
        Assert.True(ComputerBackgroundJobs.IsRunning("box6-" + steward));
        Assert.False(ComputerBackgroundJobs.IsRunning("box7-" + steward));
        await File.WriteAllTextAsync(Path.Combine(host, "exit"), "0");
        Assert.StartsWith("finished with exit code 0", (await ToldAsync()).Ending);
        Assert.Empty(told);
    }

    [WindowsFact]
    public async Task ALinkInTheJobsFolder_EndsTheJobInsteadOfHoldingItForEver()
    {
        var jobs = NewManager();
        string container = "box8-" + steward, elsewhere = Directory.CreateDirectory(Path.Combine(folder, "elsewhere")).FullName;
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "secret.txt"), "SECRET");
        foreach (bool whole in new[] { true, false })
        {
            var job = InComputer(jobs, "x", 3600, container, out string host);
            if (whole) Directory.CreateDirectory(Path.GetDirectoryName(host)!);
            else { Directory.CreateDirectory(host); await File.WriteAllTextAsync(Path.Combine(host, "beat"), "1"); }
            using (var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{(whole ? host : Path.Combine(host, "exit"))}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false })!)
                await link.WaitForExitAsync();
            try
            {
                jobs.StartedInComputer(job);
                var (ending, report, _) = await ToldAsync();
                Assert.Contains("can no longer be followed", ending);
                Assert.Contains("is a link", ending);
                Assert.DoesNotContain("SECRET", report);
                Assert.False(ComputerBackgroundJobs.IsRunning(container));
            }
            finally { Directory.Delete(whole ? host : Path.Combine(host, "exit")); }
        }
    }

    [Fact]
    public async Task TheEndOfAVeryLongOutput_IsInTheReport()
    {
        var jobs = NewManager();
        var job = InComputer(jobs, "x", 3600, "box9-" + steward, out string host);
        Directory.CreateDirectory(host);
        await File.WriteAllTextAsync(Path.Combine(host, "output.log"), "FIRST LINE\n" + new string('.', (int)(2.5 * StewardBackgroundJobs.MaxOutputBytes)) + "\nLAST LINE");
        await File.WriteAllTextAsync(Path.Combine(host, "exit"), "1");
        jobs.StartedInComputer(job);
        string report = (await ToldAsync()).Report;
        Assert.Contains("FIRST LINE", report);
        Assert.Contains("LAST LINE", report);
    }

    private StewardCommanderTools Tools(StewardBackgroundJobs jobs)
    {
        tools.BackgroundJobs = jobs;
        return tools;
    }

    /// <summary>A file's text while something else still writes it.</summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
