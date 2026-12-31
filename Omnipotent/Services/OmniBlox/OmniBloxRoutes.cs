using System.Collections.Specialized;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using KliveApi = Omnipotent.Services.KliveAPI.KliveAPI;
using UserRequest = Omnipotent.Services.KliveAPI.KliveAPI.UserRequest;

namespace Omnipotent.Services.OmniBlox
{
    /// <summary>
    /// The /omniblox/* HTTP surface for the KM dashboard, plus the one public route games post their
    /// telemetry to. Registered against the typed KliveAPI; every GET is uncacheable because the studio's
    /// state lives in memory. Errors come back as JSON {"error": "..."}.
    /// </summary>
    internal sealed class OmniBloxRoutes
    {
        private static readonly TimeSpan ReadyWait = TimeSpan.FromSeconds(20);
        private const long MaxTelemetryBytes = 512 * 1024;

        // Pictures used to go out with no validator, so every visit re-downloaded every thumbnail
        // (~50 KB each, dozens per page, the slowest route on the server). Library pictures and cycle
        // images never change in place; media URLs carry a version (v) whenever the site has one.
        private const string LibraryImageCaching = "private, max-age=3600, stale-while-revalidate=86400";
        private const string ImmutableImageCaching = "private, max-age=86400";
        private const string RevalidateCaching = "private, no-cache";

        // Compiling a place costs ~1-2 s, and the game page asks for several views and a map report of
        // the same world. Results are kept per workspace state (every file's path, size and write time);
        // the time bound only covers library relabels, which change placements without touching the files.
        // Requests for the same result share one computation, and at most two run at once: during a build
        // cycle the server is already busy, and each request computing its own copy took minutes.
        private static readonly TimeSpan WorldCacheFor = TimeSpan.FromMinutes(10);
        private const int WorldCacheEntries = 48;
        private const int WorldComputations = 2;
        private readonly SingleFlightCache worldCache = new(WorldCacheFor, WorldCacheEntries, WorldComputations);
        // The compiled worlds those results are made from. Never waits on worldCache, so the two cannot block each other.
        private readonly CompiledWorlds compiledWorlds = new();

        private readonly OmniBlox service;
        private KliveApi? api;

        public OmniBloxRoutes(OmniBlox service, KliveApi? api)
        {
            this.service = service;
            this.api = api;
        }

        private sealed class RouteException : Exception
        {
            public RouteException(HttpStatusCode code, string message) : base(message) => Code = code;
            public HttpStatusCode Code { get; }
        }

        private static RouteException Bad(string message) => new(HttpStatusCode.BadRequest, message);
        private static RouteException NotFound(string message) => new(HttpStatusCode.NotFound, message);

