using System.Net;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Modules.Insights;
using UserRequest = Omnipotent.Services.KliveAPI.KliveAPI.UserRequest;

namespace Omnipotent.Services.OmniscienceV3.Api
{
    [ApiContract]
    public sealed record InsightsRefreshDto(long JobId);

    /// <summary><c>state</c>: done (Klives checked in), dismissed, or new.</summary>
    [ApiContract]
    public sealed record WellbeingStateRequest(string SuggestionId, string State);

    [ApiContract]
    public sealed record WellbeingStateDto(string SuggestionId, string State);

    /// <summary><c>scopeKind</c>: guild or conversation (a group chat).</summary>
    [ApiContract]
    public sealed record SpaceRefreshRequest(string ScopeKind, string ScopeId);

    /// <summary>
    /// Insights routes under <c>/omniscience/v3/insights/</c>: relationship dynamics and communities (N12). The communities
    /// are also read model <c>insights.communities</c>; a person's relationships and a single pair are read from the tables
    /// the nightly job maintains.
    /// </summary>
    public sealed class InsightsRoutes
    {
        private readonly V3Host host;
        private readonly RouteRegistrar registrar;

        public InsightsRoutes(V3Host host, RouteRegistrar registrar)
        {
            this.host = host;
            this.registrar = registrar;
        }

