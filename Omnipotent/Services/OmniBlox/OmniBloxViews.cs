using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;

namespace Omnipotent.Services.OmniBlox
{
    /// <summary>What the running service adds to the overview: the orchestrator's status, the model gate and the last harvest.</summary>
    internal sealed record StudioStatus(string Status, string? CurrentGameId, bool ModelAvailable, string? ModelReason, string? LastHarvest, DateTime? LastHarvestUtc);

    /// <summary>
    /// The JSON bodies the /omniblox/* routes return, built from the studio's state. The routes and the KM
    /// site's e2e fixture export both use these, so the dashboard is always tested against the real shapes.
    /// Times come from the studio clock.
    /// </summary>
    internal static class OmniBloxViews
    {
        public static readonly JsonSerializerSettings Json = new()
        {
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            Converters = { new StringEnumConverter() },
            NullValueHandling = NullValueHandling.Include,
        };

        public static string Serialize(object body) => JsonConvert.SerializeObject(body, Json);

        /// <summary>Below this many labelled models the overview suggests switching the harvester on.</summary>
        private const long SmallLibrary = 200;
        /// <summary>A switched-on harvester that has added nothing for this long is stuck, not resting.</summary>
        internal static readonly TimeSpan HarvesterIdleAlert = TimeSpan.FromHours(24);

        /// <summary>One game's card. Lists give it a <see cref="GameDossier.WithoutHistory"/> copy, so nothing that copy drops may be used here.</summary>
        public static object GameSummary(StudioContext ctx, GameDossier g)
        {
            var checklist = StageGates.Checklist(g, ctx);
            var live = ctx.Live.Peek(g.GameId);
            var engine = g.Build.LastEngineRun;
            return new
            {
                g.GameId,
                Title = g.DisplayTitle,
                g.Stage,
                g.Paused,
                g.WaitingReason,
                g.NextAttemptUtc,
                Template = g.Brief?.Template,
                Genre = g.Brief?.Genre,
                Pitch = g.Brief?.Pitch,
                g.CreatedUtc,
                g.UpdatedUtc,
                g.StageEnteredUtc,
                g.Publish.WentPublicUtc,
                g.Publish.IsPublic,
                PlaceId = g.Slot?.PlaceId,
                UniverseId = g.Slot?.UniverseId,
                BuildRevision = g.Build.Revision,
                LastBuildOk = g.Build.LastBuildOk,
                // A world exists from Build on (what the game page's Play panel opens on).
                Playable = g.Stage != GameStage.Research && !(g.Stage == GameStage.Abandoned && g.Build.Revision == 0),
                TestPassed = g.LastTest?.Passed,
                Cycles = g.StageCycles,
                StageCycles = g.StageCycles.GetValueOrDefault(g.Stage),
                g.Build.MapScore,
                g.Build.TypeChecked,
                Engine = engine == null ? null : new { engine.Utc, engine.Revision, engine.Ok, engine.Local, engine.Passed, engine.Failed, engine.KitFailed, engine.Summary, Current = engine.Revision == g.Build.Revision },
                OpenDirectives = g.Directives.Count(d => d.Status == DirectiveStatus.Open),
                Watchdog = new { g.Progress.Level, Name = Watchdog.LevelName(g.Progress.Level), g.Progress.StalledCycles, g.Progress.LastProgressUtc },
                Live = live == null ? null : new { live.CycleId, live.Role, live.Running, live.Status, live.StartedUtc, live.LastUtc, live.Turns, live.ToolCalls, live.ToolErrors, live.ContextTokens },
                ChecklistMet = checklist.Count(c => c.Met),
                ChecklistTotal = checklist.Count,
                MilestonesDone = g.Milestones.Count(m => m.Done),
                MilestonesTotal = g.Milestones.Count,
                g.Usage,
                Reach = g.Publish.Reach is not { } reach ? null : new { reach.Playable, reach.Status, reach.Maturity, reach.MaturityLabel, Why = PlayerReach.Why(reach), reach.CheckedUtc, reach.SinceUtc, reach.Error },
                HasIcon = g.Store.IconFile != null,
                // Changes only when the icon is made again, unlike UpdatedUtc, which moves with every step of the game.
                IconVersion = g.Store.IconFile != null ? ctx.Store.IconVersion(g.GameId) : null,
                Revenue14d = g.Stats.Daily.TakeLast(14).Sum(d => d.RevenueRobux ?? 0),
                Dau7d = g.Stats.Daily.TakeLast(7).Select(d => d.DailyActiveUsers ?? 0).DefaultIfEmpty().Average(),
                DauSpark = g.Stats.Daily.TakeLast(14).Select(d => d.DailyActiveUsers ?? 0).ToList(),
                g.NextMaintenanceUtc,
                g.UrgentMaintenance,
                g.Escalations,
                g.AbandonReason,
                g.SunsetReason,
                LastActivity = g.Cycles.LastOrDefault()?.Done,
                LastActivityUtc = g.Cycles.LastOrDefault()?.Utc,
            };
        }

