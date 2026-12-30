using System.Collections.Concurrent;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Services.Demiurge;

/// <summary>A command an agent left running, on the host or in its computer.</summary>
internal sealed class BackgroundJob
{
    public string JobID { get; set; } = "";
    public string StewardID { get; set; } = "";
    public string AgentID { get; set; } = "commander";
    /// <summary>The runtime folder of the agent (see <see cref="StewardAgentRuntime"/>).</summary>
    public string Segment { get; set; } = "";
    /// <summary>The start of the command on one line, secrets masked.</summary>
    public string Command { get; set; } = "";
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

    // On the host.
    public int Pid { get; set; }
    public DateTime ProcessStartedUtc { get; set; }

    // In a computer.
    public string? ContainerID { get; set; }
    public DateTime? EndsByUtc { get; set; }
    /// <summary>It was sent off, but has given no sign of life yet.</summary>
    public bool Starting { get; set; }

    public bool StopAsked { get; set; }
    public DateTime? EndedUtc { get; set; }
    /// <summary>How it ended, in one sentence. Set with <see cref="EndedUtc"/>.</summary>
    public string? Ending { get; set; }
    /// <summary>What the agent reads when it is woken.</summary>
    public string? Report { get; set; }

    [JsonIgnore] public bool OnComputer => ContainerID != null;
    [JsonIgnore] public string Where => OnComputer ? "in your computer" : "on the host";
    [JsonIgnore] public string OutputPath => $"{StewardAgentRuntime.ContainerRoot}/{StewardBackgroundJobs.FolderName}/{JobID}/{HostShell.BackgroundOutputFile}";

    // Whether its supervisor in the computer still writes its sign of life.
    [JsonIgnore] internal string? LastBeat;
    [JsonIgnore] internal int BeatsMissed;
}

/// <summary>
/// Commands that go on after the tool call that started them. An agent used to get a process id and nothing else:
/// no output, no word of the end, so it set timers and woke again and again to look. Now the output is kept in a
/// bounded file and the agent is woken once, when the command has ended, with its exit code and last output.
///
/// Everything needed to notice the end is in files the command's own supervisor writes, so a restart of Omnipotent
/// loses nothing. Watching a computer's command takes no Docker call: its folder is on the host's disk.
/// </summary>
internal sealed class StewardBackgroundJobs : IDisposable
{
    internal const string FolderName = "jobs";
    internal const int MaxRunningPerAgent = 4;
    internal const int DefaultComputerSeconds = 2 * 60 * 60, MaxComputerSeconds = 12 * 60 * 60;
    internal const long MaxOutputBytes = 8 * 1024 * 1024;
    private const int ReportOutputTokens = 1500;
    private const string RecordFile = "job.json";
    private static readonly TimeSpan OutputKept = TimeSpan.FromDays(3), EndedListed = TimeSpan.FromHours(24);
    /// <summary>The supervisor writes a sign of life every half minute; this many looks without a new one, and it is gone.</summary>
    private const int BeatsMissedMeanGone = 8;
    /// <summary>The tool call that launches a command is over by then, with everything it may wait for.</summary>
    internal TimeSpan LaunchTakesAtMost { get; set; } = TimeSpan.FromMinutes(5);

    private readonly string directory;
    private readonly Func<BackgroundJob, Task> deliver;
    private readonly Func<string, string> mask;
    private readonly Action<string> log;
    private readonly ConcurrentDictionary<string, BackgroundJob> jobs = new(StringComparer.Ordinal);
    private readonly Timer timer;
    private int ticking, tick;
    private volatile bool disposed;

    /// <summary>A Steward that is completed, archived or deleted: its commands are ended and nobody is told.</summary>
    internal Func<string, bool>? StewardIsOver { get; set; }

    /// <param name="deliver">Wakes the agent with <see cref="BackgroundJob.Report"/>. Called again after a failure
    /// or a restart, until it returns once.</param>
    /// <param name="mask">Removes secrets from output before the agent or the disk gets it.</param>
    public StewardBackgroundJobs(string directory, Func<BackgroundJob, Task> deliver, Action<string> log,
        Func<string, string>? mask = null, TimeSpan? every = null)
    {
        this.directory = Path.GetFullPath(directory);
        this.deliver = deliver;
        this.log = log;
        this.mask = mask ?? (text => StewardToolOutput.MaskInParts(text));
        var pause = every ?? TimeSpan.FromSeconds(2);
        timer = new Timer(_ => _ = TickAsync(), null, pause, pause);
    }

