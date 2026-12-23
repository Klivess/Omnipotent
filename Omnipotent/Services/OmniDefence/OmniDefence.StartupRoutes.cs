using Newtonsoft.Json;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI.Caching;
using System.Collections.Specialized;
using System.Net;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// The routes while the service starts. They are registered before the database opens (68 s of one
    /// start on 11 Nov 2026) and until the start is over answer 503 with
    /// <c>{ ready: false, stage, seconds, message }</c>, or <c>{ ready: false, failed: true, ... }</c>
    /// once it has failed: the shape of Demiurge's guard, which the website reads as "starting" and
    /// "failed to start". KliveAPI checks the request gate and the route's permission before any
    /// handler runs, so a caller who may not use a route is refused as ever.
    /// </summary>
    public partial class OmniDefence
    {
        // The records whose start is over. The routes are open only while these are the service's
        // current ones, so an earlier start finishing late cannot open them on a new start's store.
        private volatile IpThreatTracker? readyRecords;

        /// <summary>The KliveAPI the routes register on; found among the services when not set.</summary>
        internal KliveAPI.KliveAPI? routeApi;

        internal bool RoutesOpen => readyRecords is { } records && ReferenceEquals(records, tracker);

        /// <summary>Under the lock that swaps the records: a start that a later one has overtaken must not take its place here.</summary>
        internal void OpenRoutes(IpThreatTracker records)
        {
            lock (heldLock) if (ReferenceEquals(records, tracker)) readyRecords = records;
        }

        internal const string FailedForMost = "OmniDefence failed to start. The reason is in its log.";

        private void CloseRoutes() => readyRecords = null;

        /// <summary>
        /// Registers one route on the typed KliveAPI (registration by reflection has failed silently
        /// and partially before), held back until the start is over unless <paramref name="duringStartup"/>.
        /// </summary>
        internal async Task CreateRouteAsync(string path, Func<KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, PermissionDef permission, long? maxBodyBytes = null, bool duringStartup = false)
        {
            var api = await ResolveRouteApiAsync();
            if (!duringStartup) handler = GuardUntilReady(handler, permission.Kind == PermissionKind.Public);
            await (maxBodyBytes.HasValue
                ? api.CreateBufferedRoute(path, handler, method, permission, maxBodyBytes.Value)
                : api.CreateRoute(path, handler, method, permission));
        }

        /// <summary>
        /// KliveAPI from the service list, listening or not: its route table exists from construction.
        /// GetServicesByType waits for ever for a type that never appears, so the list is read here.
        /// </summary>
        private async Task<KliveAPI.KliveAPI> ResolveRouteApiAsync()
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            while (routeApi == null)
            {
                routeApi = GetActiveServices().OfType<KliveAPI.KliveAPI>().FirstOrDefault();
                if (routeApi != null) break;
                if (DateTime.UtcNow >= deadline)
                    throw new InvalidOperationException("KliveAPI did not appear within 60 s, so the OmniDefence routes could not be registered.");
                await Task.Delay(100);
            }
            return routeApi;
        }

        /// <summary><paramref name="anyone"/>: a route without a permission says only that it is not available, never that
        /// the defence is loading or down.</summary>
        private Func<KliveAPI.KliveAPI.UserRequest, Task> GuardUntilReady(Func<KliveAPI.KliveAPI.UserRequest, Task> handler, bool anyone) => async req =>
        {
            if (RoutesOpen)
            {
                await handler(req);
                return;
            }

            CacheDeps.MarkUncacheable("OmniDefence has not finished starting");
            var (step, seconds, error) = startup.Progress();
            if (anyone)
            {
                await req.ReturnResponse("{\"ready\":false}", "application/json", new NameValueCollection { ["Retry-After"] = "5" }, HttpStatusCode.ServiceUnavailable);
                return;
            }
            string stage = step.Length == 0 ? "starting" : step;
            if (error != null)
            {
                // 503 like the rest of the start, because the page reads the body of a 503 only. No
                // Retry-After: nothing is under way that would change the answer.
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    ready = false,
                    failed = true,
                    stage,
                    error = req.Can(OmniDefencePerms.SettingsManage) ? error : FailedForMost,
                }), "application/json", null, HttpStatusCode.ServiceUnavailable);
                return;
            }
            // No "error" here: the page takes one to mean that the start has failed.
            await req.ReturnResponse(JsonConvert.SerializeObject(new
            {
                ready = false,
                stage,
                seconds,
                message = "OmniDefence is still loading. Try again in a moment.",
            }), "application/json", new NameValueCollection { ["Retry-After"] = "5" }, HttpStatusCode.ServiceUnavailable);
        };
    }
}