        public static object Overview(StudioContext ctx, StudioStatus status) => Overview(ctx, status, wholeCopies: false);

        /// <param name="wholeCopies">Copies everything, for the test that both give the same overview: it fails when this starts to read something the smaller copies leave out.</param>
        internal static object Overview(StudioContext ctx, StudioStatus status, bool wholeCopies)
        {
            var now = ctx.Clock();
            var (games, tasks, events, studio, lessons) = ctx.Store.Read(s => (
                s.Games.Values.Select(g => OmniBloxStore.Clone(wholeCopies ? g : g.WithoutHistory())).ToList(),
                s.Studio.OwnerTasks.Where(t => t.Status == OwnerTaskStatus.Open).Select(OmniBloxStore.Clone).ToList(),
                s.Events.TakeLast(40).Reverse().Select(OmniBloxStore.Clone).ToList(),
                OmniBloxStore.Clone(wholeCopies ? s.Studio : s.Studio.WithoutLists()),
                s.Playbook.Count));
            string today = now.ToString("yyyy-MM-dd");
            string weekAgo = now.AddDays(-7).ToString("yyyy-MM-dd");
            double revenue7 = games.Sum(g => g.Stats.Daily.Where(d => d.Date >= now.Date.AddDays(-7)).Sum(d => d.RevenueRobux ?? 0));
            double revenue30 = games.Sum(g => g.Stats.Daily.Where(d => d.Date >= now.Date.AddDays(-30)).Sum(d => d.RevenueRobux ?? 0));
            var library = ctx.Library.Stats();
            var (slotsTotal, slotsFree) = Slots.Count(ctx);

            // Studio-wide daily numbers across every game (Roblox analytics, so live games only).
            var daily = games.SelectMany(g => g.Stats.Daily)
                .Where(d => d.Date >= now.Date.AddDays(-30))
                .GroupBy(d => d.Date.Date)
                .OrderBy(grp => grp.Key)
                .Select(grp => new { Day = grp.Key.ToString("yyyy-MM-dd"), Robux = grp.Sum(d => d.RevenueRobux ?? 0), Players = grp.Sum(d => d.DailyActiveUsers ?? 0), Visits = grp.Sum(d => d.Visits ?? 0) })
                .ToList();

