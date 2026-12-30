using Docker.DotNet;
using Docker.DotNet.Models;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using System.Collections.Concurrent;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// Docker lifecycle for the desktop-container fleet (§4). Talks to the local Docker daemon
    /// via Docker.DotNet (named pipe on Windows, unix socket if the host ever moves to Linux).
    /// Containers are deliberately NOT stopped when Omnipotent restarts — <see cref="ReconcileAsync"/>
    /// reattaches to them on boot instead, which is what keeps logins and open tabs alive across
    /// redeploys. When Docker itself restarts they stay asleep until someone uses them: every computer
    /// starting at once is what kept a freshly started engine from answering.
    ///
    /// VNC ports are bound to 127.0.0.1 only: the RFB connection carries no auth (security type
    /// None), so network isolation IS the auth boundary — nothing off-box can reach a desktop.
    /// Desktops sit on <see cref="DesktopNetworkName"/> with inter-container traffic off, so one
    /// desktop cannot reach another's VNC or browser service over the Docker bridge either.
    /// </summary>
    public class ContainerOrchestrator
    {
        private readonly ContainerRegistry registry;
        private readonly Action<string> log;
        private readonly Func<string, string> imageForSteward;  // stewardID → image (per-Steward setting)
        private readonly string dockerUri;
        // Where published container ports are reached from this process (the Docker host's loopback).
        private readonly string daemonHost;
        private DockerClient? client;
        private readonly SemaphoreSlim clientGate = new(1, 1);
        private readonly ConcurrentDictionary<string, ImageBuildFlight> imageBuildFlights = new(StringComparer.OrdinalIgnoreCase);
        // Browser startup is single-flight per container. Readiness checks, explicit opens and
        // structured inspection can arrive concurrently; without this gate each spawned a new
        // Chromium against the same profile and manufactured SingletonLock conflicts.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> browserLaunchGates = new(StringComparer.Ordinal);

        private sealed class ImageBuildFlight
        {
            public ImageBuildFlight(bool force, Func<Task<string?>> factory)
            {
                Force = force;
                Work = new Lazy<Task<string?>>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
            }
            public bool Force { get; }
            public Lazy<Task<string?>> Work { get; }
        }

        private const int VncContainerPort = 5901;
        /// <summary>Container port for the browser-helper front door (see browser-service.py).</summary>
        private const int BrowserServiceContainerPort = 5902;
        /// <summary>Image label carrying the SHA-256 of the build context, so a changed
        /// Dockerfile/entrypoint triggers a rebuild instead of being silently ignored. The same key
        /// is stamped on containers (see <see cref="ContainerLabels.ContextHash"/>) so a container
        /// can be compared against its image for staleness.</summary>
        private const string ContextHashLabel = ContainerLabels.ContextHash;
        private static readonly TimeSpan ImageBuildTimeout = TimeSpan.FromMinutes(30);
        private const string EntrypointFile = "desktop-entrypoint.sh";
        internal static readonly string[] DesktopBuildContextFiles =
        {
            "desktop.Dockerfile", EntrypointFile, "browser-inspect.py", "browser-service.py",
            "klive-fp-manifest.json", "klive-fp-patch.js", "klive-cdp",
        };

        public ContainerOrchestrator(
            ContainerRegistry registry,
            Action<string> log,
            Func<string, string> imageForSteward,
            string dockerUri,
            string daemonHost = "127.0.0.1")
        {
            this.registry = registry;
            this.log = log ?? (_ => { });
            this.imageForSteward = imageForSteward;
            this.dockerUri = dockerUri;
            this.daemonHost = string.IsNullOrWhiteSpace(daemonHost) ? "127.0.0.1" : daemonHost;
        }

        /// <summary>
        /// The in-container control daemon for a desktop, or an unconfigured client when the registry
        /// has no published port for it (a container from before the service existed).
        /// </summary>
        public ComputerDaemonClient DaemonFor(string containerID)
        {
            var record = registry.All().LastOrDefault(r => string.Equals(r.ContainerID, containerID, StringComparison.Ordinal));
            return new ComputerDaemonClient(daemonHost, record is { Lost: false, Suspended: false } ? record.BrowserServiceHostPort : 0, containerID);
        }

        /// <summary>Test seam: lets a test stand in a fake daemon without a registry record.</summary>
        internal Func<string, ComputerDaemonClient>? DaemonOverride { get; set; }

        private ComputerDaemonClient Daemon(string containerID) => DaemonOverride?.Invoke(containerID) ?? DaemonFor(containerID);

        /// <summary>
        /// The daemon carries an exec only when it provably can: the request either reaches it (and its
        /// answer — even a timeout — is final) or provably did not, in which case docker exec runs the
        /// command instead. Telemetry for which route served it is kept so the health page can show it.
        /// </summary>
        private async Task<ContainerShellResult?> TryDaemonExecAsync(string containerID, string? command,
            IReadOnlyList<string>? argv, string? workingDirectory, int timeoutSeconds, bool idempotent, CancellationToken ct)
        {
            var daemon = Daemon(containerID);
            if (!daemon.Configured) return null;
            var outcome = await daemon.ExecAsync(command, argv, workingDirectory, timeoutSeconds, ct, idempotent);
            if (outcome.Reached)
            {
                Interlocked.Increment(ref daemonExecs);
                return outcome.Result;
            }
            Interlocked.Increment(ref dockerExecFallbacks);
            return null;
        }

        private long daemonExecs;
        private long dockerExecFallbacks;

        /// <summary>How many in-container commands went through the daemon vs. fell back to docker exec.</summary>
        public (long Daemon, long DockerExec) ExecRouteCounts => (Interlocked.Read(ref daemonExecs), Interlocked.Read(ref dockerExecFallbacks));

        internal ContainerOrchestrator(ContainerRegistry registry, DockerClient client, string dockerUri = "http://localhost")
            : this(registry, _ => { }, _ => "test-desktop", dockerUri)
        {
            this.client = client;
            clientInjected = true;
        }

        private readonly bool clientInjected;

        /// <summary>
        /// Budget for one desktop-control exec (launch/focus a window). Generous against commands
        /// that finish in milliseconds — but finite, which is the entire point.
        /// </summary>
        private static readonly TimeSpan DesktopControlTimeout = TimeSpan.FromSeconds(60);
        /// <summary>The same for opening the browser, which took 37 to 50 seconds on the loaded server.
        /// <see cref="BrowserLaunchScript"/> ends by itself a quarter of a minute before it.</summary>
        internal static readonly TimeSpan BrowserLaunchTimeout = TimeSpan.FromSeconds(120);
        /// <summary>What docker exec may still take of <paramref name="limit"/> once the control program has spent
        /// some of it without an answer: the rest, and never less than any other command gets.</summary>
        internal static TimeSpan FallbackLimit(TimeSpan limit, TimeSpan spent) =>
            limit - spent > DesktopControlTimeout ? limit - spent : DesktopControlTimeout;

        private async Task<DockerClient> GetClientAsync(CancellationToken ct = default)
        {
            if (clientInjected) return client!;
            DockerEngineConnection.ThrowIfAbsent(dockerUri);
            if (client != null) return client;
            await clientGate.WaitAsync(ct);
            try
            {
                // One generous limit per call, on purpose. Creating or starting a computer has taken 81
                // seconds on the server, and a stop legitimately waits 15 before Docker ends it by force.
                // The calls that must be answered sooner have their own limit through WithDeadlineAsync.
                return client ??= DockerEngineConnection.CreateClient(dockerUri, SlowestCall);
            }
            finally { clientGate.Release(); }
        }

        /// <summary>The longest single call: creating, starting or stopping a computer on a loaded host.</summary>
        private static readonly TimeSpan SlowestCall = TimeSpan.FromMinutes(5);
        /// <summary>Listing or looking up containers. Slow only when the engine is in trouble.</summary>
        private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Runs <paramref name="operation"/> against a wall-clock budget we enforce ourselves, and
        /// abandons it if the budget expires.
        ///
        /// This exists because passing a CancellationToken into Docker.DotNet is not sufficient to
        /// bound a call. Exec attach is a HIJACKED stream: the library drops its own timeout to
        /// infinite for the duration, and once the named pipe stops producing bytes neither our
        /// linked token nor its timeout ends the read. On 2026-09-16 that let one
        /// computer_browser_action sit for 26 minutes against a ~35-second bound, simultaneously
        /// across three Stewards on the one daemon — each agent's prompt prefix expired while it
        /// waited, which is what the fleet eventually halted over.
        ///
        /// The abandoned task keeps running and is left to finish on its own: it owns a live stream
        /// we must not dispose from under it, and the command inside the container is already bounded
        /// by GNU timeout. Its exceptions are observed so an abandoned failure cannot resurface as an
        /// unobserved-task crash long after the caller has moved on.
        /// </summary>
        internal static async Task<T> WithDeadlineAsync<T>(
            Func<CancellationToken, Task<T>> operation, TimeSpan budget, string what, CancellationToken ct)
        {
            // Not scoped with `using`: on the abandon path the call we walk away from is still holding
            // this token, and disposing a CancellationTokenSource out from under a live registration
            // throws ObjectDisposedException inside it. It is disposed only once the work is finished
            // with it, and otherwise left for the collector.
            var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var work = operation(attempt.Token);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var finished = await Task.WhenAny(work, Task.Delay(budget, timer.Token));
            if (finished == work)
            {
                timer.Cancel();   // stop the pending delay rather than leaving a timer per call
                try { return await work; } finally { attempt.Dispose(); }
            }
            // Ask politely first; the read may still be sitting on the pipe regardless.
            try { attempt.Cancel(); } catch { }
            work.ContinueWith(t =>
            {
                _ = t.Exception;   // observed, so an abandoned failure is never an unobserved-task crash
                try { attempt.Dispose(); } catch { }
            }, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
            throw new ContainerDaemonTimeoutException(
                $"the Docker daemon did not complete {what} within {budget.TotalSeconds:0.#}s");
        }

        /// <summary>How long one look at the engine waits. Longer than a healthy engine ever needs, so that
        /// a loaded one is seen as slow rather than as gone.</summary>
        internal static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(10);

        /// <summary>One look at the Docker engine: whether it answers and, if not, in which way.</summary>
        public async Task<DockerEngineProbe> ProbeEngineAsync(CancellationToken ct = default)
        {
            try
            {
                await WithDeadlineAsync(async token =>
                {
                    var docker = await GetClientAsync(token);
                    await docker.System.PingAsync(token);
                    return true;
                }, ProbeBudget, "a health check", ct);
                NoteAnswered();
                return DockerEngineProbe.Up;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref answeredTicks, 0);
                var state = DockerEngineConnection.Classify(ex);
                return new DockerEngineProbe(state, state switch
                {
                    DockerEngineState.Absent => $"the Docker daemon at {dockerUri} is not running.",
                    DockerEngineState.Busy => $"the Docker daemon at {dockerUri} did not answer within {ProbeBudget.TotalSeconds:0}s.",
                    _ => $"the Docker daemon at {dockerUri} is unreachable: {ex.Message}",
                });
            }
        }

        /// <summary><see cref="ProbeEngineAsync"/> as text: null when it answers, else why it does not.</summary>
        public async Task<string?> ProbeDaemonAsync(CancellationToken ct = default) => (await ProbeEngineAsync(ct)).Problem;

        private long answeredTicks;
        private void NoteAnswered() => Interlocked.Exchange(ref answeredTicks, DateTime.UtcNow.Ticks);
        /// <summary>When the engine last answered a check; the minimum value when the last check failed.</summary>
        internal DateTime AnsweredUtc => new(Interlocked.Read(ref answeredTicks), DateTimeKind.Utc);

        /// <summary>The Docker endpoint this orchestrator targets (for diagnostics).</summary>
        public string DockerUri => dockerUri;

        /// <summary>Total memory of the VM the daemon runs in (Docker's own MemTotal), or 0 when
        /// the daemon cannot say. This is the ceiling desktop admission is budgeted against.</summary>
        public async Task<long> GetDaemonMemoryTotalAsync(CancellationToken ct = default)
        {
            try
            {
                return await WithDeadlineAsync(async token =>
                {
                    var docker = await GetClientAsync(token);
                    return (await docker.System.GetSystemInfoAsync(token)).MemTotal;
                }, TimeSpan.FromSeconds(10), "daemon memory query", ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return 0; }
        }

        /// <summary>
        /// CPU use of one container as a share of one core, from a single non-streaming stats call
        /// (the daemon samples twice about a second apart). Null when it could not be measured, which
        /// callers must treat as "busy" — an unmeasured desktop is never stopped as idle.
        /// </summary>
        public async Task<double?> SampleCpuPercentAsync(string containerID, CancellationToken ct = default)
        {
            try
            {
                return await WithDeadlineAsync(async token =>
                {
                    var docker = await GetClientAsync(token);
                    ContainerStatsResponse? sample = null;
                    await docker.Containers.GetContainerStatsAsync(containerID,
                        new ContainerStatsParameters { Stream = false },
                        new Progress<ContainerStatsResponse>(s => sample = s), token);
                    // Progress<T> posts asynchronously; give the callback a moment to land.
                    for (int i = 0; sample == null && i < 20; i++) await Task.Delay(25, token);
                    if (sample?.CPUStats?.CPUUsage == null || sample.PreCPUStats?.CPUUsage == null) return (double?)null;
                    return DesktopCapacityPolicy.CpuPercentOfOneCore(
                        sample.CPUStats.CPUUsage.TotalUsage, sample.PreCPUStats.CPUUsage.TotalUsage,
                        sample.CPUStats.SystemUsage, sample.PreCPUStats.SystemUsage,
                        sample.CPUStats.OnlineCPUs);
                }, TimeSpan.FromSeconds(10), "container CPU sample", ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        /// <summary>
        /// Executes one fixed desktop-control operation inside an owned desktop container. This is
        /// intentionally not a shell API: operation and arguments are validated before an exec is
        /// created, and browser URLs are passed as a positional parameter rather than interpolated
        /// into a command string.
        /// </summary>
        public async Task ExecuteDesktopControlAsync(string containerID, ContainerDesktopControlCommand command, string? argument,
            CancellationToken ct = default)
        {
            SemaphoreSlim? browserGate = command == ContainerDesktopControlCommand.LaunchBrowser
                ? browserLaunchGates.GetOrAdd(containerID, _ => new SemaphoreSlim(1, 1))
                : null;
            var launched = System.Diagnostics.Stopwatch.StartNew();
            if (browserGate != null) await browserGate.WaitAsync(ct);
            // The script says when it had to start the browser rather than find it open.
            void NoteLaunch(string? stdout)
            {
                if (browserGate != null && stdout?.Contains("browser-started", StringComparison.Ordinal) == true)
                    BrowserStarted?.Invoke(containerID, launched.Elapsed, null);
            }
            try
            {
            IList<string> cmd = command switch
            {
                ContainerDesktopControlCommand.LaunchBrowser when string.IsNullOrWhiteSpace(argument)
                    => new[] { "bash", "-lc", BrowserLaunchScriptForExec, "bash", "" },
                ContainerDesktopControlCommand.LaunchBrowser when Uri.TryCreate(argument, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                    => new[] { "bash", "-lc", BrowserLaunchScriptForExec, "bash", uri.AbsoluteUri },
                ContainerDesktopControlCommand.LaunchTerminal when string.IsNullOrWhiteSpace(argument)
                    => new[] { "bash", "-lc", ApplicationLaunchScriptForExec, "desktop-launch", "xfce4-terminal" },
                ContainerDesktopControlCommand.LaunchApplication when ParseApplication(argument) is { } app
                    => new[] { "bash", "-lc", ApplicationLaunchScriptForExec, "desktop-launch", app.Executable }
                        .Concat(app.Arguments).ToArray(),
                ContainerDesktopControlCommand.FocusBrowser when string.IsNullOrWhiteSpace(argument)
                    => new[] { "sh", "-lc", "DISPLAY=:1 wmctrl -a Chromium" },
                ContainerDesktopControlCommand.FocusTerminal when string.IsNullOrWhiteSpace(argument)
                    => new[] { "sh", "-lc", "DISPLAY=:1 wmctrl -a Terminal" },
                ContainerDesktopControlCommand.FocusWindow when ParseWindowFocus(argument) is { } focus
                    => focus.ProcessName is { Length: > 0 }
                        ? new[] { "sh", "-lc", "pid=$(pgrep -o -f -- \"$1\") || exit 2; wid=$(DISPLAY=:1 wmctrl -lp | awk -v p=\"$pid\" '$3==p {print $1; exit}'); [ -n \"$wid\" ] || exit 3; DISPLAY=:1 wmctrl -ia \"$wid\"", "desktop-control", focus.ProcessName }
                        : new[] { "sh", "-lc", "DISPLAY=:1 wmctrl -a \"$1\"", "desktop-control", focus.TitleContains! },
                _ => throw new InvalidOperationException("Invalid isolated desktop-control command."),
            };

            TimeSpan limit = command == ContainerDesktopControlCommand.LaunchBrowser ? BrowserLaunchTimeout : DesktopControlTimeout;

            // The in-container daemon first: no Docker daemon on the path of a browser launch, which
            // every navigation, physical click and challenge solve performs. The browser supervisor and
            // the focus commands are idempotent, so any daemon failure may fall through to docker exec;
            // an application launch is re-run only when the daemon provably never received it, or a
            // slow answer would open the application twice.
            bool idempotentControl = command is ContainerDesktopControlCommand.LaunchBrowser
                or ContainerDesktopControlCommand.FocusBrowser or ContainerDesktopControlCommand.FocusTerminal
                or ContainerDesktopControlCommand.FocusWindow;
            var tried = System.Diagnostics.Stopwatch.StartNew();
            var served = await TryDaemonExecAsync(containerID, null, cmd.ToArray(), "/home/agent",
                (int)limit.TotalSeconds, idempotentControl, ct);
            if (served != null)
            {
                if (served.ExitCode != 0)
                    throw new InvalidOperationException($"Desktop control command failed (exit {served.ExitCode}): {(served.Stderr + served.Stdout).Trim()}");
                NoteLaunch(served.Stdout);
                return;
            }

            // Bounded like every other daemon call. This one had no ceiling at all, and it is the
            // first thing every structured browser action does (LaunchAsync("browser")) — while
            // holding the per-container launch gate, so one wedged launch stalled the whole desktop
            // rather than just its own call. These commands all return in well under a second.
            await WithDeadlineAsync(async execCt =>
            {
                var docker = await GetClientAsync(execCt);
                var created = await docker.Exec.ExecCreateContainerAsync(containerID, new ContainerExecCreateParameters
                {
                    AttachStdout = true,
                    AttachStderr = true,
                    Tty = false,
                    User = "agent",
                    WorkingDir = "/home/agent",
                    Cmd = cmd,
                }, execCt);
                using var output = await docker.Exec.StartAndAttachContainerExecAsync(created.ID, false, execCt);
                var (stdout, stderr) = await output.ReadOutputToEndAsync(execCt);
                var inspected = await docker.Exec.InspectContainerExecAsync(created.ID, execCt);
                if (inspected.ExitCode != 0)
                    throw new InvalidOperationException($"Desktop control command failed (exit {inspected.ExitCode}): {(stderr + stdout).Trim()}");
                NoteLaunch(stdout);
                return true;
            }, FallbackLimit(limit, tried.Elapsed), $"desktop control '{command}'", ct);
            }
            catch (Exception ex) when (browserGate != null && !ct.IsCancellationRequested)
            {
                BrowserStarted?.Invoke(containerID, launched.Elapsed, ex.Message);
                throw;
            }
            finally
            {
                browserGate?.Release();
            }
        }

        /// <summary>
        /// Serialises a profile-level operation with every browser launch on the supplied desktops.
        /// A session handoff holds these locks while Chromium is stopped and its on-disk profile is
        /// replaced; a competing launch must not recreate SQLite or Singleton state mid-copy.
        /// Callers also hold the corresponding desktop action gates.
        /// </summary>
        internal async Task WithBrowserLaunchLocksAsync(IEnumerable<string> containerIDs, Func<Task> operation,
            CancellationToken ct = default)
        {
            var ids = containerIDs.Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
            var held = new List<SemaphoreSlim>(ids.Count);
            try
            {
                foreach (string containerID in ids)
                {
                    var gate = browserLaunchGates.GetOrAdd(containerID, _ => new SemaphoreSlim(1, 1));
                    await gate.WaitAsync(ct);
                    held.Add(gate);
                }
                await operation();
            }
            finally
            {
                for (int i = held.Count - 1; i >= 0; i--) held[i].Release();
            }
        }

        /// <summary>
        /// Shell function <c>alive NAME</c>: whether a program of that name runs. pgrep also finds programs
        /// that have ended and were never collected; one such entry made a dead Chromium look alive for good,
        /// so it could not be started again before the whole computer was restarted.
        /// </summary>
        internal const string AliveShellFunction = "alive() { ps -C \"$1\" -o stat= 2>/dev/null | grep -qv '^Z'; }\n";

        // One idempotent browser supervisor. It waits for an in-progress start instead of spawning
        // a competitor, kills a genuinely wedged local Chromium before clearing stale singleton
        // markers, and does not return success until CDP is listening. When a browser is already
        // healthy, URL navigation uses CDP to create a visible tab without starting another process.
        internal const string BrowserLaunchScript = AliveShellFunction + """
            set -u
            export DISPLAY=:1 XDG_RUNTIME_DIR=/tmp/runtime-agent
            mkdir -p "$XDG_RUNTIME_DIR" "$OMNIPOTENT_BROWSER_PROFILE"
            if [ -r /tmp/desktop-session.env ]; then . /tmp/desktop-session.env; fi
            url="${1:-}"
            cdp_up() { python3 -c 'import urllib.request; urllib.request.build_opener(urllib.request.ProxyHandler({})).open("http://127.0.0.1:9222/json/version", timeout=1).read()' >/dev/null 2>&1; }
            # Waits for the debugger for at most $1 seconds, and only while a Chromium lives, or the process $2
            # that is about to become one. One program does all the looking: a new Python for every look competed
            # with the starting browser for the processor. After 40 seconds the visible window of a browser this
            # script started ends the wait too: it can be used by eye, and its debugger may never answer. One that
            # was open already is given the whole time, since what follows for it is a restart.
            wait_cdp() {
              python3 - "$1" "${2:-}" <<'WAIT'
            import glob, http.client, subprocess, sys, time
            limit, launched = float(sys.argv[1]), sys.argv[2]
            def look(path):
                try:
                    with open(path, errors='replace') as handle: stat = handle.read()
                except OSError: return '', 'Z'
                return stat[stat.find('(') + 1:stat.rfind(')')], stat[stat.rfind(')') + 2:][:1]
            def alive():
                if launched and look('/proc/%s/stat' % launched)[1] != 'Z': return True
                return any(name == 'chromium' and state != 'Z' for name, state in map(look, glob.glob('/proc/[0-9]*/stat')))
            def visible():
                try: return 'chromium' in subprocess.run(['wmctrl', '-lx'], capture_output=True, text=True, timeout=5).stdout.lower()
                except Exception: return False
            began = time.monotonic()
            while True:
                debugger = http.client.HTTPConnection('127.0.0.1', 9222, timeout=2)
                try:
                    debugger.request('GET', '/json/version')
                    if debugger.getresponse().status == 200: sys.exit(0)
                except (OSError, http.client.HTTPException): pass
                finally: debugger.close()
                waited = time.monotonic() - began
                if waited >= limit or not alive() or launched and waited >= 40 and visible(): sys.exit(1)
                time.sleep(0.25 if waited < 10 else 1)
            WAIT
            }
            # Reuse the tab that is already in front instead of stacking a new one per navigation.
            # Chromium's only HTTP navigation endpoint (/json/new) always creates a tab, which is how
            # a desktop ended up with 15+ of them and agents started acting on stale pages. The
            # helper drives the foreground tab over CDP and prunes blank/duplicate/cold tabs; the
            # PUT remains as the fallback when the helper is unavailable.
            open_url() {
              [ -z "$url" ] && return 0
              payload=$(python3 -c 'import base64,json,sys; print(base64.urlsafe_b64encode(json.dumps({"url":sys.argv[1],"maxTabs":6}).encode()).decode().rstrip("="))' "$url" 2>/dev/null)
              if [ -n "$payload" ] && python3 /usr/local/bin/browser-inspect.py navigate "$payload" >/dev/null 2>&1; then
                return 0
              fi
              python3 -c 'import sys,urllib.parse,urllib.request; u="http://127.0.0.1:9222/json/new?"+urllib.parse.quote(sys.argv[1],safe=""); urllib.request.build_opener(urllib.request.ProxyHandler({})).open(urllib.request.Request(u,method="PUT"),timeout=3).read()' "$url"
            }
            focus_browser() { wmctrl -a Chromium >/dev/null 2>&1 || true; wmctrl -r Chromium -b add,maximized_vert,maximized_horz >/dev/null 2>&1 || true; }
            browser_visible() { wmctrl -lx 2>/dev/null | grep -qi 'chromium'; }
            if cdp_up; then open_url; focus_browser; exit 0; fi
            if alive chromium; then
              if wait_cdp 45; then open_url; focus_browser; exit 0; fi
            fi
            # A browser left by an older launcher may not have CDP enabled but can still own this
            # profile. There is exactly one browser per desktop container, so stop every local
            # Chromium before repairing singleton markers and performing the supervised start.
            pkill -x chromium >/dev/null 2>&1 || true
            for i in $(seq 1 20); do alive chromium || break; sleep 0.25; done
            if alive chromium; then
              pkill -KILL -x chromium >/dev/null 2>&1 || true
              for i in $(seq 1 20); do alive chromium || break; sleep 0.25; done
            fi
            if alive chromium; then
              left=$(ps -C chromium -o stat= 2>/dev/null | grep -v '^Z' | tr -s ' \n' ' ')
              echo "Chromium still owns the profile after TERM/KILL (process state: ${left% }); singleton markers were not removed." >&2
              exit 1
            fi
            # Chromium inherits fd 9, keeping this lock for the browser's lifetime. A replacement
            # container sharing the persistent profile therefore cannot delete the live owner's
            # singleton markers even though its PID namespace cannot see that owner's process.
            exec 9>"$OMNIPOTENT_BROWSER_PROFILE/.omnipotent-launch.lock"
            flock -w 20 9 || { echo 'Timed out waiting for the browser profile owner to exit; singleton markers were not removed.' >&2; exit 1; }
            rm -f "$OMNIPOTENT_BROWSER_PROFILE/SingletonLock" "$OMNIPOTENT_BROWSER_PROFILE/SingletonSocket" "$OMNIPOTENT_BROWSER_PROFILE/SingletonCookie"
            : > /tmp/chromium.log
            # Chromium's own UI is a source of blocked clicks: the "Save password?" bubble lands on
            # top of the submit button of the very form that triggered it, and notification/translate
            # prompts steal focus mid-flow. Seed the profile so none of them ever appear. Merged into
            # the existing preferences (never overwriting them) so a persistent profile keeps its state.
            python3 - "$OMNIPOTENT_BROWSER_PROFILE/Default/Preferences" <<'PREFS' || true
            import json, os, sys
            path = sys.argv[1]
            os.makedirs(os.path.dirname(path), exist_ok=True)
            try:
                with open(path, 'r', encoding='utf-8') as handle: prefs = json.load(handle)
            except Exception:
                prefs = {}
            if not isinstance(prefs, dict): prefs = {}
            def branch(root, *names):
                node = root
                for name in names:
                    child = node.get(name)
                    if not isinstance(child, dict): child = {}; node[name] = child
                    node = child
                return node
            prefs['credentials_enable_service'] = False
            prefs['credentials_enable_autosignin'] = False
            branch(prefs, 'profile')['password_manager_enabled'] = False
            # Every restart of this browser follows a kill (idle-stopped container, the pkill above), so
            # Chromium would open with a "Restore pages?" bubble that takes the keyboard and swallows the
            # agent's typing and clicks. Record the last exit as clean so it never appears.
            branch(prefs, 'profile')['exit_type'] = 'Normal'
            branch(prefs, 'profile')['exited_cleanly'] = True
            branch(prefs, 'profile', 'default_content_setting_values')['notifications'] = 2
            branch(prefs, 'profile', 'default_content_setting_values')['geolocation'] = 2
            branch(prefs, 'translate')['enabled'] = False
            branch(prefs, 'bookmark_bar')['show_on_all_tabs'] = False
            with open(path, 'w', encoding='utf-8') as handle: json.dump(prefs, handle)
            PREFS
            # Assemble the per-desktop fingerprint extension into a writable dir: the baked template
            # (manifest + patch.js) plus a one-line persona.js carrying this desktop's values. This is
            # a main-world, document_start content script that normalises the page-visible environment
            # (chiefly the WebGL renderer, which --disable-gpu otherwise exposes as SwiftShader). If the
            # persona var or template is absent the block is skipped and the browser is unchanged.
            fp_args=()
            extension_dirs=()
            if [ -n "${OMNIPOTENT_FP_JSON:-}" ] && [ -f /usr/local/share/klive-fp/patch.js ]; then
              FPDIR="$HOME/.klive-fp"
              mkdir -p "$FPDIR"
              cp -f /usr/local/share/klive-fp/manifest.json /usr/local/share/klive-fp/patch.js "$FPDIR"/ 2>/dev/null || true
              printf 'self.__KFP__=%s;\n' "$OMNIPOTENT_FP_JSON" > "$FPDIR/persona.js"
              extension_dirs+=("$FPDIR")
            fi
            # Load the free solver alongside the persona extension, also when humanisation is off.
            # No account key is supplied: this cannot consume paid recognition credits.
            if [ -f /usr/local/share/klive-nopecha/manifest.json ]; then
              extension_dirs+=("/usr/local/share/klive-nopecha")
            fi
            if [ "${#extension_dirs[@]}" -gt 0 ]; then
              extension_paths=$(IFS=,; echo "${extension_dirs[*]}")
              fp_args=(--disable-extensions-except="$extension_paths" --load-extension="$extension_paths" \
                --disable-features=DisableLoadExtensionCommandLineSwitch)
            fi
            # --disable-blink-features=AutomationControlled keeps navigator.webdriver false and drops
            # the AutomationControlled hint; --lang gives the persona a real Accept-Language instead of
            # the container default. CDP stays on loopback (page JS cannot read the debug port) so
            # structured inspection keeps working. A bash array preserves the literal "*" and any
            # spaces in the profile path across the two launch forms.
            # --renderer-process-limit keeps a desktop inside its memory ceiling: tabs share renderer
            # processes instead of each growing its own, which is what the kernel used to OOM-kill.
            common_args=(--no-sandbox --disable-dev-shm-usage --disable-gpu --no-first-run --no-default-browser-check \
              --renderer-process-limit=4 \
              --hide-crash-restore-bubble --password-store=basic --disable-blink-features=AutomationControlled \
              "--lang=${OMNIPOTENT_BROWSER_LANG:-en-US}" --start-maximized \
              --remote-debugging-address=127.0.0.1 --remote-debugging-port=9222 "--remote-allow-origins=*" \
              --user-data-dir="$OMNIPOTENT_BROWSER_PROFILE")
            # After a sleep the browser comes back with the pages it had. Not after a crash or a restart: the page
            # that caused it would do so again. The mark is used up first, for the same reason.
            if [ -e "$OMNIPOTENT_BROWSER_PROFILE/.klive-reopen" ]; then
              rm -f "$OMNIPOTENT_BROWSER_PROFILE/.klive-reopen"
              common_args+=(--restore-last-session)
            fi
            # In a session of its own, so that the limit on this script cannot end the browser with it.
            if [ -n "$url" ]; then
              setsid nohup chromium "${common_args[@]}" "${fp_args[@]}" "$url" >/tmp/chromium.log 2>&1 </dev/null &
            else
              setsid nohup chromium "${common_args[@]}" "${fp_args[@]}" >/tmp/chromium.log 2>&1 </dev/null &
            fi
            # Whatever went before, the wait ends 105 seconds after this script began, inside its limit of 120.
            if wait_cdp "$((105 - SECONDS))" "$!"; then focus_browser; echo browser-started; exit 0; fi
            if browser_visible; then
              echo 'Chromium is visible but its optional CDP endpoint is unavailable; visual control remains usable.' >>/tmp/chromium.log
              focus_browser; echo browser-started
              exit 0
            fi
            echo 'Chromium failed to expose CDP after a single supervised launch.' >&2
            tail -n 20 /tmp/chromium.log >&2 || true
            exit 1
            """;

        // C# raw strings retain their source file's physical line endings. This repository is
        // commonly checked out as CRLF on Windows, while the script executes inside Linux. Strip
        // carriage returns at the Docker argv boundary so Bash never sees `set -u\r` or `$'\r'`.
        // The fourth `bash -lc` argv is deliberately just "bash" ($0), not a pretend executable
        // name that agents could mistake for a missing launcher binary.
        /// <summary>Raised when a computer's browser was not open and had to be started: how long that took, and what went wrong if it failed.</summary>
        internal event Action<string, TimeSpan, string?>? BrowserStarted;

        internal static string BrowserLaunchScriptForExec => NormalizeLinuxShellScript(BrowserLaunchScript);

        /// <summary>Run before a computer sleeps: marks that its browser, if one runs, is to open its pages again.
        /// Chromium writes the list of its open pages 2.5 seconds behind, and not at all when it is asked to close: a page
        /// opened just before was missing after the sleep. Hence the wait.</summary>
        internal static string MarkPagesForReopening => NormalizeLinuxShellScript(AliveShellFunction +
            "alive chromium && touch \"$OMNIPOTENT_BROWSER_PROFILE/.klive-reopen\" && echo marked && sleep 3\n");
        internal const string ForgetPagesForReopening = "rm -f \"$OMNIPOTENT_BROWSER_PROFILE/.klive-reopen\"\n";

        internal static string ApplicationLaunchScriptForExec => NormalizeLinuxShellScript(ApplicationLaunchScript);
        private const string ApplicationLaunchScript = """
            set -e
            if [ -r /tmp/desktop-session.env ]; then . /tmp/desktop-session.env; fi
            export DISPLAY=:1
            command -v -- "$1" >/dev/null || { printf 'Application is not installed: %s\n' "$1" >&2; exit 127; }
            log=$(mktemp /tmp/desktop-app.XXXXXX.log)
            nohup "$@" </dev/null >"$log" 2>&1 &
            app_pid=$!
            sleep 0.5
            if ! kill -0 "$app_pid" 2>/dev/null; then
                wait "$app_pid" || { code=$?; cat "$log" >&2; exit "$code"; }
            fi
            printf 'Application launch accepted; log: %s\n' "$log"
            """;
        internal static string NormalizeLinuxShellScript(string script) =>
            (script ?? "").Replace("\r", "", StringComparison.Ordinal);

        private sealed record DesktopApplicationRequest(string Executable, string[] Arguments);
        private sealed record DesktopWindowFocusRequest(string? TitleContains, string? ProcessName);

        private static DesktopApplicationRequest? ParseApplication(string? json)
        {
            try
            {
                var value = System.Text.Json.JsonSerializer.Deserialize<DesktopApplicationRequest>(json ?? "",
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (value == null || value.Executable.Length is < 1 or > 512
                    || value.Executable.Any(char.IsControl)
                    || !value.Executable.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '+' or '.' or '/')
                    || value.Executable.Contains('/') && !value.Executable.StartsWith('/')
                    || value.Executable is "/" || value.Executable.EndsWith('/') || value.Executable.Contains("//")
                    || value.Executable.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or "..")
                    || value.Arguments.Length > 128 || value.Arguments.Any(x => x.Length > 4096 || x.Any(char.IsControl)))
                    return null;
                return value;
            }
            catch { return null; }
        }

        private static DesktopWindowFocusRequest? ParseWindowFocus(string? json)
        {
            try
            {
                var value = System.Text.Json.JsonSerializer.Deserialize<DesktopWindowFocusRequest>(json ?? "",
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                string target = value?.ProcessName ?? value?.TitleContains ?? "";
                return target.Length is > 0 and <= 256 && !target.Any(char.IsControl) ? value : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Executes a shell command inside an already-owned desktop container. This is the
        /// reliable counterpart to opening XFCE Terminal and typing the same command through
        /// VNC: it runs as the container's unprivileged <c>agent</c> user, never on the host,
        /// and receives no Docker socket or extra capability. The image intentionally grants
        /// that user passwordless sudo, matching the authority it already has in the GUI.
        /// </summary>
        public Task<ContainerShellResult> ExecuteDesktopShellAsync(
            string containerID, string command, string? workingDirectory, int timeoutSeconds,
            CancellationToken ct = default) =>
            ExecuteDesktopShellAsync(containerID, command, workingDirectory, timeoutSeconds, idempotent: false, ct);

        /// <summary>
        /// Runs a shell command inside a desktop. <paramref name="idempotent"/> marks harness probes that
        /// may be re-run through docker exec after any daemon failure; an agent's own command is re-run
        /// only when the daemon provably never received it, so nothing is ever executed twice.
        /// </summary>
        public async Task<ContainerShellResult> ExecuteDesktopShellAsync(
            string containerID, string command, string? workingDirectory, int timeoutSeconds,
            bool idempotent, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("Provide a non-empty command.", nameof(command));
            if (command.Length > 65536)
                throw new ArgumentException("Command is too large (maximum 65,536 characters).", nameof(command));

            string workDir = ContainerShellResult.NormalizeWorkingDirectory(workingDirectory);
            int seconds = Math.Clamp(timeoutSeconds, 1, 900);

            var served = await TryDaemonExecAsync(containerID, command, null, workDir, seconds, idempotent, ct);
            if (served != null) return served;

            // The budget is ours to enforce, not the daemon's to respect: the inner command is
            // already bounded by GNU timeout, so anything past this is the host-side call hanging.
            try
            {
                return await WithDeadlineAsync(async execCt =>
                {
                var docker = await GetClientAsync(execCt);
                var created = await docker.Exec.ExecCreateContainerAsync(containerID, new ContainerExecCreateParameters
                {
                    AttachStdout = true,
                    AttachStderr = true,
                    Tty = false,
                    User = "agent",
                    WorkingDir = workDir,
                    Env = new List<string> { "DISPLAY=:1" },
                    // Keep the command as one argv value rather than interpolating it into a host-side
                    // shell. GNU timeout owns a process group, so descendants do not outlive the bound.
                    Cmd = new[]
                    {
                        "timeout", "--signal=TERM", "--kill-after=5s", $"{seconds}s",
                        "bash", "-lc",
                        "if [ -r /tmp/desktop-session.env ]; then . /tmp/desktop-session.env; fi; exec bash -lc \"$1\"",
                        "desktop-terminal", command,
                    },
                }, execCt);

                using var output = await docker.Exec.StartAndAttachContainerExecAsync(created.ID, false, execCt);
                using var stdout = new BoundedCaptureStream(64 * 1024);
                using var stderr = new BoundedCaptureStream(64 * 1024);
                await output.CopyOutputToAsync(Stream.Null, stdout, stderr, execCt);
                var inspected = await docker.Exec.InspectContainerExecAsync(created.ID, execCt);
                long exitCode = inspected.ExitCode;
                return new ContainerShellResult(
                    exitCode,
                    stdout.GetText(),
                    stderr.GetText(),
                    TimedOut: exitCode == 124 || exitCode == 137,
                    OutputTruncated: stdout.Truncated || stderr.Truncated);
                }, TimeSpan.FromSeconds(seconds + 15), $"a command in container {containerID[..Math.Min(12, containerID.Length)]}", ct);
            }
            catch (ContainerDaemonTimeoutException ex)
            {
                // Say which side stalled. The agent cannot act on the host being busy, and the
                // previous bare cancellation read to it as its own command failing.
                log($"Container exec abandoned after {seconds + 15}s: {ex.Message}");
                return new ContainerShellResult(124, "", $"Docker exec exceeded its bounded command window — {ex.Message}. "
                    + "The command may or may not have run; the host, not this desktop, was unresponsive.",
                    TimedOut: true, OutputTruncated: false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ContainerShellResult(124, "", "Docker exec exceeded its bounded command window.",
                    TimedOut: true, OutputTruncated: false);
            }
        }

        /// <summary>True when <paramref name="imageTag"/> exists locally.</summary>
        public async Task<bool> ImageExistsAsync(string imageTag, CancellationToken ct = default)
            => await FindImageAsync(imageTag, ct) != null;

        private async Task<ImagesListResponse?> FindImageAsync(string imageTag, CancellationToken ct)
        {
            var docker = await GetClientAsync();
            var images = await docker.Images.ListImagesAsync(new ImagesListParameters { All = true }, ct);
            var found = images.FirstOrDefault(i => i.RepoTags?.Contains(imageTag) == true);
            if (found != null) return found;

            // The image built before Projects became Demiurge: give it the current tag rather than
            // rebuilding an identical image, which takes minutes with every desktop waiting on it.
            string? legacyTag = StewardSettings.Defaults.LegacyDesktopImageFor(imageTag);
            var legacy = legacyTag == null ? null : images.FirstOrDefault(i => i.RepoTags?.Contains(legacyTag) == true);
            if (legacy == null) return null;
            int colon = imageTag.LastIndexOf(':');
            try
            {
                await docker.Images.TagImageAsync(legacy.ID, new ImageTagParameters
                {
                    RepositoryName = colon > 0 ? imageTag[..colon] : imageTag,
                    Tag = colon > 0 ? imageTag[(colon + 1)..] : "latest",
                }, ct);
                log($"Desktop image '{legacyTag}' is now also tagged '{imageTag}'.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"Could not tag desktop image '{legacyTag}' as '{imageTag}': {ex.Message}");
                return null;
            }
            images = await docker.Images.ListImagesAsync(new ImagesListParameters { All = true }, ct);
            return images.FirstOrDefault(i => i.RepoTags?.Contains(imageTag) == true);
        }

        /// <summary>The build-context hash the given image was built with, or null when the image
        /// is missing or unlabelled (a hand-built or pre-labelling image). Used both to stamp new
        /// containers and to judge existing ones stale.</summary>
        public async Task<string?> GetImageContextHashAsync(string imageTag, CancellationToken ct = default)
        {
            var image = await FindImageAsync(imageTag, ct);
            return ContainerLabels.TryGet(image?.Labels, ContextHashLabel, out var hash) ? hash : null;
        }

        /// <summary>
        /// True when a container is running an out-of-date desktop image — i.e. the Steward's
        /// current image was rebuilt from a changed build context (new baked tools) after this
        /// container was created. Recreating a stale container is how those newer tools reach a
        /// long-lived Steward whose desktop predates them. Conservative: when the current image
        /// carries no context hash (missing/unlabelled), nothing is judged stale, so a host that
        /// can't rebuild never churns its containers.
        /// </summary>
        public async Task<bool> IsRecordStaleAsync(DesktopContainerRecord record, CancellationToken ct = default)
        {
            string? currentHash = await GetImageContextHashAsync(imageForSteward(record.StewardID), ct);
            return IsStaleAgainst(record.ImageContextHash, currentHash);
        }

        /// <summary>Pure staleness comparison (Docker-free, unit-tested): a container is stale when the
        /// current image has a known context hash that differs from the one stamped on the container.
        /// An unknown current hash (missing/unlabelled image) is never stale — recreating couldn't help
        /// and would only churn. An empty stamped hash (a legacy container from before stamping) differs
        /// from any real current hash, so it is recreated once.</summary>
        internal static bool IsStaleAgainst(string? recordHash, string? currentImageHash)
        {
            if (string.IsNullOrWhiteSpace(currentImageHash)) return false;
            return !string.Equals(recordHash ?? "", currentImageHash, StringComparison.Ordinal);
        }

        /// <summary>
        /// Builds the desktop image from a shipped build context when it's missing on this host —
        /// the second half of dependency self-healing (daemon install being the first). The image
        /// carries a label with the build context's hash, so a shipped change to the
        /// Dockerfile/entrypoint rebuilds the (same-tagged) image on the next bootstrap instead of
        /// being silently ignored; running containers keep the old image until they're recreated.
        /// The context is tarred in-process (no docker CLI needed); .sh files are normalised to LF
        /// so a CRLF git checkout can't produce a container whose entrypoint dies on '\r'. Returns
        /// null on success (or already current), else a human-readable reason.
        /// </summary>
        public Task<string?> EnsureImageBuiltAsync(string imageTag, string contextDir, string dockerfileName, CancellationToken ct = default) =>
            EnsureImageBuiltAsync(imageTag, contextDir, dockerfileName, forceRebuild: false, ct: ct);

        public async Task<string?> EnsureImageBuiltAsync(string imageTag, string contextDir, string dockerfileName,
            bool forceRebuild, CancellationToken ct = default)
        {
            string key = imageTag.Trim();
            while (true)
            {
                var candidate = new ImageBuildFlight(forceRebuild,
                    () => RunImageBuildFlightAsync(imageTag, contextDir, dockerfileName, forceRebuild));
                var flight = imageBuildFlights.GetOrAdd(key, candidate);
                Task<string?> work = flight.Work.Value;
                if (ReferenceEquals(flight, candidate))
                    _ = work.ContinueWith(_ => RemoveImageBuildFlight(key, flight), CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                string? result = await work.WaitAsync(ct);
                RemoveImageBuildFlight(key, flight);
                // A live-capability repair explicitly requested a rebuild. If it happened to join
                // an ordinary currency check that did not force one, run one forced flight after
                // that check completes rather than silently treating the join as a repair.
                if (forceRebuild && !flight.Force) continue;
                return result;
            }
        }

        private void RemoveImageBuildFlight(string key, ImageBuildFlight flight)
        {
            if (imageBuildFlights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                imageBuildFlights.TryRemove(key, out _);
        }

        private async Task<string?> RunImageBuildFlightAsync(string imageTag, string contextDir,
            string dockerfileName, bool forceRebuild)
        {
            using var timeout = new CancellationTokenSource(ImageBuildTimeout);
            try
            {
                return await EnsureImageBuiltCoreAsync(imageTag, contextDir, dockerfileName,
                    forceRebuild, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return $"desktop image build exceeded its {ImageBuildTimeout.TotalMinutes:0}-minute recovery window; " +
                       "the single-flight build was stopped and a later readiness attempt may retry.";
            }
        }

        private async Task<string?> EnsureImageBuiltCoreAsync(string imageTag, string contextDir, string dockerfileName,
            bool forceRebuild, CancellationToken ct)
        {
            try
            {
                var missingContextFiles = DesktopBuildContextFiles
                    .Where(name => !File.Exists(Path.Combine(contextDir, name))).ToList();
                bool contextAvailable = Directory.Exists(contextDir) && missingContextFiles.Count == 0;
                var existing = await FindImageAsync(imageTag, ct);
                if (!contextAvailable)
                {
                    return $"desktop build context is incomplete at {contextDir}; missing: {string.Join(", ", missingContextFiles)}. " +
                           "The application output must contain every desktop asset before browser work can be trusted.";
                }

                string contextHash = ComputeContextHash(contextDir);
                if (!forceRebuild && ContainerLabels.TryGet(existing?.Labels, ContextHashLabel, out var builtHash) && builtHash == contextHash)
                    return null; // image is current
                if (existing != null && !forceRebuild)
                {
                    // An update of Omnipotent that touched the image used to hold up every computer for
                    // the minutes the rebuild takes. The previous image works, and a computer made from it
                    // gets this build's scripts before it starts.
                    RebuildInBackground(imageTag, contextDir, dockerfileName, contextHash);
                    return null;
                }

                log(existing == null
                    ? $"Desktop image '{imageTag}' not found — building it now (first build takes several minutes)…"
                    : forceRebuild
                        ? $"Desktop image '{imageTag}' failed its live capability probe — rebuilding from the verified shipped context…"
                        : $"Desktop image '{imageTag}' is stale (build context changed) — rebuilding…");
                return await BuildImageAsync(imageTag, contextDir, dockerfileName, contextHash, background: false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return $"desktop image build failed: {ex.Message}";
            }
        }

        private readonly ConcurrentDictionary<string, Task> backgroundBuilds = new(StringComparer.OrdinalIgnoreCase);
        // What a background build that failed was building, and when it may be tried again.
        private readonly ConcurrentDictionary<string, (string Hash, DateTime NotBefore)> failedBuilds = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Replaces an out-of-date image while computers go on using it. One at a time per image.</summary>
        private void RebuildInBackground(string imageTag, string contextDir, string dockerfileName, string contextHash)
        {
            if (failedBuilds.TryGetValue(imageTag, out var failed) && failed.Hash == contextHash && DateTime.UtcNow < failed.NotBefore) return;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!backgroundBuilds.TryAdd(imageTag, ready.Task)) return;
            _ = Task.Run(async () =>
            {
                string? problem;
                try
                {
                    log($"Desktop image '{imageTag}' is from an earlier build; the new one is built in the background and computers go on with this one.");
                    using var limit = new CancellationTokenSource(BackgroundBuildTimeout);
                    problem = await BuildImageAsync(imageTag, contextDir, dockerfileName, contextHash, background: true, limit.Token);
                }
                catch (Exception ex) { problem = ex.Message; }
                if (problem == null) failedBuilds.TryRemove(imageTag, out _);
                else
                {
                    failedBuilds[imageTag] = (contextHash, DateTime.UtcNow.AddHours(1));
                    log($"The new desktop image could not be built, so computers keep the previous one; it is tried again within the hour. {problem}");
                }
                backgroundBuilds.TryRemove(imageTag, out _);
                ready.TrySetResult();
            });
        }

        /// <summary>Lets a background build that failed be tried again without waiting out its hour.</summary>
        internal void ForgetFailedBuilds() => failedBuilds.Clear();

        /// <summary>The rebuild now under way for this image, or a completed task. For tests.</summary>
        internal Task BackgroundBuildOf(string imageTag) => backgroundBuilds.TryGetValue(imageTag, out var build) ? build : Task.CompletedTask;

        private static readonly TimeSpan BackgroundBuildTimeout = TimeSpan.FromHours(2);

        private async Task<string?> BuildImageAsync(string imageTag, string contextDir, string dockerfileName, string contextHash,
            bool background, CancellationToken ct)
        {
            // Its own client: one build is a single call that takes many minutes.
            var docker = clientInjected ? client! : DockerEngineConnection.CreateClient(dockerUri, BackgroundBuildTimeout);
            try
            {
                using var context = CreateTarContext(contextDir);
                string? buildError = null;
                await docker.Images.BuildImageFromDockerfileAsync(
                    new ImageBuildParameters
                    {
                        Dockerfile = dockerfileName,
                        Tags = new List<string> { imageTag },
                        Labels = new Dictionary<string, string> { [ContextHashLabel] = contextHash },
                        // Yields to running computers; it has the processor to itself when they are quiet.
                        CPUShares = background ? 128 : null,
                    },
                    context,
                    null, null,
                    new Progress<JSONMessage>(m =>
                    {
                        if (!string.IsNullOrWhiteSpace(m.Stream)) log($"docker build: {m.Stream.TrimEnd()}");
                        if (m.Error != null) buildError = m.Error.Message;
                    }),
                    ct);

                if (buildError != null) return $"docker build failed: {buildError}";
                // The previous image keeps the tag when a build fails, so finding the tag proves nothing.
                if (await GetImageContextHashAsync(imageTag, ct) != contextHash) return buildError ?? "docker build finished but the new image is missing.";
                log($"Desktop image '{imageTag}' built successfully.");
                return null;
            }
            finally { if (!clientInjected) docker.Dispose(); }
        }

        /// <summary>Container environment, including the per-desktop browser fingerprint persona. The
        /// persona is seeded from the persistent profile identity (Steward + profile segment) so it is
        /// stable across container recreation and matches the aged browser profile it drives. When the
        /// fingerprint kill switch is off, the var is simply omitted and the launcher skips the
        /// extension — the browser is then byte-for-byte the previous behaviour.</summary>
        internal const string ContainerManagedDirectory = "/project/.klive";
        internal static string ContainerProfilePath(string profileSegment) =>
            $"{ContainerManagedDirectory}/browser-profiles/{profileSegment}";

        internal static List<string> BuildContainerEnv(int width, int height, string profileSegment, string stewardID)
        {
            var env = new List<string>
            {
                $"DISPLAY_WIDTH={width}",
                $"DISPLAY_HEIGHT={height}",
                $"OMNIPOTENT_BROWSER_PROFILE={ContainerProfilePath(profileSegment)}",
                "KLIVE_AGENT_RUNTIME=/agent-runtime",
            };
            if (BrowserPersona.GloballyEnabled)
                env.Add($"OMNIPOTENT_FP_JSON={BrowserPersona.ForSeed($"{stewardID}/{profileSegment}").ToEnvJson()}");
            return env;
        }

        /// <summary>In-process tar of the exact, flat desktop build context.</summary>
        private static MemoryStream CreateTarContext(string contextDir)
        {
            var ms = new MemoryStream();
            using (var writer = new System.Formats.Tar.TarWriter(ms, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var file in DesktopBuildContextFiles.Select(name => Path.Combine(contextDir, name)))
                {
                    var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, Path.GetFileName(file))
                    {
                        DataStream = new MemoryStream(ReadContextFile(file)),
                    };
                    writer.WriteEntry(entry);
                }
            }
            ms.Position = 0;
            return ms;
        }

        /// <summary>A context file's bytes as they enter the build: scripts and the Dockerfile
        /// normalised to LF, so a CRLF checkout cannot leak '\r' into a shebang or a RUN line.</summary>
        private static byte[] ReadContextFile(string file) =>
            file.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(file), "klive-cdp", StringComparison.Ordinal)
                ? System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(file).Replace("\r\n", "\n").Replace('\r', '\n'))
                : File.ReadAllBytes(file);

        /// <summary>
        /// The harness's in-container helpers. They are refreshed in place on a running desktop when
        /// they differ from the shipped ones, because image changes otherwise reach only newly created
        /// computers — and an existing computer is never recreated, since that would discard the
        /// software its agent installed. Without this, a fix to the helper (the browser-service
        /// framing bug above all) would never reach the desktops that were actually failing.
        /// </summary>
        internal static readonly string[] LiveHelperFiles = { "browser-inspect.py", "browser-service.py", "klive-cdp" };

        /// <summary>SHA-256 of each shipped helper exactly as it would be installed.</summary>
        internal static Dictionary<string, string> ShippedHelperHashes(string contextDir) =>
            LiveHelperFiles.ToDictionary(name => name,
                name => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ReadContextFile(Path.Combine(contextDir, name))))
                    .ToLowerInvariant(),
                StringComparer.Ordinal);

        /// <summary>Which helpers a desktop needs refreshed, from `sha256sum` output of its copies.</summary>
        internal static List<string> StaleHelpers(string sha256sumOutput, IReadOnlyDictionary<string, string> shipped)
        {
            var installed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in (sha256sumOutput ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int space = line.IndexOf(' ');
                if (space <= 0) continue;
                string hash = line[..space].Trim().ToLowerInvariant();
                string name = Path.GetFileName(line[(space + 1)..].Trim().TrimStart('*'));
                if (hash.Length == 64) installed[name] = hash;
            }
            return shipped.Where(pair => !installed.TryGetValue(pair.Key, out var hash) || hash != pair.Value)
                .Select(pair => pair.Key).ToList();
        }

        /// <summary>
        /// Brings a running desktop's helpers up to the shipped versions. One read-only exec decides;
        /// stale files are written into /usr/local/bin through the Docker archive API, and the helper
        /// service is restarted (the entrypoint's supervisor brings it back within seconds; callers
        /// fall back to exec meanwhile). Returns what was refreshed, or null when already current.
        /// </summary>
        public async Task<string?> SyncDesktopHelpersAsync(string containerID, string contextDir, CancellationToken ct = default)
        {
            var shipped = ShippedHelperHashes(contextDir);
            var probe = await ExecuteDesktopShellAsync(containerID,
                "sha256sum " + string.Join(" ", LiveHelperFiles.Select(name => "/usr/local/bin/" + name))
                    + " " + ComputerDaemonToken.ContainerTokenPath
                    + " " + ComputerDaemonToken.ContainerTokenDirectory + "/" + ComputerDaemonToken.VncPasswordFileName + " 2>/dev/null; true",
                "/home/agent", 15, idempotent: true, ct);
            if (probe.TimedOut)
                throw new ContainerDaemonTimeoutException("The helper version probe timed out.");

            // The daemon's credential travels with the helpers: a desktop that predates it, was adopted,
            // or was rebuilt gets its token here, and the daemon reads it on the next request.
            bool tokenDelivered = false;
            if (!HasToken(probe.Stdout, ComputerDaemonToken.For(containerID))
                || !HoldsSecret(probe.Stdout, ComputerDaemonToken.VncPasswordFileName, ComputerDaemonToken.VncPasswordFor(containerID)))
            {
                await DeliverComputerTokenAsync(containerID, ct);
                tokenDelivered = true;
            }

            var stale = StaleHelpers(probe.Stdout, shipped);
            if (stale.Count == 0) return tokenDelivered ? "delivered the computer-daemon token" : null;

            await WriteContainerFilesAsync(containerID, HelperDirectory,
                stale.Select(name => (name, ReadContextFile(Path.Combine(contextDir, name)), ExecutableFile)), "helper refresh", ct);

            if (stale.Contains("browser-service.py"))
            {
                // Through docker exec on purpose: asking the daemon to kill itself mid-request would
                // report a dropped connection. The entrypoint's supervisor restarts it within seconds.
                await ExecuteViaDockerAsync(containerID, "pkill -f /usr/local/bin/browser-service.py >/dev/null 2>&1; true",
                    "/home/agent", 10, ct);
                Daemon(containerID).Forget();
            }
            return "refreshed " + string.Join(", ", stale) + (tokenDelivered ? " and delivered the computer-daemon token" : "");
        }

        /// <summary>Whether `sha256sum` output shows the container already holds this token.</summary>
        internal static bool HasToken(string sha256sumOutput, string token) =>
            HoldsSecret(sha256sumOutput, ComputerDaemonToken.ContainerTokenFileName, token);

        private static bool HoldsSecret(string sha256sumOutput, string fileName, string token)
        {
            string expected = ComputerDaemonToken.FileHash(token);
            foreach (string line in (sha256sumOutput ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int space = line.IndexOf(' ');
                if (space <= 0) continue;
                if (line[(space + 1)..].Trim().TrimStart('*').EndsWith(fileName, StringComparison.Ordinal)
                    && string.Equals(line[..space].Trim(), expected, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>Writes the desktop's daemon token and VNC password into it through the Docker archive API
        /// (no exec). A desktop whose entrypoint predates the password ignores it and serves VNC without one.</summary>
        public async Task DeliverComputerTokenAsync(string containerID, CancellationToken ct = default)
        {
            await WriteContainerFilesAsync(containerID, ComputerDaemonToken.ContainerTokenDirectory,
                CredentialFiles(containerID).Select(f => (f.Path[(f.Path.LastIndexOf('/') + 1)..], f.Content, f.Mode)),
                "computer credential delivery", ct);
            Daemon(containerID).Forget();
        }

        /// <summary>Where this build's copies of the scripts inside a computer are. Null delivers none
        /// before a start, and a computer keeps the ones it has.</summary>
        internal string? ScriptsDirectory { get; set; }

        private sealed record DesktopScripts(string Hash, string ContextHash, IReadOnlyList<(string Path, byte[] Content, UnixFileMode Mode)> Files);
        private DesktopScripts? scripts;

        /// <summary>The start script and the helpers of this build. They are part of the image too, but an
        /// existing computer never changes image, and a new one may come from the previous image.</summary>
        private DesktopScripts? CurrentScripts()
        {
            if (scripts != null || ScriptsDirectory == null) return scripts;
            try
            {
                var files = LiveHelperFiles.Prepend(EntrypointFile)
                    .Select(name => (Path: HelperDirectory + "/" + name, Content: ReadContextFile(Path.Combine(ScriptsDirectory, name)), Mode: ExecutableFile))
                    .ToList();
                using var all = new MemoryStream();
                foreach (var file in files)
                {
                    all.Write(System.Text.Encoding.UTF8.GetBytes(file.Path + "\0"));
                    all.Write(file.Content);
                }
                return scripts = new DesktopScripts(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(all.ToArray())).ToLowerInvariant(),
                    ComputeContextHash(ScriptsDirectory), files);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"The scripts for computers could not be read from {ScriptsDirectory}: {ex.Message}");
                return null;
            }
        }

        /// <summary>Writes this build's scripts and the computer's credentials into a stopped one, in a single
        /// request: each one has taken 13 seconds on a loaded host. Returns the hash of the scripts it now has.</summary>
        private async Task<string?> DeliverScriptsAsync(string containerID, DesktopScripts current, CancellationToken ct)
        {
            await WriteContainerFilesAsync(containerID, "/", current.Files.Concat(CredentialFiles(containerID))
                .Select(f => (f.Path.TrimStart('/'), f.Content, f.Mode)), "delivery of the computer's scripts", ct);
            Daemon(containerID).Forget();
            return current.Hash;
        }

        private static IEnumerable<(string Path, byte[] Content, UnixFileMode Mode)> CredentialFiles(string containerID)
        {
            static byte[] Line(string text) => System.Text.Encoding.UTF8.GetBytes(text + "\n");
            string directory = ComputerDaemonToken.ContainerTokenDirectory.TrimEnd('/');
            yield return ($"{directory}/{ComputerDaemonToken.ContainerTokenFileName}", Line(ComputerDaemonToken.For(containerID)), ReadableFile);
            yield return ($"{directory}/{ComputerDaemonToken.VncPasswordFileName}", Line(ComputerDaemonToken.VncPasswordFor(containerID)), ReadableFile);
        }

        private const string HelperDirectory = "/usr/local/bin";
        private const UnixFileMode ReadableFile = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        private const UnixFileMode ExecutableFile = ReadableFile | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        /// <summary>Writes root-owned files into a container, running or not, through the Docker archive API.</summary>
        private async Task WriteContainerFilesAsync(string containerID, string directory,
            IEnumerable<(string Name, byte[] Content, UnixFileMode Mode)> files, string what, CancellationToken ct)
        {
            using var archive = new MemoryStream();
            using (var writer = new System.Formats.Tar.TarWriter(archive, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var (name, content, mode) in files)
                    writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
                    {
                        DataStream = new MemoryStream(content), Mode = mode, Uid = 0, Gid = 0,
                    });
            }
            archive.Position = 0;
            await WithDeadlineAsync(async token =>
            {
                var docker = await GetClientAsync(token);
                await docker.Containers.ExtractArchiveToContainerAsync(containerID,
                    new ContainerPathStatParameters { Path = directory, AllowOverwriteDirWithFile = false }, archive, token);
                return true;
            }, TimeSpan.FromSeconds(90), $"{what} in container {ShortID(containerID)}", ct);
        }

        /// <summary>A command through docker exec only — for the few calls that must not go through the
        /// daemon (stopping the daemon itself).</summary>
        private async Task ExecuteViaDockerAsync(string containerID, string command, string workingDirectory, int seconds, CancellationToken ct)
        {
            try
            {
                await WithDeadlineAsync(async execCt =>
                {
                    var docker = await GetClientAsync(execCt);
                    var created = await docker.Exec.ExecCreateContainerAsync(containerID, new ContainerExecCreateParameters
                    {
                        AttachStdout = true,
                        AttachStderr = true,
                        Tty = false,
                        User = "agent",
                        WorkingDir = workingDirectory,
                        Cmd = new[] { "timeout", "--signal=TERM", "--kill-after=5s", $"{seconds}s", "bash", "-lc", command },
                    }, execCt);
                    using var output = await docker.Exec.StartAndAttachContainerExecAsync(created.ID, false, execCt);
                    await output.ReadOutputToEndAsync(execCt);
                    return true;
                }, TimeSpan.FromSeconds(seconds + 15), $"a command in container {containerID[..Math.Min(12, containerID.Length)]}", ct);
            }
            catch (ContainerDaemonTimeoutException ex) { log($"Docker exec abandoned: {ex.Message}"); }
        }

        /// <summary>SHA-256 over the context's file names + normalised contents (order-stable), so
        /// the staleness check sees exactly what the build would see.</summary>
        internal static string ComputeContextHash(string contextDir)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var ms = new MemoryStream();
            foreach (var file in DesktopBuildContextFiles.Select(name => Path.Combine(contextDir, name))
                         .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
            {
                byte[] name = System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(file) + "\0");
                ms.Write(name, 0, name.Length);
                byte[] bytes = ReadContextFile(file);
                ms.Write(bytes, 0, bytes.Length);
            }
            return Convert.ToHexString(sha.ComputeHash(ms.ToArray())).ToLowerInvariant();
        }

        /// <summary>
        /// The network every desktop joins instead of Docker's default bridge. Inter-container
        /// traffic is off on it, so one desktop (whose agent has a sudo shell) cannot open another
        /// desktop's VNC or its browser service over the bridge; outbound internet and
        /// the loopback-published ports still work.
        /// </summary>
        internal const string DesktopNetworkName = "demiurge-desktops";
        private const string IccOption = "com.docker.network.bridge.enable_icc";
        private volatile bool desktopNetworkReady;
        private readonly SemaphoreSlim desktopNetworkGate = new(1, 1);

        private async Task EnsureDesktopNetworkAsync(DockerClient docker, CancellationToken ct)
        {
            if (desktopNetworkReady) return;
            await desktopNetworkGate.WaitAsync(ct);
            try
            {
                if (desktopNetworkReady) return;
                var existing = (await docker.Networks.ListNetworksAsync(new NetworksListParameters
                {
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["name"] = new Dictionary<string, bool> { [DesktopNetworkName] = true },
                    },
                }, ct)).FirstOrDefault(n => string.Equals(n.Name, DesktopNetworkName, StringComparison.Ordinal));
                if (existing == null)
                {
                    await docker.Networks.CreateNetworkAsync(new NetworksCreateParameters
                    {
                        Name = DesktopNetworkName,
                        Driver = "bridge",
                        Options = new Dictionary<string, string> { [IccOption] = "false" },
                        Labels = new Dictionary<string, string> { [ContainerLabels.Owner] = ContainerLabels.OwnerValue },
                    }, ct);
                    log($"Created the isolated desktop network '{DesktopNetworkName}' (inter-container traffic off).");
                }
                else if (existing.Options == null || !existing.Options.TryGetValue(IccOption, out string? icc)
                         || !string.Equals(icc, "false", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Docker network '{DesktopNetworkName}' exists without {IccOption}=false, so desktops on it could reach each other. " +
                        $"Remove it (docker network rm {DesktopNetworkName}) and it is recreated isolated.");
                }
                desktopNetworkReady = true;
            }
            finally { desktopNetworkGate.Release(); }
        }

        /// <summary>
        /// Moves a STOPPED desktop created before <see cref="DesktopNetworkName"/> existed off the
        /// default bridge, so it starts isolated. Running containers are left alone (detaching the
        /// network that carries their published ports would cut the harness off); they move the
        /// next time they are suspended and resumed or restarted by reconcile.
        /// </summary>
        private async Task MoveToDesktopNetworkAsync(DockerClient docker, string containerID, CancellationToken ct)
        {
            await EnsureDesktopNetworkAsync(docker, ct);
            var inspect = await docker.Containers.InspectContainerAsync(containerID, ct);
            if (inspect.State?.Running == true) return;
            var networks = inspect.NetworkSettings?.Networks;
            if (networks != null && networks.Count == 1 && networks.ContainsKey(DesktopNetworkName)) return;
            if (networks == null || !networks.ContainsKey(DesktopNetworkName))
                await docker.Networks.ConnectNetworkAsync(DesktopNetworkName, new NetworkConnectParameters { Container = containerID }, ct);
            foreach (string other in (networks?.Keys ?? Enumerable.Empty<string>()).Where(n => n != DesktopNetworkName).ToList())
                await docker.Networks.DisconnectNetworkAsync(other, new NetworkDisconnectParameters { Container = containerID, Force = true }, ct);
            log($"Moved desktop {containerID[..Math.Min(12, containerID.Length)]} onto the isolated network '{DesktopNetworkName}'.");
        }

        /// <summary>A failed move is logged and the desktop starts where it was, as it always has.</summary>
        private async Task TryMoveToDesktopNetworkAsync(DockerClient docker, string containerID, CancellationToken ct)
        {
            try { await MoveToDesktopNetworkAsync(docker, containerID, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { log($"Could not move desktop {containerID[..Math.Min(12, containerID.Length)]} onto '{DesktopNetworkName}': {ex.Message}"); }
        }

        /// <summary>Docker starts no computer by itself. "unless-stopped" and "on-failure" alike start every one
        /// at once when the engine comes back from a hard stop (seen on 2026-12-23), which kept a freshly
        /// started engine busy for minutes, long enough to be taken for dead. A computer that stopped is asleep:
        /// it wakes when it is used, one by one and within the memory there is.</summary>
        private static RestartPolicy DesktopRestartPolicy => new() { Name = RestartPolicyKind.No };

        /// <summary>Limits, network, loopback ports and mounts of a desktop, the same for a new one and
        /// for one rebuilt from its saved filesystem. Creates the host folders it mounts.</summary>
        private static HostConfig BuildDesktopHostConfig(string stewardID, string? agentID)
        {
            string volumeHostDir = StewardWorkspaceLocator.HostRoot(stewardID);
            Directory.CreateDirectory(volumeHostDir);
            string profileSegment = BrowserProfileHandoff.ProfileSegment(agentID);
            string profileHostDir = BrowserProfileHandoff.ProfilePath(stewardID, agentID);
            Directory.CreateDirectory(profileHostDir);
            // Package environments contain platform-specific launchers and native binaries. Keep
            // them in an owner-specific Linux runtime mount rather than the cross-OS /project tree;
            // this persists across image/container replacement without allowing one agent's venv
            // or node_modules to corrupt another's.
            string runtimeHostDir = Path.Combine(volumeHostDir, ".klive", "agent-runtime", profileSegment);
            Directory.CreateDirectory(runtimeHostDir);
            return new HostConfig
            {
                // Ceilings, not reservations: an idle desktop costs only what it touches, and
                // the sum of these ceilings is what DesktopCapacityPolicy admits against.
                Memory = DesktopCapacityPolicy.DesktopMemoryLimitBytes,
                MemoryReservation = DesktopCapacityPolicy.DesktopMemoryReservationBytes,
                MemorySwap = DesktopCapacityPolicy.DesktopMemoryLimitBytes + DesktopCapacityPolicy.DesktopSwapAllowanceBytes,
                // Under memory pressure the kernel must pick a desktop process, never dockerd.
                OomScoreAdj = DesktopCapacityPolicy.DesktopOomScoreAdj,
                PidsLimit = DesktopCapacityPolicy.DesktopPidsLimit,
                NetworkMode = DesktopNetworkName,
                // Ephemeral host port, loopback only — see class remarks on the auth boundary.
                PortBindings = new Dictionary<string, IList<PortBinding>>
                {
                    [$"{VncContainerPort}/tcp"] = new List<PortBinding> { new() { HostIP = "127.0.0.1", HostPort = "" } },
                    // Loopback-only on the host, same as VNC: inside the container the service
                    // binds every interface (a published port arrives over the bridge), so the
                    // host binding is the confinement.
                    [$"{BrowserServiceContainerPort}/tcp"] = new List<PortBinding> { new() { HostIP = "127.0.0.1", HostPort = "" } },
                },
                // /project/.klive holds every agent's runtime and browser profile (cookies, saved
                // logins), so it is covered by an empty tmpfs and only this owner's profile is
                // bound back in; its runtime is already mounted alone at /agent-runtime.
                Binds = new List<string>
                {
                    $"{volumeHostDir}:/project",
                    $"{runtimeHostDir}:/agent-runtime",
                    $"{profileHostDir}:{ContainerProfilePath(profileSegment)}",
                },
                Tmpfs = new Dictionary<string, string> { [ContainerManagedDirectory] = "size=1m,mode=0755" },
                RestartPolicy = DesktopRestartPolicy,
                ShmSize = 256 * 1024 * 1024, // browsers crash with the 64MB default /dev/shm
            };
        }

        /// <summary>
        /// Creates and starts a desktop container. <paramref name="agentID"/> null = the
        /// Steward's shared desktop; non-null = a per-agent container. The Steward volume is
        /// mounted at /project in every container of the Steward (shared directories, §4).
        /// </summary>
        public async Task<DesktopContainerRecord> CreateDesktopContainerAsync(string stewardID, string? agentID,
            int? width = null, int? height = null, CancellationToken ct = default)
        {
            int resolvedWidth = width ?? StewardContainerConfig.ResolveDesktopWidth();
            int resolvedHeight = height ?? StewardContainerConfig.ResolveDesktopHeight();
            var docker = await GetClientAsync(ct);
            string image = imageForSteward(stewardID);
            // Stamp the container with the image's build-context hash so a later image rebuild
            // (new baked tools) makes this container detectably stale and recreatable.
            string imageContextHash = await GetImageContextHashAsync(image, ct) ?? "";

            string profileSegment = BrowserProfileHandoff.ProfileSegment(agentID);
            await EnsureDesktopNetworkAsync(docker, ct);

            var create = await docker.Containers.CreateContainerAsync(new CreateContainerParameters
            {
                Image = image,
                Name = $"demiurge-{stewardID[..Math.Min(8, stewardID.Length)]}-{(agentID == null ? "shared" : agentID[..Math.Min(8, agentID.Length)])}-{Guid.NewGuid().ToString("N")[..6]}",
                Labels = new Dictionary<string, string>
                {
                    [ContainerLabels.Owner] = ContainerLabels.OwnerValue,
                    [ContainerLabels.StewardID] = stewardID,
                    [ContainerLabels.AgentID] = agentID ?? "",
                    [ContainerLabels.Width] = resolvedWidth.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [ContainerLabels.Height] = resolvedHeight.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    [ContainerLabels.ContextHash] = imageContextHash,
                },
                Env = BuildContainerEnv(resolvedWidth, resolvedHeight, profileSegment, stewardID),
                ExposedPorts = new Dictionary<string, EmptyStruct>
                {
                    [$"{VncContainerPort}/tcp"] = default,
                    [$"{BrowserServiceContainerPort}/tcp"] = default,
                },
                HostConfig = BuildDesktopHostConfig(stewardID, agentID),
            }, ct);
            StewardTimingRun.Mark("create container");

            DesktopContainerRecord record;
            bool credentialsDelivered = false;
            string scriptsHash = "";
            try
            {
                // Before the first start: x11vnc asks for the password only if it is there when it starts.
                try
                {
                    var current = CurrentScripts();
                    if (current == null || current.ContextHash == imageContextHash) await DeliverComputerTokenAsync(create.ID, ct);
                    else await DeliverScriptsAsync(create.ID, current, ct); // the image is from an earlier build
                    scriptsHash = current?.Hash ?? "";
                    credentialsDelivered = true;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log($"Could not write the computer credentials into {ShortID(create.ID)} before its first start: {ex.Message}");
                }
                StewardTimingRun.Mark("credentials");
                await docker.Containers.StartContainerAsync(create.ID, new ContainerStartParameters(), ct);
                StewardTimingRun.Mark("start container");

                // Docker Desktop's WSL2 backend often returns from StartContainerAsync before the
                // ephemeral host port is wired into the port proxy, so a single inspect races and
                // sees no binding. Poll until Docker reports it (usually well under a second).
                int hostPort = await WaitForHostPortAsync(docker, create.ID, ScreenPortBudget, ct)
                    ?? throw new InvalidOperationException(
                        $"Container {create.ID[..12]} started but no host port was bound for VNC after waiting " +
                        $"(container state: {await DescribeStateAsync(docker, create.ID, ct)}).");

                // By the time VNC's binding exists the rest are wired too. Not fatal if absent: a
                // missing browser-service port only costs the docker-exec fallback, whereas no VNC
                // port means no desktop at all, which is why only that one throws.
                StewardTimingRun.Mark("network ports");
                int browserServicePort = 0;
                try
                {
                    browserServicePort = ResolvePublishedPort(
                        await docker.Containers.InspectContainerAsync(create.ID, ct),
                        BrowserServiceContainerPort) ?? 0;
                }
                catch (Exception ex) { log($"Could not resolve the browser-service port for {create.ID[..12]}: {ex.Message}"); }

                record = new DesktopContainerRecord
                {
                    ContainerID = create.ID,
                    StewardID = stewardID,
                    AgentID = agentID,
                    VncHostPort = hostPort,
                    BrowserServiceHostPort = browserServicePort,
                    Width = resolvedWidth,
                    Height = resolvedHeight,
                    ImageContextHash = imageContextHash,
                    ScriptsHash = scriptsHash,
                };
                registry.Add(record);
            }
            catch
            {
                // The container was created (and possibly started) but never made it into the
                // registry — it would otherwise run and hold ~2 GB forever, invisible to the
                // registry-driven reap. Tear it down before rethrowing.
                // Uses CancellationToken.None so a cancelled create still cleans up after itself.
                try { await docker.Containers.RemoveContainerAsync(create.ID, new ContainerRemoveParameters { Force = true }, CancellationToken.None); }
                catch (Exception cleanupEx) { log($"Failed to remove container {create.ID[..12]} after a failed create: {cleanupEx.Message}"); }
                throw;
            }
            log($"Created desktop container {create.ID[..12]} for Steward {stewardID}{(agentID == null ? " (shared)" : $" agent {agentID}")} on 127.0.0.1:{record.VncHostPort}.");
            try { if (!credentialsDelivered) await DeliverComputerTokenAsync(create.ID, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Not fatal: the first helper sync delivers it, and docker exec serves until then.
                log($"Could not deliver the computer-daemon token to {create.ID[..12]} yet: {ex.Message}");
            }
            return record;
        }

        /// <summary>How long Docker may take to report a computer stopped before the caller goes on without knowing.</summary>
        internal TimeSpan StopBudget { get; set; } = TimeSpan.FromSeconds(40);

        /// <summary>Idle computers retain installed packages, home files and settings.</summary>
        public async Task SuspendContainerAsync(DesktopContainerRecord record, CancellationToken ct = default)
        {
            if (record.Suspended) return;
            // Persist intent first so reconciliation cannot restart an intentionally idle machine.
            record.Suspended = true;
            registry.Update(record);
            try
            {
                await WithDeadlineAsync(async token =>
                {
                    var docker = await GetClientAsync(token);
                    // The computer closes its browser first, which takes up to ten seconds.
                    await docker.Containers.StopContainerAsync(record.ContainerID,
                        new ContainerStopParameters { WaitBeforeKillSeconds = 20 }, token);
                    return true;
                }, StopBudget, "desktop suspension", ct);
            }
            catch (Exception ex) when (ex is not ContainerDaemonTimeoutException and not OperationCanceledException)
            {
                // The daemon refused the stop, so the desktop is still running. A timed-out or
                // cancelled stop is different: the daemon may still finish it, so the record stays
                // Suspended and the next use goes through resume, which starts it only if needed.
                record.Suspended = false;
                registry.Update(record);
                throw;
            }
        }

        /// <summary>How long waking a computer may take before the caller is told it did not work. Starting one
        /// has taken 81 seconds on the loaded server; giving up at 45 left it running with nobody knowing.</summary>
        internal static readonly TimeSpan ResumeBudget = TimeSpan.FromMinutes(4);

        /// <summary>How long Docker may take to publish the screen port of a computer it has just started.</summary>
        internal TimeSpan ScreenPortBudget { get; set; } = TimeSpan.FromSeconds(40);
        /// <summary>The same for one that was already running, where the port should have been there.</summary>
        internal TimeSpan RunningPortBudget { get; set; } = TimeSpan.FromSeconds(5);
        /// <summary>A computer up for less than this may still be getting its ports from a start its caller gave up on.</summary>
        internal static readonly TimeSpan PortsSettleWithin = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Whether a computer should be stopped before it is started: it is recorded as asleep yet has run for a
        /// while, so nothing can be using it. One that is awake is in use and is never stopped here, and neither is
        /// one whose start time is unknown.
        /// </summary>
        internal static bool MayRestartUnreachable(bool suspended, string? startedAt, DateTimeOffset now) =>
            suspended && DateTimeOffset.TryParse(startedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var started) && now - started > PortsSettleWithin;

        /// <summary>
        /// Wakes a computer. One that Docker runs without a screen port used to be waited for and given up on at
        /// every try, for ever; it is stopped and started again, once per call. The caller holds the owner's
        /// provisioning gate.
        /// </summary>
        public async Task ResumeContainerAsync(DesktopContainerRecord record, CancellationToken ct = default)
        {
            await WithDeadlineAsync(async token =>
            {
                var docker = await GetClientAsync(token);
                var inspect = await docker.Containers.InspectContainerAsync(record.ContainerID, token);
                StewardTimingRun.Mark("inspect container", ignoreBelowMs: 20);
                bool unreachable = inspect.State.Running && ResolveHostPort(inspect) == null
                    && MayRestartUnreachable(record.Suspended, inspect.State.StartedAt, DateTimeOffset.UtcNow)
                    && await WaitForHostPortAsync(docker, record.ContainerID, RunningPortBudget, token) == null;
                if (unreachable)
                {
                    log($"Computer {ShortID(record.ContainerID)} runs but has no screen port, so it is stopped and started again. Before: {DescribeWiring(inspect)}.");
                    await docker.Containers.StopContainerAsync(record.ContainerID, new ContainerStopParameters { WaitBeforeKillSeconds = 15 }, token);
                    StewardTimingRun.Mark("stopping it, no screen port");
                    inspect = await docker.Containers.InspectContainerAsync(record.ContainerID, token);
                }
                if (!inspect.State.Running)
                {
                    await TryMoveToDesktopNetworkAsync(docker, record.ContainerID, token);
                    StewardTimingRun.Mark("network check", ignoreBelowMs: 20);
                    await AlignLimitsAsync(docker, record.ContainerID, inspect, token);
                    StewardTimingRun.Mark("limits check", ignoreBelowMs: 20);
                    if (CurrentScripts() is { } current && current.Hash != record.ScriptsHash)
                    {
                        try { record.ScriptsHash = await DeliverScriptsAsync(record.ContainerID, current, token) ?? ""; }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            log($"Computer {ShortID(record.ContainerID)} starts with the scripts it has; this build's could not be delivered: {ex.Message}");
                        }
                        StewardTimingRun.Mark("updating its scripts", ignoreBelowMs: 100);
                    }
                    await docker.Containers.StartContainerAsync(record.ContainerID, new ContainerStartParameters(), token);
                    StewardTimingRun.Mark("start container");
                }
                try { await ReadPortsAsync(docker, record, ScreenPortBudget, token); }
                finally
                {
                    if (unreachable)
                        try { log($"Computer {ShortID(record.ContainerID)} after that restart: {DescribeWiring(await docker.Containers.InspectContainerAsync(record.ContainerID, token))}."); }
                        catch (Exception ex) { log($"Computer {ShortID(record.ContainerID)} could not be looked at after that restart: {ex.Message}"); }
                }
                StewardTimingRun.Mark("network ports");
                record.LastUsedAt = DateTime.UtcNow;
                registry.Update(record);
                return true;
            }, ResumeBudget, "waking the computer", ct);
        }

        /// <summary>A container's networks and published ports, for the log.</summary>
        private static string DescribeWiring(ContainerInspectResponse inspect)
        {
            string networks = string.Join(", ", inspect.NetworkSettings?.Networks?.Select(n =>
                $"{n.Key} {(string.IsNullOrEmpty(n.Value?.IPAddress) ? "without an address" : n.Value.IPAddress)}") ?? Array.Empty<string>());
            string ports = string.Join(", ", inspect.NetworkSettings?.Ports?.Select(p =>
                $"{p.Key} {(p.Value is { Count: > 0 } ? "on " + p.Value[0].HostPort : "unpublished")}") ?? Array.Empty<string>());
            return $"{inspect.State?.Status ?? "unknown"} since {inspect.State?.StartedAt ?? "?"}, networks: {(networks.Length == 0 ? "none" : networks)}, ports: {(ports.Length == 0 ? "none" : ports)}";
        }

        /// <summary>Takes a running container's current ports into its record, which makes it awake.</summary>
        private async Task ReadPortsAsync(DockerClient docker, DesktopContainerRecord record, TimeSpan budget, CancellationToken ct)
        {
            int port = await WaitForHostPortAsync(docker, record.ContainerID, budget, ct)
                ?? throw new InvalidOperationException($"The computer has no screen port (container state: {await DescribeStateAsync(docker, record.ContainerID, ct)}).");
            var inspect = await docker.Containers.InspectContainerAsync(record.ContainerID, ct);
            record.VncHostPort = port;
            record.BrowserServiceHostPort = ResolvePublishedPort(inspect, BrowserServiceContainerPort) ?? 0;
            record.Suspended = false;
            record.Lost = false;
        }

        private static bool IsStopped(string? state) => state is "exited" or "dead" or "created";

        /// <summary>
        /// Corrects records that no longer say what Docker does, from one listing. A start given up on may
        /// still have finished, which left a computer running that nothing counted or ever put to sleep; one
        /// that stopped by itself stayed "awake" and failed every action; one missing during an outage
        /// stayed missing after it came back; and one Docker had given other ports was called on its old ones,
        /// so its agent had no screen until the next full pass. <paramref name="busy"/> records are being started or stopped
        /// right now and are left alone. Returns what changed.
        /// </summary>
        internal async Task<List<(DesktopContainerRecord Record, string Change)>> MatchRecordsAsync(
            Func<DesktopContainerRecord, bool> busy, CancellationToken ct = default)
        {
            DateTime asked = DateTime.UtcNow;
            var live = (await ListRunningAsync(ct)).ToDictionary(c => c.ID, StringComparer.Ordinal);
            NoteAnswered();
            var changes = new List<(DesktopContainerRecord, string)>();
            foreach (var record in registry.All())
            {
                if (busy(record)) continue;
                try
                {
                    string? listed = live.TryGetValue(record.ContainerID, out var container) ? container.State : null;
                    bool stopped = IsStopped(listed), wasLost = record.Lost;
                    bool moved = listed == "running" && !record.Suspended && !wasLost && HasOtherPorts(record, container!);
                    if (listed == null ? wasLost || record.CreatedAt > asked.AddMinutes(-1)
                        : stopped ? record.Suspended && !wasLost
                        : listed != "running" || !record.Suspended && !wasLost && !moved) continue;
                    // Found again, unless its owner was given another one meanwhile.
                    if (listed != null && wasLost && HasOtherComputer(record)) continue;
                    // The listing is older than a start or stop that finished since; only what still holds counts.
                    if (await StateNowAsync(record.ContainerID, ct) != listed || busy(record)) continue;

                    if (listed == null)
                    {
                        record.Lost = true;
                        changes.Add((record, "unavailable"));
                        log($"Computer {ShortID(record.ContainerID)} is gone from Docker and is marked missing.");
                    }
                    else if (stopped)
                    {
                        record.Suspended = true;
                        record.Lost = false;
                        changes.Add((record, "suspended"));
                        log($"Computer {ShortID(record.ContainerID)} {(wasLost ? "was found again and is" : "had stopped by itself and is now")} asleep; it wakes on its next use.");
                    }
                    else
                    {
                        await WithDeadlineAsync(async token =>
                        {
                            // One look: this runs every minute, so a port that is late is picked up next time.
                            await ReadPortsAsync(await GetClientAsync(token), record, TimeSpan.Zero, token);
                            return true;
                        }, LookupBudget, "reading a computer's ports", ct);
                        if (!moved) record.LastUsedAt = DateTime.UtcNow; // from here it goes to sleep again like any other
                        changes.Add((record, wasLost || moved ? "restored" : "resumed"));
                        log(moved
                            ? $"Computer {ShortID(record.ContainerID)} is reached on other ports than recorded; its screen is now at {record.VncHostPort}."
                            : $"Computer {ShortID(record.ContainerID)} runs although it was recorded as {(wasLost ? "missing" : "asleep")}; its record is corrected.");
                    }
                    registry.Update(record);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log($"The record of computer {ShortID(record.ContainerID)} could not be corrected: {ex.Message}");
                }
            }
            return changes;
        }

        /// <summary>Whether Docker's listing gives a running computer other ports than its record holds. A
        /// listing without a screen port says nothing.</summary>
        private static bool HasOtherPorts(DesktopContainerRecord record, ContainerListResponse container)
        {
            int Published(int inside) => container.Ports?.FirstOrDefault(p => p.PrivatePort == inside && p.PublicPort != 0)?.PublicPort ?? 0;
            int screen = Published(VncContainerPort);
            return screen != 0 && (screen != record.VncHostPort || Published(BrowserServiceContainerPort) != record.BrowserServiceHostPort);
        }

        /// <summary>A container's state as Docker names it, or null when there is no such container.</summary>
        internal Task<string?> StateNowAsync(string containerID, CancellationToken ct) => WithDeadlineAsync(async token =>
        {
            try { return (await (await GetClientAsync(token)).Containers.InspectContainerAsync(containerID, token)).State?.Status; }
            catch (DockerContainerNotFoundException) { return null; }
        }, LookupBudget, "a container's state", ct);

        private bool HasOtherComputer(DesktopContainerRecord record) => registry.All().Any(r => !r.Lost
            && r.ContainerID != record.ContainerID && r.StewardID == record.StewardID && r.AgentID == record.AgentID);

        // ── moving an existing desktop onto its own mounts ───────────────────────────────────────

        /// <summary>Repository of the images that carry a desktop's own filesystem (installed apps, home
        /// files) from a container with the old mounts to its replacement; the tag is the old container.</summary>
        internal const string KeptImageRepository = "demiurge-desktop-kept";
        private static readonly TimeSpan SaveDesktopBudget = TimeSpan.FromMinutes(8);
        /// <summary>How long a replacement may take to answer VNC before the old desktop is kept.</summary>
        internal TimeSpan ReplacementReadyBudget { get; set; } = TimeSpan.FromSeconds(60);

        private static string ShortID(string containerID) => containerID[..Math.Min(12, containerID.Length)];

        /// <summary>True for a desktop created before /project/.klive was covered: it still sees every
        /// peer's browser profile and runtime. One with an unfamiliar layout is left alone.</summary>
        internal static bool HasUncoveredMounts(ContainerInspectResponse inspect, string? agentID)
        {
            string profilePath = ContainerProfilePath(BrowserProfileHandoff.ProfileSegment(agentID));
            var binds = inspect.HostConfig?.Binds;
            bool Mounted(string path) => binds!.Any(b => b.EndsWith(":" + path, StringComparison.Ordinal));
            return binds != null && Mounted("/project") && Mounted("/agent-runtime") && !Mounted(profilePath)
                && inspect.Config?.Env?.Contains("OMNIPOTENT_BROWSER_PROFILE=" + profilePath) == true;
        }

        public Task<bool> HasUncoveredMountsAsync(DesktopContainerRecord record, CancellationToken ct = default) =>
            WithDeadlineAsync(async token =>
            {
                var docker = await GetClientAsync(token);
                return HasUncoveredMounts(await docker.Containers.InspectContainerAsync(record.ContainerID, token), record.AgentID);
            }, TimeSpan.FromSeconds(15), "a desktop mount check", ct);

        /// <summary>Saves a stopped desktop's own filesystem as an image and returns its tag. The desktop
        /// itself is not changed; a large one takes minutes.</summary>
        public async Task<string> SaveDesktopImageAsync(DesktopContainerRecord record, CancellationToken ct = default)
        {
            string image = $"{KeptImageRepository}:{ShortID(record.ContainerID)}";
            await DeleteKeptImageAsync(image); // left by an attempt that was given up on
            await WithDeadlineAsync(async token =>
            {
                // Its own client: the shared one gives up on any call after SlowestCall.
                var docker = clientInjected ? client! : DockerEngineConnection.CreateClient(dockerUri, SaveDesktopBudget);
                try
                {
                    await docker.Images.CommitContainerChangesAsync(new CommitContainerChangesParameters
                    {
                        ContainerID = record.ContainerID,
                        RepositoryName = KeptImageRepository,
                        Tag = ShortID(record.ContainerID),
                    }, token);
                }
                finally { if (!clientInjected) docker.Dispose(); }
                return true;
            }, SaveDesktopBudget, "saving a desktop's filesystem", ct);
            return image;
        }

        /// <summary>
        /// Rebuilds a stopped desktop from its saved filesystem with today's mounts, proves the rebuilt
        /// one serves its screen, puts it to sleep and hands it the old one's place in the registry. Only
        /// then is the old container removed. On any failure the old desktop is untouched and still the
        /// registered one. The caller keeps reconcile and other users of this desktop out meanwhile.
        /// </summary>
        public async Task<DesktopContainerRecord> ReplaceWithCoveredMountsAsync(DesktopContainerRecord record, string keptImage,
            string contextDir, CancellationToken ct = default)
        {
            var docker = await GetClientAsync(ct);
            string? replacementID = null;
            DesktopContainerRecord replacement;
            try
            {
                replacementID = await WithDeadlineAsync(async token =>
                {
                    await EnsureDesktopNetworkAsync(docker, token);
                    var old = await docker.Containers.InspectContainerAsync(record.ContainerID, token);
                    if (old.State?.Running == true) throw new InvalidOperationException("it is running again");
                    // The old configuration as a whole: environment, labels and host name stay the same.
                    var parameters = new CreateContainerParameters(old.Config)
                    {
                        Image = keptImage,
                        Name = $"demiurge-{record.StewardID[..Math.Min(8, record.StewardID.Length)]}-{(record.AgentID == null ? "shared" : record.AgentID[..Math.Min(8, record.AgentID.Length)])}-{Guid.NewGuid().ToString("N")[..6]}",
                        HostConfig = BuildDesktopHostConfig(record.StewardID, record.AgentID),
                        Labels = new Dictionary<string, string>(old.Config.Labels ?? new Dictionary<string, string>())
                        {
                            [ContainerLabels.Replaces] = record.ContainerID,
                        },
                    };
                    return (await docker.Containers.CreateContainerAsync(parameters, token)).ID;
                }, TimeSpan.FromSeconds(45), "creating a replacement desktop", ct);

                // The saved filesystem holds the old container's credentials, which the new one's differ
                // from, and an entrypoint that may predate the VNC password.
                await DeliverComputerTokenAsync(replacementID, ct);
                string entrypoint = Path.Combine(contextDir, EntrypointFile);
                if (File.Exists(entrypoint))
                    await WriteContainerFilesAsync(replacementID, HelperDirectory, new[] { (EntrypointFile, ReadContextFile(entrypoint), ExecutableFile) },
                        "entrypoint refresh", ct);

                await WithDeadlineAsync(async token =>
                {
                    await docker.Containers.StartContainerAsync(replacementID, new ContainerStartParameters(), token);
                    int port = await WaitForHostPortAsync(docker, replacementID, ScreenPortBudget, token)
                        ?? throw new InvalidOperationException($"the replacement exited ({await DescribeStateAsync(docker, replacementID, token)})");
                    while (!await AnswersVncAsync(port, token)) await Task.Delay(500, token);
                    return true;
                }, ReplacementReadyBudget, "bringing up a replacement desktop", ct);
                await WithDeadlineAsync(async token =>
                {
                    await docker.Containers.StopContainerAsync(replacementID, new ContainerStopParameters { WaitBeforeKillSeconds = 15 }, token);
                    return true;
                }, TimeSpan.FromSeconds(30), "putting a replacement desktop to sleep", ct);

                replacement = new DesktopContainerRecord
                {
                    ContainerID = replacementID,
                    StewardID = record.StewardID,
                    AgentID = record.AgentID,
                    Width = record.Width,
                    Height = record.Height,
                    CreatedAt = record.CreatedAt,
                    LastUsedAt = record.LastUsedAt,
                    ImageContextHash = record.ImageContextHash,
                    Suspended = true,
                };
                // The old desktop may have been woken outside this manager's gates while its copy was made.
                await WithDeadlineAsync(async token =>
                {
                    if ((await docker.Containers.InspectContainerAsync(record.ContainerID, token)).State?.Running == true)
                        throw new InvalidOperationException("it is running again");
                    return true;
                }, TimeSpan.FromSeconds(15), "checking the desktop being replaced", ct);
                ct.ThrowIfCancellationRequested();
                SecretEchoScrubber.CarryOver(record.ContainerID, replacementID);
                if (!registry.Replace(record.ContainerID, replacement))
                    throw new InvalidOperationException("the desktop was retired meanwhile");
            }
            catch
            {
                // Reconcile removes what this cannot: the replacement is labelled and not registered.
                if (replacementID != null)
                    try { await docker.Containers.RemoveContainerAsync(replacementID, new ContainerRemoveParameters { Force = true }, CancellationToken.None); }
                    catch (Exception ex) { log($"Could not remove the unused replacement desktop {ShortID(replacementID)}: {ex.Message}"); }
                throw;
            }

            log($"Desktop {ShortID(record.ContainerID)} ({record.StewardID}/{record.AgentID ?? "shared"}) was rebuilt as {ShortID(replacement.ContainerID)} with its own files and apps; it no longer sees other agents' browser profiles.");
            try { await StopContainerAsync(record.ContainerID, CancellationToken.None); }
            catch (Exception ex) { log($"Could not remove the replaced desktop {ShortID(record.ContainerID)} yet; the next reconcile does: {ex.Message}"); }
            return replacement;
        }

        /// <summary>Whether a VNC server greets on the port. A bare connect proves nothing: Docker's port
        /// proxy accepts before anything listens inside.</summary>
        private async Task<bool> AnswersVncAsync(int port, CancellationToken ct)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(daemonHost, port, attempt.Token);
                byte[] greeting = new byte[4];
                await tcp.GetStream().ReadExactlyAsync(greeting, attempt.Token);
                return greeting.AsSpan().SequenceEqual("RFB "u8);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }

        /// <summary>Best effort, never forced: Docker refuses while a container still uses the image, and
        /// <see cref="ReapOrphansAsync"/> comes back for one that stayed.</summary>
        public async Task DeleteKeptImageAsync(string image)
        {
            if (!image.StartsWith(KeptImageRepository + ":", StringComparison.Ordinal)) return;
            try
            {
                await WithDeadlineAsync(async token =>
                {
                    var docker = await GetClientAsync(token);
                    await docker.Images.DeleteImageAsync(image, new ImageDeleteParameters(), token);
                    return true;
                }, TimeSpan.FromSeconds(30), "removing a saved desktop image", CancellationToken.None);
            }
            catch (DockerImageNotFoundException) { }
            catch (Exception ex) { log($"Saved desktop image {image} was not removed: {ex.Message}"); }
        }

        /// <summary>Saved images whose desktop is gone: nothing else would ever free their disk.</summary>
        private async Task ReapKeptImagesAsync(IEnumerable<ContainerListResponse> containers, DateTime cutoff, CancellationToken ct)
        {
            try
            {
                var used = containers.Select(c => c.Image).ToHashSet(StringComparer.Ordinal);
                var docker = await GetClientAsync(ct);
                foreach (var image in await docker.Images.ListImagesAsync(new ImagesListParameters(), ct))
                    foreach (string tag in image.RepoTags ?? new List<string>())
                        if (tag.StartsWith(KeptImageRepository + ":", StringComparison.Ordinal) && !used.Contains(tag) && image.Created < cutoff)
                            await DeleteKeptImageAsync(tag);
                // The image a rebuild replaced keeps its gigabytes without a name, once no computer uses it.
                var inUse = containers.Select(c => c.ImageID).ToHashSet(StringComparer.Ordinal);
                foreach (var image in await docker.Images.ListImagesAsync(new ImagesListParameters(), ct))
                {
                    if (image.RepoTags != null && image.RepoTags.Any(tag => tag != "<none>:<none>")) continue;
                    if (!ContainerLabels.TryGet(image.Labels, ContextHashLabel, out _) || inUse.Contains(image.ID) || image.Created >= cutoff) continue;
                    try
                    {
                        await docker.Images.DeleteImageAsync(image.ID, new ImageDeleteParameters(), ct);
                        log("Removed a replaced desktop image that no computer uses.");
                    }
                    catch (DockerApiException ex) { log($"A replaced desktop image was not removed: {ex.Message}"); }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log($"Saved desktop images could not be checked: {ex.Message}"); }
        }

        /// <summary>
        /// A crash or a failed removal in <see cref="ReplaceWithCoveredMountsAsync"/> can leave both the
        /// old desktop and its replacement. The registered one is the one in use; with neither registered
        /// it is the one that ran last. The other is a stale copy: it is removed, and never adopted even
        /// if that fails, because adoption would let it displace the desktop with the newer files.
        /// </summary>
        private async Task<IList<ContainerListResponse>> SettleReplacementsAsync(DockerClient docker, IList<ContainerListResponse> live, CancellationToken ct)
        {
            var stale = new HashSet<string>(StringComparer.Ordinal);
            var tracked = registry.All().Select(r => r.ContainerID).ToHashSet(StringComparer.Ordinal);
            foreach (var replacement in live)
            {
                if (replacement.Labels == null || !replacement.Labels.TryGetValue(ContainerLabels.Replaces, out string? oldID)
                    || !live.Any(c => c.ID == oldID)) continue;
                string loser;
                if (tracked.Contains(replacement.ID)) loser = oldID;
                else if (tracked.Contains(oldID)) loser = replacement.ID;
                else
                {
                    string replacementRan = (await docker.Containers.InspectContainerAsync(replacement.ID, ct)).State?.StartedAt ?? "";
                    string oldRan = (await docker.Containers.InspectContainerAsync(oldID, ct)).State?.StartedAt ?? "";
                    loser = string.CompareOrdinal(replacementRan, oldRan) > 0 ? oldID : replacement.ID;
                }
                stale.Add(loser);
                try { await StopContainerAsync(loser, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { log($"Reconcile: failed to remove the stale desktop copy {ShortID(loser)}: {ex.Message}"); }
            }
            return stale.Count == 0 ? live : live.Where(c => !stale.Contains(c.ID)).ToList();
        }

        /// <summary>Stops and removes a container and forgets it in the registry.</summary>
        public async Task StopContainerAsync(string containerID, CancellationToken ct = default)
        {
            var docker = await GetClientAsync();
            try { await docker.Containers.StopContainerAsync(containerID, new ContainerStopParameters { WaitBeforeKillSeconds = 15 }, ct); }
            catch (DockerContainerNotFoundException) { }
            try { await docker.Containers.RemoveContainerAsync(containerID, new ContainerRemoveParameters { Force = true }, ct); }
            catch (DockerContainerNotFoundException) { }
            registry.Remove(containerID);
            log($"Stopped and removed desktop container {containerID[..Math.Min(12, containerID.Length)]}.");
        }

        /// <summary>
        /// Safety-net reap of desktop containers Docker still runs but the registry has no record
        /// for — orphans left by a create that failed after start, a registry reset/corruption, or
        /// any other drift. Containers from before 23 Dec 2026 carry restart=unless-stopped, so an untracked one
        /// would otherwise run (holding ~2 GB) forever, invisible to the registry-driven reap.
        /// Only containers older than <paramref name="minAge"/> are removed, so a container that is
        /// mid-provision (started, not yet in the registry) is never killed out from under itself.
        /// Returns the number reaped.
        /// </summary>
        public async Task<int> ReapOrphansAsync(TimeSpan minAge, CancellationToken ct = default)
        {
            IList<ContainerListResponse> live;
            try { live = await ListRunningAsync(ct); }
            catch (Exception ex)
            {
                log($"ContainerOrchestrator: Docker unreachable during orphan reap ({ex.Message}).");
                return 0;
            }

            var tracked = new HashSet<string>(registry.All().Select(r => r.ContainerID), StringComparer.Ordinal);
            var cutoff = DateTime.UtcNow - minAge;
            int reaped = 0;
            foreach (var c in live)
            {
                if (tracked.Contains(c.ID)) continue;
                if (c.Created > cutoff) continue; // too young — may be an in-flight provision
                try
                {
                    await StopContainerAsync(c.ID, ct);
                    reaped++;
                    log($"Reaped orphaned desktop container {c.ID[..Math.Min(12, c.ID.Length)]} (no registry record; created {c.Created:u}).");
                }
                catch (Exception ex) { log($"Failed to reap orphaned container {c.ID[..Math.Min(12, c.ID.Length)]}: {ex.Message}"); }
            }
            await ReapKeptImagesAsync(live, cutoff, ct);
            return reaped;
        }

        /// <summary>All live Docker containers carrying our owner label (current or pre-rename value).</summary>
        public async Task<IList<ContainerListResponse>> ListRunningAsync(CancellationToken ct = default)
        {
            return await WithDeadlineAsync(async token => await ListOwnedAsync(await GetClientAsync(token), token),
                LookupBudget, "the list of computers", ct);
        }

        /// <summary>Docker filters on one label value at a time, so filter on the key and keep both
        /// owner values; desktops created before the rename are still Demiurge's to manage.</summary>
        internal static async Task<IList<ContainerListResponse>> ListOwnedAsync(DockerClient docker, CancellationToken ct)
        {
            var all = await docker.Containers.ListContainersAsync(new ContainersListParameters
            {
                All = true,
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool> { [ContainerLabels.Owner] = true },
                },
            }, ct);
            return all.Where(c => ContainerLabels.IsOwnedByDemiurge(c.Labels)).ToList();
        }

        /// <summary>
        /// Reconciliation between the persisted registry and Docker reality. Docker containers
        /// carrying our ownership labels are adopted when their registry entry is missing;
        /// registry records whose container is gone are marked Lost (never silently dropped — the
        /// Commander should learn its desktop died). Running containers are re-inspected so a
        /// changed ephemeral port is picked up; stopped-but-present containers are recorded asleep.
        /// </summary>
        public async Task ReconcileAsync(CancellationToken ct = default, Func<DesktopContainerRecord, bool>? busy = null)
        {
            IList<ContainerListResponse> live;
            try { live = await ListRunningAsync(ct); }
            catch (Exception ex)
            {
                log($"ContainerOrchestrator: Docker unreachable during reconcile ({ex.Message}) — desktops unavailable until it returns.");
                throw; // A failed inventory must never authorize subsequent cleanup.
            }
            var docker = await GetClientAsync();

            // A desktop created before the data folder moved from SavedData/Projects still mounts a
            // path that no longer holds its volume. Replace it rather than adopt it: the next use
            // creates a fresh desktop on the moved volume (files, profiles and runtimes live there).
            if (!DemiurgeStorageMigration.UsingLegacyFolder)
            {
                var stale = live.Where(c => DemiurgeStorageMigration.MountsLegacyFolder(c.Mounts?.Select(m => m.Source))).ToList();
                foreach (var container in stale)
                {
                    try
                    {
                        await StopContainerAsync(container.ID, ct);
                        registry.Remove(container.ID);
                        log($"Reconcile: removed desktop {container.ID[..Math.Min(12, container.ID.Length)]}, which mounts the pre-rename SavedData/Projects folder; it is recreated on the moved volume on next use.");
                    }
                    catch (Exception ex) { log($"Reconcile: failed to remove pre-rename desktop {container.ID[..Math.Min(12, container.ID.Length)]}: {ex.Message}"); }
                }
                if (stale.Count > 0)
                {
                    var removed = stale.Select(c => c.ID).ToHashSet(StringComparer.Ordinal);
                    live = live.Where(c => !removed.Contains(c.ID)).ToList();
                }
            }
            live = await SettleReplacementsAsync(docker, live, ct);
            var liveByID = live.ToDictionary(c => c.ID, c => c);

            // The registry is a cache of discoverability, not the authority for whether a desktop
            // exists. A surviving labelled Docker container may still be in active use by an agent
            // even if a prior registry write/load was interrupted. Adopt it before the UI snapshots
            // the registry (and before the orphan reaper can mistake it for garbage).
            var trackedIDs = new HashSet<string>(registry.All().Select(r => r.ContainerID), StringComparer.Ordinal);
            foreach (var summary in live.Where(c => !trackedIDs.Contains(c.ID)))
            {
                if (summary.Labels == null
                    || !ContainerLabels.TryGet(summary.Labels, ContainerLabels.StewardID, out string? stewardID)
                    || string.IsNullOrWhiteSpace(stewardID))
                {
                    log($"Reconcile: labelled desktop {summary.ID[..Math.Min(12, summary.ID.Length)]} has no Steward ID; leaving it untracked for orphan cleanup.");
                    continue;
                }

                // A stopped untracked desktop is adopted asleep, not started: its record (and with it
                // whether it was idle-suspended) is what went missing, and starting every one at once
                // would bypass admission. The normal resume path wakes it when an agent needs it.
                bool stopped = !string.Equals(summary.State, "running", StringComparison.OrdinalIgnoreCase);

                try
                {
                    var inspect = await docker.Containers.InspectContainerAsync(summary.ID, ct);
                    int? port = stopped ? 0 : ResolveHostPort(inspect);
                    if (!port.HasValue)
                    {
                        log($"Reconcile: surviving desktop {summary.ID[..Math.Min(12, summary.ID.Length)]} has no VNC host port yet; adoption deferred.");
                        continue;
                    }

                    summary.Labels.TryGetValue(ContainerLabels.AgentID, out string? agentID);
                    ContainerLabels.TryGet(summary.Labels, ContainerLabels.ContextHash, out string? contextHash);
                    int width = ReadDesktopDimension(summary.Labels, inspect.Config?.Env, ContainerLabels.Width, "DISPLAY_WIDTH", 1920);
                    int height = ReadDesktopDimension(summary.Labels, inspect.Config?.Env, ContainerLabels.Height, "DISPLAY_HEIGHT", 1080);
                    var adopted = new DesktopContainerRecord
                    {
                        ContainerID = summary.ID,
                        StewardID = stewardID,
                        AgentID = string.IsNullOrWhiteSpace(agentID) ? null : agentID,
                        VncHostPort = port.Value,
                        BrowserServiceHostPort = stopped ? 0 : ResolvePublishedPort(inspect, BrowserServiceContainerPort) ?? 0,
                        Width = width,
                        Height = height,
                        CreatedAt = summary.Created,
                        LastUsedAt = DateTime.UtcNow,
                        ImageContextHash = contextHash ?? "",
                        Suspended = stopped,
                    };
                    registry.Add(adopted);
                    trackedIDs.Add(summary.ID);
                    log($"Reconcile: adopted surviving desktop {summary.ID[..Math.Min(12, summary.ID.Length)]} for Steward {stewardID}{(adopted.AgentID == null ? " (shared)" : $" agent {adopted.AgentID}")}{(stopped ? " (stopped, kept asleep)" : "")}.");
                }
                catch (Exception ex) { log($"Reconcile: failed to adopt surviving desktop {summary.ID[..Math.Min(12, summary.ID.Length)]}: {ex.Message}"); }
            }

            foreach (var record in registry.All())
            {
                if (!liveByID.TryGetValue(record.ContainerID, out var summary))
                {
                    if (!record.Lost && await StillHoldsAsync(record, state => state == null))
                    {
                        record.Lost = true;
                        registry.Update(record);
                        log($"Reconcile: container {record.ContainerID[..12]} (Steward {record.StewardID}) is gone — marked lost.");
                    }
                    continue;
                }

                if (record.Suspended && !record.Lost) continue;
                if (IsStopped(summary.State))
                {
                    // It stopped with Docker or with Windows. It wakes on its next use; starting all of them
                    // here would load a host that has only just come back, past the memory it has.
                    if (record.Lost && HasOtherComputer(record) || !await StillHoldsAsync(record, IsStopped)) continue;
                    record.Suspended = true;
                    record.Lost = false;
                    registry.Update(record);
                    log($"Reconcile: {record.ContainerID[..12]} is stopped and stays asleep until it is used.");
                    continue;
                }

                try
                {
                    var inspect = await docker.Containers.InspectContainerAsync(record.ContainerID, ct);
                    await AlignLimitsAsync(docker, record.ContainerID, inspect, ct);
                    int? port = ResolveHostPort(inspect);
                    // Docker reassigns ephemeral published ports on restart, so both must be
                    // re-read together — a stale browser-service port silently sends every action
                    // back down the docker-exec path this service exists to avoid.
                    int browserPort = ResolvePublishedPort(inspect, BrowserServiceContainerPort) ?? 0;
                    if (port.HasValue && (port.Value != record.VncHostPort || record.Lost
                        || browserPort != record.BrowserServiceHostPort))
                    {
                        record.VncHostPort = port.Value;
                        record.BrowserServiceHostPort = browserPort;
                        record.Lost = false;
                        registry.Update(record);
                    }
                }
                catch (Exception ex) { log($"Reconcile: inspect failed for {record.ContainerID[..12]}: {ex.Message}"); }
            }

            // Enforce the one-container-per-owner invariant after reality has been reattached.
            // This also cleans up duplicate records left by a crash between replacement creation
            // and old-container removal.
            foreach (var group in registry.All().Where(r => !r.Lost)
                .GroupBy(r => r.StewardID + "\0" + (r.AgentID ?? "<shared>"), StringComparer.Ordinal))
            {
                var ordered = group.OrderByDescending(r => r.LastUsedAt).ThenByDescending(r => r.CreatedAt).ToList();
                foreach (var duplicate in ordered.Skip(1))
                {
                    try
                    {
                        await StopContainerAsync(duplicate.ContainerID, ct);
                        log($"Reconcile: removed duplicate desktop {duplicate.ContainerID[..12]} for Steward owner {group.Key.Replace("\0", "/")}.");
                    }
                    catch (Exception ex) { log($"Reconcile: failed to remove duplicate {duplicate.ContainerID[..12]}: {ex.Message}"); }
                }
            }
            log($"Container reconcile complete: {registry.All().Count(r => !r.Lost)} live desktop(s).");

            // The listing is older than a start that finished since; a computer in use must not be recorded asleep or gone.
            async Task<bool> StillHoldsAsync(DesktopContainerRecord record, Func<string?, bool> what)
            {
                if (busy?.Invoke(record) == true) return false;
                try { return what(await StateNowAsync(record.ContainerID, ct)) && busy?.Invoke(record) != true; }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log($"Reconcile: {ShortID(record.ContainerID)} could not be looked at again ({ex.Message}); its record stays as it is.");
                    return false;
                }
            }
        }

        /// <summary>
        /// Brings a desktop created under an older policy (2 GB, no reservation, started with Docker) onto
        /// the current one, so admission's arithmetic holds for the whole fleet and not just new machines.
        /// Best-effort: the kernel may refuse to lower a ceiling below current use, in which case
        /// the desktop keeps its old limit until it is next stopped.
        /// </summary>
        private async Task AlignLimitsAsync(DockerClient docker, string containerID,
            ContainerInspectResponse inspect, CancellationToken ct)
        {
            var host = inspect.HostConfig;
            if (host == null) return;
            long swap = DesktopCapacityPolicy.DesktopMemoryLimitBytes + DesktopCapacityPolicy.DesktopSwapAllowanceBytes;
            if ((host.RestartPolicy == null || host.RestartPolicy.Name is RestartPolicyKind.No or RestartPolicyKind.Undefined)
                && host.Memory == DesktopCapacityPolicy.DesktopMemoryLimitBytes
                && host.MemoryReservation == DesktopCapacityPolicy.DesktopMemoryReservationBytes
                && host.MemorySwap == swap)
                return;
            try
            {
                await docker.Containers.UpdateContainerAsync(containerID, new ContainerUpdateParameters
                {
                    Memory = DesktopCapacityPolicy.DesktopMemoryLimitBytes,
                    MemoryReservation = DesktopCapacityPolicy.DesktopMemoryReservationBytes,
                    MemorySwap = swap,
                    PidsLimit = DesktopCapacityPolicy.DesktopPidsLimit,
                    RestartPolicy = DesktopRestartPolicy,
                }, ct);
                log($"Desktop {containerID[..Math.Min(12, containerID.Length)]} moved onto the current memory ceilings and restart policy.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log($"Desktop {containerID[..Math.Min(12, containerID.Length)]} kept its previous memory ceiling ({ex.Message}).");
            }
        }

        /// <summary>
        /// Polls the container's inspect until Docker reports the ephemeral VNC host-port binding,
        /// working around the WSL2 backend race where StartContainerAsync returns early. Returns
        /// null if the binding does not appear within <paramref name="budget"/> (none looks once), or if the
        /// container exits first.
        /// </summary>
        private static async Task<int?> WaitForHostPortAsync(DockerClient docker, string containerID, TimeSpan budget, CancellationToken ct)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var inspect = await docker.Containers.InspectContainerAsync(containerID, ct);
                int? port = ResolveHostPort(inspect);
                if (port.HasValue) return port;

                // The entrypoint crashed and Docker isn't retrying it — no port is ever coming.
                if (inspect.State is { Running: false, Restarting: false })
                    return null;

                if (waited.Elapsed >= budget) return null;
                await Task.Delay(waited.Elapsed < TimeSpan.FromSeconds(5) ? 250 : 1000, ct);
            }
        }

        /// <summary>How a container that no longer runs ended ("exited, exit 1"), or null when it runs or
        /// Docker cannot say.</summary>
        internal async Task<string?> StoppedStateAsync(string containerID, CancellationToken ct)
        {
            try
            {
                return await WithDeadlineAsync(async token =>
                {
                    var docker = await GetClientAsync(token);
                    var state = (await docker.Containers.InspectContainerAsync(containerID, token)).State;
                    return state == null || state.Running || state.Restarting ? null : await DescribeStateAsync(docker, containerID, token);
                }, TimeSpan.FromSeconds(10), "a container's state", ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        }

        internal string ImageFor(string stewardID) => imageForSteward(stewardID);

        /// <summary>Best-effort container status string for diagnostics; never throws.</summary>
        private static async Task<string> DescribeStateAsync(DockerClient docker, string containerID, CancellationToken ct)
        {
            try
            {
                var s = (await docker.Containers.InspectContainerAsync(containerID, ct)).State;
                if (s == null) return "unknown";
                string status = s.Status ?? "unknown";
                return s.ExitCode != 0 ? $"{status}, exit {s.ExitCode}{(string.IsNullOrEmpty(s.Error) ? "" : $": {s.Error}")}" : status;
            }
            catch { return "uninspectable"; }
        }

        private static int? ResolveHostPort(ContainerInspectResponse inspect)
            => ResolvePublishedPort(inspect, VncContainerPort);

        private static int? ResolvePublishedPort(ContainerInspectResponse inspect, int containerPort)
        {
            if (inspect.NetworkSettings?.Ports != null &&
                inspect.NetworkSettings.Ports.TryGetValue($"{containerPort}/tcp", out var bindings) &&
                bindings is { Count: > 0 } &&
                int.TryParse(bindings[0].HostPort, out int port))
                return port;
            return null;
        }

        private static int ReadDesktopDimension(IDictionary<string, string> labels, IList<string>? env,
            string labelName, string envName, int fallback)
        {
            if (labels.TryGetValue(labelName, out string? labelled)
                && int.TryParse(labelled, out int labelValue) && labelValue > 0)
                return labelValue;
            string prefix = envName + "=";
            string? envValue = env?.FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
            return envValue != null && int.TryParse(envValue[prefix.Length..], out int parsed) && parsed > 0
                ? parsed
                : fallback;
        }
    }
}
