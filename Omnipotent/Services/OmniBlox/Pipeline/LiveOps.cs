using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    /// <summary>
    /// Running live games: the maintenance session (numbers → decisions → changes → ship), shipping updates
    /// through the same build and engine tests as a launch, the day-7 and day-30 post-mortems that feed the
    /// Playbook, and the cheap checks that pull maintenance forward when a game breaks.
    /// </summary>
    public static class LiveOps
    {
        public static readonly int[] PostMortemDays = { 7, 30 };

        /// <summary>How long after a maintenance session the telemetry checks may not pull another one forward.</summary>
        public static readonly TimeSpan UrgentCooldown = TimeSpan.FromHours(12);

        /// <summary>When a queued update failed to ship, the next maintenance (which ships it again) comes this soon.</summary>
        public static readonly TimeSpan ShipRetryDelay = TimeSpan.FromHours(6);

        private const string UpdateFailedPrefix = "Update failed: ";

        public static bool MaintenanceDue(GameDossier g, DateTime now) =>
            g.Stage == GameStage.Live && !g.Paused && (g.UrgentMaintenance || g.NextMaintenanceUtc is DateTime due && due <= now);

        public static int? PostMortemDue(GameDossier g, DateTime now)
        {
            if (g.Stage is not (GameStage.Live or GameStage.Sunset) || g.Publish.WentPublicUtc is not DateTime live) return null;
            foreach (int day in PostMortemDays)
                if (now - live >= TimeSpan.FromDays(day) && !g.PostMortems.Any(p => p.DaysSinceLaunch >= day)) return day;
            return null;
        }

        public static async Task RunMaintenanceAsync(StudioContext ctx, string gameId, CancellationToken ct)
        {
            if (ctx.Cloud.HasKey)
            {
                try { await ctx.Analytics.SyncAsync(gameId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { ctx.Log($"[OmniBlox] analytics sync for {gameId} failed: {ex.Message}"); }
            }
            var game = ctx.Game(gameId)!;
            var telemetry = ctx.Telemetry.Summarize(gameId, ctx.Clock().AddDays(-7));
            string extra = "## This week's numbers\n" + AnalyticsSync.Describe(game, 14) + "\n\n## The game's own telemetry (7 days)\n" + TelemetryStore.Describe(telemetry)
                + (game.UrgentMaintenance ? "\n\nURGENT: this session was pulled forward because something looks broken (see errors above). Fix that first." : "");
            var tools = MaintenanceTools.Create(ctx, gameId);
            tools.OnInternalError = (tool, ex) => ctx.Log($"[OmniBlox] tool {tool} failed for {gameId}: {ex}");
            var outcome = await ctx.Runner.RunAsync(new CycleRequest
            {
                GameId = gameId,
                Stage = GameStage.Live,
                Role = "maintainer",
                SystemPrompt = AgentPrompts.Maintainer,
                Briefing = Briefing.Build(game, ctx, extra),
                Tools = tools,
                ContextWindowTokens = ctx.Settings.ModelContextTokens,
                Options = new LlmCallOptions { MaxTokens = ctx.Settings.MaxOutputTokens, Thinking = Orchestrator.Effort(game, "medium") },
                Observer = new CycleLog(ctx, gameId),
                OwnerMessages = () => Orchestrator.TakeNewDirectives(ctx, gameId),
            }, ct);
            Orchestrator.Record(ctx, gameId, outcome);
            if (outcome.ProviderError)
            {
                // The model was unreachable: nothing happened. Try again in an hour without logging a maintenance.
                // An urgent game is due whatever NextMaintenanceUtc says, so the wait is on the game's next attempt too.
                ctx.Update(gameId, g => g.NextAttemptUtc = g.NextMaintenanceUtc = ctx.Clock().AddHours(1));
                return;
            }

            game = ctx.Game(gameId)!;
            var record = new MaintenanceRecord { Utc = ctx.Clock(), Summary = Clip(outcome.Report.Done, 600), Urgent = game.UrgentMaintenance, Actions = outcome.Report.Decisions.Take(10).ToList() };
            bool shipFailed = false;
            if (game.PendingUpdateNotes is string notes)
            {
                var (ok, message) = await ShipUpdateAsync(ctx, gameId, notes, ct);
                record.ShippedUpdate = ok;
                record.Actions.Add((ok ? "Shipped update: " : UpdateFailedPrefix) + message);
                shipFailed = !ok;
                if (!ok) ctx.Event(EventLevel.Warning, "game.update_failed", $"The update to \"{game.DisplayTitle}\" did not ship: {Clip(message, 300)}", gameId);
            }
            int interval = game.Publish.WentPublicUtc is DateTime live && ctx.Clock() - live < TimeSpan.FromDays(14) ? 3 : Math.Max(1, ctx.Settings.MaintenanceIntervalDays);
            // A failed ship keeps its notes and is tried again within hours; after a second failure in a row it waits for
            // the normal schedule, so a ship that cannot succeed does not buy a maintainer session every few hours.
            bool failedBefore = game.Maintenance.LastOrDefault()?.Actions.Any(a => a.StartsWith(UpdateFailedPrefix, StringComparison.Ordinal)) == true;
            var next = shipFailed && !failedBefore ? ctx.Clock() + ShipRetryDelay
                : ctx.Clock().AddDays(record.ShippedUpdate || outcome.Error == null ? interval : 1);
            ctx.Update(gameId, g =>
            {
                g.Maintenance.Add(record);
                if (g.Maintenance.Count > 60) g.Maintenance.RemoveRange(0, g.Maintenance.Count - 60);
                g.UrgentMaintenance = false;
                g.NextMaintenanceUtc = next;
                if (g.SunsetReason != null)
                {
                    g.Stage = GameStage.Sunset;
                    g.StageEnteredUtc = ctx.Clock();
                    g.NextMaintenanceUtc = null;
                }
            });
            if (ctx.Game(gameId)!.Stage == GameStage.Sunset)
                ctx.Event(EventLevel.Info, "game.sunset", $"Stopped maintaining \"{game.DisplayTitle}\": {game.SunsetReason}", gameId);
        }

        /// <summary>Rebuild → engine tests → publish → re-apply the store page. The live game is only touched when every check passes.</summary>
        /// <remarks>The queued notes are cleared only once the publish succeeds, so a failed ship is tried again.</remarks>
        public static async Task<(bool Ok, string Message)> ShipUpdateAsync(StudioContext ctx, string gameId, string notes, CancellationToken ct)
        {
            var game = ctx.Game(gameId)!;
            if (game.Slot is not { } slot) return (false, "the game has no experience");
            if (!ctx.Cloud.HasKey) return (false, "no API key");
            try
            {
                var run = await BuildTools.RunBuildAsync(ctx, gameId, ct);
                if (!run.Ok) return (false, "build failed: " + string.Join("; ", run.Compile.Errors.Concat(run.Types?.Errors.Select(d => d.ToString()) ?? Enumerable.Empty<string>()).Take(3)));
                int revision = ctx.Game(gameId)!.Build.Revision;
                if (!StageGates.EnginePassed(ctx.Game(gameId)!))
                {
                    var (engine, message) = await BuildTools.RunEngineTestsAsync(ctx, gameId, ct, run, requireRoblox: true);
                    if (engine == null) return (false, "engine tests could not run: " + message);
                    if (!engine.Ok && !TestStage.GameChecksPass(engine))
                        return (false, "engine tests failed: " + EngineTests.Describe(engine).Split('\n').Skip(1).Take(3).Aggregate("", (a, b) => a + " " + b.Trim()));
                }
                var published = await ctx.Cloud.PublishPlaceAsync(slot.UniverseId, slot.PlaceId, run.Compile.PlaceXml, isXml: true, publish: true, ct);
                ctx.Update(gameId, g =>
                {
                    g.Publish.LastPublishedVersion = published.VersionNumber;
                    g.Publish.LastPublishedRevision = revision;
                    g.Publish.LastPublishedUtc = ctx.Clock();
                    g.Publish.EngineTestedRevision = revision;
                    if (g.Build.Revision == revision) g.PendingUpdateNotes = null; // whatever was queued is in what just went out
                });
                // After the publish, so nothing goes on sale that the live build does not grant yet. A refusal is retried from housekeeping.
                StorePageChores.QueueProducts(ctx, gameId);
                await StorePageChores.ProductsAsync(ctx, gameId, ct);
                ctx.Event(EventLevel.Success, "game.updated", $"Shipped an update to \"{game.DisplayTitle}\": {Clip(notes, 200)}", gameId);
                if (!game.Store.Applied && game.Store.ComplianceOk == true)
                {
                    // The build is out already: a failed store-page refresh is retried with the next ship, not counted against this one.
                    try
                    {
                        await ctx.Cloud.UpdatePlaceAsync(slot.UniverseId, slot.PlaceId, game.Store.Title, game.Store.Description, ct);
                        ctx.Update(gameId, g => g.Store.Applied = true);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                    {
                        ctx.Log($"[OmniBlox] store page refresh for {gameId} failed: {ex.Message}");
                    }
                }
                return (true, $"version {published.VersionNumber}: {Clip(notes, 200)}");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // Anything else (a client timeout on the last retry, an unreadable reply, an engine run that threw) is a
                // failed ship: it must not escape and leave the game due, or the whole maintainer cycle re-runs in 5 minutes.
                return (false, ex is TaskCanceledException ? "Roblox timed out" : ex.Message);
            }
        }

        public static async Task RunPostMortemAsync(StudioContext ctx, string gameId, int day, CancellationToken ct)
        {
            if (ctx.Cloud.HasKey)
            {
                try { await ctx.Analytics.SyncAsync(gameId, ct, 35); }
                catch (Exception ex) when (ex is not OperationCanceledException) { ctx.Log($"[OmniBlox] analytics sync for {gameId} failed: {ex.Message}"); }
            }
            var game = ctx.Game(gameId)!;
            var sb = new StringBuilder();
            sb.AppendLine($"Day {day} post-mortem for \"{game.DisplayTitle}\" ({game.Brief?.Template}, {game.Brief?.Genre}).");
            sb.AppendLine($"Pitch: {game.Brief?.Pitch}\nCore loop: {game.Brief?.CoreLoop}");
            sb.AppendLine("Products: " + string.Join("; ", game.Products.Select(p => $"{p.Name} {p.PriceRobux} R$")));
            sb.AppendLine($"Store title: {game.Store.Title}");
            sb.AppendLine("Build took " + game.StageCycles.GetValueOrDefault(GameStage.Build) + " cycles; test failures " + game.StageFailures.GetValueOrDefault(GameStage.Test) + ".");
            sb.AppendLine("Maintenance so far: " + string.Join(" | ", game.Maintenance.Select(m => $"{m.Utc:MM-dd}: {Clip(m.Summary, 160)}")));
            sb.AppendLine("\nRoblox analytics:\n" + AnalyticsSync.Describe(game, 35));
            sb.AppendLine("\nTelemetry since launch:\n" + TelemetryStore.Describe(ctx.Telemetry.Summarize(gameId, game.Publish.WentPublicUtc ?? ctx.Clock().AddDays(-day))));

            string session = $"omniblox-postmortem-{gameId}-{Guid.NewGuid():N}";
            ctx.Llm.StartSession(session, AgentPrompts.PostMortem);
            try
            {
                ctx.Llm.AppendUser(session, sb.ToString());
                var turn = await ctx.Llm.QueryAsync(session, Array.Empty<ToolDefinition>(), new LlmCallOptions { MaxTokens = 1500, Thinking = "medium", WorkClass = AIRouterWorkClass.OneShot }, ct);
                if (!turn.Success) throw new InvalidOperationException(turn.Error ?? "post-mortem call failed");
                int start = turn.Text.IndexOf('{'), end = turn.Text.LastIndexOf('}');
                if (start < 0 || end <= start) throw new FormatException("the post-mortem was not JSON");
                var j = JObject.Parse(turn.Text[start..(end + 1)]);
                var pm = new PostMortem { Utc = ctx.Clock(), DaysSinceLaunch = day, WorkedWell = Clip(Args.Str(j, "workedWell"), 1000), DidNotWork = Clip(Args.Str(j, "didNotWork"), 1000) };
                foreach (var lesson in (j["lessons"] as JArray ?? new JArray()).OfType<JObject>().Take(6))
                {
                    string text = Args.Str(lesson, "text");
                    if (text.Length < 8) continue;
                    var tags = Args.List(lesson, "tags");
                    if (game.Brief?.Template is { Length: > 0 } t && !tags.Contains(t)) tags.Add(t);
                    ctx.Playbook.Add(Args.Str(lesson, "topic", "genre"), text, $"{game.DisplayTitle}, day {day}", Args.Str(lesson, "outcome", "neutral"), Args.Num(lesson, "confidence") ?? 0.5, tags, gameId);
                    pm.Lessons.Add(text);
                }
                ctx.Update(gameId, g => g.PostMortems.Add(pm));
                ctx.Event(EventLevel.Info, "game.postmortem", $"Day {day} post-mortem for \"{game.DisplayTitle}\": {pm.Lessons.Count} lesson(s) added to the Playbook.", gameId);
                ctx.AddUsage(gameId, new CycleReport { Turns = 1, PromptTokens = turn.PromptTokens, CachedTokens = turn.CachedTokens, CompletionTokens = turn.CompletionTokens });
            }
            finally
            {
                ctx.Llm.EndSession(session);
            }
        }

        /// <summary>
        /// Cheap, no-model checks that pull a game's maintenance forward when it looks broken. Only what happened
        /// since the last maintenance (and the last publish) counts, and a game just maintained is left alone for
        /// <see cref="UrgentCooldown"/>: errors a session has already seen must not start session after session.
        /// </summary>
        public static void FlagUrgent(StudioContext ctx, string gameId)
        {
            var game = ctx.Game(gameId);
            if (game == null || game.Stage != GameStage.Live || game.UrgentMaintenance) return;
            var now = ctx.Clock();
            DateTime? lastMaintenance = game.Maintenance.Count > 0 ? game.Maintenance.Max(m => m.Utc) : null;
            if (lastMaintenance is DateTime maintained && now - maintained < UrgentCooldown) return;
            var day = ctx.Telemetry.Summarize(gameId, now.AddDays(-1));
            var since = new[] { now.AddDays(-1), lastMaintenance ?? DateTime.MinValue, game.Publish.LastPublishedUtc ?? DateTime.MinValue }.Max();
            var fresh = since > now.AddDays(-1) ? ctx.Telemetry.Summarize(gameId, since) : day;
            long errors = fresh.TopErrors.Sum(e => e.Count);
            bool errorSpike = errors >= 50 && (fresh.Sessions == 0 || errors / (double)Math.Max(1, fresh.Sessions) > 0.5);
            var week = ctx.Telemetry.Summarize(gameId, now.AddDays(-7));
            // Silence after a publish is worth one look, not one per housekeeping pass for three days.
            bool lookedSincePublish = lastMaintenance is DateTime m && game.Publish.LastPublishedUtc is DateTime p && m >= p;
            bool wentSilent = week.Sessions >= 60 && day.Sessions == 0 && !lookedSincePublish && now - (game.Publish.LastPublishedUtc ?? DateTime.MinValue) < TimeSpan.FromDays(3);
            if (!errorSpike && !wentSilent) return;
            ctx.Update(gameId, g => g.UrgentMaintenance = true);
            ctx.Event(EventLevel.Warning, "game.urgent", $"\"{game.DisplayTitle}\" needs attention: " + (errorSpike ? $"{errors} script errors in a day" : "players stopped arriving right after an update"), gameId);
        }

        private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
    }
}
