using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.EventSubscriptions
{
    /// <summary>
    /// HTTP surface of the Event Subscriptions service (all owner-gated through the new
    /// "eventsubscriptions" permission group). Every POST reads its body through a shape-checked
    /// reader: no JSON field can throw a .NET cast error into the catch-all, so a wrong-typed
    /// field answers 400 naming the field, never 500.
    /// </summary>
    internal sealed class EventSubscriptionRoutes
    {
        private const long MaxBodyBytes = EventSubscriptionRules.MaxBodyBytes;
        private readonly EventSubscriptionService service;

        public EventSubscriptionRoutes(EventSubscriptionService service) => this.service = service;

        public async Task RegisterRoutes()
        {
            await service.RegisterRouteAsync("/eventsubscriptions/list", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("live event subscription list");
                    var list = service.ListSubscriptions().Select(PresentSubscription).ToList();
                    await req.ReturnResponse(Json(new { count = list.Count, subscriptions = list }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, EventSubscriptionPerms.SubscriptionsRead);

            await service.RegisterRouteAsync("/eventsubscriptions/kinds", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("event kinds");
                    await req.ReturnResponse(Json(new { kinds = EventSubscriptionRules.KnownEventKinds }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, EventSubscriptionPerms.SubscriptionsRead);

            await service.RegisterRouteAsync("/eventsubscriptions/deliveries", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("live event delivery log");
                    string? subscriptionId = req.userParameters?.Get("subscriptionID");
                    int limit = Int(req.userParameters?.Get("limit"), 50);
                    var deliveries = service.ListDeliveries(subscriptionId, limit).Select(PresentDelivery).ToList();
                    await req.ReturnResponse(Json(new { count = deliveries.Count, deliveries }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Get, EventSubscriptionPerms.SubscriptionsRead);

            await service.RegisterBufferedRouteAsync("/eventsubscriptions/create", async req =>
            {
                try
                {
                    if (!EventSubscriptionRules.TryParseBody(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (body == null) { await Bad(req, "A JSON request body is required."); return; }
                    string? error = null;
                    if (!EventSubscriptionRules.TryReadText(body, "url", true, out string? url, out error) ||
                        !EventSubscriptionRules.TryNormalizeEvents(body, out List<string> events, out error) ||
                        !EventSubscriptionRules.TryReadSecret(body, out string secret, out bool generatedSecret, out error) ||
                        !EventSubscriptionRules.TryNormalizeFilter(body, out EventSubscriptionFilter filter, out error) ||
                        !EventSubscriptionRules.TryReadFlag(body, "enabled", true, out bool enabled, out error))
                    {
                        await Bad(req, error ?? "The request body is invalid.");
                        return;
                    }
                    string? createdBy = req.user?.Name;
                    var created = service.AddSubscription(url ?? "", events, secret, generatedSecret, filter, enabled, createdBy, out string? addError);
                    if (created == null)
                    {
                        await Bad(req, addError ?? "The subscription could not be created.");
                        return;
                    }
                    var presented = PresentSubscription(created);
                    if (generatedSecret) presented["secret"] = secret;   // shown once, never listed again
                    await req.ReturnResponse(Json(presented), code: HttpStatusCode.Created);
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, EventSubscriptionPerms.SubscriptionsManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/eventsubscriptions/delete", async req =>
            {
                try
                {
                    if (!EventSubscriptionRules.TryParseBody(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (!EventSubscriptionRules.TryReadText(body, "id", true, out string? id, out string? error))
                    {
                        await Bad(req, error ?? "A subscription id is required.");
                        return;
                    }
                    bool deleted = service.DeleteSubscription(id);
                    await req.ReturnResponse(Json(new { deleted }), code: deleted ? HttpStatusCode.OK : HttpStatusCode.NotFound);
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, EventSubscriptionPerms.SubscriptionsManage, MaxBodyBytes);

            await service.RegisterBufferedRouteAsync("/eventsubscriptions/deliveries/retry", async req =>
            {
                try
                {
                    if (!EventSubscriptionRules.TryParseBody(req.userMessageContent, out JObject? body, out string? parseError))
                    {
                        await Bad(req, parseError ?? "The request body is invalid.");
                        return;
                    }
                    if (body == null) { await Bad(req, "A JSON request body is required."); return; }
                    string? error = null;
                    if (!EventSubscriptionRules.TryReadText(body, "deliveryID", false, out string? deliveryId, out error) ||
                        !EventSubscriptionRules.TryReadText(body, "subscriptionID", false, out string? subscriptionId, out error))
                    {
                        await Bad(req, error ?? "The request body is invalid.");
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(deliveryId) && string.IsNullOrWhiteSpace(subscriptionId))
                    {
                        await Bad(req, "Provide 'deliveryID' or 'subscriptionID'.");
                        return;
                    }
                    if (!string.IsNullOrWhiteSpace(deliveryId))
                    {
                        var (found, requeued, message) = service.RetryDelivery(deliveryId);
                        await req.ReturnResponse(Json(new { requeued, message }), code: found ? HttpStatusCode.OK : HttpStatusCode.NotFound);
                        return;
                    }
                    if (service.FindSubscription(subscriptionId) == null)
                    {
                        await req.ReturnResponse(Json(new { requeued = 0, message = "Subscription not found." }), code: HttpStatusCode.NotFound);
                        return;
                    }
                    int count = service.RetryDeadLettered(subscriptionId);
                    await req.ReturnResponse(Json(new { requeued = count, message = count > 0 ? "Dead-lettered deliveries re-queued." : "Nothing dead-lettered for that subscription." }));
                }
                catch (Exception ex) { await Error(req, ex); }
            }, HttpMethod.Post, EventSubscriptionPerms.DeliveriesRetry, MaxBodyBytes);
        }

        // ---- presentation (the secret is never part of a response except the one create reply) ---

        internal static JObject PresentSubscription(EventSubscription sub)
        {
            var obj = new JObject
            {
                ["id"] = sub.Id,
                ["url"] = sub.Url,
                ["events"] = new JArray(sub.Events ?? new List<string>()),
                ["filter"] = new JObject
                {
                    ["stewardId"] = sub.Filter?.StewardId,
                    ["stewardEventType"] = sub.Filter?.StewardEventType,
                    ["taskOwner"] = sub.Filter?.TaskOwner,
                },
                ["enabled"] = sub.Enabled,
                ["hasSecret"] = !string.IsNullOrEmpty(sub.Secret),
                ["createdAtUtc"] = sub.CreatedAtUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
                ["lastDeliveryAtUtc"] = sub.LastDeliveryAtUtc?.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
                ["lastStatus"] = sub.LastStatus,
                ["consecutiveFailures"] = sub.ConsecutiveFailures,
                ["deliveredOk"] = sub.DeliveredOk,
                ["deliveredFailed"] = sub.DeliveredFailed,
                ["dropped"] = sub.Dropped,
            };
            return obj;
        }

        private static JObject PresentDelivery(EventDeliveryRecord record)
        {
            var obj = (JObject)JObject.FromObject(record);
            obj.Remove("body"); // the payload can be large; the log is a status view
            return obj;
        }

        private static async Task Bad(Services.KliveAPI.KliveAPI.UserRequest req, string message)
            => await req.ReturnResponse(Json(new { error = message }), code: HttpStatusCode.BadRequest);

        private static async Task Error(Services.KliveAPI.KliveAPI.UserRequest req, Exception ex)
            => await req.ReturnResponse(Json(new { error = "Event subscription request failed: " + ex.Message }), code: HttpStatusCode.InternalServerError);

        private static int Int(string? value, int fallback) => int.TryParse(value, out int result) ? result : fallback;
        private static string Json(object value) => EventSubscriptionService.Json(value);
    }
}
