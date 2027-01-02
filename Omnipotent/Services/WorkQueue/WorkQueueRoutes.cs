using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.WorkQueue
{
    /// <summary>
    /// HTTP surface of the platform Work Queue. Every POST reads its body through
    /// <see cref="WorkQueueBody"/> (shape-checked, no coercion): a wrong-typed or missing field
    /// answers 400 NAMING the field, never a 500 that echoes a .NET cast error.
    ///
    ///   GET  /workqueue/items            ?queue=&amp;state=&amp;limit=          workqueue.items.read
    ///   GET  /workqueue/item             ?id=                          workqueue.items.read
    ///   GET  /workqueue/stats                                          workqueue.items.read
    ///   GET  /workqueue/handlers                                       workqueue.items.read
    ///   POST /workqueue/submit           {queue, handler, payload?, priority?, dedupeKey?, maxAttempts?}   workqueue.items.submit
    ///   POST /workqueue/cancel           {id}                          workqueue.items.manage
    ///   POST /workqueue/retry            {id}                          workqueue.items.manage
    ///   POST /workqueue/purge            {queue?, state?}              workqueue.items.manage
    /// </summary>
    internal sealed class WorkQueueRoutes
    {
        private const long MaxBodyBytes = 32 * 1024;
        private readonly WorkQueueService service;

        public WorkQueueRoutes(WorkQueueService service) => this.service = service;

        public async Task RegisterRoutes()
        {
            // ---- reads -------------------------------------------------------------------------

            await service.RegisterRouteAsync("/workqueue/items", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("live work queue list");
                    string? queue = req.userParameters?.Get("queue");
                    string? state = req.userParameters?.Get("state");
                    int limit = Int(req.userParameters?.Get("limit"), 100);
                    var rows = new JArray();
                    foreach (var item in service.Snapshot(queue, state, limit)) rows.Add(PresentItem(item));
                    await req.ReturnResponse(WorkQueueService.Json(new { count = rows.Count, items = rows }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, WorkQueuePerms.ItemsRead);

            await service.RegisterRouteAsync("/workqueue/item", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("live work queue item");
                    string? id = req.userParameters?.Get("id");
                    var item = service.FindItem(id);
                    if (item == null)
                    {
                        await req.ReturnResponse(WorkQueueService.Json(new { error = "No work item has that id." }), code: HttpStatusCode.NotFound);
                        return;
                    }
                    await req.ReturnResponse(WorkQueueService.Json(PresentItem(item)));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, WorkQueuePerms.ItemsRead);

            await service.RegisterRouteAsync("/workqueue/stats", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("live work queue stats");
                    var counts = service.StateCounts();
                    await req.ReturnResponse(WorkQueueService.Json(new
                    {
                        items = service.ItemCount(),
                        byState = counts,
                        claimed = service.ClaimedTotal,
                        completed = service.CompletedTotal,
                        dead = service.DeadTotal,
                        workerPasses = service.WorkerPasses,
                        leaseSeconds = service.LeaseSeconds,
                        maxAttemptsCap = WorkQueueRules.MaxAttemptsCap,
                        backoffBaseSeconds = WorkQueueRules.BackoffBaseSeconds,
                        backoffMaxSeconds = WorkQueueRules.BackoffMaxSeconds,
                    }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, WorkQueuePerms.ItemsRead);

            await service.RegisterRouteAsync("/workqueue/handlers", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("registered work queue handlers");
                    var names = service.HandlerNames();
                    await req.ReturnResponse(WorkQueueService.Json(new { count = names.Count, handlers = names }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, WorkQueuePerms.ItemsRead);

            // ---- submit ------------------------------------------------------------------------

            await service.RegisterBufferedRouteAsync("/workqueue/submit", async req =>
            {
                try
                {
                    if (!WorkQueueBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    string? error = null;
                    if (!WorkQueueBody.Text(body, "queue", true, out string queue, out error) ||
                        !WorkQueueBody.Text(body, "handler", true, out string handler, out error) ||
                        !WorkQueueBody.Text(body, "payload", false, out string payload, out error) ||
                        !WorkQueueBody.Int32(body, "priority", WorkQueueRules.DefaultPriority, out int priority, out error) ||
                        !WorkQueueBody.Text(body, "dedupeKey", false, out string dedupeKey, out error) ||
                        !WorkQueueBody.Int32(body, "maxAttempts", WorkQueueRules.DefaultMaxAttempts, out int maxAttempts, out error))
                    {
                        await Bad(req, error ?? "The request body is invalid.");
                        return;
                    }
                    string? createdBy = req.user?.Name;
                    var created = service.Enqueue(queue, handler, payload, priority, dedupeKey, maxAttempts, createdBy,
                        out string? enqueueError, out bool alreadyLive);
                    if (created == null)
                    {
                        await Bad(req, enqueueError ?? "The work item could not be submitted.");
                        return;
                    }
                    var presented = PresentItem(created);
                    presented["alreadyLive"] = alreadyLive;
                    await req.ReturnResponse(WorkQueueService.Json(presented),
                        code: alreadyLive ? HttpStatusCode.OK : HttpStatusCode.Created);
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, WorkQueuePerms.ItemsSubmit, MaxBodyBytes);

            // ---- manage ------------------------------------------------------------------------

            await service.RegisterBufferedRouteAsync("/workqueue/cancel", async req =>
            {
                try
                {
                    if (!WorkQueueBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!WorkQueueBody.Text(body, "id", true, out string id, out string? error))
                    {
                        await Bad(req, error ?? "'id' is required.");
                        return;
                    }
                    bool cancelled = service.Cancel(id, out error);
                    if (!cancelled)
                    {
                        await NotFoundOrBad(req, error);
                        return;
                    }
                    await req.ReturnResponse(WorkQueueService.Json(new { cancelled, item = PresentItem(service.FindItem(id)) }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, WorkQueuePerms.ItemsManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/workqueue/retry", async req =>
            {
                try
                {
                    if (!WorkQueueBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!WorkQueueBody.Text(body, "id", true, out string id, out string? error))
                    {
                        await Bad(req, error ?? "'id' is required.");
                        return;
                    }
                    bool retried = service.Retry(id, out error);
                    if (!retried)
                    {
                        await NotFoundOrBad(req, error);
                        return;
                    }
                    await req.ReturnResponse(WorkQueueService.Json(new { retried, item = PresentItem(service.FindItem(id)) }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, WorkQueuePerms.ItemsManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/workqueue/purge", async req =>
            {
                try
                {
                    if (!WorkQueueBody.TryParse(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    string? error = null;
                    if (!WorkQueueBody.Text(body, "queue", false, out string queue, out error) ||
                        !WorkQueueBody.Text(body, "state", false, out string state, out error))
                    {
                        await Bad(req, error ?? "The request body is invalid.");
                        return;
                    }
                    int purged = service.Purge(string.IsNullOrWhiteSpace(queue) ? null : queue, string.IsNullOrWhiteSpace(state) ? null : state);
                    await req.ReturnResponse(WorkQueueService.Json(new { purged }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, WorkQueuePerms.ItemsManage, MaxBodyBytes);
        }

        // ---- presentation ---------------------------------------------------------------------

        internal JObject PresentItem(WorkItem? item)
        {
            if (item == null) return new JObject();
            return new JObject
            {
                ["id"] = item.Id,
                ["queue"] = item.Queue,
                ["handler"] = item.Handler,
                ["payload"] = item.Payload ?? "",
                ["priority"] = item.Priority,
                ["dedupeKey"] = item.DedupeKey,
                ["maxAttempts"] = item.MaxAttempts,
                ["attempts"] = item.Attempts,
                ["state"] = item.State,
                ["notBeforeUtc"] = WorkQueueRules.Iso(item.NotBeforeUtc),
                ["createdAtUtc"] = WorkQueueRules.Iso(item.CreatedAtUtc),
                ["createdBy"] = item.CreatedBy,
                ["lastAttemptAtUtc"] = WorkQueueRules.Iso(item.LastAttemptAtUtc),
                ["finishedAtUtc"] = WorkQueueRules.Iso(item.FinishedAtUtc),
                ["leasedBy"] = item.LeasedBy,
                ["leaseExpiresUtc"] = WorkQueueRules.Iso(item.LeaseExpiresUtc),
                ["lastError"] = item.LastError,
                ["result"] = item.Result,
                ["handlerRegistered"] = service.IsHandlerRegistered(item.Handler),
            };
        }

        private static async Task Bad(Services.KliveAPI.KliveAPI.UserRequest req, string message)
            => await req.ReturnResponse(WorkQueueService.Json(new { error = message }), code: HttpStatusCode.BadRequest);

        private static async Task NotFoundOrBad(Services.KliveAPI.KliveAPI.UserRequest req, string? error)
        {
            string message = error ?? "That work item could not be changed.";
            bool notFound = message.StartsWith("No work item has that id", StringComparison.OrdinalIgnoreCase);
            await req.ReturnResponse(WorkQueueService.Json(new { error = message }),
                code: notFound ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest);
        }

        private static async Task Error(Services.KliveAPI.KliveAPI.UserRequest req, Exception ex)
            => await req.ReturnResponse(WorkQueueService.Json(new { error = "Work Queue request failed: " + ex.Message }),
                code: HttpStatusCode.InternalServerError);

        private static int Int(string? value, int fallback) => int.TryParse(value, out int result) ? result : fallback;
    }
}
