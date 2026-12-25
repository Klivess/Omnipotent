using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.OmniDefence.Fingerprint;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// Cyberdefence service for Omnipotent. Tracks every API request, every
    /// authentication event, every KM profile action, and every IP that talks
    /// to KliveAPI. Provides Klives-only routes to query/filter the data and
    /// to ban / watch / honeypot / scan attacker IPs.
    /// </summary>
    public partial class OmniDefence : OmniService
    {
        private OmniDefenceStore store = null!;
        // Null until the gate file has been read, the first step of a start. The service counts as
        // active from the moment it starts, so request-path hooks must treat a null tracker as "not
        // ready yet", never dereference it. Until its records load (tracker.Loaded) it knows only
        // what the gate file held, and scoring is held.
        private volatile IpThreatTracker tracker = null!;
        private OmniDefenceOverviewSnapshot? overviewSnapshot;
        private OmniDefenceReadSnapshotCache? readSnapshots;
        // Start-up step by step, and the profile-link pass that follows it (both in OverviewStatus).
        internal readonly OmniDefenceStartupTrace startup = new();
        private volatile object? profileLinkStatus;
        private OmniDefenceScanner scanner = new();
        private static readonly HttpClient GeoIpClient = new() { Timeout = TimeSpan.FromSeconds(3) };

        // Discord notification dedupe state (separate from DB so it survives intra-request scenarios fast)
        private readonly ConcurrentDictionary<string, byte> recentlyScannedIps = new();
        private readonly ConcurrentDictionary<string, DateTime> lastScanByIp = new();
        private readonly ConcurrentDictionary<string, byte> geoLookupsInFlight = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> geoLookupCooldown = new(StringComparer.OrdinalIgnoreCase);

        // Cached set of routes registered as honeypots (route -> response kind)
        private readonly ConcurrentDictionary<string, string> honeypotRoutes = new(StringComparer.OrdinalIgnoreCase);

        // Cached set of blocked geographic regions (id -> row).
        private readonly ConcurrentDictionary<long, BlockedRegionRow> blockedRegions = new();
        private volatile BlockedRegionRow[] blockedRegionSnapshot = Array.Empty<BlockedRegionRow>();

        // Fingerprinting: per-IP signal aggregation + classification, and external intel.
        private FingerprintEngine? fingerprints;
        private IpIntelService? intel;
        private volatile OmniDefenceSettings settings = new();
        private readonly CancellationTokenSource intelCts = new();

        // Paced so a burst of new IPs doesn't earn a ban from the free geo service (a 429 would
        // otherwise read as a failure and cool down 6h).
        private readonly object geoRateLock = new();
        private readonly Queue<DateTime> geoRecentLookups = new();
        private const int GeoLookupsPerMinute = 40;

        public OmniDefence()
        {
            name = "OmniDefence";
            threadAnteriority = ThreadAnteriority.High;
        }

        public OmniDefenceStore Store => store;
        public IpThreatTracker Tracker => tracker;
        internal string? OverviewJson => overviewSnapshot?.CurrentJson;
        internal long OverviewBuildMs => overviewSnapshot?.LastBuildMs ?? 0;
        /// <summary>The overview builder names each step as it starts it, so a stalled build can say where it is.</summary>
        internal void OverviewStep(string step) => overviewSnapshot?.ReportStep(step);
        /// <summary>How the overview build is going. Answers whether or not an overview exists.</summary>
        /// <param name="showError">Whether to show why a start failed: the text can name files on the server.</param>
        internal object OverviewStatus(bool showError) => new
        {
            overview = overviewSnapshot?.Status(),
            auditQueue = store?.PendingAuditRows ?? 0,
            auditRowsDropped = store?.DroppedAuditRows ?? 0,
            readPoolTimeouts = store?.ReadPoolTimeouts ?? 0,
            // How long the last start took, step by step, or how far this one is.
            startup = startup.Status(showError),
            // The pass that follows start-up: which audit rows it read to link IPs to profiles.
            profileLinks = profileLinkStatus,
        };
        internal OmniDefenceReadSnapshotCache ReadSnapshots => readSnapshots
            ?? throw new InvalidOperationException("OmniDefence read snapshots are not running.");
        public OmniDefenceScanner Scanner => scanner;
        public FingerprintEngine? Fingerprints => fingerprints;
        public IpIntelService? Intel => intel;
        public OmniDefenceSettings Settings => settings;
        public string? RobotsTrapRoute => settings.RobotsTrapEnabled ? settings.RobotsTrapPath : null;

        protected override async void ServiceMain()
        {
            // Every step is named and timed (see OmniDefenceStartupTrace): whatever runs before
            // the routes open is how long the whole service is missing.
            startup.Begin();
            CloseRoutes();
            _ = ReportSlowStartupAsync();
            // Set once the fingerprints are in, or never will be. The overview's first full count waits for it.
            var fingerprintsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Directory.CreateDirectory(OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniDefenceDirectory));
                store = new OmniDefenceStore(OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniDefenceDatabaseFile));

                store.OverviewCounts.FullCountsAfter = fingerprintsRead.Task;

                // The gate first, from its own small file: it needs no database, so blocked IPs and
                // honeypot routes are judged from the first request of the start. Until the records
                // below have loaded, requests are recorded but their scoring is held.
                var records = new IpThreatTracker(store) { AutoEscalated = OnAutoEscalated };
                await startup.Step("gate", () =>
                {
                    LoadGateSnapshot(records);
                    return Task.CompletedTask;
                });
                lock (heldLock)
                {
                    // A restarted service starts over: hold again until this start's records load.
                    // Swapped under the same lock that opens scoring, so an earlier start still
                    // finishing can never open it on these records while they are empty.
                    scoringOpen = false;
                    heldScoring = new();
                    heldOverCap = 0;
                    tracker = records;
                }

                // The routes next, beside the rest of the start and not timed with it: they need no
                // database to exist, and answer "still loading" until OpenRoutes below. They used
                // to register last, and until then every one of them was "Route not found".
                Task routes = OmniDefenceRoutes.RegisterAsync(this);

                // Three steps of its own: opening the database, checking the schema, scrubbing
                // settings audits.
                await store.InitializeAsync(startup.Step);

                // Audit rows are batched, so a shutdown between flushes would drop the
                // tail of the log. Commit what is queued on the way out.
                ServiceQuitRequest += () => { try { store.ShutdownAsync().GetAwaiter().GetResult(); } catch { } };
                // So would the scores and statuses changed since the last flush.
                ServiceQuitRequest += () => { try { if (records.Loaded) records.PersistAllDirtyAsync().GetAwaiter().GetResult(); } catch { } };

                await startup.Step("settings", LoadSettingsAsync);
                OmniDefenceStore.ReadCost? ipCost = null;
                // A setting that cannot be read, or not in time, leaves the switch on and never the start waiting.
                try { store.ParallelRecordLoad = await GetBoolOmniSetting(ParallelRecordLoadSetting, defaultValue: true).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                await startup.Step("IP records", async () => ipCost = await tracker.LoadAsync());
                if (ipCost != null) startup.Detail("IP records", ipCost.ToString());
                // Straight after the records, so no later step that fails can leave scoring off. A
                // held request whose IP falls in a blocked region is caught by the gate's region
                // check on its next request, once the regions below have loaded.
                await startup.Step("held requests", () => OpenScoringAsync(records));

                await startup.Step("honeypot routes", async () =>
                {
                    var stored = await store.ListHoneypotRoutesAsync();
                    // The database decides: a route the gate file still listed was removed after the
                    // file was last written.
                    var kept = new HashSet<string>(stored.Select(hp => hp.Route), StringComparer.OrdinalIgnoreCase);
                    foreach (var route in honeypotRoutes.Keys)
                    {
                        if (!kept.Contains(route)) honeypotRoutes.TryRemove(route, out _);
                    }
                    foreach (var hp in stored)
                    {
                        honeypotRoutes[hp.Route] = hp.ResponseKind;
                    }
                    await EnsureRobotsTrapAsync();
                });

                await startup.Step("blocked regions", async () =>
                {
                    foreach (var region in await store.ListBlockedRegionsAsync())
                    {
                        blockedRegions[region.Id] = region;
                    }
                    RefreshBlockedRegionSnapshot();
                });

                // Records and honeypot routes are in from the database: write the gate file the next
                // start will read.
                SaveGateSnapshotSafely();
                ServiceQuitRequest += SaveGateSnapshotSafely;

                await ServiceLog($"OmniDefence active. Loaded {tracker.All().Count()} IP records ({ipCost}), {honeypotRoutes.Count} honeypot routes, {blockedRegions.Count} blocked regions.");

                await startup.Step("snapshots", () =>
                {
                    // The overview is expensive to aggregate. Load a recent durable body
                    // immediately, then keep rebuilding it on a single background worker.
                    string overviewPath = Path.Combine(
                        OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniDefenceDirectory),
                        "overview.snapshot.json");
                    var snapshot = new OmniDefenceOverviewSnapshot(overviewPath,
                        BuildOverviewAsync,
                        ex => _ = ServiceLogError(ex, "OmniDefence overview refresh failed."));
                    overviewSnapshot = snapshot;
                    snapshot.LoadFromDisk();
                    var refreshCts = new CancellationTokenSource();
                    ServiceQuitRequest += () =>
                    {
                        refreshCts.Cancel();
                        snapshot.SaveOnStop();
                    };
                    _ = Task.Run(() => snapshot.RunAsync(refreshCts.Token));

                    var reads = new OmniDefenceReadSnapshotCache(Path.Combine(
                        OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniDefenceDirectory), "read-snapshots"),
                        ex => _ = ServiceLogError(ex, "OmniDefence read snapshot refresh failed."),
                        msg => _ = ServiceLog(msg));
                    reads.RemoveLegacyAuditSnapshots();
                    readSnapshots = reads;
                    var readCts = new CancellationTokenSource();
                    ServiceQuitRequest += () => readCts.Cancel();
                    reads.Start(readCts.Token);
                    OmniDefenceRoutes.WarmDefaultRequests(this);
                    return Task.CompletedTask;
                });

                // Periodic flush so threat scores survive restarts.
                _ = PeriodicFlushLoop();

                // Registered long ago; a registration that failed fails the start here, as it always did.
                await startup.Step("routes", () => routes);

                startup.Ready();
                OpenRoutes(records);
                await ServiceLog($"OmniDefence start-up took {startup.Summary()}.");

                // After the routes, never before them: nothing on the start path waits for these.
                _ = Task.Run(() => FinishStartupAsync(fingerprintsRead));
            }
            catch (Exception ex)
            {
                fingerprintsRead.TrySetResult();
                startup.Failed(ex);
                await ServiceLogError(ex, "OmniDefence failed to start.");
            }
        }

        /// <summary>Off: start-up reads the IP records with one statement, one page at a time. Read once, at a start.</summary>
        internal const string ParallelRecordLoadSetting = "OmniDefence_ParallelRecordLoad";

        /// <summary>Off: every overview build walks its windows of the request log again. Read before each build.</summary>
        internal const string OverviewRunningCountsSetting = "OmniDefence_OverviewRunningCounts";
        private bool overviewRunningCounts = true;

        private async Task<string> BuildOverviewAsync()
        {
            // A setting that cannot be read leaves the switch as it was.
            try { overviewRunningCounts = await GetBoolOmniSetting(OverviewRunningCountsSetting, defaultValue: true); } catch { }
            if (!overviewRunningCounts) store.OverviewCounts.Forget();
            return await OmniDefenceRoutes.BuildOverviewJsonAsync(this, overviewRunningCounts);
        }

        /// <summary>
        /// What start-up leaves until the routes answer. Loading the fingerprint engine and its intel
        /// took 193.8 s of a 318.5 s start on 11 Nov 2026, and every /omnidefence route waited for
        /// it. The engine queues signals and commands until it has loaded, and each route answers
        /// without it, so it now loads once the service is up. The profile links follow: they read
        /// only the audit rows added since the last start. One after the other, on the one read slot
        /// for background work, and the fingerprints before the overview's first full count, which
        /// can hold that slot for minutes.
        /// </summary>
        private async Task FinishStartupAsync(TaskCompletionSource fingerprintsRead)
        {
            try { await startup.Step("fingerprinting", StartFingerprintingAsync); }
            finally { fingerprintsRead.TrySetResult(); }
            await CatchUpProfileLinksAsync();
        }

        /// <summary>
        /// A start that overruns says so, once, naming its step. A slow one used to leave only
        /// "Started service." in the log while no /omnidefence route worked.
        /// </summary>
        private async Task ReportSlowStartupAsync()
        {
            try { await Task.Delay(OmniDefenceStartupTrace.SlowAfter, cancellationToken?.Token ?? CancellationToken.None); }
            catch (OperationCanceledException) { return; }
            if (!startup.Running) return;
            await ServiceLogError(new TimeoutException(
                $"OmniDefence start-up has run for over {OmniDefenceStartupTrace.SlowAfter.TotalMinutes:0} minutes and is still in step '{startup.CurrentStep}'. " +
                "The steps after it wait for it, and every /omnidefence route answers \"still loading\" until then."));
        }

        /// <summary>
        /// Score-based Watch/Block transitions get an IP event like every manual one, and are saved
        /// with it: a deploy kills the process, and a block left to the 30 s flush was lost with it
        /// while its event said the IP was blocked.
        /// </summary>
        internal void OnAutoEscalated(IpRecord rec, string previous, string current)
        {
            string? reason;
            double score;
            lock (rec) { reason = rec.LastBlockReason; score = rec.ThreatScore; }
            var row = new IpEventRow
            {
                UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Ip = rec.Ip,
                Kind = "Auto" + current,
                Detail = current == nameof(IpThreatTracker.IpStatus.Blocked) && reason != null
                    ? reason
                    : $"Threat score {score:F0} (was {previous})"
            };
            _ = Task.Run(() => SaveEscalationAsync(rec, row, OmniDefenceGateSnapshot.ActsAtTheGate(current)));
            readSnapshots?.Invalidate(OmniDefenceReadSnapshotCache.KeyFor("ip", rec.Ip));
        }

        private async Task SaveEscalationAsync(IpRecord rec, IpEventRow row, bool gateChanged)
        {
            try { await tracker.PersistAsync(rec); }
            catch (Exception ex)
            {
                tracker.MarkDirty(rec.Ip); // the 30 s flush retries it
                await ServiceLogError(ex, "OmniDefence could not save an automatic status change at once; the periodic flush retries it.");
            }
            await RecordIpEventAsync(row);
            if (gateChanged) await SaveGateSnapshotSoonAsync();
        }

        private int gateSaveQueued;

        /// <summary>Writes the gate file a second from now, once for however many blocks arrive meanwhile: it is built from every record.</summary>
        private async Task SaveGateSnapshotSoonAsync()
        {
            if (Interlocked.Exchange(ref gateSaveQueued, 1) == 1) return;
            await Task.Delay(TimeSpan.FromSeconds(1));
            // Cleared before the file is built, so a block that just misses it queues the next one.
            Interlocked.Exchange(ref gateSaveQueued, 0);
            SaveGateSnapshotSafely();
        }

        private async Task PeriodicFlushLoop()
        {
            while (cancellationToken == null || !cancellationToken.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken?.Token ?? CancellationToken.None); }
                catch (OperationCanceledException) { return; }
                try { await tracker.PersistAllDirtyAsync(); }
                catch (Exception ex) { await ServiceLogError(ex, "OmniDefence periodic flush failed."); }
                SaveGateSnapshotSafely();
                await SendAlertDigestIfDueAsync(DateTime.UtcNow);
            }
        }

        // ------------------------------------------------------------------
        //  Start-up: the gate before the records, scoring after them
        // ------------------------------------------------------------------

        // Requests that arrive before the IP records have loaded are recorded at once but scored
        // only once the records are in. Scored on arrival, each one made a blank record for its IP;
        // its first write (the geo lookup's) overwrote the stored row's status, score and counts, so
        // an IP blocked before the restart could come back as Normal.
        private readonly object heldLock = new();
        private List<(RequestRow Row, RequestOutcome Outcome)> heldScoring = new();
        private volatile bool scoringOpen;
        private long heldOverCap;

        /// <summary>Requests held for scoring at most; beyond it they are recorded but never scored.</summary>
        internal const int MaxHeldRequests = 20_000;

        // The gate file's text as last read or written, so an unchanged gate is never rewritten.
        private readonly object gateSnapshotLock = new();
        private string? lastGateSnapshot;
        internal string? gateSnapshotPathForTests;

        private string GateSnapshotPath => gateSnapshotPathForTests ?? Path.Combine(
            OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniDefenceDirectory), OmniDefenceGateSnapshot.FileName);

        /// <summary>Tests: a service over this store and tracker, where start-up stands before the records load.</summary>
        internal void UseStoreForTests(OmniDefenceStore testStore, IpThreatTracker testTracker)
        {
            store = testStore;
            tracker = testTracker;
        }

        private void LoadGateSnapshot(IpThreatTracker records)
        {
            string path = GateSnapshotPath;
            var contents = OmniDefenceGateSnapshot.TryRead(path, out string? text, out string? problem);
            if (contents == null)
            {
                startup.Detail("gate", problem ?? "no gate snapshot");
                return;
            }
            var (ips, routes) = ApplyGateSnapshot(records, contents);
            lock (gateSnapshotLock) lastGateSnapshot = text;
            double ageMinutes = (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMinutes;
            startup.Detail("gate", $"{ips} IPs and {routes} honeypot routes from a file written {ageMinutes:0} min before");
        }

        /// <summary>Hands the gate file's IPs to the tracker and its honeypot routes to the gate.</summary>
        internal (int Ips, int Routes) ApplyGateSnapshot(IpThreatTracker records, OmniDefenceGateSnapshot.Contents contents)
        {
            int ips = records.PreloadGate(contents.Ips);
            foreach (var kv in contents.Honeypots) honeypotRoutes[kv.Key] = kv.Value;
            return (ips, contents.Honeypots.Count);
        }

        /// <summary>
        /// Writes the gate file when the gate has changed since it was last written. Never before the
        /// records have loaded: a file written from part of them would hide blocks from the next start.
        /// </summary>
        internal bool SaveGateSnapshotIfChanged()
        {
            // Built inside the lock: two saves at once (the 30 s flush and shutdown) must not let
            // the older state be the one left on disk.
            lock (gateSnapshotLock)
            {
                var records = tracker;
                if (records is null || !records.Loaded) return false;
                string json = OmniDefenceGateSnapshot.Build(records.All(), honeypotRoutes);
                if (json == lastGateSnapshot) return false;
                OmniDefenceGateSnapshot.Write(GateSnapshotPath, json);
                lastGateSnapshot = json;
                return true;
            }
        }

        private void SaveGateSnapshotSafely()
        {
            try { SaveGateSnapshotIfChanged(); }
            catch (Exception ex) { _ = ServiceLogError(ex, "OmniDefence could not write its gate snapshot; the next start judges callers only once its records load."); }
        }

        /// <summary>True when the request was held for scoring because the records have not loaded yet.</summary>
        private bool HoldUntilLoaded(RequestRow row, RequestOutcome outcome)
        {
            if (scoringOpen) return false;
            lock (heldLock)
            {
                if (scoringOpen) return false;
                if (heldScoring.Count >= MaxHeldRequests) heldOverCap++;
                else heldScoring.Add((ScoringCopy(row), outcome));
                return true;
            }
        }

        /// <summary>What scoring and alerting read from a row: no body or headers held in memory.</summary>
        private static RequestRow ScoringCopy(RequestRow row) => new()
        {
            UtcTimestamp = row.UtcTimestamp,
            Ip = row.Ip,
            Method = row.Method,
            Route = row.Route,
            Query = row.Query,
            StatusCode = row.StatusCode,
            MatchedRoute = row.MatchedRoute,
            ProfileId = row.ProfileId,
            ProfileName = row.ProfileName,
            ProfileRank = row.ProfileRank,
            UserAgent = row.UserAgent,
            DenyReason = row.DenyReason,
        };

        /// <summary>
        /// Scores the requests held while <paramref name="records"/> loaded, in arrival order; from
        /// here on each is scored as it arrives. Does nothing unless they are the service's current,
        /// loaded records: a start overtaken by a restart must not open scoring on the new start's
        /// records while they are still empty.
        /// </summary>
        internal Task OpenScoringAsync(IpThreatTracker records)
        {
            List<(RequestRow Row, RequestOutcome Outcome)> held;
            long overCap;
            lock (heldLock)
            {
                if (!ReferenceEquals(tracker, records) || !records.Loaded) return Task.CompletedTask;
                held = heldScoring;
                heldScoring = new();
                scoringOpen = true;
                overCap = heldOverCap;
            }
            int failed = 0;
            foreach (var (row, outcome) in held)
            {
                try { Score(records, row, outcome); }
                catch { failed++; }
            }
            startup.Detail("held requests", $"{held.Count} scored" +
                (overCap > 0 ? $", {overCap} over the cap of {MaxHeldRequests} recorded but not scored" : "") +
                (failed > 0 ? $", {failed} failed" : ""));
            return Task.CompletedTask;
        }

        private void Score(IpThreatTracker records, RequestRow row, RequestOutcome outcome)
        {
            records.LinkProfile(records.GetOrCreate(row.Ip!), row.ProfileId, row.ProfileName, row.ProfileRank, row.UtcTimestamp);
            outcome = ScoringOutcome(row, outcome);
            var rec = records.RecordOutcome(row.Ip!, outcome);
            _ = EnrichIpRecordAsync(rec);
            if (string.IsNullOrWhiteSpace(rec.AssociatedProfileId)) _ = MaybeAlertAsync(rec, row, outcome);
        }

        // ------------------------------------------------------------------
        //  Pre-dispatch hook from KliveAPI
        // ------------------------------------------------------------------

        /// <summary>
        /// Gate decision for one request. Until the IP records have loaded it judges by the gate file
        /// read at the start; before even that (well under a second) there is nothing to judge with,
        /// so requests pass: a null tracker used to throw here, and KliveAPI answered every request on
        /// the server with a 500 for as long as the store took to open.
        /// </summary>
        public IpThreatTracker.GateDecision EvaluateRequestGate(string ip, string route)
        {
            var records = tracker;
            if (string.IsNullOrEmpty(ip) || records is null) return IpThreatTracker.GateDecision.Allow;
            if (records.IsLinkedToKlives(ip)) return IpThreatTracker.GateDecision.Allow;
            var decision = records.Evaluate(ip);
            // A blocked IP gets the plain 403 on a trap route too, not a junk body at the server's expense.
            if (decision == IpThreatTracker.GateDecision.Block) return decision;
            // For every other status a trap route is a trap.
            if (honeypotRoutes.ContainsKey(route)) return IpThreatTracker.GateDecision.Honeypot;
            if (decision != IpThreatTracker.GateDecision.Allow) return decision;

            var rec = records.Get(ip);
            if (TryApplyBlockedRegion(rec, out string regionReason))
            {
                _ = PersistRegionBlockAsync(rec!, regionReason);
                return IpThreatTracker.GateDecision.Block;
            }

            return IpThreatTracker.GateDecision.Allow;
        }

        public bool IsLinkedToKlives(string ip) => tracker?.IsLinkedToKlives(ip) == true;

        /// <summary>
        /// Registers an auth failure for the IP and returns the count of failures
        /// within the last 10 minutes (including this one). KliveAPI uses this to
        /// fast-fail the first few failures (stale cookies) and tarpit only repeat
        /// offenders.
        /// </summary>
        public int RegisterAuthFailure(string ip)
            => tracker?.RecordAuthFailureAndCount(ip, TimeSpan.FromMinutes(10)) ?? 0;

        public bool IsHoneypotRoute(string route) => honeypotRoutes.ContainsKey(route);

        // ------------------------------------------------------------------
        //  Recording API (called from KliveAPI ProcessRequestAsync / KMProfileManager etc.)
        // ------------------------------------------------------------------

        public async Task RecordRequestAsync(RequestRow row, RequestOutcome outcome)
        {
            try
            {
                // With no tracker there is nothing to score against (they used to throw here and log
                // one error per request); with one whose records are still loading, scoring is held.
                var records = tracker;
                if (!string.IsNullOrEmpty(row.Ip) && records is not null && !HoldUntilLoaded(row, outcome))
                {
                    Score(records, row, outcome);
                }
                // Queued, not inserted: this runs in the finally of every API request, so
                // a per-row transaction here sets the write lock's arrival rate to the
                // site's total traffic and every reader queues behind it.
                store?.EnqueueRequest(row);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "OmniDefence RecordRequestAsync failed.");
            }
        }

        /// <summary>
        /// KliveAPI reports every unknown route as NotFound. For scoring, a path that only exploit
        /// tooling asks for (<see cref="ProbePatterns"/>) is a probe: it used to score the same +0.5
        /// as a typo, so scanners fired hundreds of /.env and /.git requests before any block.
        /// </summary>
        internal static RequestOutcome ScoringOutcome(RequestRow row, RequestOutcome outcome)
        {
            if (outcome == RequestOutcome.NotFound && !row.MatchedRoute && ProbePatterns.IsProbe(row.Route, row.Query))
                return RequestOutcome.Probe;
            return outcome;
        }

        public async Task RecordAuthEventAsync(AuthEventRow row)
        {
            try { await store.InsertAuthEventAsync(row); }
            catch (Exception ex) { await ServiceLogError(ex, "OmniDefence RecordAuthEventAsync failed."); }
        }

        public async Task RecordProfileAction(KMProfileManager.KMProfile? profile, string category, string action, object? detail = null, string? ip = null)
        {
            try
            {
                var row = new ProfileActionRow
                {
                    UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    ProfileId = profile?.UserID,
                    ProfileName = profile?.Name,
                    Ip = ip,
                    Category = category ?? "",
                    Action = action ?? "",
                    DetailJson = detail == null ? null : JsonConvert.SerializeObject(detail)
                };
                await store.InsertProfileActionAsync(row);
            }
            catch (Exception ex) { await ServiceLogError(ex, "OmniDefence RecordProfileAction failed."); }
        }

        public async Task RecordIpEventAsync(IpEventRow row)
        {
            try { await store.InsertIpEventAsync(row); }
            catch (Exception ex) { await ServiceLogError(ex, "OmniDefence RecordIpEventAsync failed."); }
        }

        /// <summary>
        /// Links IPs to the profile that last used them, from audit rows added since the last pass
        /// (<see cref="IpThreatTracker.CatchUpProfileLinksAsync"/>). Runs once start-up is over, in
        /// the background. It used to run inside start-up as one query over the whole request log,
        /// and everything after it waited: on 10 Nov 2026 the routes were still missing 82 and 92
        /// minutes after two starts.
        /// </summary>
        private async Task CatchUpProfileLinksAsync()
        {
            static object Status(bool running, IpThreatTracker.ProfileLinkPass? pass, long? ms, string? error) => new
            {
                running,
                fromId = pass?.FromId,
                throughId = pass?.ThroughId,
                rowsRead = pass?.RowsRead,
                ms,
                error,
            };

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            long Elapsed() => (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            profileLinkStatus = Status(true, null, null, null);
            try
            {
                var pass = await tracker.CatchUpProfileLinksAsync(
                    cancellationToken: cancellationToken?.Token ?? CancellationToken.None);
                profileLinkStatus = Status(false, pass, Elapsed(), null);
            }
            catch (OperationCanceledException)
            {
                profileLinkStatus = Status(false, null, Elapsed(), "cancelled");
            }
            catch (Exception ex)
            {
                profileLinkStatus = Status(false, null, Elapsed(), ex.Message);
                await ServiceLogError(ex, "OmniDefence profile link catch-up failed.");
            }
        }

        private async Task EnrichIpRecordAsync(IpRecord rec)
        {
            if (rec == null || string.IsNullOrWhiteSpace(rec.Ip)) return;
            lock (rec)
            {
                bool hasDetailedGeo = (!string.IsNullOrWhiteSpace(rec.City) || !string.IsNullOrWhiteSpace(rec.Region) || !string.IsNullOrWhiteSpace(rec.Isp) || !string.IsNullOrWhiteSpace(rec.Org)) && rec.Latitude.HasValue && rec.Longitude.HasValue;
                bool isKnownPrivate = string.Equals(rec.Country, "Private", StringComparison.OrdinalIgnoreCase) && string.Equals(rec.Asn, "Local", StringComparison.OrdinalIgnoreCase);
                // Records geolocated before the hosting/proxy/mobile flags existed get one more lookup.
                bool hasNetworkFlags = rec.IsHosting.HasValue;
                if (isKnownPrivate || (hasDetailedGeo && hasNetworkFlags))
                {
                    if (hasDetailedGeo) _ = EnforceBlockedRegionsAsync(rec);
                    return;
                }
            }

            if (!geoLookupsInFlight.TryAdd(rec.Ip, 0)) return;
            try
            {
                if (geoLookupCooldown.TryGetValue(rec.Ip, out var lastFail) && DateTime.UtcNow - lastFail < TimeSpan.FromHours(6)) return;

                if (!IPAddress.TryParse(rec.Ip, out var address) || IsPrivateOrLocalAddress(address))
                {
                    lock (rec)
                    {
                        rec.Country = "Private";
                        rec.Asn = "Local";
                        rec.City = null;
                        rec.Region = null;
                        rec.Isp = null;
                        rec.Org = null;
                        rec.Latitude = null;
                        rec.Longitude = null;
                    }
                    await tracker.PersistAsync(rec);
                    return;
                }

                if (!TryTakeGeoLookupSlot()) return; // over the rate limit: the next request retries
                // HTTPS only: the reply decides region blocks and classification.
                var result = ParseGeoIp(await GeoIpClient.GetStringAsync(GeoIpUrl(rec.Ip)));
                if (result != null)
                {
                    lock (rec)
                    {
                        rec.Country = string.IsNullOrWhiteSpace(result.CountryCode) ? result.Country : result.CountryCode;
                        rec.Asn = result.Asn;
                        rec.City = result.City;
                        rec.Region = result.RegionName;
                        rec.Isp = result.Isp;
                        rec.Org = result.Org;
                        rec.Latitude = result.Latitude;
                        rec.Longitude = result.Longitude;
                        rec.IsHosting = result.Hosting;
                        rec.IsProxy = result.Proxy;
                        rec.IsMobile = result.Mobile;
                        rec.Timezone = result.Timezone;
                        rec.AsName = result.AsName;
                    }
                    // A located IP without its network flags is asked about again, but not on every request.
                    if (!result.Hosting.HasValue) geoLookupCooldown[rec.Ip] = DateTime.UtcNow;
                    await tracker.PersistAsync(rec);
                    fingerprints?.Reclassify(rec.Ip);
                    await RecordIpEventAsync(new IpEventRow
                    {
                        UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        Ip = rec.Ip,
                        Kind = "GeoIP",
                        Detail = JsonConvert.SerializeObject(new { result.Country, result.CountryCode, result.RegionName, result.City, result.Zip, result.Isp, result.Org, result.Asn, result.AsName, result.Latitude, result.Longitude, result.Timezone, result.Hosting, result.Proxy, result.Mobile })
                    });
                    await EnforceBlockedRegionsAsync(rec);
                }
                else
                {
                    geoLookupCooldown[rec.Ip] = DateTime.UtcNow;
                }
            }
            catch
            {
                geoLookupCooldown[rec.Ip] = DateTime.UtcNow;
            }
            finally
            {
                geoLookupsInFlight.TryRemove(rec.Ip, out _);
            }
        }

        private static bool IsPrivateOrLocalAddress(IPAddress address)
        {
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254);
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.ToString().StartsWith("fc", StringComparison.OrdinalIgnoreCase) || address.ToString().StartsWith("fd", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        internal static string GeoIpUrl(string ip) => $"https://api.ipquery.io/{ip}?format=json";

        /// <summary>One geo lookup's answer. The property names are those of the stored GeoIP event.</summary>
        internal sealed class GeoIpResult
        {
            public string? Country;
            public string? CountryCode;
            public string? RegionName;
            public string? City;
            public string? Zip;
            public string? Isp;
            public string? Org;
            public string? Timezone;
            /// <summary>Number and holder, "AS15169 Google LLC".</summary>
            public string? Asn;
            public string? AsName;
            public double? Latitude;
            public double? Longitude;
            public bool? Hosting;
            /// <summary>Any known exit: proxy, VPN or Tor.</summary>
            public bool? Proxy;
            public bool? Mobile;
        }

        /// <summary>Reads a geo reply; null when it does not say where the IP is (the service answers an unallocated IP with a blank country near 0,0).</summary>
        internal static GeoIpResult? ParseGeoIp(string json)
        {
            var reply = JObject.Parse(json);
            var location = reply["location"] as JObject;
            var network = reply["isp"] as JObject;
            var risk = reply["risk"] as JObject;

            static string? Text(JObject? from, string key) =>
                from?[key]?.ToString() is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
            static double? Number(JObject? from, string key) =>
                from?[key] is { Type: JTokenType.Float or JTokenType.Integer } value ? value.Value<double>() : null;
            static bool? Flag(JObject? from, string key) =>
                from?[key] is { Type: JTokenType.Boolean } value ? value.Value<bool>() : null;

            string? country = Text(location, "country"), countryCode = Text(location, "country_code");
            if (country == null && countryCode == null) return null;

            string? org = Text(network, "org");
            string asn = $"{Text(network, "asn")} {org}".Trim();
            bool?[] exits = { Flag(risk, "is_proxy"), Flag(risk, "is_vpn"), Flag(risk, "is_tor") };
            return new GeoIpResult
            {
                Country = country,
                CountryCode = countryCode,
                RegionName = Text(location, "state"),
                City = Text(location, "city"),
                Zip = Text(location, "zipcode"),
                Isp = Text(network, "isp"),
                Org = org,
                Timezone = Text(location, "timezone"),
                Asn = asn.Length == 0 ? null : asn,
                AsName = org,
                Latitude = Number(location, "latitude"),
                Longitude = Number(location, "longitude"),
                Hosting = Flag(risk, "is_datacenter"),
                Proxy = exits.Any(e => e == true) ? true : exits.Any(e => e.HasValue) ? false : null,
                Mobile = Flag(risk, "is_mobile"),
            };
        }

        private bool TryTakeGeoLookupSlot()
        {
            lock (geoRateLock)
            {
                var cutoff = DateTime.UtcNow.AddMinutes(-1);
                while (geoRecentLookups.Count > 0 && geoRecentLookups.Peek() < cutoff) geoRecentLookups.Dequeue();
                if (geoRecentLookups.Count >= GeoLookupsPerMinute) return false;
                geoRecentLookups.Enqueue(DateTime.UtcNow);
                return true;
            }
        }

        // ------------------------------------------------------------------
        //  Discord notifier (replaces the per-request spam)
        // ------------------------------------------------------------------

        /// <summary>
        /// Whether this request may raise "new attacker" / escalation alerts. Over 60 days, 26 of the 33
        /// IPs that alerted were people on the KM website (17 with real-input beacon proof): its
        /// logged-out page guard and expired sessions arrive as WebsiteNoProfile, which counted as
        /// an unauth attempt. Scanners, meanwhile, only produce 404s and never alerted at all.
        /// </summary>
        internal static bool IsAlertable(IpRecord rec, RequestRow row, RequestOutcome outcome)
        {
            if (outcome == RequestOutcome.HoneypotHit) return true;
            if (row.DenyReason == null && row.StatusCode < 400) return false; // only alert on suspicious activity
            if (outcome == RequestOutcome.WebsiteNoProfile) return false;
            string? cls;
            lock (rec) cls = rec.Classification;
            return !(IpThreatTracker.IsProvenPerson(cls) || cls == nameof(IpClass.LikelyHuman));
        }

        private async Task MaybeAlertAsync(IpRecord rec, RequestRow row, RequestOutcome outcome)
        {
            try
            {
                if (rec == null) return;
                if (!IsAlertable(rec, row, outcome)) return;

                bool first;
                int? escalation = null;
                lock (rec)
                {
                    first = rec.FirstAlertedUtc == null && (rec.UnauthAttempts >= tracker.FirstAlertThreshold || outcome == RequestOutcome.HoneypotHit);
                    if (first)
                    {
                        rec.FirstAlertedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        rec.LastAlertedUtc = rec.FirstAlertedUtc;
                        rec.EscalationLevel = 1;
                    }
                    else if (rec.EscalationLevel < 2 && rec.UnauthAttempts >= tracker.Escalation2Threshold)
                    {
                        rec.EscalationLevel = 2;
                        escalation = 2;
                        rec.LastAlertedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    }
                    else if (rec.EscalationLevel < 3 && rec.UnauthAttempts >= tracker.Escalation3Threshold)
                    {
                        rec.EscalationLevel = 3;
                        escalation = 3;
                        rec.LastAlertedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    }
                }

                // Alert bookkeeping mutated the record; ensure it survives the next flush.
                if (first || escalation.HasValue) tracker.MarkDirty(rec.Ip);

                if (first)
                {
                    var builder = KliveBotDiscord.MakeSimpleEmbed(
                        $"OmniDefence: New attacker detected ({rec.Ip})",
                        BuildAlertDescription(rec, row, outcome == RequestOutcome.HoneypotHit ? "Requested a honeypot route" : "First detection"),
                        DiscordColor.Yellow);
                    await SendAlertAsync(OmniDefenceAlertBudget.Kind.NewAttacker, rec.Ip, builder);
                }
                if (escalation.HasValue)
                {
                    var color = escalation == 3 ? DiscordColor.Red : DiscordColor.Orange;
                    var builder = KliveBotDiscord.MakeSimpleEmbed(
                        $"OmniDefence: Escalation L{escalation} ({rec.Ip})",
                        BuildAlertDescription(rec, row, $"Escalated to level {escalation}"),
                        color);
                    await SendAlertAsync(OmniDefenceAlertBudget.Kind.Escalation, rec.Ip, builder);
                }
            }
            catch (Exception ex) { await ServiceLogError(ex, "OmniDefence MaybeAlertAsync failed."); }
        }

        private static string BuildAlertDescription(IpRecord rec, RequestRow row, string reason)
        {
            return $"**Reason:** {reason}\n" +
                   $"**IP:** `{rec.Ip}`\n" +
                   $"**Threat score:** {rec.ThreatScore:F0}\n" +
                   $"**Unauth attempts:** {rec.UnauthAttempts}\n" +
                   $"**Total requests:** {rec.TotalRequests}\n" +
                   $"**Status:** {rec.Status}\n" +
                   $"**Last route:** `{row.Method} {row.Route}`\n" +
                   $"**User-agent:** {row.UserAgent ?? "(none)"}";
        }

        public async Task SendBlockNotificationAsync(IpRecord rec, string actor)
        {
            try
            {
                var builder = KliveBotDiscord.MakeSimpleEmbed(
                    $"OmniDefence: IP blocked ({rec.Ip})",
                    $"**Actor:** {actor}\n" +
                    $"**Reason:** {rec.LastBlockReason ?? "(none)"}\n" +
                    $"**Threat score:** {rec.ThreatScore:F0}\n" +
                    $"**Unauth attempts:** {rec.UnauthAttempts}",
                    DiscordColor.DarkRed);
                await SendAlertAsync(OmniDefenceAlertBudget.Kind.Block, rec.Ip, builder);
            }
            catch (Exception ex) { await ServiceLogError(ex, "OmniDefence SendBlockNotificationAsync failed."); }
        }

        // Alerts are deduplicated per IP, so a scan spread over thousands of addresses needs a cap
        // of its own: past it, alerts are counted and sent as one digest.
        private readonly OmniDefenceAlertBudget alertBudget = new();
        internal Func<DiscordMessageBuilder, Task>? sendDiscordForTests;

        private Task SendAlertAsync(OmniDefenceAlertBudget.Kind kind, string ip, DiscordMessageBuilder builder) =>
            alertBudget.TryTake(kind, ip, DateTime.UtcNow) ? SendDiscordBuilderSafeAsync(builder) : Task.CompletedTask;

        internal async Task SendAlertDigestIfDueAsync(DateTime nowUtc)
        {
            try
            {
                if (alertBudget.TakeDigest(nowUtc) is not { } digest) return;
                await SendDiscordBuilderSafeAsync(KliveBotDiscord.MakeSimpleEmbed(digest.Title, digest.Body, DiscordColor.Orange));
            }
            catch (Exception ex) { await ServiceLogError(ex, "OmniDefence alert digest failed."); }
        }

        private async Task SendDiscordBuilderSafeAsync(DiscordMessageBuilder builder)
        {
            try
            {
                if (sendDiscordForTests != null) { await sendDiscordForTests(builder); return; }
                await ExecuteServiceMethod<KliveBotDiscord>("SendMessageToKlives", builder);
            }
            catch { }
        }

        // ------------------------------------------------------------------
        //  Honeypot helpers (used by KliveAPI integration to pick a response)
        // ------------------------------------------------------------------

        public string GenerateHoneypotResponse(string ip)
        {
            return JunkPayloadGenerator.GenerateJunkJson(ip ?? "unknown");
        }

        public Task RegisterHoneypotRouteAsync(string route, string? note)
        {
            honeypotRoutes[route] = "JunkJson";
            return store.UpsertHoneypotRouteAsync(new HoneypotRouteRow
            {
                Route = route,
                CreatedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ResponseKind = "JunkJson",
                Note = note
            });
        }

        public Task RemoveHoneypotRouteAsync(string route)
        {
            honeypotRoutes.TryRemove(route, out _);
            return store.DeleteHoneypotRouteAsync(route);
        }

        public IReadOnlyDictionary<string, string> HoneypotRouteSnapshot() =>
            new Dictionary<string, string>(honeypotRoutes, StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------------
        //  Blocked region helpers
        // ------------------------------------------------------------------

        public IReadOnlyCollection<BlockedRegionRow> BlockedRegionsSnapshot() => blockedRegionSnapshot.ToList();

        public void RegisterBlockedRegion(BlockedRegionRow row)
        {
            if (row == null || row.Id <= 0) return;
            blockedRegions[row.Id] = row;
            RefreshBlockedRegionSnapshot();
        }

        public void UnregisterBlockedRegion(long id)
        {
            blockedRegions.TryRemove(id, out _);
            RefreshBlockedRegionSnapshot();
        }

        private void RefreshBlockedRegionSnapshot()
        {
            blockedRegionSnapshot = blockedRegions.Values.ToArray();
        }

        public bool IsLatLonInBlockedRegion(double latitude, double longitude, out BlockedRegionRow? region)
        {
            foreach (var r in blockedRegionSnapshot)
            {
                if (latitude >= r.LatMin && latitude <= r.LatMax && longitude >= r.LonMin && longitude <= r.LonMax)
                {
                    region = r;
                    return true;
                }
            }
            region = null;
            return false;
        }

        private static bool IsLatLonInRegion(double latitude, double longitude, BlockedRegionRow region)
        {
            return latitude >= region.LatMin && latitude <= region.LatMax && longitude >= region.LonMin && longitude <= region.LonMax;
        }

        /// <summary>How the block reason of an IP blocked by this region rule starts; tells it from manual and automatic blocks.</summary>
        private static string RegionBlockPrefix(long regionId) => $"Region block #{regionId}: ";

        private static string BuildRegionBlockReason(BlockedRegionRow region)
        {
            return $"{RegionBlockPrefix(region.Id)}{(string.IsNullOrWhiteSpace(region.Reason) ? "Region block" : region.Reason)}";
        }

        private bool TryApplyBlockedRegion(IpRecord? rec, out string reason)
        {
            reason = string.Empty;
            if (rec == null || !rec.Latitude.HasValue || !rec.Longitude.HasValue) return false;
            if (IsLinkedToKlives(rec.Ip)) return false;
            if (!IsLatLonInBlockedRegion(rec.Latitude.Value, rec.Longitude.Value, out var region) || region == null) return false;
            return TryApplyBlockedRegion(rec, region, out reason);
        }

        private bool TryApplyBlockedRegion(IpRecord rec, BlockedRegionRow region, out string reason)
        {
            reason = string.Empty;
            if (rec == null || !rec.Latitude.HasValue || !rec.Longitude.HasValue) return false;
            if (IsLinkedToKlives(rec.Ip)) return false;
            if (!IsLatLonInRegion(rec.Latitude.Value, rec.Longitude.Value, region)) return false;
            reason = BuildRegionBlockReason(region);
            lock (rec)
            {
                if (string.Equals(rec.Status, nameof(IpThreatTracker.IpStatus.Blocked), StringComparison.OrdinalIgnoreCase)) return false;
                rec.Status = nameof(IpThreatTracker.IpStatus.Blocked);
                rec.LastBlockReason = reason;
            }
            return true;
        }

        private async Task PersistRegionBlockAsync(IpRecord rec, string reason, string? actorProfileId = null, string? actorProfileName = null)
        {
            try
            {
                await tracker.PersistAsync(rec);
                await RecordIpEventAsync(new IpEventRow
                {
                    UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Ip = rec.Ip,
                    Kind = "RegionBlock",
                    ActorProfileId = actorProfileId,
                    ActorProfileName = actorProfileName,
                    Detail = reason
                });
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "OmniDefence region block persistence failed.");
            }
        }

        /// <summary>
        /// Blocks every known IP inside a new region rule. The statuses change in memory at once (the
        /// gate reads those), and the records and events are written afterwards in one batch each:
        /// one write and two lock turns per IP used to hold the request for as long as the region was
        /// big and the connection busy.
        /// </summary>
        public int ApplyBlockedRegionToKnownIps(BlockedRegionRow region, string? actorProfileId, string? actorProfileName)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var changed = new List<IpRecord>();
            var events = new List<IpEventRow>();
            foreach (var rec in tracker.All())
            {
                if (!TryApplyBlockedRegion(rec, region, out string reason)) continue;
                changed.Add(rec);
                events.Add(new IpEventRow { UtcTimestamp = now, Ip = rec.Ip, Kind = "RegionBlock", ActorProfileId = actorProfileId, ActorProfileName = actorProfileName, Detail = reason });
            }
            PersistRegionChangesInBackground(changed, events, "region block");
            return changed.Count;
        }

        /// <summary>
        /// Releases the IPs a removed region rule blocked, and only those: an IP in the area that was
        /// blocked by hand, by its score or by another rule stays blocked. One that another rule also
        /// covers passes to that rule. Written as <see cref="ApplyBlockedRegionToKnownIps"/>.
        /// </summary>
        public int UnblockIpsInRegion(BlockedRegionRow region, string? actorProfileId, string? actorProfileName)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var changed = new List<IpRecord>();
            var events = new List<IpEventRow>();
            string prefix = RegionBlockPrefix(region.Id);
            foreach (var rec in tracker.All())
            {
                if (rec == null || !rec.Latitude.HasValue || !rec.Longitude.HasValue) continue;
                if (!IsLatLonInRegion(rec.Latitude.Value, rec.Longitude.Value, region)) continue;

                bool stillCovered;
                lock (rec)
                {
                    if (!string.Equals(rec.Status, nameof(IpThreatTracker.IpStatus.Blocked), StringComparison.OrdinalIgnoreCase)) continue;
                    if (rec.LastBlockReason?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                    stillCovered = IsLatLonInBlockedRegion(rec.Latitude.Value, rec.Longitude.Value, out var other);
                    if (stillCovered)
                    {
                        rec.LastBlockReason = BuildRegionBlockReason(other!);
                    }
                    else
                    {
                        rec.Status = nameof(IpThreatTracker.IpStatus.Normal);
                        rec.LastBlockReason = null;
                        // The requests refused while the rule stood raised its score, which would block it again on its next one.
                        OmniDefenceRoutes.SettleScoreForManualStatus(rec, IpThreatTracker.IpStatus.Normal, tracker);
                    }
                }
                changed.Add(rec);
                if (stillCovered) continue;
                events.Add(new IpEventRow { UtcTimestamp = now, Ip = rec.Ip, Kind = "RegionUnblock", ActorProfileId = actorProfileId, ActorProfileName = actorProfileName, Detail = $"Removed region block #{region.Id}" });
            }
            PersistRegionChangesInBackground(changed, events, "region release");
            return events.Count;
        }

        private void PersistRegionChangesInBackground(List<IpRecord> records, List<IpEventRow> events, string what)
        {
            if (records.Count == 0) return;
            // Dirty first: if the batch below fails, the 30 s flush still writes the statuses.
            foreach (var rec in records)
            {
                tracker.MarkDirty(rec.Ip);
                ReadSnapshots.Invalidate(OmniDefenceReadSnapshotCache.KeyFor("ip", rec.Ip));
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await store.UpsertIpRecordsAsync(records);
                    await store.InsertIpEventsAsync(events);
                }
                catch (Exception ex) { await ServiceLogError(ex, $"OmniDefence {what} persistence failed ({records.Count} IPs); the dirty flush retries the records."); }
            });
        }

        private async Task EnforceBlockedRegionsAsync(IpRecord rec)
        {
            if (TryApplyBlockedRegion(rec, out string reason))
            {
                await PersistRegionBlockAsync(rec, reason);
            }
        }

        // ------------------------------------------------------------------
        //  Convenience helpers
        // ------------------------------------------------------------------

        /// <summary>
        /// The address of the socket peer. X-Forwarded-For is never read: KliveAPI takes connections
        /// itself, with no proxy in front, so the header only ever holds what the caller chose to
        /// write, and one on this machine could have any address scored and blocked in its place.
        /// </summary>
        public static string ExtractClientIp(HttpListenerRequest req)
        {
            if (req == null) return "";
            try { return req.RemoteEndPoint?.Address?.ToString() ?? ""; }
            catch { return ""; }
        }

        public static string HashBody(byte[] bodyBytes)
        {
            if (bodyBytes == null || bodyBytes.Length == 0) return "";
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(bodyBytes));
        }

        /// <summary>
        /// Throttles port scans to one per IP per hour.
        /// </summary>
        public bool TryAcquireScanSlot(string ip)
        {
            ip = IpThreatTracker.NetworkKey(ip);
            var now = DateTime.UtcNow;
            if (lastScanByIp.TryGetValue(ip, out var last) && (now - last) < TimeSpan.FromHours(1))
            {
                return false;
            }
            lastScanByIp[ip] = now;
            return true;
        }
    }
}