            return new
            {
                NowUtc = now,
                Enabled = ctx.Settings.Enabled,
                HarvesterEnabled = ctx.Settings.HarvesterEnabled,
                status.Status,
                status.CurrentGameId,
                Model = new { Available = status.ModelAvailable, Reason = status.ModelReason },
                ApiKey = ctx.Cloud.HasKey,
                CreatorSet = ctx.Creator.IsSet,
                Slots = new { Total = slotsTotal, Free = slotsFree, Created = studio.CreatedExperiences.Count, CanCreate = Slots.CanCreate(ctx) },
                ctx.Settings.RequireLaunchApproval,
                ctx.Settings.RequireBuildSignoff,
                ctx.Settings.MaxGamesInProduction,
                Attention = Attention(ctx, status, tasks, library, slotsFree, games, studio.Harvester),
                StageCounts = Enum.GetValues<GameStage>().ToDictionary(st => st.ToString(), st => games.Count(g => g.Stage == st)),
                Games = games.OrderByDescending(g => g.CreatedUtc).Select(g => GameSummary(ctx, g)).ToList(),
                OwnerTasks = tasks.OrderByDescending(t => t.CreatedUtc).ToList(),
                Library = library,
                Harvester = new
                {
                    studio.Harvester.Discovered,
                    studio.Harvester.Downloaded,
                    studio.Harvester.Labeled,
                    studio.Harvester.Relabeled,
                    studio.Harvester.LastRunUtc,
                    studio.Harvester.LastError,
                    // State from before progress was kept: the library's newest model says when it last grew.
                    LastProgressUtc = studio.Harvester.LastProgressUtc ?? library.NewestUtc,
                    studio.Harvester.Idle,
                    Downloadable = library.Downloadable,
                    studio.Harvester.PriorityQueries,
                    Last = status.LastHarvest,
                    status.LastHarvestUtc,
                },
                Usage = new
                {
                    Today = studio.DailyUsage.GetValueOrDefault(today) ?? new UsageTotals(),
                    Week = SumAfter(studio.DailyUsage, weekAgo),
                    // Week's two kinds of traffic (recorded separately since they were split, so they can add
                    // up to less than Week for a while): agent cycles, mostly a re-sent transcript, and the
                    // labeller's one-shot vision calls, whose new pictures no cache can serve.
                    WeekAgents = SumAfter(studio.DailyAgentUsage, weekAgo),
                    WeekLabeler = SumAfter(studio.DailyLabelerUsage, weekAgo),
                    Labeler = studio.LabelerUsage,
                    LabelerReference = studio.LabelerReference is { } reference
                        ? new { reference.Version, reference.CreatedUtc, Examples = reference.Examples.Count, Anchors = reference.Examples.Select(e => e.Quality).OrderByDescending(q => q).ToList() }
                        : null,
                    Daily = studio.DailyUsage.OrderBy(kv => kv.Key).TakeLast(30).Select(kv => new { Day = kv.Key, kv.Value.Calls, kv.Value.PromptTokens, kv.Value.CachedTokens, kv.Value.CompletionTokens }).ToList(),
                },
                Money = new
                {
                    Spent = 0,
                    Revenue7dRobux = revenue7,
                    Revenue30dRobux = revenue30,
                    DevExRate = ctx.Settings.DevExRate,
                    Cash30dEstimateUsd = Math.Round(revenue30 * ctx.Settings.DevExRate, 2),
                },
                Daily = daily,
                studio.GamesLaunched,
                PlaybookLessons = lessons,
                Events = events,
            };
        }

        /// <summary>The days after <paramref name="afterDay"/> (yyyy-MM-dd), added up.</summary>
        private static UsageTotals SumAfter(Dictionary<string, UsageTotals> daily, string afterDay)
        {
            var total = new UsageTotals();
            foreach (var kv in daily.Where(kv => string.CompareOrdinal(kv.Key, afterDay) > 0)) total.Add(kv.Value);
            return total;
        }

