using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Scheduler
{
    /// <summary>
    /// HTTP surface of the platform scheduler. Every POST reads its body through
    /// <see cref="SchedulerBody"/> (shape-checked, no coercion): a wrong-typed or missing field
    /// answers 400 naming the field, never a 500 that echoes a .NET cast error.
    ///
    ///   GET  /scheduler/tasks          every schedule with when it next fires   system.scheduler.tasks.read
    ///   GET  /scheduler/runs           the run log (newest first)               system.scheduler.tasks.read
    ///   GET  /scheduler/actions        the allow-listed action names             system.scheduler.tasks.read
    ///   POST /scheduler/tasks/create   {name, cron, action, payload?, enabled?}  system.scheduler.tasks.manage
    ///   POST /scheduler/tasks/update   {id, cron?, action?, payload?, name?, enabled?}
    ///   POST /scheduler/tasks/delete   {id}
    ///   POST /scheduler/tasks/pause    {id}
    ///   POST /scheduler/tasks/resume   {id}
    ///   POST /scheduler/tasks/run      {id}  - fires the action now, does not move the clock
    ///   POST /scheduler/preview        {cron, count?} - the next N UTC firings, no schedule created
    /// </summary>
    internal sealed class SchedulerRoutes
    {
        private const long MaxBodyBytes = 16 * 1024;
        private readonly SchedulerService service;

        public SchedulerRoutes(SchedulerService service) => this.service = service;

        public async Task RegisterRoutes()
        {
            // ---- reads -------------------------------------------------------------------------

            await service.RegisterRouteAsync("/scheduler/tasks", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("live schedule list");
                    DateTime now = DateTime.UtcNow;
                    var rows = new JArray();
                    foreach (var task in service.SnapshotTasks()) rows.Add(PresentTask(task, now));
                    await req.ReturnResponse(SchedulerService.Json(new { count = rows.Count, tasks = rows, nowUtc = SchedulerRules.Iso(now) }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, SchedulerPerms.TasksRead);

            await service.RegisterRouteAsync("/scheduler/runs", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("live scheduler run log");
                    string? taskId = req.userParameters?.Get("taskID");
                    int limit = Int(req.userParameters?.Get("limit"), 50);
                    var runs = service.RunLog.Snapshot(taskId, limit);
                    await req.ReturnResponse(SchedulerService.Json(new { count = runs.Count, runs }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, SchedulerPerms.TasksRead);

            await service.RegisterRouteAsync("/scheduler/actions", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("registered actions");
                    var names = service.ActionNames();
                    await req.ReturnResponse(SchedulerService.Json(new { count = names.Count, actions = names }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, SchedulerPerms.TasksRead);

            // ---- preview (no side effect; lets a caller check a cron line before creating one) ---

            await service.RegisterBufferedRouteAsync("/scheduler/preview", async req =>
            {
                try
                {
                    if (!SchedulerBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!SchedulerBody.Text(body, "cron", true, out string cron, out string? error))
                    {
                        await Bad(req, error ?? "'cron' is required.");
                        return;
                    }
                    if (!SchedulerBody.Int32(body, "count", 5, out int count, out error))
                    {
                        await Bad(req, error ?? "'count' must be a whole number.");
                        return;
                    }
                    if (count < 1) count = 1;
                    if (count > 25) count = 25;
                    if (!CronExpression.TryParse(cron, out CronExpression? parsed, out error) || parsed == null)
                    {
                        await Bad(req, error ?? "That cron expression is not valid.");
                        return;
                    }
                    DateTime cursor = DateTime.UtcNow;
                    var upcoming = new JArray();
                    for (int i = 0; i < count; i++)
                    {
                        DateTime? next = parsed.NextOccurrenceUtc(cursor);
                        if (next == null) break;
                        upcoming.Add(SchedulerRules.Iso(next.Value));
                        cursor = next.Value;
                    }
                    await req.ReturnResponse(SchedulerService.Json(new
                    {
                        valid = true,
                        expression = parsed.Expression,
                        timezone = "UTC",
                        upcomingUtc = upcoming,
                    }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, SchedulerPerms.TasksRead, MaxBodyBytes);

            // ---- writes ------------------------------------------------------------------------

            await service.RegisterBufferedRouteAsync("/scheduler/tasks/create", async req =>
            {
                try
                {
                    if (!SchedulerBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    var created = service.CreateTask(body!, req.user?.Name, out string? error);
                    if (created == null)
                    {
                        await Bad(req, error ?? "The schedule could not be created.");
                        return;
                    }
                    DateTime now = DateTime.UtcNow;
                    await req.ReturnResponse(SchedulerService.Json(PresentTask(created, now)), code: HttpStatusCode.Created);
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, SchedulerPerms.TasksManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/scheduler/tasks/update", async req =>
            {
                try
                {
                    if (!SchedulerBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!SchedulerBody.Text(body, "id", true, out string id, out string? error))
                    {
                        await Bad(req, error ?? "'id' is required.");
                        return;
                    }
                    var updated = service.UpdateTask(id, body!, out error);
                    if (updated == null)
                    {
                        await NotFoundOrBad(req, error);
                        return;
                    }
                    await req.ReturnResponse(SchedulerService.Json(PresentTask(updated, DateTime.UtcNow)));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, SchedulerPerms.TasksManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/scheduler/tasks/delete", async req =>
            {
                try
                {
                    if (!SchedulerBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!SchedulerBody.Text(body, "id", true, out string id, out string? error))
                    {
                        await Bad(req, error ?? "'id' is required.");
                        return;
                    }
                    bool deleted = service.DeleteTask(id);
                    await req.ReturnResponse(SchedulerService.Json(new { deleted }),
                        code: deleted ? HttpStatusCode.OK : HttpStatusCode.NotFound);
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, SchedulerPerms.TasksManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/scheduler/tasks/pause", async req =>
            {
                try
                {
                    if (!SchedulerBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!SchedulerBody.Text(body, "id", true, out string id, out string? error))
                    {
                        await Bad(req, error ?? "'id' is required.");
                        return;
                    }
                    var paused = service.PauseTask(id, out error);
                    if (paused == null)
                    {
                        await NotFoundOrBad(req, error);
                        return;
                    }
                    await req.ReturnResponse(SchedulerService.Json(PresentTask(paused, DateTime.UtcNow)));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, SchedulerPerms.TasksManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/scheduler/tasks/resume", async req =>
            {
                try
                {
                    if (!SchedulerBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!SchedulerBody.Text(body, "id", true, out string id, out string? error))
                    {
                        await Bad(req, error ?? "'id' is required.");
                        return;
                    }
                    var resumed = service.ResumeTask(id, out error);
                    if (resumed == null)
                    {
                        await NotFoundOrBad(req, error);
                        return;
                    }
                    await req.ReturnResponse(SchedulerService.Json(PresentTask(resumed, DateTime.UtcNow)));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, SchedulerPerms.TasksManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/scheduler/tasks/run", async req =>
            {
                try
                {
                    if (!SchedulerBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!SchedulerBody.Text(body, "id", true, out string id, out string? error))
                    {
                        await Bad(req, error ?? "'id' is required.");
                        return;
                    }
                    var run = await service.RunTaskNowAsync(id);
                    if (run.Record == null)
                    {
                        await NotFoundOrBad(req, run.Error);
                        return;
                    }
                    await req.ReturnResponse(SchedulerService.Json(run.Record));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, SchedulerPerms.TasksManage, MaxBodyBytes);
        }

        // ---- presentation ---------------------------------------------------------------------

        /// <summary>One schedule as a caller sees it: the stored fields, the next UTC firing
        /// computed from the cron expression right now, and whether its TimeManager task is
        /// actually waiting (so a drifted clock is visible instead of silent).</summary>
        internal JObject PresentTask(SchedulerTask task, DateTime nowUtc)
        {
            string? nextUtc = null;
            if (task.Enabled && SchedulerRules.TryNextDueUtc(task.Cron, nowUtc, out DateTime next, out _))
                nextUtc = SchedulerRules.Iso(next);
            var obj = new JObject
            {
                ["id"] = task.Id,
                ["name"] = task.Name,
                ["cron"] = task.Cron,
                ["action"] = task.Action,
                ["payload"] = task.Payload ?? "",
                ["enabled"] = task.Enabled,
                ["createdAtUtc"] = SchedulerRules.Iso(task.CreatedAtUtc),
                ["createdBy"] = task.CreatedBy,
                ["nextRunUtc"] = nextUtc,
                ["lastRunAtUtc"] = SchedulerRules.Iso(task.LastRunAtUtc),
                ["lastRunOutcome"] = task.LastRunOutcome,
                ["runCount"] = task.RunCount,
                ["failureCount"] = task.FailureCount,
                ["timeManagerTask"] = SchedulerRules.TimeTaskName(task.Id),
                ["actionRegistered"] = service.IsActionRegistered(task.Action),
            };
            return obj;
        }

        private static async Task Bad(Services.KliveAPI.KliveAPI.UserRequest req, string message)
            => await req.ReturnResponse(SchedulerService.Json(new { error = message }), code: HttpStatusCode.BadRequest);

        private static async Task NotFoundOrBad(Services.KliveAPI.KliveAPI.UserRequest req, string? error)
        {
            string message = error ?? "That schedule could not be changed.";
            bool notFound = message.StartsWith("No schedule has that id", StringComparison.OrdinalIgnoreCase);
            await req.ReturnResponse(SchedulerService.Json(new { error = message }),
                code: notFound ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest);
        }

        private static async Task Error(Services.KliveAPI.KliveAPI.UserRequest req, Exception ex)
            => await req.ReturnResponse(SchedulerService.Json(new { error = "Scheduler request failed: " + ex.Message }),
                code: HttpStatusCode.InternalServerError);

        private static int Int(string? value, int fallback) => int.TryParse(value, out int result) ? result : fallback;
    }
}
