using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>One try at bringing Docker back, for the page and the log.</summary>
    public sealed record DockerRecoveryAttempt(DateTime AtUtc, string What, double Seconds, bool Worked, string? Outcome);

    /// <summary>What the computer host is doing right now, in words a person can read.</summary>
    /// <param name="State">up, watching (not answering, not touched yet), repairing, waiting (between
    /// tries), needs-restart (only a Windows restart is left) or elsewhere (Docker is on another host).</param>
    public sealed record DockerRecoveryView(
        string State, DateTime? DownSinceUtc, string Doing, DateTime? DoingSinceUtc, DateTime? NextAttemptUtc,
        string? Cause, IReadOnlyList<DockerRecoveryAttempt> Attempts);

    /// <summary>What was seen of an engine that does not answer, and since when. One odd look among many
    /// late answers must not end the patience those are given.</summary>
    internal sealed class DockerTrouble(DateTime since)
    {
        public DateTime Since { get; } = since;
        /// <summary>First of the latest looks in a row that found more wrong than a late answer.</summary>
        public DateTime? FailingSince { get; private set; }
        /// <summary>First of the latest looks in a row that found no engine at all.</summary>
        public DateTime? AbsentSince { get; private set; }
        public DateTime? ComputerAnsweredUtc { get; set; }

        public DockerTrouble Saw(DockerEngineState state, DateTime at)
        {
            FailingSince = state == DockerEngineState.Busy ? null : FailingSince ?? at;
            AbsentSince = state == DockerEngineState.Absent ? AbsentSince ?? at : null;
            return this;
        }
    }

    /// <summary>
    /// Brings Docker back when it stops answering, and leaves it alone when it is only busy.
    ///
    /// Before touching anything it waits: a loaded engine answers late, and restarting it stops every
    /// running computer. How long depends on what is seen (<see cref="ActAfter"/>). Then each failed try is
    /// followed by a stronger one: start Docker Desktop, restart it, restart it with WSL shut down, and
    /// restart WSL's services with it. The try after a pause picks up where the last one ended, also after
    /// a restart of Omnipotent, so a hung WSL is not met with the same too-weak repair for hours.
    ///
    /// The work belongs to the host, not to whoever asked: an agent whose wake is paused cannot leave
    /// Docker stopped halfway. Callers wait a bounded time and are then told where it stands.
    ///
    /// It never restarts Windows, never unregisters a distro and never resets Docker's data. When nothing
    /// but a Windows restart is left it says so, once.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public class ContainerDependencyBootstrapper
    {
        internal enum Rung { Start, Restart, ColdStart, ColdStartWithServices }

        /// <summary>How long an agent waits for Docker before it is told to carry on without a computer.</summary>
        internal static readonly TimeSpan CallerWait = TimeSpan.FromSeconds(75);
        /// <summary>How long Docker Desktop may take to start before it counts as failed. A cold start of WSL
        /// and the engine takes minutes on a four-core computer that is also doing other work.</summary>
        internal static readonly TimeSpan StartBudget = TimeSpan.FromMinutes(8);
        internal static readonly TimeSpan ColdStartBudget = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(5);
        /// <summary>Docker going down again this soon after a repair means the repair was too weak.</summary>
        private static readonly TimeSpan RelapseWindow = TimeSpan.FromMinutes(20);
        private static readonly TimeSpan LongestShortPause = TimeSpan.FromMinutes(5);

        private readonly Action<string> log;
        private readonly IDockerHost host;
        private readonly CancellationTokenSource lifetime = new();
        private readonly object sync = new();
        private Task? running;
        private bool tryNow;
        /// <summary>A caller saw Docker answer since the running recovery last looked.</summary>
        private bool answeredMeanwhile;
        private bool loaded;
        /// <summary>Since when this process has seen Docker not answering.</summary>
        private DateTime seenDownSinceUtc;

        // Kept on disk, so a restart of Omnipotent goes on instead of beginning again.
        private sealed class Saved
        {
            public DateTime SavedUtc { get; set; }
            public DateTime? DownSinceUtc { get; set; }
            public Rung NextRung { get; set; }
            public int Failures { get; set; }
            public DateTime? NextAttemptUtc { get; set; }
            public DateTime? RecoveredUtc { get; set; }
            /// <summary>When the latest repair began and how strong it was, whether or not its end was seen.</summary>
            public DateTime? RepairBeganUtc { get; set; }
            public Rung LastRung { get; set; }
            public bool AttentionAsked { get; set; }
            public string? Cause { get; set; }
            public List<DockerRecoveryAttempt> Attempts { get; set; } = new();
        }
        private Saved saved = new();

        private string state = "up";
        private string doing = "";
        private DateTime? doingSinceUtc;

        /// <summary>Where things stand, for tool results and logs.</summary>
        public string LastStatus { get; private set; } = "Docker has not been checked yet.";
        /// <summary>True while a repair is under way.</summary>
        public bool InProgress => running is { IsCompleted: false };
        /// <summary>Technical facts from the last failed start.</summary>
        public string LastDiagnostics { get; private set; } = "not collected";
        public DateTime? LastAttemptUtc { get { lock (sync) return saved.Attempts.Count == 0 ? null : saved.Attempts[^1].AtUtc; } }
        /// <summary>True while nothing is left to try but one Windows restart.</summary>
        public bool RestartRequired { get; private set; }

        /// <summary>Whether any running computer still answers. While one does, agents are working in it, and
        /// a restart of Docker would stop them.</summary>
        internal Func<CancellationToken, Task<bool>>? ComputersAnswer { get; set; }
        /// <summary>Docker answers again: how long it was down, and whether a person had been asked for help.</summary>
        internal event Action<TimeSpan, bool>? Recovered;
        /// <summary>Tells a person that everything was tried, once per outage; false when that did not arrive,
        /// and it is told again after the next failed try.</summary>
        internal Func<string, Task<bool>>? AttentionNeeded { get; set; }

        public ContainerDependencyBootstrapper(Action<string> log) : this(log, null) { }

        internal ContainerDependencyBootstrapper(Action<string>? log, IDockerHost? host)
        {
            this.log = log ?? (_ => { });
            this.host = host ?? new WindowsDockerHost(this.log);
        }

        /// <summary>Ends the work in progress when the service stops. Never between stopping Docker and
        /// starting it again.</summary>
        internal void Stop() => lifetime.Cancel();

        public DockerRecoveryView View
        {
            get
            {
                lock (sync)
                    return new DockerRecoveryView(state, saved.DownSinceUtc, doing, doingSinceUtc, saved.NextAttemptUtc,
                        saved.Cause, saved.Attempts.AsEnumerable().Reverse().Take(8).ToList());
            }
        }

        /// <summary>
        /// True when Docker answers. Otherwise makes sure a repair is under way and waits for it, up to
        /// <paramref name="wait"/>; <see cref="LastStatus"/> then says where it stands.
        /// </summary>
        internal async Task<bool> EnsureDaemonAsync(Func<CancellationToken, Task<DockerEngineProbe>> probe,
            CancellationToken ct = default, string dockerUri = StewardContainerConfig.DockerUriDefault, TimeSpan? wait = null)
        {
            var first = await probe(ct);
            StewardTimingRun.Mark("docker check");
            if (first.Ok) { Answered(); return true; }
            if (StewardTimingRun.Current is { Kind: StewardTimingKinds.ComputerStart } run) run.Case ??= "docker was down";
            if (!IsLocalDesktopEndpoint(dockerUri))
            {
                Say("elsewhere", $"Configured Docker endpoint {dockerUri} is unavailable. Local Docker Desktop recovery does not apply to this endpoint.");
                return false;
            }

            var work = Begin(probe, first);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(work, Task.Delay(wait ?? CallerWait, timer.Token));
            timer.Cancel();
            ct.ThrowIfCancellationRequested();
            lock (sync) return saved.DownSinceUtc == null;
        }

        public Task<bool> EnsureDaemonAsync(Func<CancellationToken, Task<string?>> probeAsync, CancellationToken ct = default,
            string dockerUri = StewardContainerConfig.DockerUriDefault) =>
            EnsureDaemonAsync(async token => await probeAsync(token) is { } problem
                ? new DockerEngineProbe(DockerEngineState.Failing, problem) : DockerEngineProbe.Up, ct, dockerUri);

        /// <summary>Someone pressed "Try now": the next try begins without the remaining pause. Returns
        /// what happens instead when there is nothing to begin.</summary>
        internal async Task<string> TryNowAsync(Func<CancellationToken, Task<DockerEngineProbe>> probe, CancellationToken ct = default,
            string dockerUri = StewardContainerConfig.DockerUriDefault)
        {
            var look = await probe(ct);
            if (look.Ok) { Answered(); return "Docker answers. Nothing had to be repaired."; }
            if (!IsLocalDesktopEndpoint(dockerUri)) return "Docker runs on another computer, so it cannot be repaired from here.";
            lock (sync)
            {
                if (InProgress && state == "repairing") return "A repair is already running. " + doing;
                tryNow = true;
            }
            _ = Begin(probe, look);
            return "Trying to bring Docker back now.";
        }

        private Task Begin(Func<CancellationToken, Task<DockerEngineProbe>> probe, DockerEngineProbe first)
        {
            lock (sync)
            {
                if (running is { IsCompleted: false }) return running;
                Load();
                MarkDown();
                answeredMeanwhile = false;
                if (!tryNow && saved.NextAttemptUtc is { } next && host.UtcNow < next)
                {
                    if (state == "up") Say("waiting", $"Docker is not answering. {saved.Cause} Next try at {Clock(next)}.".Replace("  ", " "));
                    return Task.CompletedTask;
                }
                return running = Task.Run(() => RecoverAsync(probe, first));
            }
        }

        private async Task RecoverAsync(Func<CancellationToken, Task<DockerEngineProbe>> probe, DockerEngineProbe first)
        {
            var ct = lifetime.Token;
            try
            {
                if (await WaitUntilItMustBeRepairedAsync(probe, first, ct)) { Healthy(); return; }
                while (true)
                {
                    lock (sync) tryNow = false;
                    string? exe = host.FindDockerDesktop();
                    if (exe == null)
                    {
                        Say("repairing", "Docker Desktop is not installed. Installing it now, which can take many minutes.");
                        string? failed = await host.InstallDockerAsync(ct);
                        exe = failed == null ? host.FindDockerDesktop() : null;
                        if (exe == null)
                        {
                            string why = failed == null
                                ? "Docker Desktop was installed but its program was not found. It needs a first start by hand, or a Windows restart."
                                : $"Docker Desktop could not be installed ({failed}).";
                            Pause("waiting", TimeSpan.FromMinutes(30), why, why);
                            return;
                        }
                    }

                    if (await TryOnceAsync(exe, probe, ct)) { Healthy(); return; }
                    TimeSpan pause;
                    lock (sync) pause = (saved.NextAttemptUtc ?? host.UtcNow) - host.UtcNow;
                    if (pause > LongestShortPause) return; // supervision begins the next one when it is due
                    if (await AnswersWithinAsync(probe, pause, ct)) { Healthy(); return; }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log($"Docker recovery stopped on an error: {ex}");
                string why = $"The repair itself failed ({ex.Message}).";
                Pause("waiting", TimeSpan.FromMinutes(2), why, why);
            }
        }

        // ── waiting first ──

        /// <summary>Watches an engine that does not answer until it answers (true) or repair is due (false).</summary>
        private async Task<bool> WaitUntilItMustBeRepairedAsync(Func<CancellationToken, Task<DockerEngineProbe>> probe,
            DockerEngineProbe look, CancellationToken ct)
        {
            DateTime? askedComputers = null;
            DockerTrouble trouble;
            lock (sync) trouble = new DockerTrouble(seenDownSinceUtc).Saw(look.State, host.UtcNow);
            while (true)
            {
                var processes = host.GetDockerProcesses();
                if (processes.Running && ComputersAnswer != null
                    && (askedComputers == null || host.UtcNow - askedComputers >= TimeSpan.FromSeconds(30)))
                {
                    askedComputers = host.UtcNow;
                    try { if (await ComputersAnswer(ct)) trouble.ComputerAnsweredUtc = host.UtcNow; } catch (Exception) when (!ct.IsCancellationRequested) { }
                }
                DateTime due;
                lock (sync) due = ActAfter(trouble, processes, host.UtcNow, tryNow);
                if (host.UtcNow >= due) return false;
                bool computersAnswer = ComputersStillAnswer(trouble, host.UtcNow);
                Say("watching", (look.State == DockerEngineState.Absent && processes.OldestStartUtc is { } started && host.UtcNow - started < StartBudget
                        ? "Docker Desktop is starting. "
                        : computersAnswer ? "Docker is not answering, but running computers still work. "
                        : look.State == DockerEngineState.Busy ? "Docker is taking long to answer. It may only be busy. " : "Docker is not answering. ")
                    + $"It is restarted at {Clock(due)} if that does not change.");
                await host.DelayAsync(LookEvery, ct);
                look = await LookAsync(probe, ct);
                if (look.Ok) return true;
                trouble.Saw(look.State, host.UtcNow);
            }
        }

        /// <summary>The recovery's own look. Docker answering anybody since the last one counts too: what
        /// follows then is a new trouble, with the whole patience before it.</summary>
        private async Task<DockerEngineProbe> LookAsync(Func<CancellationToken, Task<DockerEngineProbe>> probe, CancellationToken ct)
        {
            lock (sync)
                if (answeredMeanwhile) { answeredMeanwhile = false; return DockerEngineProbe.Up; }
            return await probe(ct);
        }

        /// <summary>Computers are asked every 30 seconds, and one round without an answer says little on a loaded host.</summary>
        private static bool ComputersStillAnswer(DockerTrouble seen, DateTime at) =>
            seen.ComputerAnsweredUtc is { } answered && at - answered < TimeSpan.FromMinutes(2);

        /// <summary>Pure: when an engine in this trouble may be restarted.</summary>
        internal static DateTime ActAfter(DockerTrouble seen, DockerProcesses processes, DateTime at, bool now)
        {
            if (now) return seen.Since;
            if (!processes.Running) return seen.AbsentSince ?? seen.Since + TimeSpan.FromSeconds(45);
            // An engine that takes connections but answers late gets the longest.
            DateTime due = seen.Since + TimeSpan.FromMinutes(5);
            if (seen.FailingSince is { } failing) due = Earlier(due, failing + TimeSpan.FromSeconds(90));
            if (seen.AbsentSince is { } absent) due = Earlier(due, absent + TimeSpan.FromSeconds(45));
            if (ComputersStillAnswer(seen, at)) due = seen.Since + TimeSpan.FromMinutes(15);
            // Still coming up: ending it now would only start the same wait again.
            DateTime started = processes.OldestStartUtc is { } oldest ? oldest + StartBudget : DateTime.MinValue;
            return due > started ? due : started;
        }

        private static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;

        // ── one try ──

        private static readonly HashSet<string> DockerDistros = new(StringComparer.OrdinalIgnoreCase)
        {
            "docker-desktop", "docker-desktop-data",
        };

        private async Task<bool> TryOnceAsync(string exe, Func<CancellationToken, Task<DockerEngineProbe>> probe, CancellationToken ct)
        {
            DateTime began = host.UtcNow;
            var wsl = await host.GetWslAsync(ct);
            // Docker's engine lives in WSL. When WSL cannot run on this Windows at all, no relaunch helps:
            // the state the host was left in on 2026-09-18.
            if (await host.RepairWslPackageAsync(wsl.Status, ct) is { } repaired)
            {
                RestartRequired = true;
                LastDiagnostics = wsl.Status;
                string reason = "Docker cannot start until Windows restarts once: " + repaired;
                Pause("needs-restart", TimeSpan.FromMinutes(30), reason, reason);
                await AskForAttentionAsync("Agent computers are down until Windows restarts once: " + repaired);
                return false;
            }
            RestartRequired = false;

            Rung rung;
            lock (sync) rung = saved.NextRung;
            var processes = host.GetDockerProcesses();
            // Docker can start by itself while WSL is asked, as it does when Windows has just started.
            if (rung != Rung.Start || !(processes.OldestStartUtc >= began))
            {
                if (rung == Rung.Start && processes.Running) rung = Rung.Restart;
                if (!wsl.Answers && rung < Rung.ColdStart) rung = Rung.ColdStart; // a hung WSL survives a restart of Docker
            }
            string what = rung switch
            {
                Rung.Start => "Start Docker Desktop",
                Rung.Restart => "Restart Docker Desktop",
                Rung.ColdStart => "Restart Docker Desktop and WSL",
                _ => "Restart Docker Desktop, WSL and its Windows services",
            };
            if (host.CapMemory() is { } cap) log($"Docker recovery: {cap}.");
            // The checks above can take a minute, and an engine that answers by now is left alone.
            if ((await LookAsync(probe, ct)).Ok) return true;
            Say("repairing", $"{what.Replace("Start ", "Starting ").Replace("Restart ", "Restarting ")}.");
            lock (sync) { saved.RepairBeganUtc = began; saved.LastRung = rung; Save(); }

            // From here until Docker is started again nothing may interrupt; every step has its own limit.
            if (rung != Rung.Start)
            {
                await host.StopDockerAsync(CancellationToken.None);
                lock (sync) answeredMeanwhile = false; // that was the engine just ended
                await ResetWslAsync(rung, wsl, CancellationToken.None);
                await host.DelayAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            string? outcome = null;
            try { await host.StartDockerAsync(exe, CancellationToken.None); }
            catch (Exception ex) { outcome = $"Docker Desktop could not be started ({ex.Message})."; }

            if (outcome == null)
            {
                TimeSpan budget = rung >= Rung.ColdStart ? ColdStartBudget : StartBudget;
                DateTime deadline = host.UtcNow + budget;
                Say("repairing", $"{what.Replace("Start ", "Started ").Replace("Restart ", "Restarted ")}. Waiting for its engine, until {Clock(deadline)} at most.");
                DateTime lastSeenRunning = host.UtcNow;
                while (outcome == null)
                {
                    await host.DelayAsync(LookEvery, ct);
                    if ((await LookAsync(probe, ct)).Ok)
                    {
                        Record(new DockerRecoveryAttempt(began, what, (host.UtcNow - began).TotalSeconds, true, null));
                        return true;
                    }
                    if (host.GetDockerProcesses().Running) lastSeenRunning = host.UtcNow;
                    if (host.UtcNow - lastSeenRunning > TimeSpan.FromSeconds(60)) outcome = "Docker Desktop closed again by itself.";
                    else if (host.UtcNow >= deadline) outcome = $"Its engine did not answer within {budget.TotalMinutes:0} minutes.";
                }
            }

            var facts = await host.GetFactsAsync(exe, await host.GetWslAsync(ct), ct);
            LastDiagnostics = Describe(facts);
            string? cause = Explain(facts);
            log($"Docker recovery: \"{what}\" did not work. {outcome} {cause} {LastDiagnostics}");
            Record(new DockerRecoveryAttempt(began, what, (host.UtcNow - began).TotalSeconds, false, outcome));

            int failures;
            bool everythingFailed;
            lock (sync)
            {
                failures = ++saved.Failures;
                everythingFailed = rung == Rung.ColdStartWithServices;
                saved.NextRung = rung < Rung.ColdStartWithServices ? rung + 1 : rung;
            }
            RestartRequired = everythingFailed;
            string why = $"{outcome} {cause}".Trim();
            if (!everythingFailed) Pause("waiting", PauseAfter(failures), why, cause);
            else
            {
                Pause("needs-restart", PauseAfter(failures),
                    $"{why} Docker, WSL and their Windows services were restarted and it still does not start, so Windows needs one restart. Tries go on until then.",
                    $"{cause} Restarting Docker and the parts of Windows it runs in did not help.".Trim());
                await AskForAttentionAsync("Agent computers are down and I could not bring Docker back: restarting it, WSL and its Windows services did not help. "
                    + (cause == null ? "" : cause + " ") + "Please restart Windows when it suits you. I keep trying meanwhile, and the agents' files and sign-ins are safe.");
            }
            return false;
        }

        /// <summary>
        /// Ending Docker's Windows processes leaves its Linux half running, and the next start connects to
        /// it again: on 2026-09-23 that half was "Running" while nothing in it answered. So its distros are
        /// always ended. The whole WSL machine is shut down when only Docker used it; when others do, only
        /// from the second repair on and only if they no longer answer, and in the last one regardless.
        /// </summary>
        private async Task ResetWslAsync(Rung rung, WslState wsl, CancellationToken ct)
        {
            // "Not listed" can be a slow answer as well as a hung WSL. With Docker ended there is less in its way,
            // and shutting WSL down would end distros nobody knew of.
            if (!wsl.Listed && rung == Rung.ColdStart) wsl = await host.GetWslAsync(ct);
            var others = wsl.RunningDistros.Where(d => !DockerDistros.Contains(d)).ToList();
            bool shutDown;
            if (rung == Rung.ColdStartWithServices) shutDown = true;
            else if (rung == Rung.ColdStart)
            {
                shutDown = true;
                foreach (string distro in others)
                    if (await host.DistroAnswersAsync(distro, ct)) { shutDown = false; break; }
            }
            else shutDown = wsl.Listed && others.Count == 0;

            bool done = true;
            if (shutDown)
            {
                done = await host.ShutDownWslAsync(ct);
                log($"Docker recovery: WSL {(done ? "was shut down" : "did not shut down")}"
                    + (!wsl.Listed ? "; it did not say what else ran in it." : others.Count == 0 ? "." : $", with {string.Join(", ", others)}, which {(rung == Rung.ColdStart ? "did not answer" : "also ran in it")}."));
            }
            else
            {
                foreach (string distro in DockerDistros) await host.TerminateDistroAsync(distro, ct);
                log("Docker recovery: ended Docker's own WSL distros" + (others.Count == 0 ? "." : $" and left {string.Join(", ", others)} running."));
            }
            if (rung == Rung.ColdStartWithServices || rung == Rung.ColdStart && (!done || !wsl.Answers))
            {
                log("Docker recovery: " + await host.RestartWslServiceAsync(ct));
                if (!done) await host.ShutDownWslAsync(ct);
            }
            if (rung == Rung.ColdStartWithServices)
                log("Docker recovery: " + await host.RestartVirtualMachineServiceAsync(ct));
        }

        /// <summary>Pure: the pause after the n-th failed try of an outage.</summary>
        internal static TimeSpan PauseAfter(int failures) => TimeSpan.FromMinutes(failures switch
        {
            <= 1 => 1, 2 => 2, 3 => 5, 4 => 15, 5 => 30, _ => 60,
        });

        private async Task<bool> AnswersWithinAsync(Func<CancellationToken, Task<DockerEngineProbe>> probe, TimeSpan time, CancellationToken ct)
        {
            DateTime until = host.UtcNow + time;
            while (host.UtcNow < until)
            {
                lock (sync) if (tryNow) return false;
                await host.DelayAsync(LookEvery, ct);
                if ((await LookAsync(probe, ct)).Ok) return true;
            }
            return false;
        }

        // ── reasons ──

        /// <summary>Pure: the likeliest reason Docker does not start, in plain words. Null when nothing stands out.</summary>
        internal static string? Explain(DockerHostFacts facts)
        {
            if (facts.FreeDiskGB is < 3) return $"The drive is almost full ({Number(facts.FreeDiskGB)} GB free). Docker needs a few GB to start.";
            string log = string.Join('\n', facts.DockerLog);
            bool Says(string pattern) => System.Text.RegularExpressions.Regex.IsMatch(log, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (Says("no space left on device|not enough space on the disk")) return "Docker reports that its disk is full.";
            if (!facts.Wsl.Answers) return "WSL, the part of Windows that Docker runs in, is hanging.";
            if (facts.FreeMemoryGB is < 1) return $"Windows is almost out of memory ({Number(facts.FreeMemoryGB)} GB free).";
            if (Says("0x80370102|virtualization.{0,40}(disabled|not enabled)|hypervisor is not running")) return "Virtualization is switched off in Windows or the BIOS.";
            if (Says("0x800705aa|insufficient system resources|not enough memory")) return "Windows could not give Docker's virtual machine enough memory.";
            if (Says("HCS_E_|0x8037\\w{4}|vmcompute|virtual machine.{0,60}(could not|failed|terminated)")) return "Windows could not start Docker's virtual machine.";
            if (Says("wsl.{0,40}(update|kernel).{0,40}(required|needed)|wsl --update")) return "Docker asks for a newer WSL.";
            if (!facts.DockerRunning) return "Docker Desktop closes by itself after it is started.";
            return null;
        }

        private static string Describe(DockerHostFacts facts) =>
            $"Docker Desktop {facts.DockerVersion}; Windows build {facts.WindowsBuild}; "
            + $"{Number(facts.FreeDiskGB)} GB disk free; {Number(facts.FreeMemoryGB)} GB memory free; services: {facts.Services}; "
            + $"WSL: {WindowsDockerHost.OneLine(facts.Wsl.Status, 700)}"
            + (facts.DockerLog.Count == 0 ? "" : $"; Docker's log: {string.Join(" | ", facts.DockerLog)}");

        private static string Number(double? value) => value?.ToString("0.#", CultureInfo.InvariantCulture) ?? "?";
        private static string Clock(DateTime utc) => utc.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";

        // ── state ──

        private void MarkDown()
        {
            if (saved.DownSinceUtc != null) return;
            saved.DownSinceUtc = seenDownSinceUtc = host.UtcNow;
            saved.Failures = 0;
            saved.NextAttemptUtc = null;
            saved.AttentionAsked = false;
            saved.Cause = null;
            saved.NextRung = saved.RecoveredUtc is { } back && host.UtcNow - back < RelapseWindow
                ? (Rung)Math.Min((int)saved.LastRung + 1, (int)Rung.ColdStartWithServices) : Rung.Start;
            Save();
            Say("watching", "Docker is not answering.");
        }

        /// <summary>A caller saw Docker answer. While a recovery runs, only that one ends the outage: it may be
        /// about to stop the engine, or watching one that answers for a moment only.</summary>
        private void Answered()
        {
            lock (sync)
                if (InProgress) { answeredMeanwhile = true; return; }
            Healthy();
        }

        private void Healthy()
        {
            TimeSpan? outage = null;
            bool asked = false;
            lock (sync)
            {
                Load();
                if (saved.DownSinceUtc is { } down)
                {
                    outage = host.UtcNow - down;
                    asked = saved.AttentionAsked;
                    // Only a repair can have been too weak; an engine that was merely busy was not repaired.
                    saved.RecoveredUtc = saved.RepairBeganUtc >= down ? host.UtcNow : null;
                    saved.DownSinceUtc = null;
                    saved.NextAttemptUtc = null;
                    saved.Cause = null;
                    saved.Failures = 0;
                    saved.NextRung = Rung.Start;
                    Save();
                }
                tryNow = false;
            }
            RestartRequired = false;
            if (outage is { } took)
            {
                Say("up", $"Docker answers again after {(took.TotalMinutes < 1.5 ? $"{took.TotalSeconds:0} seconds" : $"{took.TotalMinutes:0} minutes")}.");
                try { Recovered?.Invoke(took, asked); } catch (Exception ex) { log($"Docker recovery: {ex.Message}"); }
            }
            else if (state != "up" || doingSinceUtc == null) Say("up", "Docker answers.");
        }

        /// <param name="cause">The reason as the page gives it, in whole sentences; null when none is known.</param>
        private void Pause(string newState, TimeSpan pause, string why, string? cause)
        {
            DateTime next = host.UtcNow + pause;
            lock (sync) { saved.NextAttemptUtc = next; saved.Cause = cause; Save(); }
            Say(newState, $"{why} Next try at {Clock(next)}.");
        }

        private async Task AskForAttentionAsync(string text)
        {
            lock (sync) if (saved.AttentionAsked) return;
            try
            {
                if (AttentionNeeded == null || !await AttentionNeeded(text).WaitAsync(TimeSpan.FromMinutes(2)))
                {
                    log("Docker recovery: the notice that a person is needed did not arrive; it is sent again after the next try.");
                    return;
                }
            }
            catch (Exception ex) { log($"Docker recovery: could not send the notice ({ex.Message})."); return; }
            lock (sync) { saved.AttentionAsked = true; Save(); }
        }

        private void Record(DockerRecoveryAttempt attempt)
        {
            lock (sync)
            {
                saved.Attempts.Add(attempt);
                if (saved.Attempts.Count > 20) saved.Attempts.RemoveRange(0, saved.Attempts.Count - 20);
                Save();
            }
        }

        private void Say(string newState, string text)
        {
            lock (sync)
            {
                if (state == newState && doing == text) return;
                state = newState;
                doing = text;
                doingSinceUtc = host.UtcNow;
                LastStatus = text;
            }
            log($"Docker recovery: {text}");
        }

        /// <summary>Under <see cref="sync"/>. What an earlier run of Omnipotent left, unless Windows was
        /// restarted since: then everything is worth trying from the start again.</summary>
        private void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (host.ReadState() is not { Length: > 0 } json || JsonSerializer.Deserialize<Saved>(json) is not { } found) return;
                found.Attempts ??= new();
                saved = found;
                seenDownSinceUtc = host.UtcNow;
                if (host.BootedUtc > saved.SavedUtc)
                    saved = new Saved { Attempts = found.Attempts };
                else if (saved.NextAttemptUtc is { } next && next > host.UtcNow + TimeSpan.FromMinutes(1))
                    saved.NextAttemptUtc = host.UtcNow + TimeSpan.FromMinutes(1); // an update may be what fixes it
            }
            catch (Exception ex) { log($"Docker recovery: its saved state could not be read ({ex.Message}); it begins again."); saved = new Saved(); }
        }

        private void Save()
        {
            saved.SavedUtc = host.UtcNow;
            host.WriteState(JsonSerializer.Serialize(saved));
        }

        // ── memory ──

        internal double? FreeMemoryGB() => host.FreeMemoryGB();
        internal Task<bool> ReleaseDockerMemoryAsync(CancellationToken ct) => host.ReleaseDockerMemoryAsync(ct);

        // ── shared helpers ──

        internal static bool IsLocalDesktopEndpoint(string endpoint) =>
            Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && uri.Scheme == "npipe" && uri.Host is "." or "localhost"
            && uri.AbsolutePath is "/pipe/docker_engine" or "/pipe/dockerDesktopLinuxEngine";

        internal static async Task<(int ExitCode, string Output)> RunProcessAsync(
            string executable, IEnumerable<string> arguments, TimeSpan budget, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);
            try
            {
                using var process = Process.Start(psi) ?? throw new InvalidOperationException("Process did not start.");
                // Drain both pipes concurrently; installers and diagnostics can fill stderr.
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(budget);
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                    await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token);
                    string output = (await stdout + " " + await stderr).Replace("\0", "").Trim();
                    return (process.ExitCode, output.Length > 2000 ? output[..2000] : output);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    ct.ThrowIfCancellationRequested();
                    return (-1, $"Timed out after {budget.TotalSeconds:0}s.");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return (-1, ex.Message); }
        }

        /// <summary>Pure: whether `wsl -l -v` output holds at least one distro row (NAME STATE VERSION,
        /// the version a number), i.e. it is a real listing rather than an error or a timeout.</summary>
        internal static bool IsDistroListing(string output)
        {
            foreach (string raw in output.Replace("\0", "").Split('\n'))
            {
                var parts = raw.Replace("*", " ").Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && int.TryParse(parts[^1], out _)) return true;
            }
            return false;
        }

        /// <summary>Pure: running distro names from `wsl -l -v` (UTF-16 output arrives with NULs).</summary>
        internal static List<string> ParseRunningDistros(string output)
        {
            var running = new List<string>();
            foreach (string raw in output.Replace("\0", "").Split('\n'))
            {
                var parts = raw.Replace("*", " ").Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && parts[^2].Equals("Running", StringComparison.OrdinalIgnoreCase))
                    running.Add(string.Join(' ', parts[..^2]));
            }
            return running;
        }
    }
}