        /// <summary>Why the studio cannot do its work right now, most serious first. Needs the owner files as tasks are not repeated here.</summary>
        private static List<object> Attention(StudioContext ctx, StudioStatus status, List<OwnerTask> openTasks, LibraryStats library, int slotsFree, List<GameDossier> games, HarvesterState harvester)
        {
            var items = new List<(int Rank, object Item)>();
            void Add(string level, string title, string detail, string? action) =>
                items.Add((level == "error" ? 0 : level == "warning" ? 1 : 2, new { Level = level, Title = title, Detail = detail, Action = action }));

            // A public game players cannot join earns nothing and teaches nothing, whatever else is going on.
            foreach (var g in games.Where(g => g.Publish.IsPublic && g.Publish.Reach is { Playable: false }))
            {
                var reach = g.Publish.Reach!;
                Add("error", $"Nobody can play \"{g.DisplayTitle}\"",
                    $"Roblox reports {reach.Status} (since {reach.SinceUtc ?? reach.CheckedUtc:yyyy-MM-dd HH:mm} UTC): {PlayerReach.Why(reach)}. It is public, but no player can open it until that changes.", null);
            }
            if (!ctx.Settings.Enabled)
                Add("info", "The studio is switched off", "Nothing is researched, built or maintained until it is on. The asset harvester has its own switch.", "studio");
            if (!status.ModelAvailable)
                Add(ctx.Settings.Enabled ? "error" : "warning", "No model work right now", status.ModelReason ?? "KliveLLM is not available.", null);
            if (!ctx.Cloud.HasKey && !openTasks.Any(t => t.Kind == OwnerTaskKind.ApiKey))
                Add("warning", "No Roblox API key", ctx.LocalEngine is { Available: true }
                    ? "Games are researched and built offline, and their engine tests run in the studio's local engine; publishing, Roblox's own engine tests, model downloads and analytics wait for the OmniSetting OmniBlox_RobloxApiKey."
                    : "Games are researched and built offline, but publishing, engine tests, model downloads and analytics wait for the OmniSetting OmniBlox_RobloxApiKey.", null);
            // The studio creates the experiences its games publish to; say so only when it cannot and none is free.
            if (slotsFree == 0 && !openTasks.Any(t => t.Kind == OwnerTaskKind.ExperienceSlot))
            {
                if (ctx.Session is not { HasSession: true })
                    Add("warning", "OmniBlox cannot create experiences", "It creates the experiences its games publish to with your Roblox account, and none is connected. Connect it once (Roblox account → Connect, then Roblox's Quick Log In), or create blank experiences yourself and add them as universeId:placeId to OmniBlox_ExperienceSlots.", "roblox");
                else if (ctx.Cloud.HasKey && Slots.WhyNotCreating(ctx) is { } why)
                    Add("info", "Not creating experiences right now", $"Every experience is taken, and the studio is not creating one now: {why}.", null);
            }
            long labeled = library.ByStatus.GetValueOrDefault(AssetStatus.Labeled);
            if (!ctx.Settings.HarvesterEnabled && labeled < SmallLibrary)
                Add("info", "The asset harvester is off", $"The Asset Library has {labeled} labelled model(s). Builders place far better worlds with a few hundred to choose from.", "harvester");
            // On, running every minute, and adding nothing: it sat like that for 9 days before anyone looked (Nov 2026).
            var progress = harvester.LastProgressUtc ?? library.NewestUtc;
            if (ctx.Settings.HarvesterEnabled && !library.Counting && progress is { } last && ctx.Clock() - last > HarvesterIdleAlert)
                Add("warning", "The asset harvester is on but has added nothing",
                    $"Nothing found, downloaded or labelled since {last:yyyy-MM-dd HH:mm} UTC ({(ctx.Clock() - last).TotalDays:0} days). Last step: {harvester.Idle ?? harvester.LastError ?? "no reason recorded"}.", null);
            return items.OrderBy(i => i.Rank).Select(i => i.Item).ToList();
        }

        public static object Games(StudioContext ctx)
        {
            var games = ctx.Store.Read(s => s.Games.Values.OrderByDescending(g => g.CreatedUtc).Select(g => OmniBloxStore.Clone(g.WithoutHistory())).ToList());
            return new { Games = games.Select(g => GameSummary(ctx, g)).ToList() };
        }

