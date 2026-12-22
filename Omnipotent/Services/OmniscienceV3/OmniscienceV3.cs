using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniscienceV3.Agent;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Services.OmniscienceV3
{
    /// <summary>
    /// Omniscience v3, the rewrite of the personal-intelligence service (plan: indexed-baking-dahl).
    /// <para>
    /// During the rewrite it runs in shadow mode beside v2: it is registered always but stays idle unless
    /// <c>OmniscienceV3_ShadowEnabled</c> is true; then it tails v2's database (no Discord gateways of its own), so
    /// its outputs can be compared with v2's before cutover. Its routes live under <c>/omniscience/v3/</c> and its
    /// data under <c>SavedData/Omniscience/v3/</c>.
    /// </para>
    /// Boot is staged and supervised (F363): routes register first and answer an honest 503 with the current stage,
    /// then the stores open, then the kernel starts its modules. Shutdown runs in reverse (F362).
    /// </summary>
    [OmniServiceTools("omniscience_v3", "Omniscience v3 (shadow mode beside v2): the rebuilt personal-intelligence engine. Engine state, jobs, modules and LLM usage.")]
    [OmniToolGroup("engine", "Omniscience v3 engine: status, background jobs (list, inspect, retry, cancel), modules and LLM usage with cache efficiency.")]
    [OmniToolGroup("tactics", "Omniscience v3 tactics: list what can be run on a selection of people, messages or other data, start runs and read their results.")]
    public sealed class OmniscienceV3 : OmniService
    {
        public const string ShadowEnabledSetting = "OmniscienceV3_ShadowEnabled";

        /// <summary>The folder that should hold v3's databases (a full local path, for example on a faster drive). The next start
        /// moves them there (<see cref="StoreLocation"/>). Empty (the default): they stay where they are.</summary>
        public const string StoresFolderSetting = "OmniscienceV3_StoresFolder";

        /// <summary>
        /// Whether v3 feeds KliveRAG's "omniscience" source instead of v2 (off in shadow mode; on at cutover). The engine that
        /// does not feed it has its documents removed from the index (KliveRAG's <c>OmniscienceV3Connector</c>).
        /// </summary>
        public const string FeedsKliveRagSetting = "OmniscienceV3_FeedsKliveRag";

        private readonly V3Host host = new();
        private readonly RouteRegistrar registrar;
        private int routesRegistered;

        public OmniscienceV3(KliveAPI.KliveAPI? api = null)
        {
            name = "OmniscienceV3";
            threadAnteriority = ThreadAnteriority.Standard;
            registrar = new RouteRegistrar(api, () => GetActiveServices(), LogErrorSync);
            Queries = new EngineQueries(host, SystemClock.Instance, () => registrar.Registered);
            Agent = new OmniscienceV3AgentTools(host, Queries);
        }

        /// <summary>The engine read side (also used by KliveAgent through <see cref="Agent"/>).</summary>
        public EngineQueries Queries { get; }

        /// <summary>KliveAgent's tools (discovered by the tool registry through this property).</summary>
        public OmniscienceV3AgentTools Agent { get; }

        internal V3Host Host => host;

        protected override async void ServiceMain()
        {
            // Here, not in the constructor: ServiceStart clears the event before each run, so this is subscribed once per run.
            ServiceQuitRequest += OnQuit;
            try
            {
                await RunAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (host.Stopping.IsCancellationRequested)
            {
                await ServiceLog("OmniscienceV3: startup cancelled because the service is stopping.").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                host.SetFailed(Describe(ex));
                await ServiceLogError(ex, "OmniscienceV3: startup failed; its routes answer 503 with the reason.").ConfigureAwait(false);
                await host.StopAsync().ConfigureAwait(false);
            }
        }

        private async Task RunAsync()
        {
            var clock = SystemClock.Instance;
            host.Begin(clock.NowMs);
            var stopping = host.Stopping;

            if (Interlocked.Exchange(ref routesRegistered, 1) == 0)
            {
                host.SetStage("Registering routes");
                try
                {
                    await new V3Routes(host, registrar, Queries).RegisterAsync(stopping).ConfigureAwait(false);
                }
                catch
                {
                    Interlocked.Exchange(ref routesRegistered, 0);
                    throw;
                }
            }

            host.SetStage("Reading settings");
            if (!await GetBoolOmniSetting(ShadowEnabledSetting, false).ConfigureAwait(false))
            {
                host.SetDisabled("Off: set OmniscienceV3_ShadowEnabled=true to run v3 in shadow mode beside v2.");
                await ServiceLog("OmniscienceV3 is installed but off (OmniscienceV3_ShadowEnabled=false); its routes answer 503 'disabled'.").ConfigureAwait(false);
                return;
            }

            // The page shows the stage the start is in; the log keeps how long each one took, so a slow start can be read
            // afterwards (the status only ever says where it is now).
            var stageWatch = System.Diagnostics.Stopwatch.StartNew();
            string stageNow = "Reading settings";
            void Stage(string next)
            {
                if (stageWatch.Elapsed >= TimeSpan.FromSeconds(5)) LogSync($"OmniscienceV3 start-up: \"{stageNow}\" took {stageWatch.Elapsed.TotalSeconds:0} s.");
                stageNow = next;
                stageWatch.Restart();
                host.SetStage(next);
            }

            var runtime = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = StorePaths.Default(),
                Clock = clock,
                LlmClient = new KliveLlmClient(ResolveKliveLlmAsync),
                Log = LogSync,
                LogError = LogErrorSync,
                Modules = BuildModules(),
                EncoderFactory = Ml.Encoders.SharedEncoder.Production(LogSync),
                ActorPermissions = PermissionsOf,
                StoresFolder = await GetStringOmniSetting(StoresFolderSetting, "").ConfigureAwait(false),
            }, Stage, stopping).ConfigureAwait(false);
            Stage("Ready");

            if (!host.SetReady(runtime, clock.NowMs))
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
                return;
            }
            await ServiceLog($"OmniscienceV3 ready in shadow mode: {runtime.Host.Modules.Count} module(s), {registrar.Registered.Count} route(s).").ConfigureAwait(false);
        }

        /// <summary>What the person behind a run may read: KliveAgent works for Klives, a signed-in profile has its own permissions
        /// (none once it is gone), and any other actor (a playbook with no recorded saver) is nobody's.</summary>
        private Func<string, bool>? PermissionsOf(string actor)
        {
            if (actor == OmniscienceV3AgentTools.Actor) return _ => true;
            if (ApiBody.ActorUserId(actor) is not { } userId) return null;
            // Not loaded yet (just after a restart) is not "no permissions": the job that asked waits for them.
            if (GetActiveServices().OfType<KMProfileManager>().FirstOrDefault() is not { IsLoaded: true } profiles)
                throw new Kernel.Jobs.JobFailureException(Kernel.Jobs.ErrorClass.Transient, "The profiles are not loaded yet, so permissions cannot be checked.") { DeferFor = TimeSpan.FromSeconds(15) };
            var profile = profiles.GetProfileByIDFast(userId);
            return key => PermissionCatalog.Get(key) is { } permission && AccessEvaluator.Can(profile, permission);
        }

        /// <summary>The modules this build runs. Workstreams add theirs here.</summary>
        private IReadOnlyList<IIntelModule> BuildModules()
        {
            string owner = Omnipotent.Data_Handling.OmniPaths.KlivesDiscordAccountID.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return ProductionModules.Create(new ProductionModuleInputs
            {
                LegacyDatabase = () => Omnipotent.Data_Handling.OmniPaths.GetPath(Omnipotent.Data_Handling.OmniPaths.GlobalPaths.OmniscienceDbFile),
                // Discord through the connection the KliveBot service already holds; v3 opens none of its own. Off until cutover.
                DiscordFeed = new Ingest.Discord.KliveBotFeed(() => GetActiveServices().OfType<KliveBot_Discord.KliveBotDiscord>().FirstOrDefault()?.Client, owner),
                KliveBotToken = ReadKliveBotTokenAsync,
                OwnerDiscordUserId = owner,
                OwnerProfileId = () => GetActiveServices().OfType<Omnipotent.Profiles.KMProfileManager>().FirstOrDefault()?.GetOwner()?.UserID,
                // Speech-to-text comes from KliveLLM's AIRouter audio client, resolved when a transcript is first needed.
                Transcriber = async () => await ResolveKliveLlmAsync().ConfigureAwait(false) is { } llm ? new Ingest.Media.AiRouterTranscriber(llm.Audio) : null,
            });
        }

        /// <summary>KliveBot's token, read from where the bot service keeps it, for requests to Discord's bot API only.</summary>
        private async Task<string?> ReadKliveBotTokenAsync() =>
            await GetDataHandler().ReadDataFromFile(Omnipotent.Data_Handling.OmniPaths.GetPath(Omnipotent.Data_Handling.OmniPaths.GlobalPaths.KliveBotDiscordTokenText), true).ConfigureAwait(false);

        private Task<KliveLLM.KliveLLM?> ResolveKliveLlmAsync() =>
            Task.FromResult(GetActiveServices().OfType<KliveLLM.KliveLLM>().FirstOrDefault(s => s.IsServiceActive()));

        private void OnQuit()
        {
            // TerminateService raises this synchronously and does not await it. The stop is bounded so a wedged
            // component cannot hang shutdown; anything it skips is recovered at the next start (orphaned leases are
            // requeued, SQLite's WAL is durable).
            try
            {
                if (!host.StopAsync().Wait(TimeSpan.FromSeconds(20)))
                    LogErrorSync("OmniscienceV3: shutdown did not finish within 20s; continuing (state is recovered at the next start).", null);
            }
            catch (Exception ex)
            {
                LogErrorSync("OmniscienceV3: shutdown failed.", ex);
            }
        }

        private static string Describe(Exception ex) => ex switch
        {
            InstanceLockedException locked => locked.Message,
            AggregateException { InnerException: { } inner } => Describe(inner),
            _ => $"{ex.GetType().Name}: {ex.Message}",
        };

        private void LogSync(string message) => _ = ServiceLog(message);

        private void LogErrorSync(string message, Exception? ex) => _ = ex == null ? ServiceLogError(message) : ServiceLogError(ex, message);
    }
}
