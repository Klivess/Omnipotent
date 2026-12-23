using Omnipotent.Profiles;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI;
using UserRequest = Omnipotent.Services.KliveAPI.KliveAPI.UserRequest;

namespace Omnipotent.Services.Stratum
{
    /// <summary>
    /// Stratum — agentic mechatronics design platform.
    ///
    /// Phase 1 scope (this commit):
    ///   * Multi-user project / revision / artifact / attachment data model.
    ///   * On-disk storage subsystem (content-addressed blobs, JSON index).
    ///   * REST routes for project CRUD, revision listing, artifact + attachment upload/download.
    ///
    /// Later phases will add the High-Level Planner agent, Mechanical/Simulation/Electronics/Firmware
    /// agents, and the per-iteration human-in-the-loop approval gates described in arXiv 2504.14681.
    /// </summary>
    public class Stratum : OmniService
    {
        public StratumStorage Storage { get; private set; } = null!;
        public StratumRunStore RunStore { get; private set; } = null!;
        public StratumAgentManager AgentManager { get; private set; } = null!;
        public StratumPythonRunner PythonRunner { get; private set; } = null!;
        public StratumToolManager ToolManager { get; private set; } = null!;
        public StratumTimelineStore Timeline { get; private set; } = null!;
        public StratumEngineerTurnRunner EngineerTurnRunner { get; private set; } = null!;
        private StratumPartsCatalog? partsCatalog;
        private readonly SemaphoreSlim partsCatalogLock = new SemaphoreSlim(1, 1);
        private StratumRoutes routes = null!;
        private StratumConversationRoutes conversationRoutes = null!;

        /// <summary>
        /// Lazily resolves the Mouser-backed parts catalog. The OmniSetting prompt only fires the
        /// first time the Electronics Agent runs, and the result is cached for the service lifetime.
        /// </summary>
        public async Task<StratumPartsCatalog> GetPartsCatalogAsync()
        {
            if (partsCatalog != null) return partsCatalog;
            await partsCatalogLock.WaitAsync();
            try
            {
                if (partsCatalog != null) return partsCatalog;
                string mouserKey = await GetOmniSetting("MouserAPIKey", OmniSettingType.String, sensitive: true, askKlivesForFulfillment: true);
                partsCatalog = new StratumPartsCatalog(mouserKey, msg => _ = ServiceLog($"PartsCatalog: {msg}"));
                return partsCatalog;
            }
            finally { partsCatalogLock.Release(); }
        }

        private KMProfileManager? profileManager;

        /// <summary>The live profile of a user, for permission checks made outside a request (engineer tools).</summary>
        public KMProfileManager.KMProfile? GetProfile(string? userID)
        {
            if (string.IsNullOrEmpty(userID)) return null;
            if (profileManager == null)
            {
                // No manager (tests, start-up) means no profile, which refuses host code.
                try { profileManager = GetActiveServices().ToArray().OfType<KMProfileManager>().FirstOrDefault(); }
                catch { }
            }
            return profileManager?.GetProfileByIDFast(userID);
        }

        public Stratum()
        {
            name = "Stratum";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        // Firmware libraries ("owner/name", comma separated) allowed beyond the built-in list.
        private const string FirmwareLibrariesSetting = "StratumFirmwareExtraLibraries";

        private async Task RefreshFirmwareLibraries()
        {
            try { StratumFirmwareOps.SetExtraLibraries(await GetStringOmniSetting(FirmwareLibrariesSetting, "")); }
            catch (Exception ex) { _ = ServiceLogError(ex, "Stratum: failed to read the extra firmware libraries"); }
        }

        private readonly RouteStartupGate startupGate = new("Stratum");

        // Hide the inherited ones, so that every Stratum route answers 503 until the start-up recovery is done.
        public new Task CreateAPIRoute(string path, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission)
            => base.CreateAPIRoute(path, startupGate.Guard(handler), method, permission);
        public new Task CreateBufferedAPIRoute(string path, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission, long maxBodyBytes)
            => base.CreateBufferedAPIRoute(path, startupGate.Guard(handler), method, permission, maxBodyBytes);

        protected override async void ServiceMain()
        {
            int start = startupGate.Begin();
            Storage = new StratumStorage(msg => ServiceLog(msg));
            Storage.ProjectDeleted = RemoveDeletedProjectFiles;

            RunStore = new StratumRunStore(msg => ServiceLog(msg));
            AgentManager = new StratumAgentManager(this, RunStore);
            PythonRunner = new StratumPythonRunner();
            ToolManager = new StratumToolManager(() => GetStringOmniSetting(StratumToolManager.CalculixSha256Setting, ""));
            Timeline = new StratumTimelineStore(msg => ServiceLog(msg));
            EngineerTurnRunner = new StratumEngineerTurnRunner(this, Timeline);

            // Routes first, behind the gate: the recovery below reads every project's runs.
            routes = new StratumRoutes(this);
            await routes.RegisterRoutes();
            conversationRoutes = new StratumConversationRoutes(this, Timeline, EngineerTurnRunner);
            await conversationRoutes.RegisterRoutes();

            try { Storage.Load(); }
            catch { startupGate.Fail(start); throw; }

            // Mark any runs that were Running/AwaitingApproval before a restart as Interrupted —
            // their in-memory gate TCS is gone, so the user must start fresh.
            try
            {
                EngineerTurnRunner.RecoverInterruptedTurns(); // first: it doesn't need the project index
                var allProjectIDs = Storage.AllProjectIDsSnapshot();
                AgentManager.RecoverInterruptedRuns(allProjectIDs);
            }
            catch (Exception ex) { _ = ServiceLogError(ex, "Stratum: failed to recover interrupted runs"); }
            startupGate.Ready(start);

            // Tool work folders left by turns cut short by a restart.
            _ = Task.Run(() =>
            {
                try
                {
                    int removed = StratumEngineerTools.SweepStaleWorkDirs(TimeSpan.FromHours(1));
                    if (removed > 0) _ = ServiceLog($"Stratum: removed {removed} leftover work folder(s).");
                }
                catch (Exception ex) { _ = ServiceLogError(ex, "Stratum: failed to sweep work folders"); }
            });

            OnOmniSettingsChanged += (_, change) =>
            {
                if (string.Equals(change?.Setting?.Name, FirmwareLibrariesSetting, StringComparison.OrdinalIgnoreCase))
                    _ = RefreshFirmwareLibraries();
            };
            await RefreshFirmwareLibraries();

            ServiceLog("Stratum service started.");
        }

        /// <summary>Stops the project's turn if one is running and deletes its timeline and runs. The turn's last
        /// save would put its run file back, so the runs are deleted again once it has ended.</summary>
        private void RemoveDeletedProjectFiles(string projectID)
        {
            string? turnID = Timeline.GetMeta(projectID).ActiveTurnID;
            var turn = string.IsNullOrWhiteSpace(turnID) ? null : AgentManager.GetLiveRun(turnID);
            if (turn != null) AgentManager.CancelRun(turnID!);

            Timeline.DeleteProject(projectID);
            DeleteRuns();
            if (turn?.RunTask is { IsCompleted: false } running) _ = running.ContinueWith(_ => DeleteRuns(), TaskScheduler.Default);

            void DeleteRuns()
            {
                string runs = OmniPaths.GetPath(Path.Combine(OmniPaths.GlobalPaths.StratumRunsDirectory, projectID));
                try { if (Directory.Exists(runs)) Directory.Delete(runs, recursive: true); }
                catch (Exception ex) { _ = ServiceLogError(ex, $"Stratum: failed to delete the runs of deleted project {projectID}"); }
            }
        }
    }
}