        /// <summary>The whole dossier (minus its telemetry secrets), its checklist, owner tasks, saved revisions and how to play it; null when there is no such game.</summary>
        public static object? GameDetail(StudioContext ctx, string gameId)
        {
            var game = ctx.Game(gameId);
            if (game == null) return null;
            game.TelemetrySecret = "";
            game.Playtest.Secret = "";
            var tasks = ctx.Store.Read(s => s.Studio.OwnerTasks.Where(t => t.GameId == game.GameId).OrderByDescending(t => t.CreatedUtc).Select(OmniBloxStore.Clone).ToList());
            var workspace = ctx.Workspace(game.GameId);
            ctx.Store.ReadIconVersion(game.GameId); // before Summary, which shows it
            return new
            {
                Game = game,
                Summary = GameSummary(ctx, game),
                Goal = StageGates.Goal(game.Stage),
                Checklist = StageGates.Checklist(game, ctx),
                OwnerTasks = tasks,
                Revisions = workspace.Exists ? workspace.Revisions() : (IReadOnlyList<int>)Array.Empty<int>(),
                Media = MediaFiles(ctx, game.GameId),
                MediaVersions = MediaVersions(ctx, game.GameId),
                Playtest = Playtest(ctx, game),
                // What the agent is doing right now (or did last), step by step, with the pictures it looked at.
                Live = ctx.Live.Get(game.GameId),
                // Cycles whose full log is still on disk (the newest CycleLog.KeepLogs).
                CycleLogs = CycleLog.Available(ctx, game.GameId),
                EngineAvailable = StageGates.EngineAvailable(ctx, game),
                // Roblox's engine cannot run it yet and the local engine stands in (run_tests and Run now use it).
                LocalEngine = StageGates.LocalEngineStandsIn(ctx, game),
                Approvals = Gates(ctx, game),
                Watchdog = new
                {
                    game.Progress.Level,
                    Name = Watchdog.LevelName(game.Progress.Level),
                    game.Progress.StalledCycles,
                    game.Progress.SameFailureCount,
                    game.Progress.LastFailureSignature,
                    game.Progress.LastProgressUtc,
                    game.Progress.Directive,
                    History = game.Progress.History,
                    Ladder = new[]
                    {
                        $"after {Pipeline.Watchdog.RethinkAt} cycles without progress: rethink (a fresh approach, more reasoning)",
                        $"after {Pipeline.Watchdog.DeepDiveAt}: deep dive (diagnose from first principles, the kit's source and the engine's own errors)",
                        $"after {Pipeline.Watchdog.AskOwnerAt} with nothing good in between: pause the game and ask the owner — it is never abandoned automatically",
                        $"after {Pipeline.Watchdog.AskOwnerAt} with working cycles in between: tell the owner once and keep going, {Pipeline.Watchdog.SlowRetry.TotalHours:0} to {Pipeline.Watchdog.SlowestRetry.TotalHours:0} hours apart",
                    },
                },
            };
        }

        /// <summary>
        /// The owner's two launch gates for a game: whether each is on, whether the game is waiting at one now, and
        /// every decision made so far. Waiting is "build" (play and sign off the build), "launch" (approve going
        /// public) or null.
        /// </summary>
        public static object Gates(StudioContext ctx, GameDossier game)
        {
            bool atLaunch = game.Stage == GameStage.Launch;
            bool signoff = atLaunch && Approvals.SignoffNeeded(ctx, game);
            bool approval = atLaunch && !signoff && StageGates.MarketingReady(game) && game.Publish.LaunchRequestedUtc != null && !Approvals.LaunchApproved(ctx, game);
            return new
            {
                ctx.Settings.RequireBuildSignoff,
                ctx.Settings.RequireLaunchApproval,
                Waiting = signoff ? Approvals.BuildGate : approval ? Approvals.LaunchGate : null,
                Revision = game.Build.Revision,
                game.Publish.SignoffRevision,
                game.Publish.SignoffUtc,
                LaunchApproved = Approvals.LaunchApproved(ctx, game),
                game.Publish.ApprovedRevision,
                game.Publish.LaunchApprovedUtc,
                History = game.Publish.Approvals.OrderByDescending(a => a.Utc).Take(20).ToList(),
            };
        }