        public async Task RegisterAsync()
        {
            var get = HttpMethod.Get;
            var post = HttpMethod.Post;
            var routes = new List<(string, Func<UserRequest, Task>, HttpMethod, PermissionDef)>
            {
                ("/omniblox/overview", Overview, get, OmniBloxPerms.OverviewView),
                ("/omniblox/games", Games, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game", GameDetail, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/media", GameMedia, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/render", GameRender, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/files", GameFiles, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/file", GameFile, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/telemetry", GameTelemetry, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/place", GamePlace, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/live", GameLive, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/cycle", GameCycle, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/cycle/image", GameCycleImage, get, OmniBloxPerms.StudioRead),
                ("/omniblox/game/map", GameMap, get, OmniBloxPerms.StudioRead),
                ("/omniblox/assets", Assets, get, OmniBloxPerms.StudioRead),
                ("/omniblox/asset", AssetDetail, get, OmniBloxPerms.StudioRead),
                ("/omniblox/asset/image", AssetImage, get, OmniBloxPerms.StudioRead),
                ("/omniblox/events", Events, get, OmniBloxPerms.StudioRead),
                ("/omniblox/playbook", PlaybookList, get, OmniBloxPerms.StudioRead),
                ("/omniblox/tasks", Tasks, get, OmniBloxPerms.StudioRead),

                ("/omniblox/tasks/resolve", ResolveTask, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/new", NewGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/pause", PauseGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/resume", ResumeGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/steer", SteerGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/directive", DirectiveAction, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/build", BuildGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/test", TestGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/maintain", MaintainGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/playtest", PlaytestGame, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/playtest/progress", PlaytestProgressOf, get, OmniBloxPerms.StudioRead),
                ("/omniblox/games/playtest/cancel", PlaytestCancel, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/playtest/follow", PlaytestFollow, post, OmniBloxPerms.StudioAct),
                ("/omniblox/games/approve", ApproveLaunch, post, OmniBloxPerms.StudioManage),
                ("/omniblox/games/reject", RejectLaunch, post, OmniBloxPerms.StudioManage),
                ("/omniblox/games/abandon", AbandonGame, post, OmniBloxPerms.StudioManage),
                ("/omniblox/games/revive", ReviveGame, post, OmniBloxPerms.StudioManage),
                ("/omniblox/studio/toggle", Toggle, post, OmniBloxPerms.StudioManage),

                // The owner's Roblox account (its session acts as the owner on Roblox, so all of it is studio.manage).
                ("/omniblox/roblox", RobloxView, get, OmniBloxPerms.StudioManage),
                ("/omniblox/roblox/quicklogin", RobloxQuickLoginStart, post, OmniBloxPerms.StudioManage),
                ("/omniblox/roblox/quicklogin/poll", RobloxQuickLoginPoll, post, OmniBloxPerms.StudioManage),
                ("/omniblox/roblox/quicklogin/cancel", RobloxQuickLoginCancel, post, OmniBloxPerms.StudioManage),
                (CookieRoute, RobloxCookie, post, OmniBloxPerms.StudioManage),
                ("/omniblox/roblox/verify", RobloxVerify, post, OmniBloxPerms.StudioManage),
                ("/omniblox/roblox/disconnect", RobloxDisconnect, post, OmniBloxPerms.StudioManage),
                (ApiKeyRoute, RobloxApiKey, post, OmniBloxPerms.StudioManage),

                // The owner's actions on a game's place on Roblox, and "do it yourself" on their tasks.
                ("/omniblox/games/action", GameAction, post, OmniBloxPerms.StudioManage),
                ("/omniblox/tasks/delegate", DelegateTask, post, OmniBloxPerms.StudioAct),
            };

            MarkSecretRoutes();

            int registered = 0;
            foreach (var (path, handler, method, permission) in routes)
            {
                try
                {
                    var target = await ResolveApiAsync();
                    await target.CreateRoute(path, Guard(path, handler, method == HttpMethod.Get), method, permission);
                    registered++;
                }
                catch (Exception ex)
                {
                    await service.ServiceLogError(ex, $"[OmniBlox] failed to register route {path}");
                }
            }
            try
            {
                var target = await ResolveApiAsync();
                // Game servers post here; the per-game secret in the headers is the only credential.
                await target.CreateBufferedRoute("/omniblox/telemetry", Guard("/omniblox/telemetry", Telemetry, false), HttpMethod.Post, Perms.Public, MaxTelemetryBytes);
                registered++;
            }
            catch (Exception ex)
            {
                await service.ServiceLogError(ex, "[OmniBlox] failed to register the telemetry route");
            }
            await service.ServiceLog($"[OmniBlox] {registered}/{routes.Count + 1} HTTP routes registered.", false);
        }

        internal const string CookieRoute = "/omniblox/roblox/cookie";
        internal const string ApiKeyRoute = "/omniblox/roblox/apikey";

        /// <summary>A pasted Roblox session or API key must never land in OmniDefence's stored request bodies.</summary>
        internal static void MarkSecretRoutes()
        {
            KliveApi.MarkSecretBodyRoute(CookieRoute);
            KliveApi.MarkSecretBodyRoute(ApiKeyRoute);
        }

        private async Task<KliveApi> ResolveApiAsync()
        {
            if (api != null) return api;
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while ((api = service.FindService<KliveApi>()) == null)
            {
                if (DateTime.UtcNow >= deadline) throw new InvalidOperationException("KliveAPI did not appear within 90 s.");
                await Task.Delay(100);
            }
            return api;
        }

        private Func<UserRequest, Task> Guard(string path, Func<UserRequest, Task> handler, bool isGet) => async req =>
        {
            try
            {
                if (isGet) CacheDeps.MarkUncacheable("omniblox live state");
                if (!service.Ready.IsCompleted) await Task.WhenAny(service.Ready, Task.Delay(ReadyWait));
                if (!service.Ready.IsCompletedSuccessfully)
                {
                    string why = service.Ready.IsFaulted ? "OmniBlox failed to start: " + service.Ready.Exception?.GetBaseException().Message : "OmniBlox is still starting; try again in a moment.";
                    await Respond(req, new { error = why }, HttpStatusCode.ServiceUnavailable);
                    return;
                }
                await handler(req);
            }
            catch (RouteException ex)
            {
                await Respond(req, new { error = ex.Message }, ex.Code);
            }
            catch (SingleFlightBusyException ex)
            {
                await Respond(req, new { error = ex.Message }, HttpStatusCode.ServiceUnavailable);
            }
            catch (KliveApi.RequestBodyTooLargeException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await service.ServiceLogError(ex, $"[OmniBlox] {path} failed", false);
                await Respond(req, new { error = ex.Message }, HttpStatusCode.InternalServerError);
            }
        };

        // ─────────────── helpers ───────────────

        private StudioContext Ctx => service.Context!;

        private static Task Respond(UserRequest req, object body, HttpStatusCode code = HttpStatusCode.OK) =>
            req.ReturnResponse(OmniBloxViews.Serialize(body), "application/json", code: code);

        private static JObject Body(UserRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.userMessageContent)) return new JObject();
            try { return JToken.Parse(req.userMessageContent) as JObject ?? throw Bad("The request body must be a JSON object."); }
            catch (JsonException) { throw Bad("The request body is not valid JSON."); }
        }

        private static string Query(UserRequest req, string name, string fallback = "") =>
            req.userParameters?[name] is string v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

        private static string RequiredQuery(UserRequest req, string name) =>
            Query(req, name) is { Length: > 0 } v ? v : throw Bad($"'{name}' is required.");