        public async Task RegisterAsync(CancellationToken ct)
        {
            await Get("insights/communities", OmnisciencePerms.PersonsRead, req => ApiResponses.OkAsync(req, Insights.Communities()), ct).ConfigureAwait(false);

            await Get("insights/person", OmnisciencePerms.PersonsRead, req =>
            {
                var q = ApiQuery.Of(req);
                return ApiResponses.OkAsync(req, Guard(() => Insights.PersonRelationships(q.Required("personId", 200), q.Int("limit", 25, 1, 100))));
            }, ct).ConfigureAwait(false);

            await Get("insights/pair", OmnisciencePerms.PersonsRead, req =>
            {
                var q = ApiQuery.Of(req);
                string a = q.Required("a", 200), b = q.Required("b", 200);
                return ApiResponses.OkAsync(req, Guard(() => Insights.Pair(a, b)) ?? throw ApiException.NotFound("These two have too few interactions to be tracked as a relationship."));
            }, ct).ConfigureAwait(false);

            // Community pages (N13): servers and group chats.
            await Get("insights/spaces", OmnisciencePerms.PersonsRead, req => ApiResponses.OkAsync(req, Insights.Spaces()), ct).ConfigureAwait(false);

            await Get("insights/space", OmnisciencePerms.PersonsRead, req =>
            {
                var q = ApiQuery.Of(req);
                string kind = q.Required("scopeKind", 16), id = q.Required("scopeId", 200);
                return ApiResponses.OkAsync(req, Insights.Space(kind, id)
                    ?? throw ApiException.NotFound("There is no community page for this server or chat yet. It is built at night for the busiest ones; ask for it with insights/space/refresh."));
            }, ct).ConfigureAwait(false);

            await registrar.RouteAsync(V3Routes.Prefix + "/insights/space/refresh", HttpMethod.Post, OmniscienceV3Perms.EngineManage, async req =>
            {
                var body = ApiBody.Read<SpaceRefreshRequest>(req);
                long jobId;
                try { jobId = await Insights.RequestSpaceAsync(body.ScopeKind ?? "", body.ScopeId ?? "", host.Stopping).ConfigureAwait(false); }
                catch (KeyNotFoundException ex) { throw ApiException.NotFound(ex.Message); }
                catch (ArgumentException ex) { throw ApiException.BadRequest(ex.Message); }
                await ApiResponses.OkAsync(req, new InsightsRefreshDto(jobId), HttpStatusCode.Accepted).ConfigureAwait(false);
            }, RouteRegistrar.DefaultMaxBodyBytes, ct).ConfigureAwait(false);

            // Similar people and their map (N16).
            await Get("insights/similar", OmnisciencePerms.PersonsRead, req =>
            {
                var q = ApiQuery.Of(req);
                return ApiResponses.OkAsync(req, Guard(() => Insights.Similar(q.Required("personId", 200), q.Int("limit", 12, 1, 50))));
            }, ct).ConfigureAwait(false);

            await Get("insights/map", OmnisciencePerms.PersonsRead, req => ApiResponses.OkAsync(req, Insights.PeopleMap(ApiQuery.Of(req).Int("limit", 5000, 1, 20000))), ct).ConfigureAwait(false);

            // What the map draws on demand: who talks to whom, likeness to one person, and the past nights.
            await Get("insights/map/ties", OmnisciencePerms.PersonsRead, req => ApiResponses.OkAsync(req, Insights.MapTies(ApiQuery.Of(req).Int("per", 3, 1, 12))), ct).ConfigureAwait(false);

            await Get("insights/map/resemblance", OmnisciencePerms.PersonsRead, req =>
            {
                var q = ApiQuery.Of(req);
                return ApiResponses.OkAsync(req, Guard(() => Insights.MapResemblance(q.Required("personId", 200))));
            }, ct).ConfigureAwait(false);

            await Get("insights/map/history", OmnisciencePerms.PersonsRead, req => ApiResponses.OkAsync(req, Insights.MapHistory(ApiQuery.Of(req).Int("days", 30, 1, 730))), ct).ConfigureAwait(false);

            await Get("insights/wellbeing", OmnisciencePerms.PersonsRead, req =>
            {
                var q = ApiQuery.Of(req);
                return ApiResponses.OkAsync(req, Insights.Wellbeing(q.Str("state", 16)?.ToLowerInvariant(), q.Int("limit", 50, 1, 200)));
            }, ct).ConfigureAwait(false);

            await registrar.RouteAsync(V3Routes.Prefix + "/insights/wellbeing/state", HttpMethod.Post, OmniscienceV3Perms.AlertsManage, async req =>
            {
                var body = ApiBody.Read<WellbeingStateRequest>(req);
                bool changed;
                try { changed = await Insights.SetWellbeingStateAsync(body.SuggestionId ?? "", body.State, ApiBody.Actor(req), host.Stopping).ConfigureAwait(false); }
                catch (ArgumentException ex) { throw ApiException.BadRequest(ex.Message); }
                if (!changed) throw ApiException.NotFound($"No check-in suggestion '{body.SuggestionId}' that can be changed.");
                await ApiResponses.OkAsync(req, new WellbeingStateDto(body.SuggestionId!, body.State)).ConfigureAwait(false);
            }, RouteRegistrar.DefaultMaxBodyBytes, ct).ConfigureAwait(false);

            await registrar.RouteAsync(V3Routes.Prefix + "/insights/refresh", HttpMethod.Post, OmniscienceV3Perms.EngineManage, async req =>
            {
                long jobId = await Insights.RefreshAsync(host.Stopping).ConfigureAwait(false);
                await ApiResponses.OkAsync(req, new InsightsRefreshDto(jobId), HttpStatusCode.Accepted).ConfigureAwait(false);
            }, RouteRegistrar.DefaultMaxBodyBytes, ct).ConfigureAwait(false);
        }

        private InsightsModule Insights =>
            host.Require().Host.Modules.OfType<InsightsModule>().FirstOrDefault() ?? throw ApiException.Unavailable(ApiErrors.Unavailable, "The insights module is not installed in this build.");

        private static T Guard<T>(Func<T> work)
        {
            try { return work(); }
            catch (TacticRefusedException ex) { throw new ApiException(HttpStatusCode.UnprocessableEntity, "refused", ex.Message); }
            catch (KeyNotFoundException ex) { throw ApiException.NotFound(ex.Message); }
            catch (ArgumentException ex) { throw ApiException.BadRequest(ex.Message); }
        }

        private Task Get(string path, PermissionDef permission, Func<UserRequest, Task> handler, CancellationToken ct) =>
            registrar.RouteAsync(V3Routes.Prefix + "/" + path, HttpMethod.Get, permission, handler, RouteRegistrar.DefaultMaxBodyBytes, ct);
    }
}
