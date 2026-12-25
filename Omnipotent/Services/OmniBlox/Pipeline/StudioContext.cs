using System.Security.Cryptography;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Omnipotent.Services.OmniBlox.Marketing;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    /// <summary>The owner's switches, read from OmniSettings every minute.</summary>
    public sealed class StudioSettings
    {
        public bool Enabled { get; set; }
        public string? ApiKey { get; set; }
        /// <summary>The owner's signed-in Roblox session (.ROBLOSECURITY), for the dashboard actions no API key can do.</summary>
        public string? SessionCookie { get; set; }
        public long? CreatorUserId { get; set; }
        public long? CreatorGroupId { get; set; }
        public List<ExperienceSlot> Slots { get; set; } = new();
        /// <summary>A private experience kept for the owner's playtests of any game at any stage (never a game's slot).</summary>
        public ExperienceSlot? PlaytestSlot { get; set; }
        public bool RequireLaunchApproval { get; set; } = true;
        /// <summary>The owner plays and signs off each tested build before any marketing work starts.</summary>
        public bool RequireBuildSignoff { get; set; } = true;
        public int MaxGamesInProduction { get; set; } = 1;
        public bool HarvesterEnabled { get; set; } = true;
        /// <summary>The asset labeller waits for its own KliveLLM lane, not the studio agents'.</summary>
        public bool LabellerChecksOwnLane { get; set; } = true;
        public string TelemetryBaseUrl { get; set; } = "https://klive.dev";
        /// <summary>US dollars paid per Robux by the Developer Exchange (shown as an estimate only).</summary>
        public double DevExRate { get; set; } = 0.0038;
        public int MaintenanceIntervalDays { get; set; } = 7;
        /// <summary>The output cap of one agent reply (reasoning included); big enough for a whole source file.</summary>
        public int MaxOutputTokens { get; set; } = 16_384;
        /// <summary>The model's context window. A cycle hands over to the next one as its prompt nears it (the work carries on).</summary>
        public long ModelContextTokens { get; set; } = 260_000;
    }

    /// <summary>Web research for the research loop (KliveRAG's SearXNG search and page fetch in production).</summary>
    public interface IWebResearch
    {
        Task<string> SearchAsync(string query, int maxResults, string? timeRange, CancellationToken ct);
        Task<string> FetchAsync(string url, CancellationToken ct);
    }

    /// <summary>Everything the pipeline's stages and tools share.</summary>
    public sealed class StudioContext
    {
        public required OmniBloxStore Store { get; init; }
        public required AssetLibrary Library { get; init; }
        public required RobloxPublicClient Public { get; init; }
        public required RobloxCloudClient Cloud { get; init; }
        /// <summary>The owner's Roblox session: the icon, store thumbnails and maturity questionnaire (null where the studio runs without one).</summary>
        public RobloxSessionClient? Session { get; init; }
        public required IOmniBloxLlm Llm { get; init; }
        public required AgentCycleRunner Runner { get; init; }
        public required Playbook Playbook { get; init; }
        public required TelemetryStore Telemetry { get; init; }
        public required AnalyticsSync Analytics { get; init; }
        public required MarketingStudio Marketing { get; init; }
        public required AssetHarvester Harvester { get; init; }
        public required IWebResearch Web { get; init; }
        public required Func<DateTime> Clock { get; init; }
        public required Action<string> Log { get; init; }
        public Func<string, Task> Alert { get; init; } = _ => Task.CompletedTask;
        public StudioSettings Settings { get; set; } = new();

        private readonly SemaphoreSlim readyWork = new(0, 1);

        /// <summary>
        /// The owner did something that makes a game ready: the idle control loop looks now instead of at its next
        /// round. Call it after the store's Mutate or Update has returned, never inside one. Several calls count as one.
        /// </summary>
        public void SignalReady()
        {
            try { readyWork.Release(); }
            catch (SemaphoreFullException) { /* one is waiting to be seen already */ }
        }

        /// <summary>Takes a signal that is waiting, or waits up to <paramref name="limit"/> for one.</summary>
        internal Task<bool> TakeReadyAsync(TimeSpan limit, CancellationToken ct) => readyWork.WaitAsync(limit, ct);

        private Playtests? playtests;

        /// <summary>The owner's playtests: builds of any revision, published to a private experience or downloaded for Studio.</summary>
        public Playtests Playtests => LazyInitializer.EnsureInitialized(ref playtests, () => new Playtests(this));

        /// <summary>The cycles running now, for the dashboard's live view.</summary>
        public LiveBoard Live { get; } = new();

        /// <summary>Whose the API key and session are (checked with Roblox whenever either changes).</summary>
        public CredentialCheck Credentials { get; } = new();

        /// <summary>One store-page chore sweep at a time (housekeeping and a fresh Roblox connection could both start one; a questionnaire must not be answered twice).</summary>
        public SemaphoreSlim ChoreGate { get; } = new(1, 1);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> launchGates = new(StringComparer.Ordinal);

        /// <summary>
        /// Held by a launch from its first change on Roblox to its last, and by the owner's takedown or "make private": one
        /// never works on the experience while the other does. Dispose the result to let go.
        /// </summary>
        public async Task<IDisposable> EnterLaunchGateAsync(string gameId, CancellationToken ct)
        {
            var gate = launchGates.GetOrAdd(gameId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            return new GateRelease(gate);
        }

        private sealed class GateRelease(SemaphoreSlim gate) : IDisposable
        {
            private int released;
            public void Dispose() { if (Interlocked.Exchange(ref released, 1) == 0) gate.Release(); }
        }

        /// <summary>The Luau type checker (luau-lsp); null where the studio runs without it (unit tests).</summary>
        public LuauToolchain? Luau { get; init; }

        /// <summary>The local engine (Lune), which runs the engine test while Roblox's cannot (no API key or slot); null where the studio runs without it.</summary>
        public ILocalEngine? LocalEngine { get; init; }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (DateTime Stamp, SpriteImage? Image)> sprites = new();

        /// <summary>Roblox's own picture of a library model (transparent background), decoded once; null when there is none.</summary>
        public SpriteImage? SpriteFor(long assetId)
        {
            string path = Library.ThumbnailPath(assetId);
            if (!File.Exists(path)) return null;
            var stamp = File.GetLastWriteTimeUtc(path);
            if (sprites.TryGetValue(assetId, out var cached) && cached.Stamp == stamp) return cached.Image;
            SpriteImage? image;
            try { image = SpriteImage.Decode(File.ReadAllBytes(path)); }
            catch (IOException) { image = null; }
            if (sprites.Count > 800) sprites.Clear();
            sprites[assetId] = (stamp, image);
            return image;
        }

        /// <summary>A picture of a game's world as it is now (see <see cref="WorldRenderer"/> for the views).</summary>
        public byte[] Render(string gameId, string view, int width = 1280, int height = 760, bool labels = false, bool caption = true, bool marketing = false,
            (System.Numerics.Vector3 Eye, System.Numerics.Vector3 Target, float Fov)? camera = null)
        {
            var result = Compile(gameId, placeFile: false);
            if (result.Parts.Count == 0 && result.Terrain == null) throw new InvalidOperationException("the world is empty");
            return RenderCompiled(gameId, result, view, width, height, labels, caption, marketing, camera);
        }

        /// <summary>Everything the renderer needs to draw a compiled world: its parts, scene, terrain and the library's model pictures.</summary>
        public RenderWorld RenderWorldFor(string gameId, CompileResult result) =>
            new() { Parts = result.Parts, Scene = Workspace(gameId).LoadScene(), Terrain = result.Terrain, Sprite = SpriteFor };

        /// <summary>The same for a world several requests share. A new one for each picture, because the renderer keeps its shapes in it.</summary>
        public RenderWorld RenderWorldFor(CompiledWorld world) =>
            new() { Parts = world.Parts, Scene = world.Scene, Terrain = world.Terrain, Sprite = SpriteFor };

        /// <summary>Compiles a game's files and keeps only what pictures and map reports need.</summary>
        public CompiledWorld CompileWorld(string gameId) => new(Compile(gameId, placeFile: false), Workspace(gameId));

        public byte[] RenderCompiled(string gameId, CompileResult result, string view, int width = 1280, int height = 760, bool labels = false, bool caption = true, bool marketing = false,
            (System.Numerics.Vector3 Eye, System.Numerics.Vector3 Target, float Fov)? camera = null)
        {
            return RenderPicture(RenderWorldFor(gameId, result), view, width, height, labels, caption, marketing, camera);
        }

        public static byte[] RenderPicture(RenderWorld world, string view, int width = 1280, int height = 760, bool labels = false, bool caption = true, bool marketing = false,
            (System.Numerics.Vector3 Eye, System.Numerics.Vector3 Target, float Fov)? camera = null) =>
            WorldRenderer.Render(world, new RenderRequest
            {
                View = view, Width = width, Height = height, Labels = labels, Caption = caption && !marketing, Marketing = marketing, Camera = camera,
            });

        public RobloxCreator Creator => new(Settings.CreatorUserId, Settings.CreatorGroupId);

        public GameWorkspace Workspace(string gameId) =>
            new(Store.WorkspaceDirectory(gameId), Path.Combine(Store.GameDirectory(gameId), "snapshots"));

        public string TelemetryUrl => Settings.TelemetryBaseUrl.TrimEnd('/') + "/omniblox/telemetry";

        public GameDossier? Game(string gameId) => Store.Read(s => s.Game(gameId) is { } g ? OmniBloxStore.Clone(g) : null);

        public void Update(string gameId, Action<GameDossier> change)
        {
            Store.Mutate(s =>
            {
                var g = s.Game(gameId) ?? throw new KeyNotFoundException("No game " + gameId);
                change(g);
                // The launch ends with an update to the game it made live, which is where the watchdog lets go of it.
                if (g.Stage == GameStage.Live && (g.Progress.Level > 0 || g.Progress.Tracks.Count > 0)) Watchdog.LaunchDone(g, Clock());
                s.Touch(g, Clock());
            });
        }

        public void Event(EventLevel level, string kind, string message, string? gameId = null) =>
            Store.Mutate(s => s.AddEvent(level, kind, message, gameId, Clock()));

        private sealed record CatalogCopy(long Version, DateTime BuiltUtc, Build.WorldGen.AssetCatalog Catalog);
        private volatile CatalogCopy? catalog;
        private readonly object catalogLock = new();
        private int catalogRefreshing;

        /// <summary>
        /// How long a catalog is kept once labels have changed under it. While the harvester labels a few models every
        /// half minute, each world tool, render and map report would otherwise rebuild it; a model labelled a few minutes
        /// ago missing from the generator's choices costs nothing. Zero rebuilds on every change (tests).
        /// </summary>
        public TimeSpan CatalogRefreshAfter { get; set; } = TimeSpan.FromMinutes(10);

        private bool IsCurrent(CatalogCopy c) => c.Version == Library.CatalogVersion || Clock() - c.BuiltUtc < CatalogRefreshAfter;

        /// <summary>
        /// The library sorted by role, style and biome for the world generator and the map report. When its labels have
        /// changed a new one is built in the background and the old one answers until it is there: only the first
        /// caller after a start waits for a build (the studio warms it, see OmniBlox.ServiceMain).
        /// </summary>
        public Build.WorldGen.AssetCatalog Catalog()
        {
            if (catalog is { } kept)
            {
                if (IsCurrent(kept)) return kept.Catalog;
                if (CatalogRefreshAfter > TimeSpan.Zero)
                {
                    if (Interlocked.CompareExchange(ref catalogRefreshing, 1, 0) == 0)
                        CatalogRefresh = Task.Run(() =>
                        {
                            try { RebuildCatalog(); }
                            catch (Exception ex) { Log("[OmniBlox] rebuilding the world catalog failed, the old one stays: " + ex.Message); }
                            finally { Volatile.Write(ref catalogRefreshing, 0); }
                        });
                    return kept.Catalog;
                }
            }
            return RebuildCatalog();
        }

        /// <summary>
        /// Looks up single models of the catalog. Until the first one is built, each model asked about is read from the
        /// library and sorted by itself, with the same answer: a map report needs the few models of its own world, and
        /// waited up to 25 minutes for all 33,000 after a start on the server.
        /// </summary>
        public Func<long, Build.WorldGen.CatalogEntry?> CatalogLookup()
        {
            if (catalog != null) return Catalog().Get;
            var known = new System.Collections.Concurrent.ConcurrentDictionary<long, Build.WorldGen.CatalogEntry?>();
            return id => known.GetOrAdd(id, one => Library.Get(one) is { Status: AssetStatus.Labeled, Placeable: true } record
                ? Build.WorldGen.AssetCatalog.Classify(record) : null);
        }

        /// <summary>The background rebuild of the catalog (tests await it).</summary>
        internal Task CatalogRefresh { get; private set; } = Task.CompletedTask;

        private Build.WorldGen.AssetCatalog RebuildCatalog()
        {
            lock (catalogLock)
            {
                if (catalog is { } c && IsCurrent(c)) return c.Catalog;
                long version = Library.CatalogVersion; // read first: a label saved during the build makes this copy old, not current
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var records = Library.Labeled();
                var built = Build.WorldGen.AssetCatalog.FromRecords(records);
                // The first build holds up whatever asked (a map report, a builder's tool), so say when it is slow.
                if (timer.ElapsedMilliseconds > 2000) Log($"[OmniBlox] world catalog rebuilt from {records.Count} labelled models in {timer.Elapsed.TotalSeconds:0.0} s");
                catalog = new CatalogCopy(version, Clock(), built);
                return built;
            }
        }

        /// <summary>How to stand a library asset on the ground, from its measurements and label.</summary>
        public AssetPlacement? AssetInfo(long assetId)
        {
            var rec = Library.Get(assetId);
            if (rec?.Measurements is not { } m || !rec.Placeable) return null;
            return new AssetPlacement(new RbxVector3(m.Pivot[0], m.Pivot[1], m.Pivot[2]), rec.Label?.FrontYaw ?? 0, new RbxVector3(m.SizeX, m.SizeY, m.SizeZ), rec.Label?.What is { Length: > 0 } w ? w : rec.Name);
        }

        /// <summary>
        /// Compiles a game's workspace into a place (with the given product ids baked into its config). The
        /// engine-test build starts its own scripts in Roblox's engine (see <see cref="CompileInput.EngineTest"/>).
        /// The place file is written before this returns, so nobody writes it later under the store's lock; pass
        /// <paramref name="placeFile"/> false when only the parts, scripts or terrain are needed.
        /// </summary>
        public CompileResult Compile(string gameId, bool engineTest = false, bool placeFile = true)
        {
            var game = Game(gameId) ?? throw new KeyNotFoundException("No game " + gameId);
            var result = PlaceCompiler.Compile(new CompileInput
            {
                GameId = gameId,
                Workspace = Workspace(gameId),
                LoadAsset = Library.LoadModel,
                PrefetchAssets = Library.Prefetch,
                AssetInfo = AssetInfo,
                Products = game.Products,
                TelemetryUrl = TelemetryUrl,
                TelemetrySecret = game.TelemetrySecret,
                EngineTest = engineTest,
            });
            if (placeFile) result.WritePlace();
            return result;
        }

        public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        public void AddUsage(string gameId, CycleReport report) => Store.Mutate(s =>
        {
            var g = s.Game(gameId);
            if (g != null)
            {
                g.Usage.Add(report.Turns, report.PromptTokens, report.CachedTokens, report.CompletionTokens);
                g.Usage.AddResent(report.ResentTokens, report.ResentCachedTokens);
                s.MarkGame(gameId);
            }
            AssetHarvester.AddDailyUsage(s.Studio, Clock(), report.Turns, report.PromptTokens, report.CachedTokens, report.CompletionTokens,
                report.ResentTokens, report.ResentCachedTokens);
            s.MarkStudio();
        });
    }
}