        /// <summary>
        /// How the owner can play the game now: whether there is a world, whether Roblox is set up for it (and in
        /// which private experience), whether the last build sent there is still what that experience runs, and
        /// whether someone is in it. The builds sent and the sessions played are in the dossier's Playtest.
        /// </summary>
        public static object Playtest(StudioContext ctx, GameDossier game)
        {
            var access = ctx.Playtests.Describe(game);
            var occupant = ctx.Store.Read(s => s.Studio.PlaytestSlot is { } o ? OmniBloxStore.Clone(o) : null);
            var last = game.Playtest.LastPublish;
            bool inExperience = last != null && (last.OwnExperience ? !game.Publish.IsPublic : occupant?.GameId == game.GameId);
            var other = occupant != null && occupant.GameId != game.GameId && access is { Available: true, OwnExperience: false } ? ctx.Game(occupant.GameId) : null;
            return new
            {
                Playable = ctx.Workspace(game.GameId).Exists,
                Roblox = new { access.Available, access.OwnExperience, UniverseId = access.Slot?.UniverseId, PlaceId = access.Slot?.PlaceId, access.Reason },
                InExperience = inExperience,
                JoinUrl = inExperience ? Playtests.JoinUrl(last!.PlaceId) : null,
                OtherGame = other == null ? null : new { other.GameId, Title = other.DisplayTitle, occupant!.Build },
                Playing = ctx.Playtests.IsPlaying(game),
            };
        }

        /// <summary>The map report on the game's current files (score, play area, findings, the plan); null when it has no world yet.</summary>
        public static object? Map(StudioContext ctx, string gameId)
        {
            if (!ctx.Workspace(gameId).Exists) return null;
            return Map(ctx, ctx.CompileWorld(gameId));
        }

        /// <summary>The map report on a world already compiled.</summary>
        public static object Map(StudioContext ctx, CompiledWorld result)
        {
            var scene = result.Scene;
            var analysis = Build.MapReport.Analyze(scene, result.Parts, result.Terrain, result.Manifest, catalog: ctx.CatalogLookup());
            return new
            {
                analysis.Score,
                analysis.AreaWidth,
                analysis.AreaDepth,
                analysis.Objects,
                analysis.DistinctModels,
                analysis.DressedShare,
                analysis.Kind,
                analysis.Blocked,
                Bar = Build.MapReport.Bar,
                Categories = analysis.Categories.Select(c => new { c.Name, c.Score, c.Max, c.Note }).ToList(),
                Findings = analysis.Findings.Select(f => new { f.Severity, f.Area, f.Message }).ToList(),
                analysis.Facts,
                Zones = scene.Layout.Zones.Select(z => new { z.Id, z.Name, z.Purpose, z.Area, z.Order, z.Theme }).ToList(),
                Landmarks = scene.Layout.Landmarks.Select(l => new { l.Name, l.Position, l.ObjectId, l.Note }).ToList(),
                scene.Layout.Concept,
                Bounds = scene.Bounds.HasArea ? scene.Bounds.Area : null,
                Terrain = result.Terrain == null ? null : new { result.Terrain.OriginX, result.Terrain.OriginZ, result.Terrain.MaxX, result.Terrain.MaxZ, scene.Land?.Biome },
                Compiled = result.Ok,
                Errors = result.Errors.Take(10).ToList(),
            };
        }

        public static readonly string[] MediaNames = { "icon.png", "thumb1.png", "thumb2.png", "thumb3.png", "trailer.mp4" };

        /// <summary>Which of the marketing files exist on disk.</summary>
        public static List<string> MediaFiles(StudioContext ctx, string gameId)
        {
            string dir = ctx.Store.MediaDirectory(gameId);
            return MediaNames.Where(n => File.Exists(Path.Combine(dir, n))).ToList();
        }