    // ── starting ──

    /// <summary>Starts a host script. Throws, with a message for the agent, when it cannot.</summary>
    public async Task<BackgroundJob> StartOnHostAsync(string stewardID, string agentID, string segment, string interpreter,
        string script, string? workingDirectory, CancellationToken ct)
    {
        var job = NewJob(stewardID, agentID, segment, script);
        string folder = FolderOf(job);
        try
        {
            var shell = interpreter == "bash"
                ? await HostShell.StartBashAsync(script, folder, workingDirectory, ct)
                : await HostShell.StartPowerShellAsync(script, folder, workingDirectory, ct);
            job.Pid = shell.Pid;
            job.ProcessStartedUtc = shell.StartedUtc;
            Save(job);
        }
        catch
        {
            if (job.Pid != 0) HostShell.Stop(job.Pid, job.ProcessStartedUtc);
            DeleteFolder(folder);
            throw;
        }
        jobs[job.JobID] = job;
        return job;
    }

    /// <summary>
    /// The command that starts <paramref name="command"/> in the background of the agent's computer. Between
    /// <see cref="Launching"/> and <see cref="ConfirmStartAsync"/> it is run there like any other; run twice, it starts one.
    /// </summary>
    public (BackgroundJob Job, string Launch) PrepareInComputer(string stewardID, string agentID, string segment, string containerID,
        string command, string? workingDirectory, int seconds)
    {
        var job = NewJob(stewardID, agentID, segment, command);
        job.ContainerID = containerID;
        seconds = Math.Clamp(seconds, 1, MaxComputerSeconds);
        job.EndsByUtc = job.StartedUtc.AddSeconds(seconds);
        string workDir = ContainerShellResult.NormalizeWorkingDirectory(workingDirectory);
        static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));
        string launch = $$"""
            d={{StewardAgentRuntime.ContainerRoot}}/{{FolderName}}/{{job.JobID}}
            mkdir -p "$d" && cd "$d" || exit 1
            echo {{Base64(command)}} | base64 -d > command.sh
            echo {{Base64(Supervisor)}} | base64 -d > run.sh
            echo {{Base64(OutputKeeper)}} | base64 -d > keep.py
            mkdir started 2>/dev/null && setsid -f bash "$d/run.sh" "$d" {{seconds}} '{{workDir.Replace("'", "'\\''")}}' {{MaxOutputBytes}} >/dev/null 2>&1 </dev/null
            for i in $(seq 50); do [ -s beat ] && { echo {{StartedMarker}}; exit 0; }; sleep 0.1; done
            echo 'The command did not start.' >&2; exit 1
            """.Replace("\r\n", "\n");
        if (launch.Length > 65_000)
            throw new InvalidOperationException("The command is too long to run in the background. Write it to a script file with write_file and run that file.");
        return (job, launch);
    }

    internal const string StartedMarker = "BACKGROUND_STARTED";

    /// <summary>Takes a command on record before it is sent to the computer: whatever becomes of the answer, a command that
    /// does start is watched, and its computer stays up for it.</summary>
    public void Launching(BackgroundJob job)
    {
        job.Starting = true;
        Directory.CreateDirectory(FolderOf(job));
        Save(job);
        Pin(job);
        jobs[job.JobID] = job;
    }

    /// <summary>Takes a command on record that is known to run.</summary>
    public void StartedInComputer(BackgroundJob job)
    {
        Launching(job);
        job.Starting = false;
        Save(job);
    }

    public enum Start { Running, NotRunning, Stopping, Unknown }

    /// <summary>
    /// What became of a launch. An answer that is missing or late says nothing about the command, so its own sign of life
    /// decides. One that shows none within <paramref name="patience"/> is called off, so that it cannot start later, when the
    /// agent has long started it again.
    /// </summary>
    public async Task<Start> ConfirmStartAsync(BackgroundJob job, bool saidSo, TimeSpan? patience = null)
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); ; await Task.Delay(200))
        {
            if (saidSo || HasStarted(job))
            {
                job.Starting = false;
                Save(job);
                return Start.Running;
            }
            if (waited.Elapsed > (patience ?? TimeSpan.FromSeconds(10))) break;
        }
        // The supervisor shows its sign of life and then looks for this file; here it is the other way round. One of the two
        // sees the other, however close they are.
        try
        {
            AskToStop(job);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Background job {job.JobID} could not be called off: {ex.Message}");
            return Start.Unknown; // it stays on record, and is watched should it start after all
        }
        await Task.Delay(500);
        if (HasStarted(job))
        {
            job.Starting = false;
            job.StopAsked = true;
            Save(job);
            return Start.Stopping;
        }
        Forget(job);
        return Start.NotRunning;
    }

    private bool HasStarted(BackgroundJob job)
    {
        try { return File.Exists(FileOf(job, "beat")) || File.Exists(FileOf(job, HostShell.BackgroundExitFile)); }
        catch (StewardAgentRuntime.RuntimeLinkException) { return true; } // something is there; watching it says what
    }

    private void Forget(BackgroundJob job)
    {
        jobs.TryRemove(job.JobID, out _);
        ComputerBackgroundJobs.End(job.ContainerID!, job.JobID);
        DeleteFolder(FolderOf(job));
    }

    /// <summary>
    /// Runs in the computer: the command under a time limit, its output through the keeper, a sign of life every
    /// half minute, and its exit code at the end. A file named stop, written by the host, ends it.
    /// </summary>
    internal const string Supervisor = """
        #!/bin/bash
        d=$1
        date +%s > "$d/beat"
        [ -e "$d/stop" ] && { echo 143 > "$d/exit"; exit; }
        exec 3> >(exec python3 "$d/keep.py" "$d/output.log" "$4")
        keeper=$!
        cd "$3" 2>/dev/null || { echo "[$3 does not exist: running in /project]" >&3; cd /project || cd ~; }
        timeout --signal=TERM --kill-after=10s "${2}s" bash -l "$d/command.sh" >&3 2>&1 3>&- </dev/null &
        main=$!
        exec 3>&-
        (
          n=0
          while kill -0 $main 2>/dev/null; do
            [ -e "$d/stop" ] && kill -TERM $main
            n=$((n + 1)); [ $((n % 10)) = 0 ] && date +%s > "$d/beat"
            sleep 3
          done
        ) &
        wait $main
        code=$?
        # What it started and left behind may hold the output open: the last lines get five seconds.
        for i in $(seq 50); do kill -0 $keeper 2>/dev/null || break; sleep 0.1; done
        echo $code > "$d/exit.tmp" && mv "$d/exit.tmp" "$d/exit"
        """;

    /// <summary>Writes its input to a file that keeps the first and the last part once it grows past its limit.</summary>
    internal const string OutputKeeper = """
        import os, sys
        path, limit = sys.argv[1], int(sys.argv[2])
        part = limit // 8
        out = open(path, "wb", buffering=0)
        size = 0
        while True:
            data = os.read(0, 65536)
            if not data:
                break
            out.write(data)
            size += len(data)
            if size > limit:
                out.close()
                with open(path, "rb") as f:
                    head = f.read(part)
                    f.seek(-part, 2)
                    tail = f.read()
                out = open(path, "wb", buffering=0)
                out.write(head + b"\n[... a part of the output was dropped here ...]\n" + tail)
                size = out.tell()
        """;

    private BackgroundJob NewJob(string stewardID, string agentID, string segment, string command)
    {
        int running = jobs.Values.Count(j => j.EndedUtc == null && j.StewardID == stewardID && j.AgentID == agentID);
        if (running >= MaxRunningPerAgent)
            throw new InvalidOperationException($"You already have {running} background commands running, which is the most. "
                + "Wait for one to end, or stop one with background_jobs action=stop.");
        string line = System.Text.RegularExpressions.Regex.Replace(mask(command.Length > 2000 ? command[..2000] : command).Trim(), @"\s+", " ");
        return new BackgroundJob
        {
            JobID = Guid.NewGuid().ToString("N")[..8], StewardID = stewardID, AgentID = agentID, Segment = segment,
            Command = line.Length <= 160 ? line : UnicodeText.Prefix(line, 160) + "…",
        };
    }

    // ── looking and stopping ──

    /// <summary>The Steward's commands: the running ones, and those that ended in the last day. A worker's own only.</summary>
    public List<BackgroundJob> List(string stewardID, string agentID) => jobs.Values
        .Where(job => job.StewardID == stewardID && (agentID == "commander" || job.AgentID == agentID))
        .OrderBy(job => job.EndedUtc != null).ThenByDescending(job => job.StartedUtc).ToList();

    public BackgroundJob? Find(string stewardID, string agentID, string jobID) =>
        List(stewardID, agentID).FirstOrDefault(job => string.Equals(job.JobID, jobID.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>What a running command has printed so far.</summary>
    public string OutputSoFar(BackgroundJob job)
    {
        string text = ReadOutput(job);
        return text.Length == 0 ? "No output yet." : StewardToolOutput.StartAndEnd(text, DemiurgeContextBudget.ToolResultBudget * 4 - 400)
            + (job.OnComputer ? $"\n[The whole output so far: {job.OutputPath}]" : "");
    }

    /// <summary>Asks a command to end. Its agent is told once it has.</summary>
    public void Stop(BackgroundJob job)
    {
        job.StopAsked = true;
        try { Save(job); }
        catch (DirectoryNotFoundException) { return; } // it ended just now and has been reported
        if (job.OnComputer) AskToStop(job);
        else HostShell.Stop(job.Pid, job.ProcessStartedUtc);
    }

    private void AskToStop(BackgroundJob job)
    {
        string stop = FileOf(job, "stop");
        Directory.CreateDirectory(Path.GetDirectoryName(stop)!);
        File.WriteAllText(stop, "");
    }

    // ── watching ──

    /// <summary>Takes up the commands of the run before this one: they went on without us.</summary>
    public void Resume()
    {
        if (!Directory.Exists(directory)) return;
        foreach (string folder in Directory.EnumerateDirectories(directory))
        {
            string record = Path.Combine(folder, RecordFile);
            try
            {
                if (!File.Exists(record)) { if (Directory.GetCreationTimeUtc(folder) < DateTime.UtcNow.AddHours(-1)) DeleteFolder(folder); continue; }
                var job = JsonConvert.DeserializeObject<BackgroundJob>(File.ReadAllText(record));
                if (job == null || job.JobID.Length == 0 || !jobs.TryAdd(job.JobID, job)) continue;
                if (job.OnComputer && job.EndedUtc == null) Pin(job);
            }
            catch (Exception ex) { log($"Background job record {record} could not be read: {ex.Message}"); }
        }
    }

    internal async Task TickAsync()
    {
        if (disposed || jobs.IsEmpty || Interlocked.Exchange(ref ticking, 1) == 1) return;
        try
        {
            int now = Interlocked.Increment(ref tick);
            foreach (var job in jobs.Values)
            {
                if (disposed) return;
                try { await LookAsync(job, now); }
                catch (Exception ex) { log($"Background job {job.JobID} of {job.StewardID}/{job.AgentID} could not be checked: {ex.Message}"); }
            }
        }
        finally { Volatile.Write(ref ticking, 0); }
    }

    private async Task LookAsync(BackgroundJob job, int now)
    {
        try { await LookOnceAsync(job, now); }
        catch (StewardAgentRuntime.RuntimeLinkException ex) when (job.EndedUtc == null)
        {
            // The host does not follow a link the computer put there, today or tomorrow.
            await EndAsync(job, null, $"can no longer be followed: {ex.Message} It may still be running; look in your computer's terminal");
        }
    }

    private async Task LookOnceAsync(BackgroundJob job, int now)
    {
        if (job.EndedUtc is { } ended)
        {
            if (job.Report != null) await DeliverAsync(job);
            else if (DateTime.UtcNow - ended > EndedListed) { DeleteFolder(FolderOf(job)); jobs.TryRemove(job.JobID, out _); }
            return;
        }
        if (job.Starting)
        {
            // Whoever launched it decides about it. Omnipotent may have been restarted in between: then its files do.
            if (DateTime.UtcNow - job.StartedUtc < LaunchTakesAtMost) return;
            if (!HasStarted(job)) { Forget(job); return; }
            job.Starting = false;
            Save(job);
        }
        if (now % 30 == 0 && !job.StopAsked && StewardIsOver?.Invoke(job.StewardID) == true) Stop(job);

        // Asked before the exit code is read: a process that is gone has written it.
        bool gone = job.OnComputer ? now % 15 == 0 && SupervisorIsGone(job) : !HostShell.IsRunning(job.Pid, job.ProcessStartedUtc);
        int? code = ReadExitCode(job);
        if (code == null && !gone)
        {
            if (!job.OnComputer && now % 5 == 0) KeepBounded(Path.Combine(FolderOf(job), HostShell.BackgroundOutputFile));
            return;
        }
        await EndAsync(job, code);
    }

    private bool SupervisorIsGone(BackgroundJob job)
    {
        if (job.EndsByUtc is { } by && DateTime.UtcNow > by.AddMinutes(10)) return true;
        string? beat = null;
        try { beat = File.ReadAllText(FileOf(job, "beat")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* counts as missed */ }
        // Counted in looks and not by the clock: after the server itself slept, every sign of life is old.
        if (beat != null && beat != job.LastBeat) { job.LastBeat = beat; job.BeatsMissed = 0; return false; }
        return ++job.BeatsMissed >= BeatsMissedMeanGone;
    }

    private async Task EndAsync(BackgroundJob job, int? code, string? instead = null)
    {
        DateTime ended = DateTime.UtcNow;
        try { if (code != null) ended = File.GetLastWriteTimeUtc(FileOf(job, HostShell.BackgroundExitFile)); } catch (IOException) { }
        string after = "after " + Spell(ended - job.StartedUtc);
        string ending = instead ?? (job.StopAsked ? $"was stopped {after}"
            : code == 0 ? $"finished with exit code 0 {after}"
            : job.OnComputer && code is 124 or 137 && ended >= job.EndsByUtc?.AddSeconds(-5) ? $"was ended by its time limit {after}"
            : code != null ? $"FAILED with exit code {code} {after}"
            : $"ended without an exit code {after}: {(job.OnComputer ? "the computer was stopped or restarted" : "the server was restarted")}, or something killed it");

        string text = "", output;
        string? unread = null;
        try { text = ReadOutput(job); }
        catch (StewardAgentRuntime.RuntimeLinkException ex) { unread = ex.Message; }
        if (unread != null) output = $"Its output was not read: {unread}";
        else if (text.Length == 0) output = "It printed nothing.";
        else if (job.OnComputer)
        {
            string shown = StewardToolOutput.StartAndEnd(text, ReportOutputTokens * 4);
            output = "Output:\n" + shown + (shown.Length == text.Length ? "" : $"\n[Whole output: {job.OutputPath}, for {OutputKept.TotalDays:0} days. "
                + "Read a part of it with read_file startLine/maxLines, search it with grep, or use the same path in your computer's terminal.]");
        }
        else output = "Output:\n" + await StewardToolOutput.FitAsync(job.StewardID, job.Segment, "background", text, ReportOutputTokens);

        job.Report = $"Background command {job.JobID} {job.Where}, started {TemporalFormat.Stamp(job.StartedUtc)}: {job.Command}\n{output}";
        job.Ending = ending;
        job.EndedUtc = ended;
        if (job.OnComputer) ComputerBackgroundJobs.End(job.ContainerID!, job.JobID);
        Save(job);
        await DeliverAsync(job);
    }

    private async Task DeliverAsync(BackgroundJob job)
    {
        if (StewardIsOver?.Invoke(job.StewardID) != true) await deliver(job);
        job.Report = null;
        // Saved before the folder goes: a folder that cannot be deleted now must not wake the agent again later.
        Save(job);
        DeleteFolder(FolderOf(job));
    }

    // ── files ──

    private string FolderOf(BackgroundJob job) => Path.Combine(directory, job.JobID);

    /// <summary>A file the supervisor writes: in the record's folder on the host, in the agent's runtime folder for a computer.</summary>
    private string FileOf(BackgroundJob job, string name)
    {
        if (!job.OnComputer) return Path.Combine(FolderOf(job), name);
        string path = StewardAgentRuntime.HostPath(job.StewardID, job.Segment, FolderName, job.JobID, name);
        StewardAgentRuntime.EnsureNoLinks(job.StewardID, path);
        return path;
    }

    private void Save(BackgroundJob job) =>
        StewardDurableFile.WriteAllText(Path.Combine(FolderOf(job), RecordFile), JsonConvert.SerializeObject(job, Formatting.Indented));

    private static void Pin(BackgroundJob job) =>
        ComputerBackgroundJobs.Begin(job.ContainerID!, job.JobID, (job.EndsByUtc ?? DateTime.UtcNow).AddMinutes(10));

    private int? ReadExitCode(BackgroundJob job)
    {
        string path = FileOf(job, HostShell.BackgroundExitFile);
        return File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out int code) ? code : null;
    }

    private string ReadOutput(BackgroundJob job)
    {
        string path = FileOf(job, HostShell.BackgroundOutputFile);
        string text;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string Part(long length)
            {
                byte[] bytes = new byte[length];
                return Encoding.UTF8.GetString(bytes, 0, stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false));
            }
            // A host script can be far ahead of the last time its file was cut to size.
            if (stream.Length <= 2 * MaxOutputBytes) text = Part(stream.Length);
            else
            {
                text = Part(MaxOutputBytes / 8);
                stream.Seek(-MaxOutputBytes, SeekOrigin.End);
                text += Dropped + Part(MaxOutputBytes);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return ""; }
        text = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Trim('\n');
        return job.OnComputer ? SecretEchoScrubber.Scrub(job.ContainerID!, text) : mask(text);
    }

    private const string Dropped = "\n[... a part of the output was dropped here ...]\n";

    /// <summary>Cuts a host script's output to its first and last part while the script runs. It writes at the end of
    /// the file whatever that is, so it goes on undisturbed; what it writes during the cut can be lost.</summary>
    internal static void KeepBounded(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length <= MaxOutputBytes) return;
        const int Part = (int)(MaxOutputBytes / 8);
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        byte[] tail = new byte[Part];
        file.Seek(-Part, SeekOrigin.End);
        int read = file.ReadAtLeast(tail, Part, throwOnEndOfStream: false);
        file.Position = Part;
        file.Write(Encoding.UTF8.GetBytes(Dropped));
        file.Write(tail, 0, read);
        file.SetLength(file.Position);
    }

    /// <summary>Hourly: deletes the output commands left in the runtime folders once nobody needs it.</summary>
    public void Sweep(string stewardID, DateTime now)
    {
        string runtimes = StewardAgentRuntime.HostPath(stewardID, "");
        if (!Directory.Exists(runtimes)) return;
        foreach (string runtime in Directory.EnumerateDirectories(runtimes))
        {
            string folder = Path.Combine(runtime, FolderName);
            if (new DirectoryInfo(folder) is not { Exists: true, LinkTarget: null }) continue;
            foreach (var ended in new DirectoryInfo(folder).EnumerateDirectories())
                if (!(jobs.TryGetValue(ended.Name, out var job) && job.EndedUtc == null)
                    && ended.EnumerateFiles().Select(f => f.LastWriteTimeUtc).Append(ended.CreationTimeUtc).Max() < now - OutputKept)
                    DeleteFolder(ended.FullName);
        }
    }

    private void DeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"Background job folder {folder} could not be deleted: {ex.Message}"); }
    }

    internal static string Spell(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        return time.TotalSeconds < 60 ? $"{time.TotalSeconds:0} s"
            : time.TotalMinutes < 60 ? $"{(int)time.TotalMinutes} min {time.Seconds} s"
            : $"{(int)time.TotalHours} h {time.Minutes} min";
    }

    /// <summary>Stops watching. The commands go on, and the next run takes them up.</summary>
    public void Dispose()
    {
        disposed = true;
        timer.Dispose();
    }
}