        private static string Required(JObject body, string name) =>
            body[name]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string?)body[name]) ? ((string)body[name]!).Trim() : throw Bad($"'{name}' is required.");

        /// <summary>
        /// Reads one boolean field of a POST /omniblox/* body. An absent or null field keeps
        /// <paramref name="fallback"/> - exactly what the old nullable-bool cast plus ?? fallback did.
        /// A JSON boolean, or the string "true"/"false" (which that cast also accepted, through
        /// bool.Parse), is read as that value. Any OTHER token - a number (1, 0, 1e309), an object,
        /// an array, "" or "abc" - is rejected naming the field, via Bad(...): a RouteException(400)
        /// that Guard's first catch arm answers as HTTP 400 {"error": ...}. Without this guard those
        /// tokens reached Guard's last catch-all as a FormatException / InvalidCastException and
        /// answered HTTP 500 echoing the raw .NET message ("String 'abc' was not recognized as a
        /// valid Boolean.", "Cannot cast Newtonsoft.Json.Linq.JObject to System.Boolean").
        /// </summary>
        internal static bool Flag(JObject body, string field, bool fallback)
        {
            JToken? token = body[field];
            if (token == null || token.Type == JTokenType.Null) return fallback;
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (token.Type == JTokenType.String && bool.TryParse(token.ToString(), out bool parsed)) return parsed;
            throw Bad("'" + field + "' must be true or false.");
        }

        private GameDossier RequireGame(string id) => Ctx.Game(id) ?? throw NotFound("No game " + id);

        private static string WorldStamp(Build.GameWorkspace workspace) => CompiledWorlds.Stamp(workspace);

        private static string WeakETag(string key) =>
            "W/\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 12) + "\"";

        // ─────────────── GET (bodies built by OmniBloxViews) ───────────────

        private StudioStatus Status() => new(
            service.Orchestrator?.Status ?? service.StartupState,
            service.Orchestrator?.CurrentGameId,
            service.ModelGate.Ok,
            service.ModelGate.Reason,
            service.LastHarvest?.ToString(),
            service.LastHarvestUtc);

        private Task Overview(UserRequest req) => Respond(req, OmniBloxViews.Overview(Ctx, Status()));

        private Task Games(UserRequest req) => Respond(req, OmniBloxViews.Games(Ctx));

        private async Task GameDetail(UserRequest req)
        {
            string id = RequiredQuery(req, "id");
            await Respond(req, OmniBloxViews.GameDetail(Ctx, id) ?? throw NotFound("No game " + id));
        }

        private async Task GameMedia(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            string file = RequiredQuery(req, "file");
            if (!OmniBloxViews.MediaNames.Contains(file, StringComparer.OrdinalIgnoreCase)) throw Bad("Unknown media file.");
            string path = Path.Combine(Ctx.Store.MediaDirectory(game.GameId), file);
            if (!File.Exists(path)) throw NotFound("Not made yet.");
            string type = file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "video/mp4" : "image/png";
            var headers = new NameValueCollection { ["Content-Disposition"] = $"inline; filename=\"{game.GameId}-{file}\"" };
            // The site versions these URLs (v = the file's version), so a versioned copy can be reused.
            await req.ReturnFileResponse(path, type, Query(req, "v").Length > 0 ? ImmutableImageCaching : RevalidateCaching, headers);
        }

        /// <summary>
        /// The size of a picture of the world: the nearest of a few widths and heights to what was asked for, 1280 x 760
        /// when nothing was, so that callers asking for slightly different sizes share one computation and cache entry.
        /// </summary>
        internal static (int Width, int Height) RenderSize(string w, string h)
        {
            static int Nearest(string asked, int fallback, params int[] sizes) =>
                int.TryParse(asked, out int n) ? sizes.MinBy(size => Math.Abs((long)size - n)) : fallback;
            return (Nearest(w, 1280, 640, 1280, 1920), Nearest(h, 760, 380, 760, 1080));
        }

        /// <summary>
        /// The world as the agents see it: view = map (plan overlay), overview, aerial, iso, spawn, zone:&lt;id&gt;, an
        /// object id or a camera "x,y,z&gt;x,y,z"; labels=1 draws object ids; marketing=1 uses the bright store look.
        /// w and h pick the nearest of a few sizes (see <see cref="RenderSize"/>).
        /// </summary>
        private async Task GameRender(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            var workspace = Ctx.Workspace(game.GameId);
            if (!workspace.Exists) throw NotFound("This game has no world yet.");
            string view = Query(req, "view", "iso");
            var (width, height) = RenderSize(Query(req, "w"), Query(req, "h"));
            bool labels = Query(req, "labels") is "1" or "true";
            bool marketing = Query(req, "marketing") is "1" or "true";
            // The time bucket ends a browser's copy when the server's does, so a library relabel (which moves
            // models without touching the workspace) shows up within WorldCacheFor there too.
            long bucket = DateTime.UtcNow.Ticks / WorldCacheFor.Ticks;
            string key = $"render|{game.GameId}|{WorldStamp(workspace)}|{bucket}|{view}|{width}x{height}|{labels}|{marketing}";
            // Revalidated on every view: an unchanged world costs a 304 and no compile.
            await req.ReturnValidatedBinaryResponse(WeakETag(key), () => worldCache.GetAwaitedAsync(key, async () =>
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var (result, reused) = await compiledWorlds.GetAsync(Ctx, game.GameId);
                var compiled = timer.Elapsed;
                if (result.IsEmpty)
                    throw NotFound(result.Ok ? "The world is empty." : "The world does not build right now: " + result.Errors[0]);
                try
                {
                    var world = Ctx.RenderWorldFor(result);
                    byte[] picture = StudioContext.RenderPicture(world, view, width, height, labels: labels, caption: false, marketing: marketing);
                    if (timer.Elapsed.TotalSeconds > 15)
                        Ctx.Log($"[OmniBlox] the {view} picture of {game.DisplayTitle} took {timer.Elapsed.TotalSeconds:0.0} s ({compiled.TotalSeconds:0.0} s of it {(reused ? "waiting for the world another request built" : "building the world")}, {world.SpriteTime.TotalSeconds:0.0} s fetching the models' pictures, {result.Parts.Count} parts)");
                    return picture;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException) { throw Bad(ex.Message); }
            }), "image/png", RevalidateCaching);
        }

        /// <summary>The cycle the game is running now (or ran last), step by step; null when none has run since the server started.</summary>
        private async Task GameLive(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            await Respond(req, new { Live = Ctx.Live.Get(game.GameId) });
        }

        /// <summary>One past cycle's full log (every message, tool call and result, with picture names).</summary>
        private async Task GameCycle(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            string cycle = RequiredQuery(req, "cycle");
            var entries = CycleLog.Read(Ctx, game.GameId, cycle) ?? throw NotFound("That cycle's log is gone (only the newest " + CycleLog.KeepLogs + " are kept) or never existed.");
            var report = game.Cycles.FirstOrDefault(c => c.CycleId == cycle);
            await Respond(req, new { CycleId = cycle, Report = report, Entries = entries });
        }

        private async Task GameCycleImage(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            string path = CycleLog.ImagePath(Ctx, game.GameId, RequiredQuery(req, "cycle"), RequiredQuery(req, "file")) ?? throw NotFound("No such picture.");
            await req.ReturnFileResponse(path, "image/png", ImmutableImageCaching);
        }

        /// <summary>The map report on the game's current files: score, play area, coverage, zones, spawn, findings.</summary>
        private async Task GameMap(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            var workspace = Ctx.Workspace(game.GameId);
            if (!workspace.Exists) throw NotFound("This game has no world yet.");
            var map = await worldCache.GetAwaitedAsync($"map|{game.GameId}|{WorldStamp(workspace)}", async () =>
            {
                if (!workspace.Exists) throw NotFound("This game has no world yet."); // it may have waited its turn a while
                return OmniBloxViews.Map(Ctx, (await compiledWorlds.GetAsync(Ctx, game.GameId)).World);
            });
            await Respond(req, map);
        }

        private async Task GameFiles(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            await Respond(req, OmniBloxViews.Files(Ctx, game.GameId));
        }

        private async Task GameFile(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            string? text;
            try { text = Ctx.Workspace(game.GameId).ReadFile(RequiredQuery(req, "path")); }
            catch (ArgumentException ex) { throw Bad(ex.Message); }
            if (text == null) throw NotFound("No such file.");
            await Respond(req, new { Path = Query(req, "path"), Content = text });
        }

        /// <summary>A playtest build as a place file for Roblox Studio (which build it is comes back in X-OmniBlox-Build).</summary>
        private async Task GamePlace(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            PlaytestBuild built;
            try { built = Ctx.Playtests.Build(game.GameId, Query(req, "build", "latest"), Playtests.Studio); }
            catch (PlaytestException ex) { throw Refused(ex); }
            var headers = new NameValueCollection
            {
                ["Content-Disposition"] = $"attachment; filename=\"{Playtests.FileName(game, built.Label)}\"",
                ["X-OmniBlox-Build"] = built.Label,
            };
            // Compiler messages are not always plain ASCII, which a header cannot carry.
            if (built.Note != null) headers["X-OmniBlox-Note"] = Uri.EscapeDataString(built.Note);
            Ctx.Event(EventLevel.Info, "playtest.studio", $"Playtest {built.Label} downloaded for Roblox Studio.", game.GameId);
            await req.ReturnBinaryResponse(built.Compile.PlaceXml, "application/xml", HttpStatusCode.OK, headers);
        }

        private static RouteException Refused(PlaytestException ex) => new(ex.Problem switch
        {
            PlaytestProblem.NoWorld or PlaytestProblem.NoSuchBuild => HttpStatusCode.NotFound,
            PlaytestProblem.DoesNotCompile => HttpStatusCode.UnprocessableEntity,
            _ => HttpStatusCode.Conflict,
        }, ex.Message);

        private async Task GameTelemetry(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            int days = int.TryParse(Query(req, "days", "7"), out int d) ? Math.Clamp(d, 1, 90) : 7;
            await Respond(req, OmniBloxViews.Telemetry(Ctx, game.GameId, days));
        }

        private Task Assets(UserRequest req)
        {
            string? status = Query(req, "status") is { Length: > 0 } s ? s : null;
            int limit = int.TryParse(Query(req, "limit", "60"), out int l) ? Math.Clamp(l, 1, 200) : 60;
            int offset = int.TryParse(Query(req, "offset", "0"), out int o) ? Math.Max(0, o) : 0;
            return Respond(req, OmniBloxViews.Assets(Ctx, Query(req, "q"), status, limit, offset, placeableOnly: Query(req, "placeable") != "all"));
        }

        private async Task AssetDetail(UserRequest req)
        {
            long id = long.TryParse(RequiredQuery(req, "id"), out long v) ? v : throw Bad("'id' must be a number.");
            await Respond(req, OmniBloxViews.AssetDetail(Ctx, id) ?? throw NotFound("No such asset."));
        }

        private async Task AssetImage(UserRequest req)
        {
            long id = long.TryParse(RequiredQuery(req, "id"), out long v) ? v : throw Bad("'id' must be a number.");
            string view = Query(req, "view", "thumb").ToLowerInvariant();
            string path = view == "thumb" ? Ctx.Library.ThumbnailPath(id)
                : view is "front" or "right" or "top" or "iso" ? Ctx.Library.RenderPath(id, view)
                : throw Bad("view must be thumb, front, right, top or iso");
            if (!File.Exists(path)) throw NotFound("No such image yet.");
            await req.ReturnFileResponse(path, "image/png", LibraryImageCaching);
        }

        private Task Events(UserRequest req)
        {
            int limit = int.TryParse(Query(req, "limit", "100"), out int l) ? Math.Clamp(l, 1, 1000) : 100;
            return Respond(req, OmniBloxViews.Events(Ctx, limit, Query(req, "gameId")));
        }

        private Task PlaybookList(UserRequest req) => Respond(req, OmniBloxViews.Playbook(Ctx));

        private Task Tasks(UserRequest req) => Respond(req, OmniBloxViews.Tasks(Ctx));

        // ─────────────── POST ───────────────

        private async Task ResolveTask(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "taskId");
            string action = (string?)body["action"] ?? "done";
            if (action is not ("done" or "dismiss")) throw Bad("action must be 'done' or 'dismiss'.");
            var kind = Ctx.Store.Read(s => s.Studio.OwnerTasks.FirstOrDefault(t => t.TaskId == id)?.Kind) ?? throw NotFound("No such task.");
            // The launch gates are studio.manage (games/approve, games/reject); this route only needs studio.act.
            if (kind is OwnerTaskKind.LaunchApproval or OwnerTaskKind.BuildSignoff) throw Bad("Approve it (or request changes) from the game itself.");
            OwnerTask? task = null;
            Ctx.Store.Mutate(s =>
            {
                task = s.Studio.OwnerTasks.FirstOrDefault(t => t.TaskId == id);
                if (task == null || task.Status != OwnerTaskStatus.Open) return;
                task.Status = action == "dismiss" ? OwnerTaskStatus.Dismissed : OwnerTaskStatus.Done;
                task.ResolvedUtc = DateTime.UtcNow;
                if (task.GameId != null && s.Game(task.GameId) is { } waiting && waiting.NextAttemptUtc > DateTime.UtcNow)
                {
                    waiting.NextAttemptUtc = DateTime.UtcNow;
                    s.MarkGame(waiting.GameId);
                }
                s.MarkStudio();
                s.AddEvent(EventLevel.Info, "owner.resolved", $"{(action == "dismiss" ? "Dismissed" : "Done")}: {task.Title}", task.GameId);
            });
            if (task == null) throw NotFound("No such task.");
            Ctx.SignalReady();
            await Respond(req, new { ok = true });
        }

        /// <summary>
        /// The owner passes a launch gate: { gameId, gate: "build" | "launch", note? }. Without a gate, the one the game
        /// is waiting at. Approves exactly the revision (and, for the launch, the store page and products) it has now.
        /// </summary>
        private async Task ApproveLaunch(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            var game = RequireGame(id);
            if (game.Stage != GameStage.Launch) throw Bad("This game is not waiting at a launch gate.");
            string gate = ((string?)body["gate"])?.Trim().ToLowerInvariant() is { Length: > 0 } g ? g : Approvals.SignoffNeeded(Ctx, game) ? Approvals.BuildGate : Approvals.LaunchGate;
            if (gate is not (Approvals.BuildGate or Approvals.LaunchGate)) throw Bad("gate must be 'build' or 'launch'.");
            if (gate == Approvals.LaunchGate && Approvals.SignoffNeeded(Ctx, game)) throw Bad($"Sign off the build (r{game.Build.Revision}) first: play it, then approve the build.");
            if (gate == Approvals.LaunchGate && !StageGates.MarketingReady(game)) throw Bad("The store page, icon, thumbnails and compliance check are not ready yet; the launch can be approved once they are.");
            try { Approvals.Approve(Ctx, id, gate, Clip((string?)body["note"] ?? "", 1000)); }
            catch (InvalidOperationException ex) { throw Bad(ex.Message); }
            await Respond(req, new { ok = true, gate });
        }

        /// <summary>
        /// The owner asks for changes at a gate: { gameId, gate, note, backToBuild? }. The note becomes a direction for
        /// the agents; the build gate (or backToBuild) sends the game back to Build, the launch gate to marketing.
        /// </summary>
        private async Task RejectLaunch(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            var game = RequireGame(id);
            string gate = ((string?)body["gate"])?.Trim().ToLowerInvariant() is { Length: > 0 } g ? g : Approvals.SignoffNeeded(Ctx, game) ? Approvals.BuildGate : Approvals.LaunchGate;
            if (gate is not (Approvals.BuildGate or Approvals.LaunchGate)) throw Bad("gate must be 'build' or 'launch'.");
            string note = Clip(Required(body, "note"), 2000);
            bool backToBuild = Flag(body, "backToBuild", false);
            try { Approvals.RequestChanges(Ctx, service.Orchestrator, id, gate, note, backToBuild); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { throw Bad(ex.Message); }
            await Respond(req, new { ok = true, gate });
        }

        private async Task NewGame(UserRequest req)
        {
            var orchestrator = service.Orchestrator ?? throw new RouteException(HttpStatusCode.ServiceUnavailable, "The studio is not running.");
            string? theme = (string?)Body(req)["theme"];
            int inProduction = Ctx.Store.Read(s => s.Games.Values.Count(g => g.InProduction && !g.Paused));
            if (inProduction >= Ctx.Settings.MaxGamesInProduction)
                throw new RouteException(HttpStatusCode.Conflict, $"Already {inProduction} game(s) in production (OmniBlox_MaxGamesInProduction = {Ctx.Settings.MaxGamesInProduction}). Pause or finish one first.");
            string id = orchestrator.StartGame(theme);
            Ctx.SignalReady();
            await Respond(req, new { ok = true, gameId = id });
        }

        private async Task PauseGame(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            bool paused = Flag(body, "paused", true);
            RequireGame(id);
            if (!paused) Orchestrator.Resume(Ctx, id);
            else Ctx.Update(id, g => g.Paused = true);
            Ctx.Event(EventLevel.Info, "owner.pause", paused ? "Paused by the owner." : "Resumed by the owner.", id);
            await Respond(req, new { ok = true });
        }

        /// <summary>Unpauses a game (including one the watchdog paused to ask for help); the watchdog starts over.</summary>
        private async Task ResumeGame(UserRequest req)
        {
            string id = Required(Body(req), "gameId");
            RequireGame(id);
            Orchestrator.Resume(Ctx, id);
            Ctx.Event(EventLevel.Info, "owner.resume", "Resumed by the owner; the watchdog starts over.", id);
            await Respond(req, new { ok = true });
        }

        /// <summary>
        /// The owner's direction for a game. It becomes a directive: delivered to a cycle that is running now (at its
        /// next turn), leading every briefing until an agent reports it done (or the owner drops it). Steering a game
        /// the watchdog paused also resumes it — the direction is the help it asked for.
        /// </summary>
        private async Task SteerGame(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            string note = Required(body, "note");
            if (note.Length > 2000) throw Bad("Keep the direction under 2000 characters.");
            RequireGame(id);
            var (directiveId, resumed) = GameActions.AddDirective(Ctx, id, note);
            await Respond(req, new { ok = true, directiveId, resumed });
        }

        /// <summary>Drops an open directive the owner no longer wants (or reopens one that was closed).</summary>
        private async Task DirectiveAction(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            string directiveId = Required(body, "directiveId");
            string action = (string?)body["action"] ?? "drop";
            if (action is not ("drop" or "reopen")) throw Bad("action must be 'drop' or 'reopen'.");
            RequireGame(id);
            bool found = false;
            Ctx.Store.Mutate(s =>
            {
                var g = s.Game(id)!;
                var d = g.Directives.FirstOrDefault(x => x.DirectiveId.Equals(directiveId, StringComparison.OrdinalIgnoreCase));
                if (d == null) return;
                found = true;
                if (action == "drop") { d.Status = DirectiveStatus.Dropped; d.ResolvedUtc = Ctx.Clock(); }
                else { d.Status = DirectiveStatus.Open; d.ResolvedUtc = null; d.Delivered = false; d.Response = null; }
                s.Touch(g, Ctx.Clock());
            });
            if (!found) throw NotFound("No such directive.");
            await Respond(req, new { ok = true });
        }

        /// <summary>Builds the game's current files now and answers with the full report (syntax, types, geometry, map).</summary>
        private async Task BuildGame(UserRequest req)
        {
            string id = Required(Body(req), "gameId");
            RequireGame(id);
            if (!Ctx.Workspace(id).Exists) throw NotFound("This game has no files yet.");
            var run = await Pipeline.Tools.BuildTools.RunBuildAsync(Ctx, id, CancellationToken.None);
            Ctx.Event(run.Ok ? EventLevel.Info : EventLevel.Warning, "owner.build", run.Ok ? $"Built r{Ctx.Game(id)!.Build.Revision} on the owner's request." : "The owner's build failed.", id);
            await Respond(req, new { ok = run.Ok, report = run.Report, revision = Ctx.Game(id)!.Build.Revision, mapScore = run.Map.Score });
        }

        /// <summary>
        /// Runs the game in Roblox's engine now — or in the studio's local engine while there is no API key or slot —
        /// in the background (about a minute); the result lands in the game's Build.LastEngineRun and its event log.
        /// </summary>
        private async Task TestGame(UserRequest req)
        {
            string id = Required(Body(req), "gameId");
            var game = RequireGame(id);
            if (!Ctx.Workspace(id).Exists) throw NotFound("This game has no files yet.");
            bool local = !StageGates.EngineAvailable(Ctx, game);
            if (local && !StageGates.LocalEngineStandsIn(Ctx, game))
                throw new RouteException(HttpStatusCode.Conflict, Ctx.Cloud.HasKey
                    ? $"Engine tests need an experience to run in: {Pipeline.Slots.Unavailable(Ctx, ask: false)}."
                    : "Engine tests need the Roblox API key (OmniSetting OmniBlox_RobloxApiKey).");
            if (Pipeline.Tools.BuildTools.EngineRunning(id)) throw new RouteException(HttpStatusCode.Conflict, "An engine test run is already going for this game.");
            var ctx = Ctx;
            _ = Task.Run(async () =>
            {
                try
                {
                    var (run, message) = await Pipeline.Tools.BuildTools.RunEngineTestsAsync(ctx, id, CancellationToken.None);
                    ctx.Event(run is { Ok: true } ? EventLevel.Success : EventLevel.Warning, "owner.test", "Engine test run (owner's request): " + (run?.Summary ?? message), id);
                }
                catch (Exception ex)
                {
                    ctx.Event(EventLevel.Error, "owner.test", "The engine test run failed: " + ex.Message, id);
                    ctx.Log("[OmniBlox] owner engine test for " + id + " failed: " + ex);
                }
            });
            await Respond(req, new { ok = true, started = true, local });
        }

        private async Task ReviveGame(UserRequest req)
        {
            string id = Required(Body(req), "gameId");
            RequireGame(id);
            try { Orchestrator.Revive(Ctx, id); }
            catch (InvalidOperationException ex) { throw Bad(ex.Message); }
            await Respond(req, new { ok = true, stage = Ctx.Game(id)!.Stage });
        }

        private async Task MaintainGame(UserRequest req)
        {
            string id = Required(Body(req), "gameId");
            var game = RequireGame(id);
            if (game.Stage != GameStage.Live) throw Bad("Only live games get maintenance.");
            Ctx.Update(id, g => { g.UrgentMaintenance = true; g.NextAttemptUtc = null; });
            Ctx.SignalReady();
            await Respond(req, new { ok = true });
        }

        /// <summary>
        /// {gameId, build?, fresh?, track?}: publishes a playtest build to the game's private experience. With track it
        /// starts in the background and answers at once with its progress (or that of the one already running, joined);
        /// without, it answers when Roblox has the build, with the link that joins it.
        /// </summary>
        private async Task PlaytestGame(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            var game = RequireGame(id);
            string build = (string?)body["build"] is { Length: > 0 } b ? b.Trim() : "latest";
            bool fresh = Flag(body, "fresh", false);
            if (Flag(body, "track", false))
            {
                var (job, joined) = Ctx.Playtests.Start(id, build, fresh);
                await Respond(req, new { ok = true, joined, job = JobView(job, game.DisplayTitle) });
                return;
            }
            PlaytestPublishResult result;
            try
            {
                result = await Ctx.Playtests.PublishAsync(id, build, fresh, followed: false, CancellationToken.None);
            }
            catch (PlaytestException ex)
            {
                throw Refused(ex);
            }
            catch (Roblox.RobloxApiException ex)
            {
                throw new RouteException(HttpStatusCode.BadGateway, Playtests.Explain(ex));
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException)
            {
                throw new RouteException(HttpStatusCode.GatewayTimeout, Playtests.Explain(ex));
            }
            await Respond(req, ResultView(result));
        }

        /// <summary>?id=: the game's newest playtest job, running or ended; null when none has run since the server started.</summary>
        private Task PlaytestProgressOf(UserRequest req)
        {
            var game = RequireGame(RequiredQuery(req, "id"));
            return Respond(req, new { job = Ctx.Playtests.Job(game.GameId) is { } job ? JobView(job, game.DisplayTitle) : null });
        }

        /// <summary>{gameId}: stops the game's running playtest before Roblox has it (cancelled false when it is too late or none runs).</summary>
        private async Task PlaytestCancel(UserRequest req)
        {
            string id = Required(Body(req), "gameId");
            var game = RequireGame(id);
            var job = Ctx.Playtests.Job(id);
            bool cancelled = job?.Cancel() ?? false;
            await Respond(req, new { ok = true, cancelled, job = job == null ? null : JobView(job, game.DisplayTitle) });
        }

        /// <summary>A playtest that reached Roblox: the reply of the untracked route, and "result" on a finished job.</summary>
        internal static object ResultView(PlaytestPublishResult result)
        {
            var p = result.Publish;
            return new
            {
                ok = true,
                build = p.Build,
                version = p.Version,
                reused = result.Reused,
                joinUrl = result.JoinUrl,
                gameUrl = $"https://www.roblox.com/games/{p.PlaceId}",
                universeId = p.UniverseId,
                placeId = p.PlaceId,
                ownExperience = p.OwnExperience,
                serversRestarted = p.ServersRestarted,
                warnings = result.Warnings,
            };
        }

        internal static object JobView(PlaytestJob job, string title)
        {
            var p = job.Progress();
            return new
            {
                id = p.JobId,
                gameId = p.GameId,
                title,
                asked = p.Asked,
                fresh = p.Fresh,
                state = p.State,
                stage = p.Stage,
                detail = p.Detail,
                percent = p.Percent,
                build = p.Build,
                objects = p.Objects == null ? null : new { done = p.Objects.Done, total = p.Objects.Total },
                upload = p.Upload == null ? null : new
                {
                    sent = p.Upload.Sent,
                    total = p.Upload.Total,
                    attempt = p.Upload.Attempt,
                    maxAttempts = p.Upload.MaxAttempts,
                    bytesPerSecond = p.Upload.BytesPerSecond,
                    problem = p.Upload.Problem,
                },
                canCancel = p.CanCancel,
                elapsedMs = p.ElapsedMs,
                stageMs = p.StageMs,
                idleMs = p.IdleMs,
                stages = p.Stages.Select(s => new { stage = s.Stage, ms = s.Ms }),
                error = p.Error,
                result = job.Result == null ? null : ResultView(job.Result),
            };
        }

        private async Task PlaytestFollow(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            if (body["follow"] is not JValue { Type: JTokenType.Boolean } follow) throw Bad("'follow' must be true or false.");
            RequireGame(id);
            Ctx.Playtests.SetFollow(id, (bool)follow);
            await Respond(req, new { ok = true, follow = (bool)follow });
        }

        private async Task AbandonGame(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            string reason = (string?)body["reason"] is { Length: > 0 } r ? r.Trim() : "abandoned by the owner";
            RequireGame(id);
            try { Orchestrator.Abandon(Ctx, id, reason); }
            catch (InvalidOperationException ex) { throw Bad(ex.Message); }
            await Respond(req, new { ok = true });
        }

        private async Task Toggle(UserRequest req)
        {
            var body = Body(req);
            if (body["enabled"] is JValue e && e.Type == JTokenType.Boolean) await service.SetSwitchAsync("OmniBlox_Enabled", (bool)e);
            if (body["harvester"] is JValue h && h.Type == JTokenType.Boolean) await service.SetSwitchAsync("OmniBlox_HarvesterEnabled", (bool)h);
            await Respond(req, new { ok = true, enabled = Ctx.Settings.Enabled, harvester = Ctx.Settings.HarvesterEnabled });
        }

        // ─────────────── the owner's Roblox account ───────────────

        private RobloxConnection Connection => service.Connection ?? throw new RouteException(HttpStatusCode.ServiceUnavailable, "The Roblox connection is not ready.");

        private Task RobloxView(UserRequest req) => Respond(req, Connection.View());

        /// <summary>{switchAccount?}: a new Quick Log In code; with switchAccount, whoever confirms it becomes the studio's account.</summary>
        private async Task RobloxQuickLoginStart(UserRequest req)
        {
            var body = Body(req);
            await Respond(req, await Connection.StartAsync(CancellationToken.None, switchAccount: body["switchAccount"]?.Type == JTokenType.Boolean && (bool)body["switchAccount"]!));
        }

        private async Task RobloxQuickLoginPoll(UserRequest req) => await Respond(req, await Connection.PollAsync(CancellationToken.None));

        private async Task RobloxQuickLoginCancel(UserRequest req) => await Respond(req, await Connection.CancelAsync(CancellationToken.None));

        /// <summary>A pasted .ROBLOSECURITY cookie (bare, as a name=value pair or a whole Cookie header). Never echoed back.</summary>
        private async Task RobloxCookie(UserRequest req)
        {
            var body = Body(req);
            await Respond(req, await Connection.UseCookieAsync(Required(body, "cookie"), CancellationToken.None, switchAccount: body["switchAccount"]?.Type == JTokenType.Boolean && (bool)body["switchAccount"]!));
        }

        /// <summary>A new Open Cloud API key, checked with Roblox before it is kept. Never echoed back.</summary>
        private async Task RobloxApiKey(UserRequest req) => await Respond(req, await Connection.SetApiKeyAsync(Required(Body(req), "apiKey"), CancellationToken.None));

        private GameActions Actions => service.Actions ?? throw new RouteException(HttpStatusCode.ServiceUnavailable, "Game actions are not ready.");

        /// <summary>
        /// {gameId, action: sync|private|public|takedown|move, archive?, target?}: starts the action in the background
        /// (its steps land in the game's OwnerAction); 409 with the reason when it cannot start.
        /// </summary>
        private async Task GameAction(UserRequest req)
        {
            var body = Body(req);
            string id = Required(body, "gameId");
            RequireGame(id);
            string action = Required(body, "action");
            bool archive = body["archive"]?.Type == JTokenType.Boolean && (bool)body["archive"]!;
            string? target = body["target"]?.Type == JTokenType.String ? (string?)body["target"] : null;
            try
            {
                string title = Actions.Start(id, action, archive, target);
                await Respond(req, new { ok = true, started = title });
            }
            catch (GameActionRefused ex) { throw new RouteException(HttpStatusCode.Conflict, ex.Message); }
        }

        /// <summary>{taskId}: the studio does the owner's task itself when it can, or hands it to the game's agent; 409 with why not.</summary>
        private async Task DelegateTask(UserRequest req)
        {
            string taskId = Required(Body(req), "taskId");
            try { await Respond(req, new { ok = true, message = Actions.Delegate(taskId) }); }
            catch (GameActionRefused ex) { throw new RouteException(HttpStatusCode.Conflict, ex.Message); }
        }

        private async Task RobloxVerify(UserRequest req) => await Respond(req, await Connection.VerifyAsync(CancellationToken.None));

        private async Task RobloxDisconnect(UserRequest req) => await Respond(req, await Connection.DisconnectAsync(CancellationToken.None));

        // ─────────────── telemetry (public) ───────────────

        private async Task Telemetry(UserRequest req)
        {
            string gameId = req.req?.Headers["X-OmniBlox-Game"] ?? "";
            string key = req.req?.Headers["X-OmniBlox-Key"] ?? "";
            var game = gameId.Length > 0 ? Ctx.Game(gameId) : null;
            static bool Matches(string key, string secret) =>
                secret.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(secret));
            bool live = game != null && Matches(key, game.TelemetrySecret);
            // Playtest builds carry their own key: what the owner does there stays out of the game's real numbers.
            bool playtest = !live && game != null && Matches(key, game.Playtest.Secret);
            if (!live && !playtest)
            {
                await Respond(req, new { error = "unknown game or key" }, HttpStatusCode.Unauthorized);
                return;
            }
            JObject payload;
            try { payload = JObject.Parse(req.userMessageContent ?? ""); }
            catch (JsonException) { throw Bad("Not JSON."); }
            if (playtest)
            {
                await Respond(req, new { ok = true, kept = Ctx.Playtests.Ingest(gameId, payload, DateTime.UtcNow) });
                return;
            }
            // Counted from what the store kept, not the payload: the rate limit and name filter can drop events.
            var keptByName = new Dictionary<string, int>(StringComparer.Ordinal);
            int kept = Ctx.Telemetry.Ingest(gameId, payload, DateTime.UtcNow, keptByName);
            if (kept > 0)
                Ctx.Store.Mutate(s =>
                {
                    if (s.Game(gameId) is not { } g) return;
                    var t = g.Stats.Telemetry;
                    t.Events += kept;
                    t.Sessions += keptByName.GetValueOrDefault("session_start");
                    t.Errors += keptByName.GetValueOrDefault("error");
                    t.Purchases += keptByName.GetValueOrDefault("purchase");
                    t.Feedback += keptByName.GetValueOrDefault("feedback");
                    t.LastEventUtc = DateTime.UtcNow;
                    s.MarkGame(gameId);
                });
            await Respond(req, new { ok = true, kept });
        }

        private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
    }
}