        /// <summary>Each marketing file's version (see <see cref="OmniBloxStore.MediaVersion"/>), by its name.</summary>
        public static Dictionary<string, string> MediaVersions(StudioContext ctx, string gameId)
        {
            var versions = new Dictionary<string, string>();
            foreach (string name in MediaNames)
                if (ctx.Store.MediaVersion(gameId, name) is { } version) versions[name] = version;
            return versions;
        }

        public static object Files(StudioContext ctx, string gameId)
        {
            var workspace = ctx.Workspace(gameId);
            return new { Files = workspace.Exists ? workspace.ListFiles() : (IReadOnlyList<Build.WorkspaceFile>)Array.Empty<Build.WorkspaceFile>() };
        }

        public static object Telemetry(StudioContext ctx, string gameId, int days)
        {
            var summary = ctx.Telemetry.Summarize(gameId, ctx.Clock().AddDays(-days));
            return new
            {
                Days = days,
                summary.Events, summary.Sessions, summary.AvgSessionSeconds, summary.MedianSessionSeconds, summary.DeathsPerSession,
                summary.Purchases, summary.PurchaseRobux, summary.PurchasesByKey, summary.FeedbackByRating, summary.FeedbackByReason,
                TopErrors = summary.TopErrors.Select(e => new { e.Message, e.Count }).ToList(), summary.Funnel, summary.FunnelName, summary.Funnels, summary.FunnelStepNames, summary.SessionsByDay, summary.PeakPlayersPerServer, summary.LastEventUtc,
            };
        }

        public static object Assets(StudioContext ctx, string text, string? status, int limit, int offset, bool placeableOnly)
        {
            var records = text.Length > 0
                ? ctx.Library.Search(new AssetSearchQuery { Text = text, PlaceableOnly = placeableOnly, Limit = Math.Min(50, limit) })
                : ctx.Library.Recent(status, limit, offset);
            return new { Assets = records.Select(AssetDto).ToList(), Stats = ctx.Library.Stats() };
        }

        public static object AssetDto(AssetRecord r) => new
        {
            r.AssetId, r.Name, r.CreatorName, r.CreatorVerified, r.Status, r.StatusReason, r.Placeable, r.UpVotes, r.UpVotePercent,
            r.HasScripts, r.ScriptsRemoved, r.ScriptFlags, r.Triangles, r.HasThumbnail, r.Renders, r.TimesUsed, r.DiscoveredQuery,
            Size = r.Measurements == null ? null : new[] { r.Measurements.SizeX, r.Measurements.SizeY, r.Measurements.SizeZ },
            Colors = r.Measurements?.Colors, Materials = r.Measurements?.Materials, Proportions = r.Measurements?.Proportions, PerformanceCost = r.Measurements?.PerformanceCost,
            Label = r.Label, Summary = r.Summary(), r.DiscoveredUtc, r.AnalyzedUtc, r.LabeledUtc,
        };

        /// <summary>One asset with its measurements and the notes builders left about it; null when unknown.</summary>
        public static object? AssetDetail(StudioContext ctx, long assetId)
        {
            var rec = ctx.Library.Get(assetId);
            return rec == null ? null : new { Asset = AssetDto(rec), rec.Description, rec.Measurements, rec.UsageNotes };
        }

        public static object Events(StudioContext ctx, int limit, string gameId) =>
            new { Events = ctx.Store.Read(s => s.Events.Where(e => gameId.Length == 0 || e.GameId == gameId).TakeLast(limit).Reverse().Select(OmniBloxStore.Clone).ToList()) };

        public static object Playbook(StudioContext ctx) =>
            new { Lessons = ctx.Store.Read(s => s.Playbook.OrderByDescending(l => l.Confidence).ThenByDescending(l => l.Utc).Select(OmniBloxStore.Clone).ToList()) };

        public static object Tasks(StudioContext ctx) =>
            new { Tasks = ctx.Store.Read(s => s.Studio.OwnerTasks.OrderByDescending(t => t.CreatedUtc).Take(200).Select(OmniBloxStore.Clone).ToList()) };
    }
}
