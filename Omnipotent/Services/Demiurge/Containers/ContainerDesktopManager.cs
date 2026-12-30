using Omnipotent.Data_Handling;
using System.Collections.Concurrent;
using System.Runtime.Versioning;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// The platform's desktop subsystem: owns the orchestrator, the registry, the per-container
    /// VNC transport pool, and the shared-desktop input lock. Implements both allocation
    /// mechanics the Commander can choose between (§4) — per-agent containers and one shared
    /// Steward desktop with an input lock. Docker being unreachable is non-fatal: desktop
    /// operations surface a clear error while non-desktop preparation can continue.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public partial class ContainerDesktopManager
    {
        private readonly ContainerRegistry registry;
        private readonly ContainerOrchestrator orchestrator;
        private readonly InputLockCoordinator inputLock = new();
        private readonly Action<string> log;

        // One transport per container ID, lazily connected.
        private readonly ConcurrentDictionary<string, VncTransport> transports = new(StringComparer.Ordinal);
        // Captures and input must observe one coherent desktop state.  VncTransport serialises
        // socket writes, but this gate serialises the whole observe → act → settle transaction.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> actionGates = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> provisioningGates = new(StringComparer.Ordinal);
        // A session handoff touches two persistent Chromium profiles. Keep competing handoffs for
        // one Steward serial so an agent cannot copy half of A while another replaces A from B.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> browserSessionHandoffGates = new(StringComparer.Ordinal);
        // Startup, Steward resume, and the desktop-list route can all request reconciliation at
        // once. Docker reconciliation mutates the persisted registry, so keep it single-flight.
        private readonly SemaphoreSlim reconcileGate = new(1, 1);
        // Admission is a check-then-start; hold it across the start so two concurrent requests
        // cannot both see the last free slot. Evictions only ever TRY other owners' gates.
        private readonly SemaphoreSlim admissionGate = new(1, 1);
        // Klives watching or driving a desktop from the website counts as use.
        private readonly ConcurrentDictionary<string, DateTime> lastViewedUtc = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ComputerScreen> screens = new(StringComparer.Ordinal);
        // Which agent has which computer, and who waits for one.
        private readonly ComputerSlots slots;
        private readonly LastPictures pictures;
        private int takingPictures;
        private readonly string vncHost;
        private long daemonMemoryTotalBytes;
        private DateTime daemonMemorySampledUtc = DateTime.MinValue;
        private System.Threading.Timer? supervisionTimer;
        private int supervising;
        private readonly CancellationTokenSource supervisionLifetime = new();
        // Docker was away, so what runs and on which ports has to be read again.
        private volatile bool reattachNeeded;
        private volatile bool reconciledOnce;
        /// <summary>Whether the registry has been matched with Docker in full since this manager was made, by
        /// whichever path came first. Stays true through a later Docker outage: from then on the list is shown
        /// as last known, not waited for. Nothing may be deleted on the strength of it.</summary>
        internal bool ReconciledOnce => reconciledOnce;
        private DateTime? lastSupervisionUtc;
        private DateTime memoryReleasedUtc = DateTime.MinValue;
        internal bool KeepsImage { get; set; } // not over a test's stand-in for Docker
        private int keepingImage;
        private DateTime imageNextTryUtc = DateTime.MinValue;

        /// <summary>Desktops unused this long are stopped in place (0 disables). Set from host settings.</summary>
        public TimeSpan IdleSuspendAfter { get; set; } = DesktopCapacityPolicy.DefaultIdleSuspendAfter;

        /// <summary>Where start-up times are kept; null keeps none.</summary>
        internal StewardTimingLog? Timings { get; set; }
        internal const string AlreadyRunning = "already running";

        public ContainerRegistry Registry => registry;
        public ContainerOrchestrator Orchestrator => orchestrator;
        public InputLockCoordinator InputLock => inputLock;
        /// <summary>Raised when desktop discoverability changes so Steward clients can refresh.</summary>
        public event Action<DesktopContainerRecord, string>? DesktopChanged;
        /// <summary>Tells a person that the computer host needs them, and when it is back after that. False when
        /// it did not arrive.</summary>
        internal Func<string, Task<bool>>? HostNotice { get; set; }

        public ContainerDesktopManager(
            Action<string> log,
            Func<string, string> imageForSteward,
            string dockerUri,
            string vncHost = "127.0.0.1")
        {
            this.log = log ?? (_ => { });
            this.vncHost = vncHost;
            slots = new ComputerSlots(DateTime.UtcNow);
            registry = new ContainerRegistry(log);
            pictures = new LastPictures(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeScreensDirectory), this.log);
            orchestrator = new ContainerOrchestrator(registry, log, imageForSteward, dockerUri, vncHost);
            orchestrator.BrowserStarted += (containerID, took, error) =>
            {
                var record = registry.All().FirstOrDefault(r => r.ContainerID == containerID);
                Timings?.Record(new StewardTiming
                {
                    Kind = StewardTimingKinds.BrowserStart, Case = "opened", StewardID = record?.StewardID ?? "", AgentID = record?.AgentID,
                    StartedAt = DateTime.UtcNow - took, TotalMs = Math.Round(took.TotalMilliseconds, 1), Ok = error == null, Error = error,
                });
            };
            KeepsImage = true;
            orchestrator.ScriptsDirectory = ResolveBuildContextDirectory();
            bootstrapper = RecoveryOf(null);
            // A browser-service rejection now degrades to docker exec instead of failing the action;
            // this is where the harness/service disagreement still gets reported.
            BrowserServiceClient.Diagnostics = this.log;
            ComputerDaemonClient.Diagnostics = this.log;
        }

        /// <summary>Test seam: a manager over a given registry and orchestrator.</summary>
        internal ContainerDesktopManager(ContainerRegistry registry, ContainerOrchestrator orchestrator, IDockerHost? host = null,
            string? picturesDirectory = null, ComputerSlots.Times? times = null, Action<string>? log = null)
        {
            this.log = log ??= _ => { };
            slots = new ComputerSlots(DateTime.UtcNow, times);
            pictures = new LastPictures(picturesDirectory, log);
            vncHost = "127.0.0.1";
            this.registry = registry;
            this.orchestrator = orchestrator;
            bootstrapper = RecoveryOf(host);
        }

        private ContainerDependencyBootstrapper RecoveryOf(IDockerHost? host)
        {
            var recovery = new ContainerDependencyBootstrapper(log, host) { ComputersAnswer = AnyComputerAnswersAsync };
            recovery.AttentionNeeded = text => HostNotice?.Invoke(text) ?? Task.FromResult(false);
            recovery.Recovered += (outage, wasAsked) =>
            {
                if (wasAsked) _ = HostNotice?.Invoke("Agent computers are back. Docker had been down for " +
                    (outage.TotalHours >= 2 ? $"{outage.TotalHours:0} hours." : $"{outage.TotalMinutes:0} minutes."));
                reattachNeeded = true;
                // A build that Docker going down cut off is not one that failed.
                imageNextTryUtc = DateTime.MinValue;
                imageCheckedUtc.Clear();
                orchestrator.ForgetFailedBuilds();
                _ = SuperviseOnceAsync(); // not at the next minute: agents are waiting
            };
            return recovery;
        }

        /// <summary>Boot reconciliation — reattach to surviving containers (§9 restart/redeploy).</summary>
        public async Task ReconcileAsync(CancellationToken ct = default)
        {
            await reconcileGate.WaitAsync(ct);
            try
            {
                var before = registry.All()
                    .GroupBy(r => r.ContainerID, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (g.Last().Lost, g.Last().Suspended, g.Last().VncHostPort), StringComparer.Ordinal);
                await orchestrator.ReconcileAsync(ct, SomeoneIsWorkingOn);
                // Docker may assign a new ephemeral host port when a stopped container restarts.
                // Never leave the pooled VNC client dialing its persisted, now-stale endpoint.
                var records = registry.All()
                    .GroupBy(r => r.ContainerID, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
                foreach (var pair in transports.ToArray())
                {
                    if (!records.TryGetValue(pair.Key, out var record) || record.Lost || record.Suspended || pair.Value.Port != record.VncHostPort)
                        if (transports.TryRemove(new KeyValuePair<string, VncTransport>(pair.Key, pair.Value))) pair.Value.Dispose();
                }
                foreach (var record in records.Values)
                {
                    if (!before.TryGetValue(record.ContainerID, out var prior))
                        NotifyDesktopChanged(record, "discovered");
                    else if (prior.Lost != record.Lost || prior.Suspended != record.Suspended || prior.VncHostPort != record.VncHostPort)
                        NotifyDesktopChanged(record, record.Lost ? "unavailable" : record.Suspended ? "suspended" : "restored");
                }
                reattachNeeded = false;
                reconciledOnce = true;
            }
            catch { reattachNeeded = true; throw; }
            finally { reconcileGate.Release(); }
        }

        /// <summary>Probes the Docker daemon; null when healthy, else a human-readable reason.</summary>
        public Task<string?> ProbeDaemonAsync(CancellationToken ct = default) => orchestrator.ProbeDaemonAsync(ct);

        private readonly ContainerDependencyBootstrapper bootstrapper;

        /// <summary>
        /// The computer host for the website, answered from what is already known. Asking Docker first made
        /// the page wait longest exactly when Docker was the thing in trouble.
        /// </summary>
        public async Task<object> GetHostHealthAsync(CancellationToken ct = default)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var parts = new List<string>();
            void Part(string name)
            {
                // The two waits for Docker below end after HealthWait; anything longer than that is worth a name.
                if (clock.Elapsed > HealthWait * 1.5) parts.Add($"{name} {clock.Elapsed.TotalSeconds:0.0} s");
                clock.Restart();
            }
            // Supervision looks every minute; an older answer means it is not running yet, or a long round of it is.
            if (bootstrapper.View.State == "up" && DateTime.UtcNow - orchestrator.AnsweredUtc > TimeSpan.FromSeconds(90))
                await Task.WhenAny(ShareForHealth(ref healthLook, "a look at Docker", LookAtDockerAsync), Task.Delay(HealthWait, ct));
            Part("the look at Docker");
            var recovery = bootstrapper.View;
            string? problem = recovery.State != "up" ? recovery.Doing : null;
            Part("the state of the repair");
            long memory = problem == null ? await DaemonMemoryForHealthAsync(ct) : Interlocked.Read(ref daemonMemoryTotalBytes);
            Part("Docker's memory");
            var all = registry.All();
            var live = all.Where(r => !r.Lost).ToList();
            var turns = slots.Snapshot(DateTime.UtcNow);
            Part("the list of computers");
            if (parts.Count > 0) log($"Computer host health was slow: {string.Join(", ", parts)}.");
            return new
            {
                endpoint = orchestrator.DockerUri,
                daemonProblem = problem,
                recoveryInProgress = bootstrapper.InProgress,
                recoveryStatus = bootstrapper.LastStatus,
                restartRequired = bootstrapper.RestartRequired,
                lastAttemptUtc = bootstrapper.LastAttemptUtc,
                diagnostics = bootstrapper.LastDiagnostics,
                lastSupervisionUtc,
                recovery,
                capacity = new
                {
                    daemonMemoryGB = Math.Round(memory / (1024.0 * 1024 * 1024), 1),
                    desktopMemoryLimitGB = Math.Round(DesktopCapacityPolicy.DesktopMemoryLimitBytes / (1024.0 * 1024 * 1024), 2),
                    maxRunningDesktops = DesktopCapacityPolicy.MaxRunningDesktops(memory),
                    running = live.Count(r => !r.Suspended),
                    stopped = live.Count(r => r.Suspended),
                    idleSuspendMinutes = IdleSuspendAfter.TotalMinutes,
                    turnMinutes = slots.Lengths.TurnLength.TotalMinutes,
                    held = turns.Held.Select(h => new { h.ContainerID, h.Since, h.EndsAt }).ToArray(),
                    line = turns.Line.Select(w => new { w.StewardID, w.AgentID, w.Since }).ToArray(),
                    sharing = Usage?.Days(7),
                },
                computers = all.Select(r => new
                {
                    r.ContainerID, r.StewardID, r.AgentID, r.Lost, r.Suspended, r.LastUsedAt,
                }).ToArray(),
            };
        }

        /// <summary>How long the health page waits for Docker before it answers with what is known.</summary>
        internal static readonly TimeSpan HealthWait = TimeSpan.FromSeconds(1);
        private readonly object healthGate = new();
        private Task? healthLook, healthMemory;

        /// <summary>
        /// Joins the look the health page already has under way, or starts one. It runs on the manager's lifetime,
        /// not the request's, so its answer is there for the next poll when this one does not wait for it.
        /// </summary>
        private Task ShareForHealth(ref Task? shared, string what, Func<CancellationToken, Task> look)
        {
            lock (healthGate)
            {
                if (shared is { IsCompleted: false }) return shared;
                var work = Omnipotent.Service_Manager.WorkMeter.Carry(async () =>
                {
                    var took = System.Diagnostics.Stopwatch.StartNew();
                    try { await look(supervisionLifetime.Token); }
                    catch (OperationCanceledException) when (SupervisionStopped) { }
                    catch (Exception ex) { log($"Computer host health: {what} failed: {ex.Message}"); }
                    if (took.Elapsed > HealthWait) log($"Computer host health: {what} took {took.Elapsed.TotalSeconds:0.0} s.");
                });
                // Nothing ambient (request trace, response-cache scope) may follow it past the response.
                using (ExecutionContext.SuppressFlow()) return shared = Task.Run(work);
            }
        }

        /// <summary>
        /// Docker's memory for display. Source of truth: Docker's own MemTotal. Only writer:
        /// <see cref="GetDaemonMemoryTotalAsync"/>, which keeps the last good value when a read fails. At most ten
        /// minutes old plus one refresh. Only the first read ever is waited for; 0 until it is there.
        /// </summary>
        private async Task<long> DaemonMemoryForHealthAsync(CancellationToken ct)
        {
            long known = Interlocked.Read(ref daemonMemoryTotalBytes);
            if (known > 0 && DateTime.UtcNow - daemonMemorySampledUtc < TimeSpan.FromMinutes(10)) return known;
            var read = ShareForHealth(ref healthMemory, "asking Docker for its memory", GetDaemonMemoryTotalAsync);
            if (known > 0) return known;
            await Task.WhenAny(read, Task.Delay(HealthWait, ct));
            return Interlocked.Read(ref daemonMemoryTotalBytes);
        }

        internal DockerRecoveryView Recovery => bootstrapper.View;

        /// <summary>"Try now" on the website: brings Docker back without waiting for the next planned try.</summary>
        public Task<string> RecoverHostAsync(CancellationToken ct = default) => 
            bootstrapper.TryNowAsync(orchestrator.ProbeEngineAsync, ct, orchestrator.DockerUri);

        /// <summary>Whether the control program in any running computer answers, which needs no Docker.</summary>
        private async Task<bool> AnyComputerAnswersAsync(CancellationToken ct)
        {
            var awake = registry.All().Where(r => !r.Lost && !r.Suspended && r.BrowserServiceHostPort > 0).ToList();
            var answers = await Task.WhenAll(awake.Select(r => orchestrator.DaemonFor(r.ContainerID).HealthAsync(ct, fresh: true)));
            return answers.Any(health => health != null);
        }

        private async Task<long> GetDaemonMemoryTotalAsync(CancellationToken ct)
        {
            if (MemoryForSlots is { } fixedAmount) return fixedAmount;
            long cached = Interlocked.Read(ref daemonMemoryTotalBytes);
            if (cached > 0 && DateTime.UtcNow - daemonMemorySampledUtc < TimeSpan.FromMinutes(10)) return cached;
            long total = await orchestrator.GetDaemonMemoryTotalAsync(ct);
            if (total > 0)
            {
                Interlocked.Exchange(ref daemonMemoryTotalBytes, total);
                daemonMemorySampledUtc = DateTime.UtcNow;
                return total;
            }
            return cached;
        }

        /// <summary>
        /// Continuous supervision. Recovery used to run only when an agent's tool happened to fail
        /// or at Omnipotent start, so a daemon that died overnight stayed dead until something
        /// tripped over it — and nothing ever stopped an idle desktop. Every minute this looks at the
        /// daemon (and has it brought back when it is down), matches the records with what really runs,
        /// and stops desktops that have been idle long enough to release their RAM.
        /// </summary>
        public void StartSupervision(TimeSpan? firstRun = null)
        {
            lock (supervisionLifetime)
            {
                if (SupervisionStopped) return;
                supervisionTimer ??= new System.Threading.Timer(_ => _ = SuperviseOnceAsync(), null,
                    firstRun ?? TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1));
            }
        }

        /// <summary>True once <see cref="StopSupervision"/> ran: another manager owns the desktops now.</summary>
        internal bool SupervisionStopped => supervisionLifetime.IsCancellationRequested;

        /// <summary>
        /// Ends supervision for good at a service stop or restart, cancelling a tick in progress. A
        /// restart builds a new manager with its own registry and gates; a supervisor left behind on the
        /// old ones suspended or rebuilt desktops the new manager's agents were using. Desktops keep
        /// running and open transports stay usable.
        /// </summary>
        public void StopSupervision()
        {
            lock (supervisionLifetime)
            {
                supervisionTimer?.Dispose();
                supervisionTimer = null;
                supervisionLifetime.Cancel();
                bootstrapper.Stop();
            }
        }

        /// <summary>Waits for a running supervision tick to end; false when it is still going after <paramref name="limit"/>.</summary>
        internal async Task<bool> WaitForSupervisionTickAsync(TimeSpan limit)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref supervising) != 0)
            {
                if (waited.Elapsed >= limit) return false;
                await Task.Delay(50);
            }
            return true;
        }

        internal async Task SuperviseOnceAsync()
        {
            if (Interlocked.Exchange(ref supervising, 1) == 1) return; // a slow tick is still running
            try
            {
                if (SupervisionStopped) return; // a timer callback already on its way when it was stopped
                lastSupervisionUtc = DateTime.UtcNow;
                _ = TakePicturesAsync(supervisionLifetime.Token); // needs no Docker, and nothing here waits for it
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(supervisionLifetime.Token);
                cts.CancelAfter(TimeSpan.FromMinutes(15));
                // Recovery runs by itself; this only makes sure one is under way when it is needed.
                if (!await bootstrapper.EnsureDaemonAsync(orchestrator.ProbeEngineAsync, cts.Token, orchestrator.DockerUri, wait: TimeSpan.Zero))
                {
                    reattachNeeded = true;
                    return;
                }
                KeepImageCurrent();
                if (reattachNeeded)
                {
                    log("Desktop supervisor: Docker answers again — reattaching desktops.");
                    await ReconcileAsync(cts.Token);
                }
                else await MatchRecordsAsync(cts.Token);
                await GetDaemonMemoryTotalAsync(cts.Token);
                await SuspendIdleDesktopsAsync(cts.Token);
                await CoverOneSleepingDesktopAsync(cts.Token);
                await ReleaseUnusedMemoryAsync(cts.Token);
            }
            catch (OperationCanceledException) when (SupervisionStopped) { }
            catch (Exception ex) { log($"Desktop supervisor tick failed: {ex.Message}"); }
            finally { Interlocked.Exchange(ref supervising, 0); }
        }

        /// <summary>
        /// Keeps a picture of every running computer that is at most about a minute old, for whoever opens it
        /// next. Asked from the control program inside: about 30 KB and a few hundredths of a second, where a
        /// picture over VNC moves 8 MB. A computer whose agent has just looked at its screen is left alone.
        /// </summary>
        internal async Task TakePicturesAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref takingPictures, 1) == 1) return;
            try
            {
                await Task.WhenAll(registry.All().Where(r => !r.Lost && !r.Suspended).Select(async record =>
                {
                    if (pictures.Of(record.ContainerID) is { } last && DateTime.UtcNow - last.TakenAt < TimeSpan.FromSeconds(45)) return;
                    if (await DaemonFor(record.ContainerID).CaptureJpegAsync(quality: 60, maxWidth: 1280, ct) is { } shot)
                        pictures.Keep(record.ContainerID, shot.Jpeg);
                }));
                var existing = registry.All().Select(r => r.ContainerID).ToHashSet(StringComparer.Ordinal);
                pictures.Save(existing);
                foreach (string gone in screens.Keys.Where(id => !existing.Contains(id)).ToList()) screens.TryRemove(gone, out _);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { log($"Taking pictures of the computers failed: {ex.Message}"); }
            finally { Interlocked.Exchange(ref takingPictures, 0); }
        }

        /// <summary>A computer's screen for the live view, or null for one that is unknown or retired.</summary>
        internal IScreenSource? ScreenOf(string containerID)
        {
            if (registry.All().All(r => r.ContainerID != containerID || r.Lost)) return null;
            return screens.GetOrAdd(containerID, id => new ComputerScreen(id, registry, pictures, GetTransport,
                known => transports.TryGetValue(known, out var open) ? open : null, DaemonFor));
        }

        /// <summary>Builds a missing or outdated image without anything waiting for it. A build that failed
        /// used to end the whole tick, so an engine that was back never got its computers back.</summary>
        private void KeepImageCurrent()
        {
            string image = StewardSettings.Defaults.DesktopImage;
            if (!KeepsImage || ImageIsCurrent(image) || DateTime.UtcNow < imageNextTryUtc
                || Interlocked.Exchange(ref keepingImage, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                string? problem = null;
                try { problem = await EnsureImageAsync(image, supervisionLifetime.Token); }
                catch (Exception ex) when (SupervisionStopped || ex is OperationCanceledException) { }
                catch (Exception ex) { problem = ex.Message; }
                if (problem != null)
                {
                    // One build after another kept Docker too busy to answer. An agent that needs the image still has it built at once.
                    imageNextTryUtc = DateTime.UtcNow.AddMinutes(20);
                    log($"Desktop image: {problem}");
                }
                Interlocked.Exchange(ref keepingImage, 0);
            });
        }

        /// <summary>Whether this computer is being made, woken or stopped right now.</summary>
        private bool SomeoneIsWorkingOn(DesktopContainerRecord record) =>
            provisioningGates.TryGetValue($"{record.StewardID}/{record.AgentID ?? "shared"}", out var gate) && gate.CurrentCount == 0
            || stopping.TryGetValue(record.ContainerID, out var since) && DateTime.UtcNow - since < StopSettles;

        /// <summary>Puts right what a record says about a computer when Docker says otherwise.</summary>
        internal async Task MatchRecordsAsync(CancellationToken ct)
        {
            await reconcileGate.WaitAsync(ct);
            try
            {
                var changes = await orchestrator.MatchRecordsAsync(SomeoneIsWorkingOn, ct);
                foreach (var (record, change) in changes)
                {
                    if (record.Suspended || record.Lost) ForgetTurn(record.ContainerID);
                    else if (transports.TryRemove(record.ContainerID, out var stale)) stale.Dispose();
                    NotifyDesktopChanged(record, change);
                }
            }
            finally { reconcileGate.Release(); }
        }

        /// <summary>
        /// Docker's Linux machine keeps files it has read in memory and does not hand that back to Windows
        /// by itself: 1.5 GB in use grew to 4.6 GB after reading 3 GB, and one request returned it in ten
        /// seconds. Asked for only while Windows is short of memory, since that is what starves Docker.
        /// </summary>
        private async Task ReleaseUnusedMemoryAsync(CancellationToken ct)
        {
            if (!ContainerDependencyBootstrapper.IsLocalDesktopEndpoint(orchestrator.DockerUri)) return;
            if (DateTime.UtcNow - memoryReleasedUtc < TimeSpan.FromMinutes(20)) return;
            bool anyAwake = registry.All().Any(r => !r.Lost && !r.Suspended);
            if (bootstrapper.FreeMemoryGB() is not { } before || before >= (anyAwake ? 1 : 2)) return;
            memoryReleasedUtc = DateTime.UtcNow;
            if (!await bootstrapper.ReleaseDockerMemoryAsync(ct)) return;
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            log($"Windows was short of memory ({before:0.0} GB free), so Docker gave back what it did not need: {bootstrapper.FreeMemoryGB():0.0} GB free now.");
        }

        /// <summary>Stops, in place, every desktop idle past <see cref="IdleSuspendAfter"/> that is
        /// not in use (no action in flight, no input lease, not being watched, CPU quiet).</summary>
        internal async Task<int> SuspendIdleDesktopsAsync(CancellationToken ct)
        {
            if (IdleSuspendAfter <= TimeSpan.Zero) return 0;
            int stopped = 0;
            var now = DateTime.UtcNow;
            foreach (var record in registry.All().Where(r => DesktopCapacityPolicy.IsIdle(r, now, IdleSuspendAfter)).ToList())
            {
                if (IsPinned(record) || slots.IsHeld(record.ContainerID, now) || BackgroundCommands?.Invoke(record.ContainerID).Count > 0) continue;
                double? cpu = await orchestrator.SampleCpuPercentAsync(record.ContainerID, ct);
                if (cpu == null || cpu >= DesktopCapacityPolicy.BusyCpuPercent) continue; // working, or unknown
                try
                {
                    if (await SuspendDesktopAsync(record.ContainerID, ct))
                    {
                        stopped++;
                        log($"Desktop {Short(record.ContainerID)} ({record.StewardID}/{record.AgentID ?? "shared"}) stopped after {(now - record.LastUsedAt).TotalMinutes:0} idle minutes to release its memory; it resumes on next use.");
                    }
                }
                catch (Exception ex) { log($"Idle desktop {Short(record.ContainerID)} could not be stopped: {ex.Message}"); }
            }
            return stopped;
        }

        // Per owner: the rebuild now running on its sleeping desktop, cancelled when someone wants it.
        private readonly ConcurrentDictionary<string, CancellationTokenSource> remounts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> remountNotBefore = new(StringComparer.Ordinal);

        /// <summary>
        /// Desktops created before /project/.klive was covered can read and rewrite every peer's browser
        /// profile and runtime, and mounts cannot change on an existing container. So while such a desktop
        /// sleeps, its filesystem is saved as an image and it is rebuilt from that with today's mounts,
        /// apps and home files included. One per call, only with a free slot to prove the rebuilt one
        /// starts. Nobody waits for it: an agent that wants the desktop cancels the work and gets the old
        /// one as before, and the next sleep tries again. Returns true when a desktop was rebuilt.
        /// </summary>
        internal async Task<bool> CoverOneSleepingDesktopAsync(CancellationToken ct)
        {
            foreach (var record in registry.All().Where(r => r.Suspended && !r.Lost).OrderByDescending(r => r.LastUsedAt).ToList())
            {
                if (remountNotBefore.TryGetValue(record.ContainerID, out var notBefore) && DateTime.UtcNow < notBefore) continue;
                if (IsPinned(record)) continue;
                string ownerKey = $"{record.StewardID}/{record.AgentID ?? "shared"}";
                var provisionGate = provisioningGates.GetOrAdd(ownerKey, _ => new SemaphoreSlim(1, 1));
                using var work = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // Announced before the gate is taken, so whoever finds the gate held can cancel this.
                if (!remounts.TryAdd(ownerKey, work)) continue;
                bool held = false;
                try
                {
                    held = await provisionGate.WaitAsync(0, ct);
                    if (!held || !record.Suspended) continue;
                    if (!await orchestrator.HasUncoveredMountsAsync(record, work.Token))
                    {
                        remountNotBefore[record.ContainerID] = DateTime.MaxValue;
                        continue;
                    }
                    if (!await HasFreeDesktopSlotAsync(work.Token)) return false;
                    await RebuildWithCoveredMountsAsync(record, work.Token);
                    return true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && work.IsCancellationRequested)
                {
                    log($"Desktop {Short(record.ContainerID)} was needed while it was being rebuilt with its own mounts; it resumes unchanged and is rebuilt when it next sleeps.");
                    return false;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    remountNotBefore[record.ContainerID] = DateTime.UtcNow.AddHours(6);
                    log($"Desktop {Short(record.ContainerID)} could not be rebuilt with its own mounts and stays as it was: {ex.Message}");
                    return false;
                }
                finally
                {
                    if (held) try { provisionGate.Release(); } catch (ObjectDisposedException) { } // retired meanwhile
                    remounts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(ownerKey, work));
                }
            }
            return false;
        }

        private async Task RebuildWithCoveredMountsAsync(DesktopContainerRecord record, CancellationToken ct)
        {
            string image = $"{ContainerOrchestrator.KeptImageRepository}:{Short(record.ContainerID)}";
            DesktopContainerRecord replacement;
            try
            {
                image = await orchestrator.SaveDesktopImageAsync(record, ct);
                // The trial start is a running desktop like any other, and reconcile must not see the
                // half-made pair.
                await admissionGate.WaitAsync(ct);
                try
                {
                    if (!await HasFreeDesktopSlotAsync(ct)) throw new InvalidOperationException("no free desktop slot to start the rebuilt one in");
                    await reconcileGate.WaitAsync(ct);
                    try { replacement = await orchestrator.ReplaceWithCoveredMountsAsync(record, image, ResolveBuildContextDirectory(), ct); }
                    finally { reconcileGate.Release(); }
                }
                finally { admissionGate.Release(); }
            }
            catch
            {
                await orchestrator.DeleteKeptImageAsync(image);
                throw;
            }
            remountNotBefore.TryRemove(record.ContainerID, out _);
            if (transports.TryRemove(record.ContainerID, out var transport)) transport.Dispose();
            actionGates.TryRemove(record.ContainerID, out _);
            NotifyDesktopChanged(replacement, "replaced");
        }

        private async Task<bool> HasFreeDesktopSlotAsync(CancellationToken ct)
        {
            long memory = await GetDaemonMemoryTotalAsync(ct);
            return memory > 0 && registry.All().Count(r => !r.Lost && !r.Suspended) < DesktopCapacityPolicy.MaxRunningDesktops(memory);
        }

        /// <summary>Takes an owner's provisioning gate for someone who wants the desktop now, cancelling
        /// a rebuild that holds it.</summary>
        private async Task WaitForProvisioningAsync(string ownerKey, SemaphoreSlim provisionGate, CancellationToken ct)
        {
            if (await provisionGate.WaitAsync(0, ct)) return;
            if (remounts.TryGetValue(ownerKey, out var rebuild))
                try { rebuild.Cancel(); } catch (ObjectDisposedException) { }
            await provisionGate.WaitAsync(ct);
        }

        /// <summary>Records that Klives is watching or driving a desktop, so it is never stopped under him.</summary>
        public void MarkViewed(string containerID)
        {
            if (!string.IsNullOrEmpty(containerID)) lastViewedUtc[containerID] = DateTime.UtcNow;
        }

        private bool IsPinned(DesktopContainerRecord record) => IsInAction(record) || KlivesWatches(record);

        private bool KlivesWatches(DesktopContainerRecord record) =>
            lastViewedUtc.TryGetValue(record.ContainerID, out var viewed) && DateTime.UtcNow - viewed < TimeSpan.FromMinutes(5);

        /// <summary>Something is being done on it at this very moment, by an agent or by Klives.</summary>
        private bool IsInAction(DesktopContainerRecord record)
        {
            if (actionGates.TryGetValue(record.ContainerID, out var gate) && gate.CurrentCount == 0) return true;
            if (inputLock.CurrentHolder(record.ContainerID) != null || DesktopTurns.KlivesControls(record.ContainerID)) return true;
            return provisioningGates.TryGetValue(OwnerKey(record), out var provisioning) && provisioning.CurrentCount == 0;
        }

        private static string OwnerKey(DesktopContainerRecord record) => $"{record.StewardID}/{record.AgentID ?? "shared"}";

        private static string Short(string containerID) => containerID[..Math.Min(12, containerID.Length)];

        /// <summary>One-line remedy shown to the agent/logs when the desktop layer is unusable.</summary>
        public string SetupHint =>
            $"Desktop control needs Docker running on the host ({orchestrator.DockerUri}) and the desktop image built. " +
            $"Auto-setup state: {bootstrapper.LastStatus} " +
            "Website work must wait for this repair; scripts may continue only for non-browser preparation or diagnostics.";

        /// <summary>Longest an answer from Docker is taken as still true, for calls made one after another.</summary>
        private static readonly TimeSpan DockerAnswerHolds = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan ImageCheckHolds = TimeSpan.FromMinutes(10);
        private readonly ConcurrentDictionary<string, DateTime> imageCheckedUtc = new(StringComparer.OrdinalIgnoreCase);

        private bool ImageIsCurrent(string imageTag) =>
            imageCheckedUtc.TryGetValue(imageTag, out var at) && DateTime.UtcNow - at < ImageCheckHolds;

        /// <summary>One look at Docker, without waiting for its repair: null when it answers, else where that stands.</summary>
        public async Task<string?> LookAtDockerAsync(CancellationToken ct = default) =>
            await bootstrapper.EnsureDaemonAsync(orchestrator.ProbeEngineAsync, ct, orchestrator.DockerUri, wait: TimeSpan.Zero)
                ? null : bootstrapper.LastStatus;

        /// <summary>Null when Docker answers; otherwise its repair is under way and this says where it stands.</summary>
        public async Task<string?> EnsureDockerAsync(CancellationToken ct = default)
        {
            if (DateTime.UtcNow - orchestrator.AnsweredUtc < DockerAnswerHolds) return null;
            bool up = await bootstrapper.EnsureDaemonAsync(orchestrator.ProbeEngineAsync, ct, orchestrator.DockerUri);
            StewardTimingRun.Mark("docker start", ignoreBelowMs: 100);
            return up ? null : bootstrapper.LastStatus;
        }

        private async Task<string?> EnsureImageAsync(string imageTag, CancellationToken ct)
        {
            // Only the built-in tag is owned by the shipped Docker context. A Steward can point at
            // a custom image, but self-healing must never overwrite that tag with our base image.
            if (!string.Equals(imageTag, StewardSettings.Defaults.DesktopImage, StringComparison.OrdinalIgnoreCase))
                return await orchestrator.ImageExistsAsync(imageTag, ct) ? null
                    : $"custom desktop image '{imageTag}' is not present. Build/pull that image, or reset this Steward's DesktopImage to '{StewardSettings.Defaults.DesktopImage}' so Demiurge can self-heal it.";
            if (ImageIsCurrent(imageTag)) return null;
            string? problem = await orchestrator.EnsureImageBuiltAsync(imageTag, ResolveBuildContextDirectory(), "desktop.Dockerfile", ct);
            StewardTimingRun.Mark("desktop image");
            if (problem == null) imageCheckedUtc[imageTag] = DateTime.UtcNow;
            return problem;
        }

        /// <summary>
        /// Makes sure Docker runs and the desktop image exists, so that a computer can be made. Brings
        /// Docker back when it is down, waiting a bounded time for it. Returns null when ready, else where
        /// it stands in plain words.
        /// </summary>
        public async Task<string?> TryBootstrapAsync(string imageTag, CancellationToken ct = default) =>
            await EnsureDockerAsync(ct) ?? await EnsureImageAsync(imageTag, ct);

        /// <summary>
        /// What an agent's next action on its computer needs, and nothing more. A computer that is awake and
        /// answers needs neither Docker nor the image, so it goes on working while Docker is in trouble; a
        /// sleeping one needs Docker; only a new one needs the image too. Null when ready.
        /// </summary>
        public async Task<string?> PrepareAsync(Steward steward, string agentID, string imageTag, CancellationToken ct = default)
        {
            string? owner = steward.DesktopAllocation == DesktopAllocationMode.SharedDesktopWithInputLock ? null : agentID;
            var computer = registry.ForSteward(steward.StewardID).Where(r => r.AgentID == owner).MaxBy(r => r.LastUsedAt);
            if (computer == null) return await TryBootstrapAsync(imageTag, ct);
            if (!computer.Suspended && await orchestrator.DaemonFor(computer.ContainerID).HealthAsync(ct) != null) return null;
            if (await EnsureDockerAsync(ct) is { } problem) return problem;
            if (!computer.Suspended)
                // It may have stopped by itself. Its record then says so, and it is woken like any other.
                try { await MatchRecordsAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { log($"Computer {Short(computer.ContainerID)} could not be looked up: {ex.Message}"); }
            return null;
        }

        /// <summary>Finds the shipped context in a published build and, for developer/test runs,
        /// in the source tree. A candidate is accepted only when every Docker COPY dependency is
        /// present, preventing a partial output folder from shadowing the complete source context.</summary>
        internal static string ResolveBuildContextDirectory()
        {
            var candidates = new List<string>
            {
                Path.Combine(AppContext.BaseDirectory, "Services", "Demiurge", "Containers"),
                Path.Combine(Environment.CurrentDirectory, "Services", "Demiurge", "Containers"),
                Path.Combine(Environment.CurrentDirectory, "Omnipotent", "Services", "Demiurge", "Containers"),
            };
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                candidates.Add(Path.Combine(dir.FullName, "Services", "Demiurge", "Containers"));
                candidates.Add(Path.Combine(dir.FullName, "Omnipotent", "Services", "Demiurge", "Containers"));
            }

            return candidates.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(candidate =>
                       ContainerOrchestrator.DesktopBuildContextFiles.All(name => File.Exists(Path.Combine(candidate, name))))
                   ?? candidates[0];
        }

        // What a desktop MUST have before visual work is worth attempting: a display, a window manager
        // (focus, maximise, wmctrl), a frame the agent can see and a route for its input — VNC or the
        // in-container daemon, whichever answers. The XFCE panel and session make the desktop pleasant
        // for a human, but an agent can work without them, and the entrypoint restarts them within
        // seconds; failing readiness over them used to restart the whole container, killing the
        // browser and whatever the agent was halfway through.
        private static readonly string[] RequiredCapabilities = { "display", "window-manager", "frame", "input" };

        /// <summary>Components reported when down but never a reason to fail readiness or restart.</summary>
        private static readonly string[] AdvisoryCapabilities = { "desktop-shell", "panel" };

        // Chromium being installed only proves the image contains a binary. Browser work also
        // requires the visible process, its local CDP endpoint, and a tab the inspection helper
        // can actually query. Without this live probe, a detached launcher failure was reported
        // to agents as the misleading "Browser opened." success.
        private static readonly string[] RequiredBrowserCapabilities =
            { "browser-process", "browser-cdp", "browser-tabs" };

        // One shell probe of the baked stack. `set +e` so a missing tool yields "no", not a
        // non-zero exit that would mask the other answers.
        private const string ReadinessProbeScript =
            ContainerOrchestrator.AliveShellFunction +
            "set +e\n" +
            "echo \"display=$(xdpyinfo -display :1 >/dev/null 2>&1 && echo up || echo down)\"\n" +
            "echo \"desktop-shell=$(alive xfce4-session && alive xfdesktop && echo up || echo down)\"\n" +
            "echo \"panel=$(alive xfce4-panel && echo up || echo down)\"\n" +
            "echo \"window-manager=$(DISPLAY=:1 wmctrl -m >/dev/null 2>&1 && echo up || echo down)\"\n" +
            "echo \"xvfb=$(alive Xvfb && echo up || echo down)\"\n" +
            "echo \"x11vnc=$(alive x11vnc && echo up || echo down)\"\n" +
            "echo \"chromium=$(command -v chromium >/dev/null 2>&1 && echo yes || echo no)\"\n" +
            "echo \"firefox=$(command -v firefox >/dev/null 2>&1 && echo yes || echo no)\"\n" +
            "echo \"browser-inspect=$([ -f /usr/local/bin/browser-inspect.py ] && echo yes || echo no)\"\n" +
            "echo \"ffmpeg=$(command -v ffmpeg >/dev/null 2>&1 && echo yes || echo no)\"\n" +
            "echo \"image-version=$(sed -n 's/.*\\\"imageVersion\\\":\\\"\\([^\\\"]*\\)\\\".*/\\1/p' /etc/klive-desktop.json 2>/dev/null)\"\n";

        private const string BrowserReadinessProbeScript =
            ContainerOrchestrator.AliveShellFunction +
            "set +e\n" +
            "echo \"browser-process=$(alive chromium && echo up || echo down)\"\n" +
            "echo \"browser-cdp=$(python3 -c 'import urllib.request; urllib.request.urlopen(\\\"http://127.0.0.1:9222/json/version\\\", timeout=2).read(); print(\\\"up\\\")' 2>/dev/null || echo down)\"\n" +
            "echo \"browser-tabs=$(python3 /usr/local/bin/browser-inspect.py tabs 1 0 >/dev/null 2>&1 && echo up || echo down)\"\n" +
            "printf 'chromium-log='\n" +
            "tail -n 12 /tmp/chromium.log 2>/dev/null | tr '\\n' ' ' | cut -c 1-1200\n";

        /// <summary>
        /// Preflight a Steward's human-usable desktop: self-heal Docker and provision new computers, then
        /// probe the visible shell and framebuffer. Browser CDP is an optional inspection aid and
        /// is deliberately not part of this gate. The result's facts
        /// are recorded by the caller so later wakes start from known-good state instead of
        /// re-deriving the environment.
        /// </summary>
        public async Task<DesktopReadiness> EnsureDesktopReadyAsync(
            Steward steward, string agentID, string imageTag, CancellationToken ct = default)
        {
            using var run = Timings?.Begin(StewardTimingKinds.ComputerStart, steward.StewardID, agentID);
            try
            {
                var readiness = await EnsureDesktopReadyCoreAsync(steward, agentID, imageTag, ct);
                if (run != null) run.Case ??= readiness.Ok ? AlreadyRunning : "not started";
                if (readiness.Ok || !ct.IsCancellationRequested) // a pause is no failed start
                    run?.Finish(readiness.Ok, readiness.Ok ? null : readiness.Summary, restStage: "other");
                return readiness;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (run != null) run.Case ??= "not started";
                run?.Finish(false, ex.Message);
                throw;
            }
        }

        private async Task<DesktopReadiness> EnsureDesktopReadyCoreAsync(
            Steward steward, string agentID, string imageTag, CancellationToken ct)
        {
            // An existing computer must remain usable even when building a new base image fails, and one that
            // answers must remain usable while Docker does not.
            string? notReady = await PrepareAsync(steward, agentID, imageTag, ct);
            if (notReady != null)
                return new DesktopReadiness { Ok = false, Summary = $"Desktop not ready — {notReady}" };

            DesktopContainerRecord record;
            DesktopReadiness? started;
            try { (record, started) = await EnsureDesktopCoreAsync(steward, agentID, requireVisualReady: true, frameIsEnough: false, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // Nothing is wrong with the computer: every one the host can run is in use, and this agent is in line.
            catch (DesktopCapacityException) { throw; }
            catch (Exception ex)
            {
                return new DesktopReadiness { Ok = false, Summary = $"Desktop provisioning failed: {ex.Message}" };
            }

            // A computer that was just started has been watched until it was ready; asking again only cost time.
            var readiness = started ?? await WatchUntilReadyAsync(record, WatchAwake, frameIsEnough: false, ct);
            StewardTimingRun.Mark("readiness check", ignoreBelowMs: 20);
            if (readiness.Ok) return readiness;

            // Repair ladder, cheapest and least destructive first. A container restart kills the
            // browser and everything the agent had open, so it is the last rung, not the first.
            //   1. Watch it: the entrypoint restarts a dead window manager, panel or session within seconds,
            //      and a busy host can simply be slow to answer. WatchUntilReadyAsync did that already.
            //   2. Repair components in place through the daemon (no Docker on the path, no restart).
            string? repairedInPlace = await RepairComponentsInPlaceAsync(record, readiness, ct);
            StewardTimingRun.Mark("repair", ignoreBelowMs: 20);
            if (repairedInPlace != null)
            {
                readiness = await WatchUntilReadyAsync(record, WatchAwake, frameIsEnough: false, ct);
                StewardTimingRun.Mark("second readiness check");
                if (readiness.Ok)
                    return WithSummaryPrefix(readiness, $"Desktop ready after in-place repair ({repairedInPlace}). ");
            }

            //   3. Only a desktop whose display is gone, or that nothing can reach, is restarted.
            if (!NeedsContainerRestart(readiness.Capabilities))
                return readiness;
            //      A computer that was watched through its whole start and never answered would not gain from
            //      another start right away, and one that cannot be reached because Docker is slow would lose
            //      everything its agent has open.
            if (started != null || !(await orchestrator.ProbeEngineAsync(ct)).Ok)
                return readiness;

            // Repair the existing machine. Replacing it destroys apt installs and home files;
            // a temporary VNC or daemon fault is never evidence that those files are disposable.
            log($"Desktop {record.ContainerID[..Math.Min(12, record.ContainerID.Length)]} failed readiness; restarting its existing container.");

            if (steward.DesktopAllocation == DesktopAllocationMode.SharedDesktopWithInputLock &&
                inputLock.CurrentHolder(record.ContainerID) is { } holder && holder != agentID)
                return new DesktopReadiness
                {
                    Ok = false,
                    ContainerID = record.ContainerID,
                    ImageVersion = readiness.ImageVersion,
                    Capabilities = readiness.Capabilities,
                    Summary = readiness.Summary + $" Repair is deferred while agent {holder} controls the shared desktop.",
                };

            var repaired = await RestartDesktopAsync(record, agentID, ct);
            StewardTimingRun.Mark("container restart");
            if (!repaired.Ok) return repaired;
            return new DesktopReadiness
            {
                Ok = true,
                ContainerID = repaired.ContainerID,
                ImageVersion = repaired.ImageVersion,
                Capabilities = repaired.Capabilities,
                Summary = "Desktop ready after automatic shell/VNC repair. " + repaired.Summary,
            };
        }

        private static DesktopReadiness WithSummaryPrefix(DesktopReadiness readiness, string prefix) => new()
        {
            Ok = readiness.Ok,
            ContainerID = readiness.ContainerID,
            ImageVersion = readiness.ImageVersion,
            Capabilities = readiness.Capabilities,
            Summary = prefix + readiness.Summary,
        };

        /// <summary>
        /// A restart is warranted only when the display server itself is gone, or when neither the VNC
        /// route nor the daemon can reach the desktop at all. Anything narrower is repaired in place.
        /// </summary>
        internal static bool NeedsContainerRestart(IReadOnlyDictionary<string, string> capabilities)
        {
            bool daemonUp = string.Equals(capabilities.GetValueOrDefault("computerd"), "up", StringComparison.Ordinal);
            bool displayUp = string.Equals(capabilities.GetValueOrDefault("display"), "up", StringComparison.Ordinal);
            bool vncUp = string.Equals(capabilities.GetValueOrDefault("vnc"), "up", StringComparison.Ordinal);
            if (!daemonUp && !vncUp) return true;          // unreachable by every route
            if (!displayUp && capabilities.ContainsKey("display")) return true;  // the display server died
            return false;
        }

        /// <summary>
        /// Restarts missing desktop components inside the container through the daemon: the window
        /// manager (focus and maximise depend on it) and, when it is gone, the shell pieces. Returns what
        /// was done, or null when there was nothing to do or no daemon to do it with.
        /// </summary>
        private async Task<string?> RepairComponentsInPlaceAsync(DesktopContainerRecord record, DesktopReadiness readiness,
            CancellationToken ct)
        {
            var caps = readiness.Capabilities;
            if (!string.Equals(caps.GetValueOrDefault("computerd"), "up", StringComparison.Ordinal)) return null;
            var steps = new List<string>();
            var script = new System.Text.StringBuilder(ContainerOrchestrator.AliveShellFunction + "set +e\nexport DISPLAY=:1\nif [ -r /tmp/desktop-session.env ]; then . /tmp/desktop-session.env; fi\n");
            if (!CapabilityIsReady("window-manager", caps))
            {
                script.Append("alive xfwm4 || (nohup xfwm4 --compositor=off >>/tmp/xfwm4.log 2>&1 </dev/null &)\n");
                steps.Add("window manager restarted");
            }
            if (!CapabilityIsReady("panel", caps))
            {
                script.Append("alive xfce4-panel || (nohup xfce4-panel >>/tmp/xfce4-panel.log 2>&1 </dev/null &)\n");
                steps.Add("panel restarted");
            }
            if (steps.Count == 0) return null;
            script.Append("sleep 2\n");
            try
            {
                var result = await orchestrator.ExecuteDesktopShellAsync(record.ContainerID, script.ToString(), "/home/agent", 20, idempotent: true, ct);
                log($"Desktop {record.ContainerID[..Math.Min(12, record.ContainerID.Length)]} in-place repair: {string.Join(", ", steps)} (exit {result.ExitCode}).");
                return string.Join(", ", steps);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log($"Desktop {record.ContainerID[..Math.Min(12, record.ContainerID.Length)]} in-place repair failed: {ex.Message}");
                return null;
            }
        }

        private async Task<DesktopReadiness> EnsureBrowserReadyAsync(
            DesktopContainerRecord record, DesktopReadiness desktopReadiness, CancellationToken ct)
        {
            try { await orchestrator.ExecuteDesktopControlAsync(record.ContainerID, ContainerDesktopControlCommand.LaunchBrowser, null, ct); }
            catch (Exception ex)
            {
                return new DesktopReadiness
                {
                    Ok = false, ContainerID = record.ContainerID, ImageVersion = desktopReadiness.ImageVersion,
                    Capabilities = desktopReadiness.Capabilities,
                    Summary = desktopReadiness.Summary + $" Browser launch command failed: {ex.Message}",
                };
            }

            Dictionary<string, string> caps = new(desktopReadiness.Capabilities, StringComparer.Ordinal);
            string lastLog = "";
            for (int attempt = 1; attempt <= 8; attempt++)
            {
                try
                {
                    var probe = await orchestrator.ExecuteDesktopShellAsync(record.ContainerID,
                        BrowserReadinessProbeScript, "/home/agent", 10, ct);
                    if (probe.Success)
                    {
                        foreach (var pair in ParseCapabilities(probe.Stdout)) caps[pair.Key] = pair.Value;
                        caps.TryGetValue("chromium-log", out lastLog);
                        if (BrowserControlIsReady(caps))
                        {
                            return new DesktopReadiness
                            {
                                Ok = true, ContainerID = record.ContainerID, ImageVersion = desktopReadiness.ImageVersion,
                                Capabilities = caps,
                                Summary = desktopReadiness.Summary + " Browser control ready (process up, CDP up, inspectable tab up).",
                            };
                        }
                    }
                    else lastLog = probe.Format(1200);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { lastLog = ex.Message; }
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);
            }

            string browserState = string.Join(", ", RequiredBrowserCapabilities.Select(cap =>
                $"{cap} {caps.GetValueOrDefault(cap, "unknown")}"));
            string logTail = string.IsNullOrWhiteSpace(lastLog) ? "(no Chromium log output)" : TruncateOneLine(lastLog, 1200);
            return new DesktopReadiness
            {
                Ok = false, ContainerID = record.ContainerID, ImageVersion = desktopReadiness.ImageVersion,
                Capabilities = caps,
                Summary = desktopReadiness.Summary +
                    $" Browser failed live readiness after launch: {browserState}. Chromium log: {logTail}",
            };
        }

        private async Task<string?> ArchiveBrokenBrowserProfileAsync(DesktopContainerRecord record, CancellationToken ct)
        {
            const string recoveryScript =
                "set +e\n" +
                "profile=\"${OMNIPOTENT_BROWSER_PROFILE:-}\"\n" +
                "if [ -z \"$profile\" ]; then echo 'browser-profile-recovery=skipped:no-profile-path'; exit 0; fi\n" +
                "pkill -x chromium >/dev/null 2>&1 || true\n" +
                "sleep 1\n" +
                "stamp=$(date -u +%Y%m%dT%H%M%SZ)\n" +
                "if [ -e \"$profile\" ]; then mv \"$profile\" \"${profile}.recovery-${stamp}\" || exit 1; echo \"browser-profile-recovery=archived:${profile}.recovery-${stamp}\"; else echo 'browser-profile-recovery=created-empty'; fi\n" +
                "mkdir -p \"$profile\"\n";
            try
            {
                var result = await orchestrator.ExecuteDesktopShellAsync(record.ContainerID, recoveryScript, "/home/agent", 20, ct);
                if (!result.Success)
                {
                    log($"Desktop {record.ContainerID[..Math.Min(12, record.ContainerID.Length)]} browser-profile recovery failed: {result.Format(1200)}");
                    return null;
                }
                string summary = TruncateOneLine(result.Stdout, 1200);
                log($"Desktop {record.ContainerID[..Math.Min(12, record.ContainerID.Length)]} {summary}");
                return summary;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log($"Desktop {record.ContainerID[..Math.Min(12, record.ContainerID.Length)]} browser-profile recovery failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>How long a computer is watched before it counts as not ready.</summary>
        /// <param name="Limit">At most this long.</param>
        /// <param name="Silent">Give up when nothing in it has answered for this long.</param>
        /// <param name="Unchanged">Give up when it answers but nothing has moved for this long.</param>
        /// <param name="AskDocker">Ask through Docker instead when its control program is silent for this long.</param>
        internal sealed record StartWatch(TimeSpan Limit, TimeSpan Silent, TimeSpan Unchanged, TimeSpan AskDocker)
        {
            /// <summary>How long the first picture may keep a computer from counting as unchanged: the 25 seconds
            /// its control program may take for one, asked for after two, and a little more.</summary>
            public static readonly TimeSpan FirstPicture = TimeSpan.FromSeconds(30);

            /// <summary>Whether to stop watching. All times are since the watch began.</summary>
            /// <param name="firstPicture">The control program just answered, the display is up, no usable picture
            /// has come yet, and the first attempt at one over VNC or from the control program is still under way.</param>
            public bool IsOver(TimeSpan now, TimeSpan lastAnswer, TimeSpan lastChange, bool answers, bool firstPicture) =>
                now >= Limit || now - lastAnswer >= Silent
                || answers && now - lastChange >= Unchanged && !(firstPicture && now < FirstPicture);

            /// <summary>Just started. With a tenth of a processor, all a loaded host may leave it, the screen
            /// took more than 70 seconds to come up.</summary>
            public static readonly StartWatch Starting = new(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(20));
            /// <summary>Was already running: it should answer at once, or is slow, or is broken.</summary>
            public static readonly StartWatch Awake = new(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(1));
        }

        internal StartWatch WatchStart { get; set; } = StartWatch.Starting;
        internal StartWatch WatchAwake { get; set; } = StartWatch.Awake;

        /// <summary>
        /// Looks at a computer until it is ready or it is clear that it will not be. Its control program and
        /// its screen server are asked side by side and the first usable picture counts: they used to be asked
        /// one after the other, each waited out in full, which alone took 36 and 40 seconds of a start.
        /// Time runs out only while nothing changes, so a slow computer that keeps getting further is not
        /// given up on and started over. The first attempt at a picture is no standstill either; later ones are,
        /// since a computer that is broken starts them for ever.
        /// </summary>
        /// <param name="frameIsEnough">Stop at the first picture, without waiting for the window manager.</param>
        private async Task<DesktopReadiness> WatchUntilReadyAsync(DesktopContainerRecord record, StartWatch watch,
            bool frameIsEnough, CancellationToken ct)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var daemon = orchestrator.DaemonFor(record.ContainerID);
            Task<(byte[] bgra, int width, int height)>? vnc = null;
            Task<(byte[] Bgra, int Width, int Height)?>? shot = null;
            Task? firstVnc = null, firstShot = null;
            (int Width, int Height, bool Usable)? vncFrame = null, daemonFrame = null;
            string? vncError = null, vncErrorKind = null, seen = null, stopped = null;
            Dictionary<string, string>? probed = null;
            TimeSpan lastChange = TimeSpan.Zero, lastAnswer = TimeSpan.Zero, nextProbe = daemon.Configured ? watch.AskDocker : TimeSpan.FromSeconds(1), nextStateCheck = TimeSpan.FromSeconds(3);
            while (true)
            {
                var health = await daemon.HealthAsync(ct, fresh: true);
                bool controls = health is { IsControlPlane: true };
                if (vncFrame is not { Usable: true }) vnc ??= GetTransport(record).CaptureFrameAsync(ct);
                // VNC first, for a moment: its frame proves the way agents usually see and click.
                if (shot == null && daemonFrame is not { Usable: true } && health is { IsControlPlane: true, AuthConfigured: true } && health.Has("screenshot")
                    && (vncError != null || clock.Elapsed > TimeSpan.FromSeconds(2)))
                    shot = daemon.CaptureBgraAsync(ct);
                firstVnc ??= vnc;
                firstShot ??= shot;
                if (vnc != null || shot != null)
                    await Task.WhenAny(new Task?[] { vnc, shot, Task.Delay(clock.Elapsed < TimeSpan.FromSeconds(10) ? 250 : 1000, ct) }.OfType<Task>());
                ct.ThrowIfCancellationRequested();
                if (vnc is { IsCompleted: true })
                {
                    if (vnc.IsCompletedSuccessfully)
                    {
                        vncFrame = (vnc.Result.width, vnc.Result.height, IsCompleteFrame(vnc.Result.bgra, vnc.Result.width, vnc.Result.height));
                        vncError = null;
                    }
                    else
                    {
                        var error = vnc.Exception?.GetBaseException();
                        vncError = error?.Message ?? "cancelled";
                        vncErrorKind = error?.GetType().Name;
                    }
                    vnc = null;
                }
                if (shot is { IsCompleted: true })
                {
                    if (shot.IsCompletedSuccessfully && shot.Result is { } captured)
                        daemonFrame = (captured.Width, captured.Height, IsCompleteFrame(captured.Bgra, captured.Width, captured.Height));
                    shot = null;
                }

                // Only a computer whose control program is missing or never came up still pays for a docker exec.
                if (!controls && clock.Elapsed >= nextProbe && stopped == null)
                {
                    nextProbe = clock.Elapsed + TimeSpan.FromSeconds(15);
                    try
                    {
                        var probe = await orchestrator.ExecuteDesktopShellAsync(record.ContainerID, ReadinessProbeScript, "/home/agent", 30, idempotent: true, ct);
                        if (probe.Success) probed = ParseCapabilities(probe.Stdout);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) { vncError ??= ex.Message; }
                }
                var caps = controls ? CapabilitiesFromHealth(health!) : new Dictionary<string, string>(probed ?? new(), StringComparer.Ordinal);
                if (!controls) caps["computerd"] = health == null ? "down" : "outdated";
                caps["vnc"] = vncFrame != null ? "up" : "down";
                if (vncFrame == null && vncError != null) caps["vnc-error"] = vncError;
                var frame = vncFrame is { Usable: true } ? vncFrame : daemonFrame is { Usable: true } ? daemonFrame : vncFrame;
                caps["frame"] = frame == null ? "unavailable" : frame.Value.Usable ? "usable" : "incomplete";
                if (frame is { } size) caps["frame-size"] = $"{size.Width}x{size.Height}";
                caps["frame-route"] = vncFrame is { Usable: true } ? "vnc" : "computerd";
                // A picture over VNC comes from a live display, whatever could not be asked about it.
                if (vncFrame is { Usable: true } && !caps.ContainsKey("display")) caps["display"] = "up";
                // A wedged x11vnc is not a broken desktop when the daemon can see and drive the same display.
                bool daemonInput = health is { IsControlPlane: true, AuthConfigured: true } && health.Has("input") && health.Tools.GetValueOrDefault("xdotool");
                caps["input"] = vncFrame != null || daemonInput ? "up" : "down";
                caps["input-route"] = vncFrame != null ? "vnc" : daemonInput ? "computerd" : "none";

                var readiness = Describe(record, caps);
                if (readiness.Ok || frameIsEnough && caps["frame"] == "usable") return readiness;

                string now = string.Join(',', caps.Where(c => c.Key is not ("memory" or "vnc-error" or "frame-size")).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => c.Key + "=" + c.Value)) + vncErrorKind;
                if (now != seen) { seen = now; lastChange = clock.Elapsed; }
                bool answers = health != null || vncFrame != null || probed != null;
                if (answers) lastAnswer = clock.Elapsed;
                if (!answers && clock.Elapsed >= nextStateCheck)
                {
                    nextStateCheck = clock.Elapsed + TimeSpan.FromSeconds(15);
                    stopped = await orchestrator.StoppedStateAsync(record.ContainerID, ct);
                }
                bool firstPicture = controls && caps["frame"] != "usable" && caps.GetValueOrDefault("display") == "up"
                    && (firstVnc is { IsCompleted: false } || firstShot is { IsCompleted: false });
                if (stopped != null || watch.IsOver(clock.Elapsed, lastAnswer, lastChange, answers, firstPicture))
                {
                    Observe(vnc);
                    Observe(shot);
                    log($"Desktop {Short(record.ContainerID)} is not ready after {clock.Elapsed.TotalSeconds:0} s: {readiness.Summary}{(vncError == null ? "" : $" Screen: {vncError}")}{(stopped == null ? "" : $" It has stopped ({stopped}).")}");
                    return stopped == null ? readiness : WithSummaryPrefix(readiness, $"The computer stopped by itself ({stopped}). ");
                }
                await Task.Delay(clock.Elapsed < TimeSpan.FromSeconds(10) ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(1), ct);
            }

            // An attempt still under way goes on alone; what becomes of it no longer matters.
            static void Observe(Task? attempt) => attempt?.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }

        /// <summary>What a look at a computer means, in one line, with whether it can be worked in.</summary>
        private static DesktopReadiness Describe(DesktopContainerRecord record, Dictionary<string, string> caps)
        {
            caps.TryGetValue("image-version", out var imageVersion);
            var missing = RequiredCapabilities.Where(c => !CapabilityIsReady(c, caps)).ToList();
            var degraded = DegradedCapabilities(caps);
            string capsText = string.Join(", ", new[]
            {
                $"display {caps.GetValueOrDefault("display", "?")}",
                $"desktop-shell {caps.GetValueOrDefault("desktop-shell", "?")}",
                $"panel {caps.GetValueOrDefault("panel", "?")}",
                $"window-manager {caps.GetValueOrDefault("window-manager", "?")}",
                $"vnc {caps.GetValueOrDefault("vnc", "?")}",
                $"frame {caps.GetValueOrDefault("frame", "?")} {caps.GetValueOrDefault("frame-size", "")}".TrimEnd(),
                $"chromium {caps.GetValueOrDefault("chromium", "?")}",
                $"firefox {caps.GetValueOrDefault("firefox", "?")}",
                $"browser-inspect {caps.GetValueOrDefault("browser-inspect", "?")}",
                $"ffmpeg {caps.GetValueOrDefault("ffmpeg", "?")}",
            });
            bool ok = DesktopControlIsReady(caps);
            string routes = $" Input via {caps.GetValueOrDefault("input-route", "vnc")}, frames via {caps.GetValueOrDefault("frame-route", "vnc")}, " +
                            $"control daemon {caps.GetValueOrDefault("computerd", "down")}.";
            string advisory = degraded.Count == 0 ? "" : $" Cosmetic components down (self-restarting, not blocking): {string.Join(", ", degraded)}.";
            return new DesktopReadiness
            {
                Ok = ok,
                ContainerID = record.ContainerID,
                ImageVersion = imageVersion ?? "",
                Capabilities = caps,
                Summary = ok
                    ? $"Desktop ready (image v{(string.IsNullOrEmpty(imageVersion) ? "?" : imageVersion)}): {capsText}.{routes}{advisory}"
                    : $"Desktop degraded (image v{(string.IsNullOrEmpty(imageVersion) ? "?" : imageVersion)}): {capsText}. Missing: {string.Join(", ", missing)}.{routes}",
            };
        }

        internal static bool BrowserControlIsReady(IReadOnlyDictionary<string, string> capabilities) =>
            RequiredBrowserCapabilities.All(cap => string.Equals(capabilities.GetValueOrDefault(cap), "up", StringComparison.Ordinal));

        internal static bool DesktopControlIsReady(IReadOnlyDictionary<string, string> capabilities) =>
            RequiredCapabilities.All(cap => CapabilityIsReady(cap, capabilities));

        /// <summary>Advisory components that are down, for the readiness summary.</summary>
        internal static IReadOnlyList<string> DegradedCapabilities(IReadOnlyDictionary<string, string> capabilities) =>
            AdvisoryCapabilities.Where(cap => capabilities.ContainsKey(cap) && !CapabilityIsReady(cap, capabilities)).ToList();

        private static bool CapabilityIsReady(string capability, IReadOnlyDictionary<string, string> capabilities) =>
            capability switch
            {
                // Input is served by VNC, or by the daemon when VNC is down. A probe that predates the
                // daemon only reports "vnc", which is the input route it implies.
                "input" => string.Equals(capabilities.GetValueOrDefault("input"), "up", StringComparison.Ordinal)
                           || (!capabilities.ContainsKey("input")
                               && string.Equals(capabilities.GetValueOrDefault("vnc"), "up", StringComparison.Ordinal)),
                "display" or "desktop-shell" or "panel" or "window-manager" or "vnc" =>
                    string.Equals(capabilities.GetValueOrDefault(capability), "up", StringComparison.Ordinal),
                "frame" => string.Equals(capabilities.GetValueOrDefault(capability), "usable", StringComparison.Ordinal),
                _ => string.Equals(capabilities.GetValueOrDefault(capability), "yes", StringComparison.Ordinal),
            };

        /// <summary>The exec probe's vocabulary, filled from the daemon's /health instead of a docker exec.</summary>
        internal static Dictionary<string, string> CapabilitiesFromHealth(ComputerDaemonHealth health)
        {
            string Up(bool value) => value ? "up" : "down";
            var image = health.Image?.Capabilities ?? new List<string>();
            var caps = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["display"] = Up(health.Component("display") || health.Component("xvfb")),
                ["desktop-shell"] = Up(health.Component("session") && health.Component("desktop")),
                ["panel"] = Up(health.Component("panel")),
                ["window-manager"] = Up(health.Component("windowManager")),
                ["xvfb"] = Up(health.Component("xvfb")),
                ["x11vnc"] = Up(health.Component("x11vnc")),
                ["chromium"] = image.Count == 0 || image.Contains("chromium") ? "yes" : "no",
                ["firefox"] = image.Count == 0 || image.Contains("firefox") ? "yes" : "no",
                ["browser-inspect"] = "yes",
                ["ffmpeg"] = health.Tools.TryGetValue("ffmpeg", out bool ffmpeg) && ffmpeg ? "yes" : "no",
                ["image-version"] = health.Image?.Version ?? "",
                ["computerd"] = "up",
                ["computerd-protocol"] = health.Protocol.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["browser-process"] = Up(health.Browser?.Process == true),
                ["browser-cdp"] = Up(health.Browser?.Cdp == true),
            };
            if (health.Resources?.Memory is { } memory)
            {
                if (memory.UsedMB is { } used && memory.LimitMB is { } limit)
                    caps["memory"] = $"{used:0}/{limit:0} MB";
                if (memory.OomKills is { } kills) caps["oom-kills"] = kills.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return caps;
        }

        private static bool BrowserFailedToStart(IReadOnlyDictionary<string, string> capabilities) =>
            !string.Equals(capabilities.GetValueOrDefault("browser-process"), "up", StringComparison.Ordinal);

        private static Dictionary<string, string> ParseCapabilities(string? stdout)
        {
            var caps = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) caps[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
            return caps;
        }

        private static string TruncateOneLine(string text, int max)
        {
            string oneLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
        }

        /// <summary>
        /// Ensures a desktop exists for the given agent under the Steward's allocation mode and
        /// returns a tool adapter bound to it. PerAgentContainers → a container per agent;
        /// SharedDesktopWithInputLock → one Steward desktop all agents share behind the lock.
        /// </summary>
        public async Task<ContainerToolAdapter> GetAdapterForAgentAsync(
            Steward steward, string agentID,
            Func<string, Task<string>>? resolveSecretsAsync = null,
            int actionSettleMs = 350, int typingDelayMs = 18,
            bool requireVisualReady = true,
            CancellationToken ct = default)
        {
            var record = await EnsureDesktopAsync(steward, agentID, requireVisualReady, ct);
            using var preparing = UseComputer(record, agentID);
            await EnsureHelpersCurrentAsync(record, ct);
            var transport = GetTransport(record);
            bool shared = steward.DesktopAllocation == DesktopAllocationMode.SharedDesktopWithInputLock;
            return new ContainerToolAdapter(
                transport, record.ContainerID, agentID,
                actionGates.GetOrAdd(record.ContainerID, _ => new SemaphoreSlim(1, 1)),
                inputLock: shared ? inputLock : null,
                dockerControlAsync: (command, argument, token) => orchestrator.ExecuteDesktopControlAsync(record.ContainerID, command, argument, token),
                terminalAsync: (command, workingDirectory, timeoutSeconds, token) =>
                    orchestrator.ExecuteDesktopShellAsync(record.ContainerID, command, workingDirectory, timeoutSeconds, token),
                resolveSecretsAsync: resolveSecretsAsync,
                takeBrowserSessionAsync: (sourceAgentID, token) =>
                    TakeBrowserSessionAsync(steward, agentID, sourceAgentID, token),
                actionSettleMs: actionSettleMs,
                typingDelayMs: typingDelayMs,
                // 0 on a container created before the helper service existed; the adapter then falls
                // back to docker exec, so an old desktop keeps working without being recreated.
                browserServiceHostPort: record.BrowserServiceHostPort,
                browserServiceHost: vncHost,
                desktopWidth: record.Width,
                desktopHeight: record.Height,
                pictureTaken: jpeg => pictures.Keep(record.ContainerID, jpeg),
                beginUse: () => UseComputer(record, agentID));
        }

        /// <summary>The control daemon of a desktop, for health pages and repair actions.</summary>
        public ComputerDaemonClient DaemonFor(string containerID) => orchestrator.DaemonFor(containerID);

        /// <summary>
        /// Every computer (optionally one Steward's) with what its own daemon reports — the data behind
        /// the website's computer pages. Probes run in parallel, each bounded, and a sleeping or missing
        /// computer is never woken to be described.
        /// </summary>
        public async Task<List<object>> DescribeComputersAsync(string? stewardID, CancellationToken ct = default)
        {
            var records = (stewardID == null ? registry.All() : registry.ForSteward(stewardID))
                .GroupBy(r => r.ContainerID, StringComparer.Ordinal).Select(g => g.Last()).ToList();
            var described = await Task.WhenAll(records.Select(async record =>
            {
                ComputerDaemonHealth? health = null;
                if (!record.Lost && !record.Suspended)
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(5));
                    try { health = await DaemonFor(record.ContainerID).HealthAsync(budget.Token); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { health = null; }
                }
                bool vnc = transports.TryGetValue(record.ContainerID, out var transport) && transport.Connected;
                string state = record.Lost ? "missing" : record.Suspended ? "asleep"
                    : health == null ? (vnc ? "running" : "unreachable")
                    : health.Component("display") || health.Component("xvfb") ? "running" : "degraded";
                var memory = health?.Resources?.Memory;
                return (object)new
                {
                    record.ContainerID,
                    record.StewardID,
                    AgentID = record.AgentID ?? "shared",
                    record.Width,
                    record.Height,
                    record.CreatedAt,
                    record.LastUsedAt,
                    state,
                    vncConnected = vnc,
                    actionInFlight = actionGates.TryGetValue(record.ContainerID, out var gate) && gate.CurrentCount == 0,
                    controlledBy = inputLock.CurrentHolder(record.ContainerID),
                    daemon = health == null ? null : new
                    {
                        health.Protocol,
                        health.UptimeSeconds,
                        health.AuthConfigured,
                        imageVersion = health.Image?.Version,
                        health.Components,
                        browser = new
                        {
                            up = health.BrowserUp,
                            process = health.Browser?.Process ?? false,
                            tabs = health.Browser?.Tabs,
                            processes = health.Browser?.ProcessCount ?? 0,
                        },
                        memory = memory == null ? null : new { memory.UsedMB, memory.LimitMB, memory.AvailableMB, memory.OomKills },
                        load = health.Resources?.Load1,
                        cpus = health.Resources?.Cpus,
                        diskFreeMB = health.Resources?.RootFreeMB,
                        events = health.Events.TakeLast(8).Select(e => new { e.Seq, e.At, e.Kind, e.Message }).ToList(),
                    },
                };
            }));
            return described.ToList();
        }

        internal const string StopBrowsersScript = ContainerOrchestrator.AliveShellFunction +
            "for b in chromium firefox-esr; do pkill -x $b >/dev/null 2>&1; done\n" +
            "for i in $(seq 1 20); do alive chromium || alive firefox-esr || break; sleep 0.25; done\n" +
            "for b in chromium firefox-esr; do pkill -KILL -x $b >/dev/null 2>&1; done\ntrue\n";

        /// <summary>
        /// A repair Klives, or an agent on its own computer, asks for by name. Ordered from gentlest to most disruptive:
        /// restarting the browser keeps everything but open pages; restarting desktop components keeps
        /// the browser; restarting the computer keeps installed software, files and sign-ins but ends
        /// every running process; refreshing helpers swaps in this build's in-container tooling.
        /// </summary>
        /// <param name="by">The agent that repairs its own computer; null when Klives does. An agent never
        /// takes a shared computer from under the agent that is using it.</param>
        public async Task<string> RepairComputerAsync(string containerID, string action, CancellationToken ct = default, string? by = null, Steward? steward = null)
        {
            var record = registry.All().LastOrDefault(r => r.ContainerID == containerID && !r.Lost)
                ?? throw new InvalidOperationException("That computer is not in the registry (or its container is gone).");
            string id12 = record.ContainerID[..Math.Min(12, record.ContainerID.Length)];
            if (by != null && inputLock.CurrentHolder(record.ContainerID) is { } holder && holder != by)
                throw new InvalidOperationException($"Agent {holder} is using this shared computer right now. Try again when it is done.");
            // Klives goes before the Stewards in line. An agent that wakes its own computer takes its place as for any other use.
            Task WakeAsync() => by != null && steward != null ? EnsureDesktopAsync(steward, by, requireVisualReady: true, ct) : ResumeDesktopAsync(record.ContainerID, ct);
            switch ((action ?? "").Trim().ToLowerInvariant())
            {
                case "restart-browser":
                {
                    if (record.Suspended) await WakeAsync();
                    // Firefox too: agents open it when Chromium will not start, and the two together do not
                    // fit in a computer's memory.
                    await orchestrator.ExecuteDesktopShellAsync(record.ContainerID, StopBrowsersScript, "/home/agent", 20, idempotent: true, ct);
                    await orchestrator.ExecuteDesktopControlAsync(record.ContainerID, ContainerDesktopControlCommand.LaunchBrowser, null, ct);
                    log($"Desktop {id12}: browser restarted on request.");
                    return "Browser restarted with its saved profile; sign-ins are kept, open pages were closed.";
                }
                case "restart-components":
                {
                    if (record.Suspended) await WakeAsync();
                    const string script =
                        "set +e\nexport DISPLAY=:1\nif [ -r /tmp/desktop-session.env ]; then . /tmp/desktop-session.env; fi\n" +
                        "pkill -x xfce4-panel; pkill -x xfdesktop; pkill -x xfwm4; sleep 1\n" +
                        "(nohup xfwm4 --compositor=off >>/tmp/xfwm4.log 2>&1 </dev/null &)\n" +
                        "(nohup xfce4-panel >>/tmp/xfce4-panel.log 2>&1 </dev/null &)\n" +
                        "(nohup xfdesktop >>/tmp/xfdesktop.log 2>&1 </dev/null &)\nsleep 2\n";
                    var result = await orchestrator.ExecuteDesktopShellAsync(record.ContainerID, script, "/home/agent", 30, idempotent: true, ct);
                    log($"Desktop {id12}: desktop components restarted on request (exit {result.ExitCode}).");
                    return "Window manager, panel and desktop restarted; the browser and other apps kept running.";
                }
                case "restart-computer":
                {
                    string owner = by ?? record.AgentID ?? "klives";
                    if (record.Suspended) await WakeAsync();
                    else await ThrowUnlessVisibleAsync(record, await RestartDesktopAsync(record, owner, ct), ct);
                    log($"Desktop {id12}: computer restarted on request.");
                    return "Computer restarted. Installed software, files and browser sign-ins are kept; running apps were closed.";
                }
                case "refresh-helpers":
                {
                    HelpersCurrent.TryRemove(record.ContainerID, out _);
                    HelperRefreshRetryAfter.TryRemove(record.ContainerID, out _);
                    string? refreshed = await orchestrator.SyncDesktopHelpersAsync(record.ContainerID, ResolveBuildContextDirectory(), ct);
                    string? fingerprint = ShippedHelperFingerprint();
                    if (fingerprint != null) HelpersCurrent[record.ContainerID] = fingerprint;
                    return refreshed == null ? "Helpers were already current." : char.ToUpperInvariant(refreshed[0]) + refreshed[1..] + ".";
                }
                default:
                    throw new ArgumentException("action must be restart-browser, restart-components, restart-computer or refresh-helpers.");
            }
        }

        /// <summary>A desktop daemon's privileged JSON route for the website's diagnostics drawer.</summary>
        public Task<string?> ComputerDiagnosticsAsync(string containerID, CancellationToken ct = default) =>
            DaemonFor(containerID).GetJsonAsync("/diag", "diag", ct, timeoutSeconds: 15);

        // Desktops whose in-container helpers are known to match this build (container → fingerprint
        // of the shipped helpers), and when a failed refresh may be retried.
        private static readonly ConcurrentDictionary<string, string> HelpersCurrent = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTime> HelperRefreshRetryAfter = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> helperRefreshGates = new(StringComparer.Ordinal);
        private static string? shippedHelperFingerprint;

        private static string? ShippedHelperFingerprint()
        {
            if (shippedHelperFingerprint != null) return shippedHelperFingerprint;
            try
            {
                var hashes = ContainerOrchestrator.ShippedHelperHashes(ResolveBuildContextDirectory());
                return shippedHelperFingerprint = string.Join(",", hashes.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value));
            }
            catch { return null; }
        }

        /// <summary>
        /// Makes sure this desktop runs the helpers this build ships (see
        /// <see cref="ContainerOrchestrator.SyncDesktopHelpersAsync"/>): one cheap check per desktop per
        /// process, a refresh in place when they differ. Never fails the caller — a desktop with old
        /// helpers still works, it just lacks the newer verification and DevTools modes.
        /// </summary>
        private async Task EnsureHelpersCurrentAsync(DesktopContainerRecord record, CancellationToken ct)
        {
            string? fingerprint = ShippedHelperFingerprint();
            if (fingerprint == null) return;
            if (HelpersCurrent.TryGetValue(record.ContainerID, out var known) && known == fingerprint) return;
            if (HelperRefreshRetryAfter.TryGetValue(record.ContainerID, out var retryAfter) && DateTime.UtcNow < retryAfter) return;
            var gate = helperRefreshGates.GetOrAdd(record.ContainerID, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(45), ct)) return;
            string id12 = record.ContainerID[..Math.Min(12, record.ContainerID.Length)];
            try
            {
                if (HelpersCurrent.TryGetValue(record.ContainerID, out known) && known == fingerprint) return;
                string? refreshed = await orchestrator.SyncDesktopHelpersAsync(record.ContainerID, ResolveBuildContextDirectory(), ct);
                HelpersCurrent[record.ContainerID] = fingerprint;
                HelperRefreshRetryAfter.TryRemove(record.ContainerID, out _);
                if (refreshed != null) log($"Desktop {id12}: {refreshed} in place so it runs this build's browser helpers.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                HelperRefreshRetryAfter[record.ContainerID] = DateTime.UtcNow.AddMinutes(5);
                log($"Desktop {id12}: browser helper refresh failed ({ex.GetType().Name}: {ex.Message}); it keeps its current helpers and is retried later.");
            }
            finally { gate.Release(); }
        }

        /// <summary>How long a session handoff waits for the Steward's handoff slot and for the
        /// source desktop to go quiet before telling the agent to retry.</summary>
        internal static readonly TimeSpan SessionHandoffGateWait = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Directly gives <paramref name="recipientAgentID"/> a copy of another Steward agent's
        /// persistent Chromium sign-in state. Cookie/session values never pass through an LLM tool
        /// result, the event log, or the dashboard; only the local profile bytes move between the
        /// two agent-owned virtual desktops. The destination's previous profile is replaced.
        /// </summary>
        public async Task<string> TakeBrowserSessionAsync(Steward steward, string recipientAgentID,
            string sourceAgentID, CancellationToken ct = default)
        {
            string recipient = (recipientAgentID ?? "").Trim();
            string source = (sourceAgentID ?? "").Trim();
            if (recipient.Length == 0) throw new ArgumentException("A recipient agent ID is required.", nameof(recipientAgentID));
            if (source.Length == 0) throw new ArgumentException("Provide sourceAgentId — the commander is 'commander'.", nameof(sourceAgentID));
            if (string.Equals(source, recipient, StringComparison.OrdinalIgnoreCase))
                return "Your browser session is already your own; no handoff was needed.";

            var sourceRecord = registry.ResolveForAgent(steward.StewardID, source);
            if (sourceRecord == null)
                throw new InvalidOperationException($"Agent '{source}' has no desktop browser session to take yet.");
            var recipientRecord = await EnsureDesktopAsync(steward, recipient, requireVisualReady: false, ct);
            if (string.Equals(sourceRecord.ContainerID, recipientRecord.ContainerID, StringComparison.Ordinal))
                return "Both agents already resolve to the same desktop and browser session.";

            var handoffGate = browserSessionHandoffGates.GetOrAdd(steward.StewardID, _ => new SemaphoreSlim(1, 1));
            if (!await handoffGate.WaitAsync(SessionHandoffGateWait, ct))
                throw new InvalidOperationException(
                    "Another browser-session handoff in this Steward is still running. Nothing was changed; retry take_session in a minute.");
            // The recipient adapter is calling this while holding its own action gate. Acquiring it
            // again would self-deadlock; only drain the source desktop, which is the one another
            // agent could otherwise still be mutating while its profile is copied. That wait is
            // bounded: the source agent may itself be inside take_session holding its own gate and
            // waiting on handoffGate, and an unbounded wait here deadlocked both.
            var actionGatesToHold = new[] { sourceRecord.ContainerID }
                .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal)
                .Select(id => actionGates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1))).ToList();
            var heldActionGates = new List<SemaphoreSlim>(actionGatesToHold.Count);
            try
            {
                foreach (var gate in actionGatesToHold)
                {
                    if (!await gate.WaitAsync(SessionHandoffGateWait, ct))
                        throw new InvalidOperationException(
                            $"Agent '{source}' is busy on its desktop, so its browser session could not be copied safely. " +
                            "Nothing was changed; retry take_session shortly.");
                    heldActionGates.Add(gate);
                }

                await orchestrator.WithBrowserLaunchLocksAsync(
                    new[] { sourceRecord.ContainerID, recipientRecord.ContainerID },
                    async () =>
                    {
                        await StopBrowserForSessionHandoffAsync(sourceRecord.ContainerID, ct);
                        await StopBrowserForSessionHandoffAsync(recipientRecord.ContainerID, ct);
                        BrowserProfileHandoff.Copy(
                            BrowserProfileHandoff.ProfilePath(steward.StewardID, sourceRecord.AgentID),
                            BrowserProfileHandoff.ProfilePath(steward.StewardID, recipientRecord.AgentID));
                    }, ct);

                // Start the recipient's one visible Chromium immediately. Its supervisor deletes
                // any runtime Singleton artefacts and establishes the normal CDP/control channel.
                await orchestrator.ExecuteDesktopControlAsync(recipientRecord.ContainerID,
                    ContainerDesktopControlCommand.LaunchBrowser, null, ct);
                log($"Browser session handed from {source} to {recipient} in Steward {steward.StewardID}; token values were not exposed.");
                return $"Browser session taken from agent '{source}'. Your visible Chromium was restarted with that sign-in; inspect the target site to verify it still accepts the session.";
            }
            finally
            {
                for (int i = heldActionGates.Count - 1; i >= 0; i--) heldActionGates[i].Release();
                handoffGate.Release();
            }
        }

        private async Task StopBrowserForSessionHandoffAsync(string containerID, CancellationToken ct)
        {
            const string stopBrowser =
                ContainerOrchestrator.AliveShellFunction +
                "set +e\n" +
                "pkill -x chromium >/dev/null 2>&1 || true\n" +
                "for i in $(seq 1 40); do alive chromium || exit 0; sleep 0.25; done\n" +
                "echo 'Chromium did not exit before the session handoff.' >&2\n" +
                "exit 1\n";
            var result = await orchestrator.ExecuteDesktopShellAsync(containerID, stopBrowser, "/home/agent", 20, ct);
            if (!result.Success)
                throw new InvalidOperationException("Could not stop Chromium for the browser-session handoff: "
                    + (result.Stderr + " " + result.Stdout).Trim());
        }

        /// <summary>Creates (or resolves) the desktop record an agent should use. A freshly created
        /// container is probed until its desktop server answers, so the first computer_* tool doesn't
        /// race the container's boot (x11vnc/Xvfb take a few seconds to come up).</summary>
        public async Task<DesktopContainerRecord> EnsureDesktopAsync(Steward steward, string agentID,
            bool requireVisualReady = true, CancellationToken ct = default)
        {
            // Inside a preflight the preflight ends the timing, once the computer has passed its check.
            var outer = StewardTimingRun.Current is { Kind: StewardTimingKinds.ComputerStart } current ? current : null;
            if (outer is { Groundwork: false }) return await StartedAsync();
            var run = outer ?? Timings?.Begin(StewardTimingKinds.ComputerStart, steward.StewardID, agentID);
            try
            {
                var record = await StartedAsync();
                run?.Finish(true); // records nothing when it was running already
                return record;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (run != null) run.Case ??= "not started";
                run?.Finish(false, ex.Message);
                throw;
            }
            finally { if (outer == null) run?.Dispose(); }

            async Task<DesktopContainerRecord> StartedAsync()
            {
                var (record, readiness) = await EnsureDesktopCoreAsync(steward, agentID, requireVisualReady, frameIsEnough: true, ct);
                if (readiness != null) await ThrowUnlessVisibleAsync(record, readiness, ct);
                return record;
            }
        }

        /// <summary>
        /// The agent's computer, running. With every computer the host can run in use, the call takes a place in
        /// line and waits a while for its turn; after that it is told where it stands, and the computer is started
        /// for it when its place comes up.
        /// </summary>
        /// <returns>The computer and, when it had to be started and its screen is wanted, what watching that
        /// start showed.</returns>
        private async Task<(DesktopContainerRecord Record, DesktopReadiness? Started)> EnsureDesktopCoreAsync(Steward steward, string agentID,
            bool requireVisualReady, bool frameIsEnough, CancellationToken ct)
        {
            string ownerKey = OwnerKeyFor(steward, agentID);
            bool first = HasNoTurns(steward.StewardID);
            DateTime asked = DateTime.UtcNow;
            IDisposable? place = null;
            Acquired? got;
            try
            {
                while ((got = await TryAcquireAsync(steward, agentID, requireVisualReady, first, offer: false, ct)) == null)
                {
                    if (place == null)
                    {
                        place = slots.Ask(ownerKey, steward, agentID, DateTime.UtcNow, first);
                        KeepLineMoving();
                    }
                    if (DateTime.UtcNow - asked >= SlotWait)
                    {
                        Usage?.WaitedInVain();
                        slots.Promise(ownerKey, agentID);
                        SaveLine();
                        throw new DesktopCapacityException(DescribePlace(ownerKey));
                    }
                    await Task.Delay(SlotPoll, ct);
                }
                foreach (string other in slots.Leave(ownerKey, agentID)) CallForComputer(steward.StewardID, other);
                if (place != null)
                {
                    StewardTimingRun.Mark("waiting for a free computer");
                    Usage?.Waited(DateTime.UtcNow - asked);
                }
            }
            finally
            {
                place?.Dispose();
                // The place stays with an agent that was told to go on with other work, and with nobody else.
                slots.Withdraw(ownerKey, agentID);
            }

            var record = got.Record;
            if (got.Created) NotifyDesktopChanged(record, "created");
            else if (got.Resumed) NotifyDesktopChanged(record, "resumed");
            if (got.Resumed) WelcomeBack(record);

            // Readiness probing is deliberately outside the provisioning lock: a terminal call
            // may use the newly started container while a visual caller waits for Xvfb/x11vnc.
            if (!requireVisualReady || !(got.Created || got.Resumed || IsStarting(record.ContainerID))) return (record, null);
            try
            {
                var readiness = await WatchUntilReadyAsync(record, WatchStart, frameIsEnough, ct);
                if (readiness.Ok || readiness.Capabilities.GetValueOrDefault("frame") == "usable") starting.TryRemove(record.ContainerID, out _);
                return (record, readiness);
            }
            finally { StewardTimingRun.Mark("first screen"); }
        }

        private sealed record Acquired(DesktopContainerRecord Record, bool Created, bool Resumed);

        /// <summary>One try at getting an agent's computer running: null when there is no room for it now.</summary>
        /// <param name="offer">It is started for an agent that waits elsewhere, and is kept for it a while.</param>
        private async Task<Acquired?> TryAcquireAsync(Steward steward, string agentID, bool requireVisualReady, bool first, bool offer, CancellationToken ct)
        {
            bool sharedAllocation = steward.DesktopAllocation == DesktopAllocationMode.SharedDesktopWithInputLock;
            string ownerKey = OwnerKeyFor(steward, agentID);
            var provisionGate = provisioningGates.GetOrAdd(ownerKey, _ => new SemaphoreSlim(1, 1));
            DesktopContainerRecord record;
            bool created = false;
            bool resumed = false;
            await WaitForProvisioningAsync(ownerKey, provisionGate, ct);
            StewardTimingRun.Mark("waiting for this computer's other start", ignoreBelowMs: 20);
            try
            {
                string? targetAgent = sharedAllocation ? null : agentID;
                var owned = registry.ForSteward(steward.StewardID)
                    .Where(r => r.AgentID == targetAgent && !r.Lost)
                    .OrderByDescending(r => r.LastUsedAt)
                    .ThenByDescending(r => r.CreatedAt)
                    .ToList();
                var existing = owned.FirstOrDefault();
                // Registry drift used to leave an old and a replacement desktop running for one
                // owner, making browser state nondeterministic. Keep the newest active record and
                // retire every duplicate while this owner's provisioning gate is held.
                foreach (var duplicate in owned.Skip(1))
                {
                    log($"Desktop owner {ownerKey} has duplicate container {duplicate.ContainerID[..12]}; removing it in favour of {existing!.ContainerID[..12]}.");
                    if (transports.TryRemove(duplicate.ContainerID, out var duplicateTransport)) duplicateTransport.Dispose();
                    if (actionGates.TryRemove(duplicate.ContainerID, out var duplicateActionGate)) duplicateActionGate.Dispose();
                    await orchestrator.StopContainerAsync(duplicate.ContainerID, ct);
                    ForgetTurn(duplicate.ContainerID);
                }

                // Image updates apply to new computers. Existing machines own their installed
                // applications and home directories; acquisition must never erase them.
                if (existing != null)
                {
                    record = existing;
                    if (record.Suspended)
                    {
                        if (StewardTimingRun.Current is { Kind: StewardTimingKinds.ComputerStart } waking) waking.Case = requireVisualReady ? "woken" : "woken, screen not needed";
                        await admissionGate.WaitAsync(ct);
                        try
                        {
                            StewardTimingRun.Mark("waiting for other computers to start", ignoreBelowMs: 20);
                            if (!await TryMakeRoomLockedAsync(ownerKey, record.ContainerID, first, ct)) return null;
                            StewardTimingRun.Mark("making room");
                            await StartSleepingAsync(record, ct);
                        }
                        finally { admissionGate.Release(); }
                        if (transports.TryRemove(record.ContainerID, out var oldTransport)) oldTransport.Dispose();
                        resumed = true;
                    }
                }
                else
                {
                    if (StewardTimingRun.Current is { Kind: StewardTimingKinds.ComputerStart } creating) creating.Case = requireVisualReady ? "created" : "created, screen not needed";
                    await admissionGate.WaitAsync(ct);
                    try
                    {
                        StewardTimingRun.Mark("waiting for other computers to start", ignoreBelowMs: 20);
                        if (!await TryMakeRoomLockedAsync(ownerKey, null, first, ct)) return null;
                        StewardTimingRun.Mark("making room");
                        try { record = await orchestrator.CreateDesktopContainerAsync(steward.StewardID, targetAgent, ct: ct); }
                        catch (Exception ex) when (ex is Docker.DotNet.DockerImageNotFoundException
                            || ex is Docker.DotNet.DockerApiException && ex.Message.Contains("No such image", StringComparison.OrdinalIgnoreCase))
                        {
                            // Removed since it was last seen, by a cleanup or a reset of Docker.
                            imageCheckedUtc.Clear();
                            if (await EnsureImageAsync(orchestrator.ImageFor(steward.StewardID), ct) is { } problem) throw new InvalidOperationException(problem);
                            record = await orchestrator.CreateDesktopContainerAsync(steward.StewardID, targetAgent, ct: ct);
                        }
                    }
                    finally { admissionGate.Release(); }
                    starting[record.ContainerID] = DateTime.UtcNow;
                    created = true;
                }
                if (offer) slots.Offer(record.ContainerID, ownerKey, agentID, DateTime.UtcNow);
                else slots.Touch(record.ContainerID, ownerKey, agentID, DateTime.UtcNow, first);
                NoteUse(record);
                return new Acquired(record, created, resumed);
            }
            finally { provisionGate.Release(); }
        }

        /// <summary>Callers must never receive a computer whose screen was never seen. The error names the
        /// actual cause: display down, screen server crash-looping (with its own log), or stopped.</summary>
        private async Task ThrowUnlessVisibleAsync(DesktopContainerRecord record, DesktopReadiness readiness, CancellationToken ct)
        {
            if (readiness.Ok || readiness.Capabilities.GetValueOrDefault("frame") == "usable") return;
            string diagnostics = await DescribeDesktopFailureAsync(record, ct);
            throw new InvalidOperationException(
                $"The computer {Short(record.ContainerID)} did not show its screen in time. {readiness.Summary} " +
                $"Last capture error: {readiness.Capabilities.GetValueOrDefault("vnc-error", "none")}. Live container state — {diagnostics}");
        }

        /// <summary>Best-effort in-container probe for the framebuffer-timeout error message: which
        /// desktop processes are up and the tail of x11vnc's own log. Never throws — a diagnostic
        /// that fails must not mask the underlying readiness failure it is describing.</summary>
        private async Task<string> DescribeDesktopFailureAsync(DesktopContainerRecord record, CancellationToken ct)
        {
            const string probe =
                ContainerOrchestrator.AliveShellFunction +
                "set +e\n" +
                "echo \"xvfb=$(alive Xvfb && echo up || echo down)\"\n" +
                "echo \"x11vnc=$(alive x11vnc && echo up || echo down)\"\n" +
                "echo \"xfwm4=$(alive xfwm4 && echo up || echo down)\"\n" +
                "echo \"display=$(xdpyinfo -display :1 >/dev/null 2>&1 && echo up || echo down)\"\n" +
                "echo \"xsetroot=$(command -v xsetroot >/dev/null 2>&1 && echo present || echo missing)\"\n" +
                "echo \"--- x11vnc.log tail ---\"\n" +
                "tail -n 12 /tmp/x11vnc.log 2>/dev/null || echo \"(no x11vnc log)\"\n";
            try
            {
                using var diagTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                diagTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var result = await orchestrator.ExecuteDesktopShellAsync(record.ContainerID, probe, "/home/agent", 8, diagTimeout.Token);
                string text = (result.Stdout + (string.IsNullOrWhiteSpace(result.Stderr) ? "" : "\n" + result.Stderr)).Trim();
                return string.IsNullOrWhiteSpace(text)
                    ? "diagnostic probe returned no output."
                    : text.Replace("\r\n", " | ").Replace('\n', ' ').Trim();
            }
            catch (Exception ex)
            {
                return $"diagnostic probe could not run ({ex.Message}).";
            }
        }

        /// <summary>
        /// A frame is usable once the transport has delivered a STRUCTURALLY COMPLETE framebuffer:
        /// sane dimensions and at least width*height*4 bytes of pixel data. This is a rigid, confirmed
        /// signal rather than a heuristic — <see cref="VncTransport.CaptureFrameAsync"/> only returns
        /// after a full FramebufferUpdate covering the whole screen has been applied (it throws
        /// otherwise), so a frame that reaches this method already proves the RFB handshake succeeded
        /// and x11vnc is serving a live Xvfb display of the expected size.
        ///
        /// We deliberately do NOT judge pixel brightness. A dark desktop — a dark theme, a dark solid
        /// root, a fullscreen dark application — is a perfectly valid desktop. The previous luminance
        /// heuristic rejected those as "black" and was the direct cause of spurious "no usable
        /// framebuffer" readiness failures that left agents with a working desktop reported as broken.
        /// </summary>
        internal static bool IsCompleteFrame(byte[] bgra, int width, int height)
        {
            if (bgra == null || width < 320 || height < 200) return false;
            return bgra.LongLength >= checked((long)width * height * 4);
        }

        /// <summary>The transport for a container by ID, or null if unknown.</summary>
        public VncTransport? GetTransportByContainerID(string containerID)
        {
            var record = registry.All().FirstOrDefault(r => r.ContainerID == containerID && !r.Lost);
            return record == null ? null : GetTransport(record);
        }

        /// <summary>
        /// Everything Klives' remote-control input route needs for one container: how his input reaches
        /// it, the per-container action gate (so human input serialises with agent
        /// observe→act→settle transactions instead of interleaving mid-drag), and the registry
        /// record for steward/agent attribution. Null when the container is unknown or retired.
        /// </summary>
        public (Func<CancellationToken, Task<IDesktopInput>> Route, SemaphoreSlim ActionGate, DesktopContainerRecord Record)? GetRemoteControlByContainerID(string containerID)
        {
            var record = registry.All().FirstOrDefault(r => r.ContainerID == containerID && !r.Lost);
            if (record == null) return null;
            MarkViewed(containerID);
            return (ct => InputRouteAsync(containerID, ct),
                actionGates.GetOrAdd(record.ContainerID, _ => new SemaphoreSlim(1, 1)),
                record);
        }

        /// <summary>How input reaches a computer now: over VNC, or through its control program while VNC is away.
        /// Looked up for every use, because a restart gives a computer another port and closes its old connection.</summary>
        private Task<IDesktopInput> InputRouteAsync(string containerID, CancellationToken ct)
        {
            var record = registry.All().LastOrDefault(r => r.ContainerID == containerID && !r.Lost)
                ?? throw new InvalidOperationException("The computer no longer exists.");
            if (record.Suspended) throw new InvalidOperationException("The computer is asleep.");
            return ContainerToolAdapter.InputRouteAsync(GetTransport(record), DaemonFor(containerID), containerID, () => (record.Width, record.Height), ct);
        }

        /// <summary>Releases what a remote-control session left pressed, whichever way it was pressed.</summary>
        internal async Task ReleaseRemoteControlAsync(string containerID)
        {
            await ContainerToolAdapter.ReleaseDaemonInputsAsync(containerID);
            if (transports.TryGetValue(containerID, out var transport)) await ReleaseTransportInputsAsync(containerID, transport);
        }

        private VncTransport GetTransport(DesktopContainerRecord record)
        {
            if (transports.TryGetValue(record.ContainerID, out var existing) && existing.Port != record.VncHostPort)
                if (transports.TryRemove(new KeyValuePair<string, VncTransport>(record.ContainerID, existing))) existing.Dispose();
            return transports.GetOrAdd(record.ContainerID,
                _ => new VncTransport(vncHost, record.VncHostPort, log,
                    () => ComputerDaemonToken.VncPasswordFor(record.ContainerID)));
        }

        private async Task<DesktopReadiness> RestartDesktopAsync(DesktopContainerRecord record, string agentID, CancellationToken ct)
        {
            string ownerKey = $"{record.StewardID}/{record.AgentID ?? "shared"}";
            var provisionGate = provisioningGates.GetOrAdd(ownerKey, _ => new SemaphoreSlim(1, 1));
            await provisionGate.WaitAsync(ct);
            try
            {
                var actionGate = actionGates.GetOrAdd(record.ContainerID, _ => new SemaphoreSlim(1, 1));
                if (!await actionGate.WaitAsync(0, ct))
                    throw new InvalidOperationException("Desktop repair deferred while an action is in progress.");
                try
                {
                    if (inputLock.CurrentHolder(record.ContainerID) is { } holder && holder != agentID)
                        throw new InvalidOperationException("Desktop repair deferred while another agent controls it.");
                    try { await orchestrator.SuspendContainerAsync(record, ct); }
                    catch (OperationCanceledException) { stopping[record.ContainerID] = DateTime.UtcNow; throw; }
                    catch (ContainerDaemonTimeoutException) { stopping[record.ContainerID] = DateTime.UtcNow; }
                    await WaitUntilDownAsync(record.ContainerID, ct);
                    await orchestrator.ResumeContainerAsync(record, ct);
                    if (transports.TryRemove(record.ContainerID, out var transport)) transport.Dispose();
                }
                finally { actionGate.Release(); }
            }
            finally { provisionGate.Release(); }
            return await WatchUntilReadyAsync(record, WatchStart, frameIsEnough: false, ct);
        }

        /// <summary>Wakes a computer that exists. Whoever asks is served before the Stewards in line, and has to ask
        /// again when nothing came free meanwhile.</summary>
        public async Task ResumeDesktopAsync(string containerID, CancellationToken ct = default)
        {
            var record = registry.All().FirstOrDefault(r => r.ContainerID == containerID && !r.Lost)
                ?? throw new InvalidOperationException("Computer is missing; resume cannot recreate its filesystem.");
            string place = "klives/" + OwnerKey(record);
            DateTime asked = DateTime.UtcNow;
            IDisposable? waiting = null;
            (DesktopContainerRecord Record, bool WasAsleep)? got;
            try
            {
                while ((got = await TryResumeAsync(record, place, ct)) == null)
                {
                    if (waiting == null)
                    {
                        waiting = slots.Ask(place, new Steward { StewardID = record.StewardID }, record.AgentID ?? "shared", DateTime.UtcNow, first: true);
                        KeepLineMoving();
                    }
                    if (DateTime.UtcNow - asked >= ResumeWait)
                        throw new DesktopCapacityException($"All {await SlotCountAsync(ct)} computers this server can run are in use right now, and none came free within a minute. "
                            + "The agent that has had one longest was asked to finish; try again in about five minutes.");
                    await Task.Delay(SlotPoll, ct);
                }
            }
            finally { waiting?.Dispose(); slots.Withdraw(place, record.AgentID ?? "shared"); }
            var awake = got.Value.Record;
            if (got.Value.WasAsleep)
            {
                NotifyDesktopChanged(awake, "resumed");
                WelcomeBack(awake);
            }
            await ThrowUnlessVisibleAsync(awake, await WatchUntilReadyAsync(awake, WatchStart, frameIsEnough: true, ct), ct);
        }

        /// <summary>One try at waking a computer: null when there is no room for it now.</summary>
        private async Task<(DesktopContainerRecord Record, bool WasAsleep)?> TryResumeAsync(DesktopContainerRecord record, string place, CancellationToken ct)
        {
            string containerID = record.ContainerID;
            string ownerKey = OwnerKey(record);
            var provisionGate = provisioningGates.GetOrAdd(ownerKey, _ => new SemaphoreSlim(1, 1));
            await WaitForProvisioningAsync(ownerKey, provisionGate, ct);
            try
            {
                // It may have been rebuilt under a new container while this waited.
                if (registry.All().All(r => r.ContainerID != containerID))
                    record = registry.All().FirstOrDefault(r => r.StewardID == record.StewardID && r.AgentID == record.AgentID && !r.Lost)
                        ?? throw new InvalidOperationException("Computer is missing; resume cannot recreate its filesystem.");
                await admissionGate.WaitAsync(ct);
                bool asleep = record.Suspended;
                try
                {
                    if (asleep && !await TryMakeRoomLockedAsync(place, record.ContainerID, first: true, ct)) return null;
                    if (asleep) await StartSleepingAsync(record, ct);
                    else await orchestrator.ResumeContainerAsync(record, ct);
                }
                finally { admissionGate.Release(); }
                if (transports.TryRemove(record.ContainerID, out var transport)) transport.Dispose();
                slots.Touch(record.ContainerID, ownerKey, "klives", DateTime.UtcNow, withoutTurns: true);
                NoteUse(record);
                return (record, asleep);
            }
            finally { provisionGate.Release(); }
        }

        /// <summary>Stops an idle desktop in place. Returns true only when it was actually stopped.</summary>
        public async Task<bool> SuspendDesktopAsync(string containerID, CancellationToken ct = default)
        {
            var record = registry.All().FirstOrDefault(r => r.ContainerID == containerID && !r.Lost);
            if (record == null || record.Suspended) return false;
            string ownerKey = $"{record.StewardID}/{record.AgentID ?? "shared"}";
            var provisionGate = provisioningGates.GetOrAdd(ownerKey, _ => new SemaphoreSlim(1, 1));
            await provisionGate.WaitAsync(ct);
            try
            {
                // An acquisition since the reaper's snapshot wins over resource cleanup.
                if (DateTime.UtcNow - record.LastUsedAt < TimeSpan.FromMinutes(5)
                    || slots.IsHeld(containerID, DateTime.UtcNow)
                    || inputLock.CurrentHolder(containerID) != null) return false;
                var actionGate = actionGates.GetOrAdd(containerID, _ => new SemaphoreSlim(1, 1));
                if (!await actionGate.WaitAsync(0, ct)) return false;
                try
                {
                    await PutToSleepAsync(record, "nobody had used it for a while", ct);
                    NotifyDesktopChanged(record, "suspended");
                    return true;
                }
                finally { actionGate.Release(); }
            }
            finally { provisionGate.Release(); }
        }

        /// <summary>Tears down a container and its transport (agent retired / Steward completed).</summary>
        public async Task DisposeDesktopAsync(string containerID, CancellationToken ct = default)
        {
            var record = registry.All().FirstOrDefault(r => r.ContainerID == containerID);
            ForgetTurn(containerID);
            useSavedUtc.TryRemove(containerID, out _);
            stopping.TryRemove(containerID, out _);
            ComputerBackgroundJobs.Forget(containerID);
            if (record != null) slots.Leave(OwnerKey(record));
            if (actionGates.TryRemove(containerID, out var gate)) gate.Dispose();
            if (record != null)
            {
                string ownerKey = record.AgentID == null
                    ? $"{record.StewardID}/shared"
                    : $"{record.StewardID}/{record.AgentID}";
                if (provisioningGates.TryRemove(ownerKey, out var provisioningGate)) provisioningGate.Dispose();
            }
            await orchestrator.StopContainerAsync(containerID, ct);
            if (record != null) NotifyDesktopChanged(record, "removed");
        }

        private void NotifyDesktopChanged(DesktopContainerRecord record, string change)
        {
            try { DesktopChanged?.Invoke(record, change); }
            catch (Exception ex) { log($"Desktop lifecycle notification failed for {record.ContainerID}: {ex.Message}"); }
        }

        /// <summary>Wake cancellation/retirement cleanup: gives back the shared desktop's input lock and
        /// releases the keys and buttons still held on the desktops this agent uses, whichever route
        /// pressed them. A peer's own desktop is left alone.</summary>
        public async Task ReleaseAgentInputsAsync(string stewardID, string agentID)
        {
            foreach (var record in registry.ForSteward(stewardID))
            {
                inputLock.Release(record.ContainerID, agentID);
                if (record.Suspended || record.AgentID != null && record.AgentID != agentID) continue;
                // Klives is dragging or typing there right now. His session releases everything when it ends.
                if (DesktopTurns.KlivesControls(record.ContainerID)) continue;
                // Between actions, not in the middle of a peer's drag on a shared desktop; an action that
                // takes longer than this does not keep the input pressed.
                var actionGate = actionGates.GetOrAdd(record.ContainerID, _ => new SemaphoreSlim(1, 1));
                bool gated = false;
                try { gated = await actionGate.WaitAsync(TimeSpan.FromSeconds(5)); } catch (ObjectDisposedException) { }
                try
                {
                    await ContainerToolAdapter.ReleaseDaemonInputsAsync(record.ContainerID);
                    if (transports.TryGetValue(record.ContainerID, out var transport))
                        await ReleaseTransportInputsAsync(record.ContainerID, transport);
                }
                finally { if (gated) try { actionGate.Release(); } catch (ObjectDisposedException) { } }
            }
        }

        /// <summary>Releases what a desktop's VNC transport holds down, through the control daemon when the
        /// connection dropped with it still pressed. Best effort.</summary>
        internal async Task ReleaseTransportInputsAsync(string containerID, VncTransport transport)
        {
            try { await transport.ReleaseAllAsync(CancellationToken.None); } catch { }
            try { await transport.ReleaseHeldThroughAsync(DaemonFor(containerID)); } catch { }
        }
    }

    /// <summary>A desktop was not started because every slot the host can safely run is in use. Nothing is broken:
    /// the text says where in line the agent stands.</summary>
    public sealed class DesktopCapacityException : InvalidOperationException
    {
        public DesktopCapacityException(string message) : base(message) { }
    }
}
