using System.Globalization;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Omnipotent.Services.OmniBlox.Marketing;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox
{
    /// <summary>
    /// An autonomous Roblox game studio: it researches what to build, builds the game (labelled free models
    /// + the Game Kit + its own Luau), tests it in Roblox's engine, makes its own marketing, publishes and
    /// monetizes it, then maintains it while the next game starts. Spends no money; its only model provider
    /// is AIRouter. See Docs/omniblox.md (technical) and Docs/omniblox-plan.md (product plan).
    /// </summary>
    public class OmniBlox : OmniService
    {
        private readonly Omnipotent.Services.KliveAPI.KliveAPI? injectedApi;
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource stop = new();

        internal Task Ready => ready.Task;
        internal string StartupState { get; private set; } = "starting";
        internal StudioContext? Context { get; private set; }
        internal Orchestrator? Orchestrator { get; private set; }
        /// <summary>Connecting the owner's Roblox account from the dashboard (Quick Log In or a pasted cookie).</summary>
        internal RobloxConnection? Connection { get; private set; }
        /// <summary>The owner's actions on games' places on Roblox (update, visibility, take down, move, "do it yourself").</summary>
        internal GameActions? Actions { get; private set; }
        internal HarvestStepReport? LastHarvest { get; private set; }
        internal DateTime? LastHarvestUtc { get; private set; }
        internal (bool Ok, string? Reason) ModelGate { get; private set; } = (false, "not checked yet");

        public OmniBlox() : this(null) { }

        public OmniBlox(Omnipotent.Services.KliveAPI.KliveAPI? kliveApi)
        {
            name = "OmniBlox";
            threadAnteriority = ThreadAnteriority.Standard;
            injectedApi = kliveApi;
        }

        protected override async void ServiceMain()
        {
            _ = new OmniBloxRoutes(this, injectedApi).RegisterAsync();
            try
            {
                StartupState = "loading";
                string root = OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniBloxDirectory);
                var store = new OmniBloxStore(root, message => _ = ServiceLog(message, false));
                store.Load();
                store.StartFlusher();
                var library = new AssetLibrary(Path.Combine(root, "assets"));
                library.Open();
                if (library.OpenNote != null) await ServiceLog("[OmniBlox] " + library.OpenNote, false);
                // One pass over the file first: the count, the index and the catalog below each read most of it, and on a
                // cold, busy disk they kept each other waiting for half an hour.
                library.CountFailed = ex => _ = ServiceLogError(ex, "[OmniBlox] counting the asset library failed", false);
                var fileRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // The overview's first poll used to work the counts out itself; now it waits a moment for these.
                var counted = library.WarmStatsAfter(() =>
                {
                    try
                    {
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        long bytes = library.ReadAhead();
                        _ = ServiceLog($"[OmniBlox] asset library read into memory: {bytes / 1048576.0:0} MB in {timer.ElapsedMilliseconds} ms", false);
                    }
                    finally { fileRead.TrySetResult(); } // whatever happened, the catalog goes on
                });
                _ = Task.Run(async () =>
                {
                    if (await counted == null) _ = ServiceLog($"[OmniBlox] asset library counted in {library.LastCountTook.TotalMilliseconds:0} ms", false);
                    try { if (library.LoadSearch() is { } ready) _ = ServiceLog("[OmniBlox] asset search: " + ready, false); }
                    catch (Exception ex) { _ = ServiceLogError(ex, "[OmniBlox] reading the asset search into memory failed; searches read the database", false); }
                    try { if (library.BuildDownloadableIndex() is { } note) _ = ServiceLog("[OmniBlox] " + note, false); }
                    catch (Exception ex) { _ = ServiceLogError(ex, "[OmniBlox] building the download index failed", false); }
                });
                var telemetry = new TelemetryStore(Path.Combine(root, "telemetry.db"));
                telemetry.Open();

                Func<DateTime> clock = () => DateTime.UtcNow;
                var settings = new StudioSettings();
                var http = new RobloxHttp(RobloxHttp.CreateDefaultClient(), clock);
                var publicApi = new RobloxPublicClient(http);
                var cloud = new RobloxCloudClient(http, () => settings.ApiKey);
                var session = new RobloxSessionClient(http, () => settings.SessionCookie, rotated => _ = SaveSessionCookieAsync(rotated));
                var llm = new KliveLlmBridge(FindService<KliveLLM.KliveLLM>);
                var runner = new AgentCycleRunner(llm, clock);
                var playbook = new Playbook(store, clock);
                var analytics = new AnalyticsSync(cloud, store, clock);
                string ffmpeg = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.FFMpegDirectory), "ffmpeg.exe");
                var marketing = new MarketingStudio(ffmpeg);
                var harvester = new AssetHarvester(library, publicApi, cloud, new AssetLabeler(llm), llm, store, clock, message => _ = ServiceLog(message, false))
                {
                    LabellerChecksOwnLane = () => settings.LabellerChecksOwnLane,
                };

                var ctx = new StudioContext
                {
                    Store = store,
                    Library = library,
                    Public = publicApi,
                    Cloud = cloud,
                    Session = session,
                    Llm = llm,
                    Runner = runner,
                    Playbook = playbook,
                    Telemetry = telemetry,
                    Analytics = analytics,
                    Marketing = marketing,
                    Harvester = harvester,
                    Web = new KliveRagWebResearch(FindService<KliveRAG.KliveRAG>),
                    Clock = clock,
                    Log = message => _ = ServiceLog(message, false),
                    Alert = AlertAsync,
                    Settings = settings,
                    Luau = new Build.LuauToolchain(Path.Combine(root, "tools"), message => _ = ServiceLog(message, false)),
                    LocalEngine = new LuneEngine(new Build.LuneToolchain(Path.Combine(root, "tools"), message => _ = ServiceLog(message, false))),
                };
                Context = ctx;
                // Reads every labelled model once; the first world tool would wait for it otherwise.
                _ = Task.Run(async () =>
                {
                    await fileRead.Task;
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    try { ctx.Catalog(); _ = ServiceLog($"[OmniBlox] world catalog ready in {timer.ElapsedMilliseconds} ms", false); }
                    catch (Exception ex) { _ = ServiceLogError(ex, "[OmniBlox] building the world catalog failed", false); }
                });
                await RefreshSettingsAsync();
                Orchestrator = new Orchestrator(ctx);
                Connection = new RobloxConnection(ctx, new RobloxQuickLogin(http, clock), SaveSessionCookieAsync,
                    async creator => { settings.CreatorUserId = creator; await SaveSettingAsync(CreatorUserIdSetting, creator.ToString(CultureInfo.InvariantCulture), sensitive: false); },
                    async key => { settings.ApiKey = key; await SaveSettingAsync(ApiKeySetting, key, sensitive: true); });
                var orchestrator = Orchestrator;
                Actions = new GameActions(ctx, orchestrator.LaunchStepAsync);
                ServiceQuitRequest += OnQuit;
                ready.TrySetResult();
                StartupState = "running";

                _ = Task.Run(() => Orchestrator.RunAsync(stop.Token));
                _ = Task.Run(CheckCredentialsAsync);
                _ = Task.Run(HarvesterLoopAsync);
                _ = Task.Run(SettingsLoopAsync);
                _ = Task.Run(() => WatchLoopAsync(new LiveWatch(ctx)));

                var counts = store.Read(s => (Games: s.Games.Count, Live: s.Games.Values.Count(g => g.Stage == GameStage.Live), Tasks: s.Studio.OwnerTasks.Count(t => t.Status == OwnerTaskStatus.Open)));
                await ServiceLog($"[OmniBlox] Ready: {counts.Games} game(s), {counts.Live} live, {counts.Tasks} open owner task(s). Studio {(settings.Enabled ? "ON" : "off")}, harvester {(settings.HarvesterEnabled ? "on" : "off")}, API key {(cloud.HasKey ? "set" : "missing")}.");
            }
            catch (Exception ex)
            {
                StartupState = "failed to start: " + ex.Message;
                ready.TrySetException(ex);
                await ServiceLogError(ex, "[OmniBlox] failed to start");
            }
        }

        internal async Task RefreshSettingsAsync()
        {
            var ctx = Context;
            if (ctx == null) return;
            // Values the studio set itself (a rotated cookie, a connected key or creator) whose save has not landed are
            // retried here, and the stored value never replaces them: it is the older one.
            foreach (var (setting, unsaved) in unsavedSettings.ToArray()) await TrySaveSettingAsync(setting, unsaved, retry: true);
            long writesAtStart = Interlocked.Read(ref settingWrites);
            var s = new StudioSettings
            {
                Enabled = await GetBoolOmniSetting("OmniBlox_Enabled", defaultValue: false),
                ApiKey = NullIfBlank(await GetStringOmniSetting(ApiKeySetting, "", sensitive: true)),
                SessionCookie = NullIfBlank(await GetStringOmniSetting(SessionCookieSetting, "", sensitive: true)),
                CreatorUserId = ParseId(await GetStringOmniSetting(CreatorUserIdSetting, "")),
                CreatorGroupId = ParseId(await GetStringOmniSetting("OmniBlox_CreatorGroupId", "")),
                Slots = (await GetStringListOmniSetting("OmniBlox_ExperienceSlots", new List<string>())).Select(ExperienceSlot.Parse).Where(x => x != null).Select(x => x!).ToList(),
                PlaytestSlot = ExperienceSlot.Parse(await GetStringOmniSetting("OmniBlox_PlaytestSlot", "")),
                RequireLaunchApproval = await GetBoolOmniSetting("OmniBlox_RequireLaunchApproval", defaultValue: true),
                RequireBuildSignoff = await GetBoolOmniSetting("OmniBlox_RequireBuildSignoff", defaultValue: true),
                MaxGamesInProduction = Math.Clamp(await GetIntOmniSetting("OmniBlox_MaxGamesInProduction", 1), 1, 3),
                HarvesterEnabled = await GetBoolOmniSetting("OmniBlox_HarvesterEnabled", defaultValue: false),
                LabellerChecksOwnLane = await GetBoolOmniSetting("OmniBlox_LabellerChecksOwnLane", defaultValue: true),
                TelemetryBaseUrl = (await GetStringOmniSetting("OmniBlox_TelemetryBaseUrl", "https://klive.dev")).Trim(),
                DevExRate = double.TryParse(await GetStringOmniSetting("OmniBlox_DevExRate", "0.0038"), NumberStyles.Float, CultureInfo.InvariantCulture, out double rate) ? rate : 0.0038,
                MaintenanceIntervalDays = Math.Clamp(await GetIntOmniSetting("OmniBlox_MaintenanceIntervalDays", 7), 1, 60),
                MaxOutputTokens = Math.Clamp(await GetIntOmniSetting("OmniBlox_MaxOutputTokens", 16_384), 4096, 65_536),
                // The model's window, not a hand-over size: the hand-over is worked out from it. (It replaced
                // OmniBlox_CycleContextTokens, whose 120K default is already stored on the server.)
                ModelContextTokens = Math.Clamp(await GetIntOmniSetting("OmniBlox_ModelContextTokens", 260_000), 64_000, 2_000_000),
            };
            // The playtest experience runs unfinished builds, so a game is never given it as its own.
            if (s.PlaytestSlot is { } playtest && s.Slots.RemoveAll(slot => slot.UniverseId == playtest.UniverseId) > 0 && ctx.Settings.PlaytestSlot?.UniverseId != playtest.UniverseId)
                await ServiceLog($"[OmniBlox] experience {playtest.UniverseId} is the playtest experience (OmniBlox_PlaytestSlot), so it is not used as an experience slot.", false);
            // Mutate in place: the Roblox client holds a closure over this object.
            var t = ctx.Settings;
            bool switchedOn = s.Enabled && !t.Enabled;
            t.Enabled = s.Enabled;
            if (Interlocked.Read(ref settingWrites) == writesAtStart)
            {
                t.ApiKey = unsavedSettings.TryGetValue(ApiKeySetting, out var key) ? NullIfBlank(key.Value) : s.ApiKey;
                t.SessionCookie = unsavedSettings.TryGetValue(SessionCookieSetting, out var cookie) ? NullIfBlank(cookie.Value) : s.SessionCookie;
                t.CreatorUserId = unsavedSettings.TryGetValue(CreatorUserIdSetting, out var creator) ? ParseId(creator.Value) : s.CreatorUserId;
            }
            t.CreatorGroupId = s.CreatorGroupId;
            t.Slots = s.Slots;
            t.PlaytestSlot = s.PlaytestSlot;
            t.RequireLaunchApproval = s.RequireLaunchApproval;
            t.RequireBuildSignoff = s.RequireBuildSignoff;
            t.MaxGamesInProduction = s.MaxGamesInProduction;
            t.HarvesterEnabled = s.HarvesterEnabled;
            t.LabellerChecksOwnLane = s.LabellerChecksOwnLane;
            t.TelemetryBaseUrl = string.IsNullOrWhiteSpace(s.TelemetryBaseUrl) ? "https://klive.dev" : s.TelemetryBaseUrl;
            t.DevExRate = s.DevExRate;
            t.MaintenanceIntervalDays = s.MaintenanceIntervalDays;
            t.MaxOutputTokens = s.MaxOutputTokens;
            t.ModelContextTokens = s.ModelContextTokens;
            if (switchedOn) ctx.SignalReady();
            try { ModelGate = await ctx.Llm.CheckAvailableAsync(CancellationToken.None); } catch { }
        }

        internal const string SessionCookieSetting = "OmniBlox_RobloxSessionCookie";
        private const string ApiKeySetting = "OmniBlox_RobloxApiKey";
        private const string CreatorUserIdSetting = "OmniBlox_CreatorUserId";

        /// <summary>Setting → value the studio applied in memory but could not save yet (see <see cref="RefreshSettingsAsync"/>).</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Value, bool Sensitive)> unsavedSettings = new(StringComparer.Ordinal);
        private long settingWrites;

        /// <summary>
        /// Keeps the owner's Roblox session in its OmniSetting (null forgets it): one Roblox rotated (or the next restart
        /// starts with a dead session), or one connected from the dashboard. Applied to the running studio at once.
        /// </summary>
        private async Task SaveSessionCookieAsync(string? cookie)
        {
            if (Context is { } ctx) ctx.Settings.SessionCookie = cookie;
            await SaveSettingAsync(SessionCookieSetting, cookie ?? "", sensitive: true);
        }

        /// <summary>Writes one of OmniBlox's string OmniSettings (what the dashboard's Roblox account card changes).</summary>
        private async Task SaveSettingAsync(string setting, string value, bool sensitive)
        {
            var unsaved = (value, sensitive);
            unsavedSettings[setting] = unsaved;
            Interlocked.Increment(ref settingWrites);
            await TrySaveSettingAsync(setting, unsaved, retry: false);
        }

        private async Task TrySaveSettingAsync(string setting, (string Value, bool Sensitive) unsaved, bool retry)
        {
            try
            {
                var manager = await GetOmniGlobalSettingsManager();
                // A write that failed on disk answers false rather than throwing.
                if (!await manager.SetOmniSetting(setting, unsaved.Value, serviceID, name, OmniSettingType.String, sensitive: unsaved.Sensitive))
                    throw new IOException("OmniSettings did not store it");
                unsavedSettings.TryRemove(new KeyValuePair<string, (string, bool)>(setting, unsaved));
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"[OmniBlox] could not save {setting}; the studio keeps the new value and retries the save every minute", appearInConsole: !retry);
            }
        }

        internal async Task SetSwitchAsync(string setting, bool value)
        {
            var manager = await GetOmniGlobalSettingsManager();
            await manager.SetBoolOmniSetting(setting, value, serviceID, name);
            await RefreshSettingsAsync();
        }

        private async Task SettingsLoopAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(60), stop.Token); }
                catch (OperationCanceledException) { return; }
                try { await RefreshSettingsAsync(); } catch { /* settings briefly unavailable */ }
                await CheckCredentialsAsync();
            }
        }

        /// <summary>
        /// Asks Roblox whose the API key and session are whenever either changed (a key or cookie pasted straight into
        /// OmniSettings skips the dashboard's checks): see <see cref="CredentialCheck"/>.
        /// </summary>
        private async Task CheckCredentialsAsync()
        {
            if (Context is not { } ctx) return;
            try { await ctx.Credentials.CheckAsync(ctx, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { await ServiceLogError(ex, "[OmniBlox] checking the Roblox key and session failed", false); }
        }

        private async Task HarvesterLoopAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                var ctx = Context;
                bool ran = false;
                if (ctx != null && ctx.Settings.HarvesterEnabled)
                {
                    try
                    {
                        LastHarvest = await ctx.Harvester.RunOnceAsync(stop.Token);
                        LastHarvestUtc = DateTime.UtcNow;
                        ran = true;
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        ctx.Store.Mutate(s => { s.Studio.Harvester.LastError = ex.Message; s.MarkStudio(); });
                        await ServiceLogError(ex, "[OmniBlox] harvester step failed", false);
                    }
                }
                try { await Task.Delay(ran ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(60), stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>The live games' watch (whether players can join, their analytics), on or off: see <see cref="LiveWatch"/>.</summary>
        private async Task WatchLoopAsync(LiveWatch watch)
        {
            while (!stop.IsCancellationRequested)
            {
                try { await watch.StepAsync(stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex) { await ServiceLogError(ex, "[OmniBlox] live watch step failed", false); }
                try { await Task.Delay(TimeSpan.FromMinutes(1), stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        }

        private void OnQuit()
        {
            try { stop.Cancel(); } catch { }
            try { Context?.Store.StopAsync().Wait(TimeSpan.FromSeconds(8)); } catch { }
            try { Context?.Library.Dispose(); } catch { }
            try { Context?.Telemetry.Dispose(); } catch { }
        }

        internal async Task AlertAsync(string message)
        {
            try
            {
                var discord = FindService<KliveBot_Discord.KliveBotDiscord>();
                if (discord != null) await discord.SendMessageToKlives("[OmniBlox] " + message);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "[OmniBlox] could not send a Discord alert", false);
            }
        }

        /// <summary>Finds a running service without the unbounded wait of GetServicesByType.</summary>
        internal T? FindService<T>() where T : OmniService
        {
            try { return GetActiveServices().ToArray().OfType<T>().FirstOrDefault(); }
            catch (InvalidOperationException) { return null; }
            catch (ArgumentException) { return null; }
        }

        private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

        private static long? ParseId(string? s) => long.TryParse((s ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;
    }

    /// <summary>KliveRAG's self-hosted search (SearXNG) and page fetcher, for the research loop.</summary>
    internal sealed class KliveRagWebResearch : IWebResearch
    {
        private readonly Func<KliveRAG.KliveRAG?> resolve;

        public KliveRagWebResearch(Func<KliveRAG.KliveRAG?> resolve) => this.resolve = resolve;

        public async Task<string> SearchAsync(string query, int maxResults, string? timeRange, CancellationToken ct)
        {
            var rag = resolve();
            if (rag == null) return "Web search is unavailable right now (KliveRAG is not running); rely on the Roblox charts and game details.";
            return await rag.WebSearchAsync(query, maxResults, 2, timeRange).WaitAsync(TimeSpan.FromSeconds(90), ct);
        }

        public async Task<string> FetchAsync(string url, CancellationToken ct)
        {
            var rag = resolve();
            if (rag == null) return "Page fetching is unavailable right now (KliveRAG is not running).";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "Not a web URL.";
            if (await RefusedHostAsync(uri, ct) is { } refused) return refused;
            return await rag.WebFetchAsync(url, 2500).WaitAsync(TimeSpan.FromSeconds(60), ct);
        }

        /// <summary>
        /// The researcher's URLs come from search results and pages it read, so they may point at this server or the
        /// home network: only hosts that resolve to public addresses are fetched, and never with credentials in the URL.
        /// </summary>
        internal static async Task<string?> RefusedHostAsync(Uri uri, CancellationToken ct)
        {
            if (uri.UserInfo.Length > 0) return "Refused: the URL carries credentials.";
            string host = uri.IdnHost.TrimEnd('.');
            if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || !host.Contains('.') && !host.Contains(':'))
                return "Refused: not a public web host.";
            System.Net.IPAddress[] addresses;
            try
            {
                addresses = System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var literal)
                    ? new[] { literal }
                    : await System.Net.Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException or TimeoutException)
            {
                return "Could not resolve that host.";
            }
            if (addresses.Length == 0 || addresses.Any(a => !Omnipotent.Services.OmniscienceV3.Modules.Links.HttpLinkFetcher.IsPublic(a)))
                return "Refused: that host is on a private, local or reserved network.";
            return null;
        }
    }
}
