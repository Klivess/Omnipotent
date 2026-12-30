using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.OmniDefence.Fingerprint;
using System.Collections.Specialized;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// All <c>/omnidefence/*</c> HTTP routes. Every route requires
    /// an <c>omnidefence.*</c> permission (see <see cref="Omnipotent.Profiles.Permissions.OmniDefencePerms"/>).
    /// </summary>
    internal static partial class OmniDefenceRoutes
    {
        internal const string DerivedRequestOriginSql = "COALESCE(NULLIF(request_origin, ''), CASE WHEN client_page IS NOT NULL AND client_page <> '' THEN CASE WHEN profile_id IS NOT NULL AND profile_id <> '' THEN 'WebsiteProfile' ELSE 'WebsiteNoProfile' END WHEN profile_id IS NOT NULL AND profile_id <> '' THEN 'DirectApiProfile' ELSE 'DirectApi' END)";
        private const string RequestSelectSql = "SELECT id, utc_ts, ip, method, route, query, status_code, duration_ms, profile_id, profile_name, profile_rank, perm_required, perm_key, matched_route, body_hash, body_length, user_agent, deny_reason, " + DerivedRequestOriginSql + " AS request_origin, client_page FROM requests";
        private static readonly JsonSerializer CamelCase = JsonSerializer.Create(new JsonSerializerSettings
        {
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
        });

        // ---- The overview's reads of the request log ----
        // Each names the utc_ts index (INDEXED BY), so it costs the window it asks about and not the
        // whole log. Left to the planner, "busiest routes today" did the opposite. SQLite has no
        // statistics for this database, so it cannot tell that "utc_ts >= ?" keeps only the newest
        // rows, and it prefers to walk the whole route index, where the rows come out already
        // grouped. That walk fetches every row ever logged, in route order, to test its utc_ts. On
        // 10 Nov 2026 the log held 1,694,632 rows, about 3,000 of them from the last day, and a build
        // was still in that step more than an hour after it started; the four steps before it took
        // under 51 seconds together. OverviewQueryCostTests holds each read to its window.

        /// <summary>Every request since $week, oldest first: when, and whether it was denied or errored.</summary>
        internal const string OverviewWindowSql =
            "SELECT utc_ts, (deny_reason IS NOT NULL OR status_code >= 400) FROM requests INDEXED BY ix_requests_ts WHERE utc_ts >= $week";

        /// <summary>One hour of the request log. <c>H</c> is the unix time of its first second.</summary>
        internal sealed record HourOfRequests(long H, long Requests, long Denied);

        /// <summary>The last week of the request log by hour, with the last 24 hours counted to the second.</summary>
        internal sealed record RequestWindow(long Requests7d, long Requests24h, long Denied24h, List<HourOfRequests> Hourly);

        /// <summary>
        /// One pass over the week. The rows arrive in time order and are folded into hours here:
        /// grouping in SQL (GROUP BY utc_ts / 3600) sorts the whole window first, because SQLite
        /// cannot tell that the index already delivers it in that order.
        /// </summary>
        internal static Task<RequestWindow> ReadRequestWindowAsync(OmniDefenceStore store, long week, long day)
            => store.WithReadAsync(conn => ReadRequestWindowAsync(conn, week, day));

        internal static async Task<RequestWindow> ReadRequestWindowAsync(SqliteConnection conn, long week, long day)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = OverviewWindowSql;
            cmd.Parameters.AddWithValue("$week", week);
            long requests7d = 0, requests24h = 0, denied24h = 0;
            var hourly = new List<HourOfRequests>(7 * 24 + 1);
            long hour = long.MinValue, hourRequests = 0, hourDenied = 0;
            using var reader = await cmd.ExecuteReaderAsync();
            while (reader.Read())
            {
                long ts = reader.GetInt64(0);
                bool denied = !reader.IsDBNull(1) && reader.GetInt64(1) != 0;
                long startOfHour = ts - ts % 3600;
                if (startOfHour != hour)
                {
                    if (hourRequests > 0) hourly.Add(new HourOfRequests(hour, hourRequests, hourDenied));
                    hour = startOfHour;
                    hourRequests = 0;
                    hourDenied = 0;
                }
                hourRequests++;
                requests7d++;
                if (denied) hourDenied++;
                if (ts >= day)
                {
                    requests24h++;
                    if (denied) denied24h++;
                }
            }
            if (hourRequests > 0) hourly.Add(new HourOfRequests(hour, hourRequests, hourDenied));
            return new RequestWindow(requests7d, requests24h, denied24h, hourly);
        }

        /// <summary>The ten busiest routes since $t.</summary>
        internal const string OverviewTopRoutesSql =
            "SELECT route, COUNT(*) AS hits FROM requests INDEXED BY ix_requests_ts WHERE utc_ts >= $t GROUP BY route ORDER BY hits DESC, route LIMIT 10";

        /// <summary>
        /// Requests since $t by where they came from. Equal counts come last name first: the order
        /// SQLite already gave them, now asked for, so the running counts can give the same.
        /// </summary>
        internal const string OverviewOriginsSql =
            "SELECT origin, COUNT(*) AS hits FROM (SELECT " + DerivedRequestOriginSql + " AS origin FROM requests INDEXED BY ix_requests_ts WHERE utc_ts >= $t) GROUP BY origin ORDER BY hits DESC, origin DESC";

        /// <summary>An auth event that counts as an unauthorised attempt.</summary>
        internal const string UnauthEventSql =
            "type IN ('UnauthRoute','InsufficientClearance','InvalidPassword','WebsiteNoProfile','WebsiteInvalidProfile')";

        /// <summary>All auth events, and the unauthorised attempts since $day.</summary>
        internal const string OverviewAuthSql =
            "SELECT COUNT(*) AS totalAuthEvents, COALESCE(SUM(CASE WHEN utc_ts >= $day AND " + UnauthEventSql + " THEN 1 ELSE 0 END), 0) AS unauth24h FROM auth_events";

        /// <summary>
        /// Runs at the very start, before the database opens: registering must not touch the store.
        /// Until the start is over each route answers "still loading" (<see cref="OmniDefence.CreateRouteAsync"/>).
        /// </summary>
        public static async Task RegisterAsync(OmniDefence parent)
        {
            // Overview
            await parent.CreateRouteAsync("/omnidefence/overview", async req =>
            {
                CacheDeps.MarkUncacheable("precomputed OmniDefence overview");
                string? json = parent.OverviewJson;
                if (json == null)
                {
                    await req.ReturnResponse("{\"pending\":true}", "application/json", null, HttpStatusCode.ServiceUnavailable);
                    return;
                }
                if (!req.Can(OmniDefencePerms.TrafficRead)) json = OverviewWithoutOwners(json);
                await req.ReturnResponse(json, "application/json");
            }, HttpMethod.Get, OmniDefencePerms.OverviewView);

            // How the overview build is going. Answers even when the overview itself cannot: whether a
            // build is running, for how long, in which step, and how old the overview being served is.
            // Not held back during start-up either: it says how far the start is, or why it failed.
            await parent.CreateRouteAsync("/omnidefence/overview/status", async req =>
            {
                CacheDeps.MarkUncacheable("OmniDefence overview build status");
                await req.ReturnResponse(JsonConvert.SerializeObject(parent.OverviewStatus(req.Can(OmniDefencePerms.SettingsManage))), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.OverviewView, duringStartup: true);

            // Requests filtered query
            await parent.CreateRouteAsync("/omnidefence/requests", async req =>
            {
                CacheDeps.MarkUncacheable("precomputed OmniDefence request list");
                if (new[] { "ip", "profile", "route", "status", "method", "origin" }
                    .Any(name => req.userParameters.Get(name)?.Length > 256))
                {
                    await req.ReturnResponse("{\"error\":\"Filter is too long.\"}", "application/json", null, HttpStatusCode.BadRequest);
                    return;
                }
                var (sql, parameters) = BuildRequestsQuery(req.userParameters);
                string key = RequestsKey(sql, parameters);
                ReadSnapshotReply reply = parent.ReadSnapshots.GetOrQueue(key, false,
                    async ct => JsonConvert.SerializeObject(RedactQueries(await parent.Store.QueryBoundedAsync(sql, parameters, ct))));
                await SendReadSnapshot(req, reply);
            }, HttpMethod.Get, OmniDefencePerms.TrafficRead);

            // Single request detail (full body, headers, query, etc.)
            await parent.CreateRouteAsync("/omnidefence/request", async req =>
            {
                string? rawId = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(rawId) || !long.TryParse(rawId, out long id) || id <= 0)
                {
                    await req.ReturnResponse("Missing or invalid id", "text/plain", null, HttpStatusCode.BadRequest);
                    return;
                }
                var row = await parent.Store.GetRequestByIdAsync(id);
                if (row == null)
                {
                    await req.ReturnResponse("Request not found", "text/plain", null, HttpStatusCode.NotFound);
                    return;
                }
                // Decode headers_json so the client receives a parsed object alongside the raw JSON.
                Dictionary<string, string>? headers = null;
                if (row.TryGetValue("headers_json", out var hdrsRaw) && hdrsRaw is string hdrsStr && !string.IsNullOrWhiteSpace(hdrsStr))
                {
                    try { headers = JsonConvert.DeserializeObject<Dictionary<string, string>>(hdrsStr); }
                    catch { headers = null; }
                }
                var (body, bodyRedacted) = OmniDefenceStore.RedactStoredBody(row.GetValueOrDefault("route") as string, row.GetValueOrDefault("body_text") as string,
                    row.GetValueOrDefault("body_hash") as string);
                var resp = new Dictionary<string, object?>(row)
                {
                    ["query"] = OmniDefenceStore.RedactSensitiveQuery(row.GetValueOrDefault("query") as string),
                    // A row the upkeep's body scrub has not reached yet is not served as it stands either.
                    ["body_text"] = body,
                    ["body_hash"] = bodyRedacted ? null : row.GetValueOrDefault("body_hash"),
                    ["headers"] = headers
                };
                await req.ReturnResponse(JsonConvert.SerializeObject(resp), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.TrafficRead);

            // Auth events
            await parent.CreateRouteAsync("/omnidefence/auth-events", async req =>
            {
                var (sql, parameters) = BuildAuthEventsQuery(req);
                var rows = await parent.Store.QueryAsync(sql, parameters);
                await req.ReturnResponse(JsonConvert.SerializeObject(rows), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.AuthRead);

            // Profile actions
            await parent.CreateRouteAsync("/omnidefence/profile-actions", async req =>
            {
                var (sql, parameters) = BuildProfileActionsQuery(req);
                var rows = await parent.Store.QueryAsync(sql, parameters);
                await req.ReturnResponse(JsonConvert.SerializeObject(rows), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.AuthRead);

            // IPs list
            await parent.CreateRouteAsync("/omnidefence/ips", async req =>
            {
                string? status = req.userParameters.Get("status");
                double minScore = double.TryParse(req.userParameters.Get("minScore"), out var ms) ? ms : 0;
                string? query = req.userParameters.Get("query") ?? req.userParameters.Get("q");
                int limit = int.TryParse(req.userParameters.Get("limit"), out var l) ? Math.Clamp(l, 1, 1000) : 200;
                int offset = int.TryParse(req.userParameters.Get("offset"), out var o) ? Math.Max(0, o) : 0;

                var rows = FilterIpRecords(parent.Tracker.All(), status, minScore, query, limit, offset);
                await req.ReturnResponse(JsonConvert.SerializeObject(rows), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.TrafficRead);

            // Tactical map data. The whole records only with traffic.read, as /omnidefence/ips; the
            // overview permission alone gets the map without who uses each address (see OverviewOnly).
            await parent.CreateRouteAsync("/omnidefence/ip-map", async req =>
            {
                CacheDeps.MarkUncacheable("live OmniDefence IP records");
                var rows = parent.Tracker.All()
                    .OrderByDescending(r => r.LastSeen)
                    .ToList();
                if (req.Can(OmniDefencePerms.TrafficRead))
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(rows), "application/json");
                    return;
                }
                var limited = JArray.FromObject(rows);
                foreach (var row in limited.OfType<JObject>()) OverviewOnly(row);
                await req.ReturnResponse(limited.ToString(Formatting.None), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.OverviewView);

            // IP detail
            await parent.CreateRouteAsync("/omnidefence/ip", async req =>
            {
                CacheDeps.MarkUncacheable("precomputed OmniDefence IP detail");
                string? ip = req.userParameters.Get("ip");
                if (string.IsNullOrWhiteSpace(ip) || ip.Length > 128)
                {
                    await req.ReturnResponse("Missing or invalid ip", "text/plain", null, HttpStatusCode.BadRequest);
                    return;
                }
                ip = IpThreatTracker.NetworkKey(ip.Trim());
                string key = OmniDefenceReadSnapshotCache.KeyFor("ip", ip);
                ReadSnapshotReply reply = parent.ReadSnapshots.GetOrQueue(key, true, async ct =>
                {
                    var detail = await parent.Store.GetIpDetailBoundedAsync(ip, RequestSelectSql, ct);
                    return JsonConvert.SerializeObject(new
                    {
                        record = parent.Tracker.Get(ip) ?? detail.Record,
                        recentRequests = RedactQueries(detail.RecentRequests),
                        events = detail.Events,
                        auth = detail.Auth
                    });
                });
                await SendReadSnapshot(req, reply);
            }, HttpMethod.Get, OmniDefencePerms.TrafficRead);

            // Block
            await parent.CreateRouteAsync("/omnidefence/ip/block", async req =>
            {
                var body = ParseJsonBody(req);
                string ip = (body.GetValueOrDefault("ip") as string ?? "").Trim();
                string reason = body.GetValueOrDefault("reason") as string ?? "Manual block";
                if (string.IsNullOrEmpty(ip)) { await req.ReturnResponse("Missing ip", "text/plain", null, HttpStatusCode.BadRequest); return; }
                if (parent.IsLinkedToKlives(ip)) { await req.ReturnResponse("Refusing to block a Klives-linked IP", "text/plain", null, HttpStatusCode.Conflict); return; }
                var rec = parent.Tracker.GetOrCreate(ip);
                lock (rec) { rec.Status = nameof(IpThreatTracker.IpStatus.Blocked); rec.LastBlockReason = reason; }
                await parent.Tracker.PersistAsync(rec);
                await parent.RecordIpEventAsync(new IpEventRow
                {
                    UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Ip = ip,
                    Kind = "Block",
                    ActorProfileId = req.user?.UserID,
                    ActorProfileName = req.user?.Name,
                    Detail = reason
                });
                parent.ReadSnapshots.Invalidate(OmniDefenceReadSnapshotCache.KeyFor("ip", ip));
                _ = parent.SendBlockNotificationAsync(rec, req.user?.Name ?? "Unknown");
                await req.ReturnResponse("{\"ok\":true}", "application/json");
            }, HttpMethod.Post, OmniDefencePerms.IpBlock);

            // Unblock
            await parent.CreateRouteAsync("/omnidefence/ip/unblock", async req =>
            {
                await ResetIpToNormalAsync(parent, req, "Unblock");
            }, HttpMethod.Post, OmniDefencePerms.IpBlock);

            // Untrap / release hostile statuses (Blocked / Tarpit / Honeypot)
            await parent.CreateRouteAsync("/omnidefence/ip/untrap", async req =>
            {
                await ResetIpToNormalAsync(parent, req, "Untrap");
            }, HttpMethod.Post, OmniDefencePerms.IpBlock);

            // Set status (Watch / Tarpit / Honeypot / Normal / Blocked)
            await parent.CreateRouteAsync("/omnidefence/ip/status", async req =>
            {
                var body = ParseJsonBody(req);
                string ip = (body.GetValueOrDefault("ip") as string ?? "").Trim();
                string status = body.GetValueOrDefault("status") as string ?? "";
                if (string.IsNullOrEmpty(ip)) { await req.ReturnResponse("Missing ip", "text/plain", null, HttpStatusCode.BadRequest); return; }
                if (!Enum.TryParse<IpThreatTracker.IpStatus>(status, true, out var parsed))
                {
                    await req.ReturnResponse("Invalid status", "text/plain", null, HttpStatusCode.BadRequest);
                    return;
                }
                if ((parsed == IpThreatTracker.IpStatus.Blocked || parsed == IpThreatTracker.IpStatus.Tarpit || parsed == IpThreatTracker.IpStatus.Honeypot) && parent.IsLinkedToKlives(ip))
                {
                    await req.ReturnResponse("Refusing to apply hostile status to a Klives-linked IP", "text/plain", null, HttpStatusCode.Conflict);
                    return;
                }
                var rec = parent.Tracker.GetOrCreate(ip);
                lock (rec)
                {
                    rec.Status = parsed.ToString();
                    if (parsed != IpThreatTracker.IpStatus.Blocked) rec.LastBlockReason = null;
                    SettleScoreForManualStatus(rec, parsed, parent.Tracker);
                }
                await parent.Tracker.PersistAsync(rec);
                await parent.RecordIpEventAsync(new IpEventRow
                {
                    UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Ip = ip,
                    Kind = "StatusChange:" + parsed,
                    ActorProfileId = req.user?.UserID,
                    ActorProfileName = req.user?.Name
                });
                parent.ReadSnapshots.Invalidate(OmniDefenceReadSnapshotCache.KeyFor("ip", ip));
                await req.ReturnResponse("{\"ok\":true}", "application/json");
            }, HttpMethod.Post, OmniDefencePerms.IpBlock);

            // Note
            await parent.CreateRouteAsync("/omnidefence/ip/note", async req =>
            {
                var body = ParseJsonBody(req);
                string ip = (body.GetValueOrDefault("ip") as string ?? "").Trim();
                string? note = body.GetValueOrDefault("note") as string ?? body.GetValueOrDefault("notes") as string;
                if (string.IsNullOrEmpty(ip)) { await req.ReturnResponse("Missing ip", "text/plain", null, HttpStatusCode.BadRequest); return; }
                parent.Tracker.SetNotes(ip, note);
                var rec = parent.Tracker.GetOrCreate(ip);
                await parent.Tracker.PersistAsync(rec);
                parent.ReadSnapshots.Invalidate(OmniDefenceReadSnapshotCache.KeyFor("ip", ip));
                await req.ReturnResponse("{\"ok\":true}", "application/json");
            }, HttpMethod.Post, OmniDefencePerms.IpAct);

            // Active port scan
            await parent.CreateRouteAsync("/omnidefence/ip/scan", async req =>
            {
                var body = ParseJsonBody(req);
                string raw = (body.GetValueOrDefault("ip") as string ?? "").Trim();
                if (string.IsNullOrEmpty(raw)) { await req.ReturnResponse("Missing ip", "text/plain", null, HttpStatusCode.BadRequest); return; }
                // Only a public address, written out in full: a hostname, loopback or LAN address would
                // map ports on the server itself or the home network, which the internet cannot see.
                if (!TryParseScanTarget(raw, LocalAddresses(), out string ip))
                {
                    await req.ReturnResponse("Only a public IP address outside this server's own network can be scanned", "text/plain", null, HttpStatusCode.BadRequest);
                    return;
                }
                if (!parent.TryAcquireScanSlot(ip))
                {
                    await req.ReturnResponse("Rate limited (1 scan per IP per hour)", "text/plain", null, (HttpStatusCode)429);
                    return;
                }
                var result = await parent.Scanner.ScanAsync(ip);
                var rec = parent.Tracker.GetOrCreate(ip);
                lock (rec) { rec.LastScannedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
                await parent.Tracker.PersistAsync(rec);
                await parent.RecordIpEventAsync(new IpEventRow
                {
                    UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Ip = ip,
                    Kind = "Scan",
                    ActorProfileId = req.user?.UserID,
                    ActorProfileName = req.user?.Name,
                    Detail = JsonConvert.SerializeObject(new { open = result.OpenPorts, probed = result.ProbedPorts, durationMs = result.Duration.TotalMilliseconds, error = result.Error })
                });
                parent.ReadSnapshots.Invalidate(OmniDefenceReadSnapshotCache.KeyFor("ip", ip));
                await req.ReturnResponse(JsonConvert.SerializeObject(result), "application/json");
            }, HttpMethod.Post, OmniDefencePerms.IpAct);

            // Blocked regions list
            await parent.CreateRouteAsync("/omnidefence/regions", async req =>
            {
                // In-memory rules: never from the shared response cache, or a new rule is missing from the next read.
                CacheDeps.MarkUncacheable("live OmniDefence region rules");
                var rows = parent.BlockedRegionsSnapshot().OrderByDescending(r => r.Id).ToList();
                await req.ReturnResponse(JsonConvert.SerializeObject(rows.Select(r => new
                {
                    id = r.Id,
                    latMin = r.LatMin,
                    latMax = r.LatMax,
                    lonMin = r.LonMin,
                    lonMax = r.LonMax,
                    reason = r.Reason,
                    createdUtc = r.CreatedUtc,
                    createdBy = r.CreatedBy
                })), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.RegionsManage);

            // Add a blocked region
            await parent.CreateRouteAsync("/omnidefence/regions/add", async req =>
            {
                var body = ParseJsonBody(req);
                string? regionError = null;
                double? rLatMin = TryReadOptionalDouble(body, body.ContainsKey("latMin") ? "latMin" : "lat_min", ref regionError);
                double? rLatMax = TryReadOptionalDouble(body, body.ContainsKey("latMax") ? "latMax" : "lat_max", ref regionError);
                double? rLonMin = TryReadOptionalDouble(body, body.ContainsKey("lonMin") ? "lonMin" : "lon_min", ref regionError);
                double? rLonMax = TryReadOptionalDouble(body, body.ContainsKey("lonMax") ? "lonMax" : "lon_max", ref regionError);
                if (regionError != null) { await req.ReturnResponse("{\"error\":" + JsonConvert.SerializeObject(regionError) + "}", "application/json", null, HttpStatusCode.BadRequest); return; }
                double latMin = rLatMin ?? 0;
                double latMax = rLatMax ?? 0;
                double lonMin = rLonMin ?? 0;
                double lonMax = rLonMax ?? 0;
                string? reason = body.GetValueOrDefault("reason") as string;
                if (double.IsNaN(latMin) || double.IsInfinity(latMin) || double.IsNaN(latMax) || double.IsInfinity(latMax) || double.IsNaN(lonMin) || double.IsInfinity(lonMin) || double.IsNaN(lonMax) || double.IsInfinity(lonMax))
                {
                    await req.ReturnResponse("Invalid bounds", "text/plain", null, HttpStatusCode.BadRequest);
                    return;
                }
                if (latMin >= latMax || lonMin >= lonMax)
                {
                    await req.ReturnResponse("Invalid bounds", "text/plain", null, HttpStatusCode.BadRequest);
                    return;
                }
                var row = new BlockedRegionRow
                {
                    LatMin = latMin,
                    LatMax = latMax,
                    LonMin = lonMin,
                    LonMax = lonMax,
                    Reason = string.IsNullOrWhiteSpace(reason) ? "Region block" : reason,
                    CreatedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    CreatedBy = req.user?.Name
                };
                long id = await parent.Store.InsertBlockedRegionAsync(row);
                row.Id = id;
                parent.RegisterBlockedRegion(row);
                int blockedCount = parent.ApplyBlockedRegionToKnownIps(row, req.user?.UserID, req.user?.Name);
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    ok = true,
                    id,
                    blockedCount,
                    region = new { id, latMin = row.LatMin, latMax = row.LatMax, lonMin = row.LonMin, lonMax = row.LonMax, reason = row.Reason, createdUtc = row.CreatedUtc, createdBy = row.CreatedBy }
                }), "application/json");
            }, HttpMethod.Post, OmniDefencePerms.RegionsManage);

            // Remove a blocked region
            await parent.CreateRouteAsync("/omnidefence/regions/remove", async req =>
            {
                var body = ParseJsonBody(req);
                long id = Convert.ToInt64(body.GetValueOrDefault("id") ?? 0);
                if (id <= 0) { await req.ReturnResponse("Missing id", "text/plain", null, HttpStatusCode.BadRequest); return; }
                bool unblockIpsInRegion = ReadBoolean(body, "unblockIpsInRegion", "unblockIpsInBox", "unblockIps");
                var region = parent.BlockedRegionsSnapshot().FirstOrDefault(r => r.Id == id);
                await parent.Store.DeleteBlockedRegionAsync(id);
                parent.UnregisterBlockedRegion(id);
                int unblockedCount = unblockIpsInRegion && region != null
                    ? parent.UnblockIpsInRegion(region, req.user?.UserID, req.user?.Name)
                    : 0;
                await req.ReturnResponse(JsonConvert.SerializeObject(new { ok = true, unblockedCount }), "application/json");
            }, HttpMethod.Post, OmniDefencePerms.RegionsManage);

            // Honeypot routes management
            await parent.CreateRouteAsync("/omnidefence/honeypot-routes", async req =>
            {
                var storedRoutes = await parent.Store.ListHoneypotRoutesAsync();
                var rows = new List<object>();
                foreach (var row in storedRoutes)
                {
                    long hits = await parent.Store.ScalarLongAsync(
                        "SELECT COUNT(*) FROM requests WHERE route=$route AND deny_reason='Honeypot'",
                        new() { ["$route"] = row.Route });
                    long lastHit = await parent.Store.ScalarLongAsync(
                        "SELECT COALESCE(MAX(utc_ts), 0) FROM requests WHERE route=$route AND deny_reason='Honeypot'",
                        new() { ["$route"] = row.Route });
                    rows.Add(new
                    {
                        route = row.Route,
                        createdUtc = row.CreatedUtc,
                        responseKind = row.ResponseKind,
                        note = row.Note,
                        hits,
                        lastHit
                    });
                }
                await req.ReturnResponse(JsonConvert.SerializeObject(rows), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.HoneypotsManage);

            await parent.CreateRouteAsync("/omnidefence/honeypot-routes/add", async req =>
            {
                var body = ParseJsonBody(req);
                string route = (body.GetValueOrDefault("route") as string ?? "").Trim();
                string? note = body.GetValueOrDefault("note") as string;
                if (string.IsNullOrEmpty(route)) { await req.ReturnResponse("Missing route", "text/plain", null, HttpStatusCode.BadRequest); return; }
                if (!route.StartsWith('/')) route = "/" + route;
                await parent.RegisterHoneypotRouteAsync(route, note);
                await req.ReturnResponse("{\"ok\":true}", "application/json");
            }, HttpMethod.Post, OmniDefencePerms.HoneypotsManage);

            await parent.CreateRouteAsync("/omnidefence/honeypot-routes/remove", async req =>
            {
                var body = ParseJsonBody(req);
                string route = (body.GetValueOrDefault("route") as string ?? "").Trim();
                if (string.IsNullOrEmpty(route)) { await req.ReturnResponse("Missing route", "text/plain", null, HttpStatusCode.BadRequest); return; }
                await parent.RemoveHoneypotRouteAsync(route);
                await req.ReturnResponse("{\"ok\":true}", "application/json");
            }, HttpMethod.Post, OmniDefencePerms.HoneypotsManage);

            // Profiles overview: the last `days` (default 30, at most 90) from the utc_ts index. Over the
            // whole log the grouping walked every profiled row ever logged on an unbounded read slot.
            await parent.CreateRouteAsync("/omnidefence/profiles", async req =>
            {
                int days = int.TryParse(req.userParameters.Get("days"), out int d) ? Math.Clamp(d, 1, MaxProfilesDays) : 30;
                long since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - days * 86_400L;
                await ReplyBoundedAsync(req, async ct => JsonConvert.SerializeObject(await parent.Store.QueryBoundedAsync(
                    ProfilesSql, new() { ["$since"] = since }, ct)));
            }, HttpMethod.Get, OmniDefencePerms.AuthRead);

            // Profile detail. The newest rows come from ix_requests_profile_ts (added by the store's upkeep);
            // with only the profile_id index every row of the profile was fetched and sorted.
            await parent.CreateRouteAsync("/omnidefence/profile", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id) || id.Length > 256) { await req.ReturnResponse("Missing id", "text/plain", null, HttpStatusCode.BadRequest); return; }
                await ReplyBoundedAsync(req, async ct =>
                {
                    var parameters = new Dictionary<string, object?> { ["$id"] = id };
                    var recent = await parent.Store.QueryBoundedAsync(
                        "SELECT * FROM requests WHERE profile_id=$id ORDER BY utc_ts DESC LIMIT 200", parameters, ct);
                    var actions = await parent.Store.QueryBoundedAsync(
                        "SELECT * FROM profile_actions WHERE profile_id=$id ORDER BY utc_ts DESC LIMIT 200", parameters, ct);
                    var auth = await parent.Store.QueryBoundedAsync(
                        "SELECT * FROM auth_events WHERE profile_id=$id ORDER BY utc_ts DESC LIMIT 200", parameters, ct);
                    return JsonConvert.SerializeObject(new { recentRequests = RedactQueries(recent), actions, authEvents = auth });
                });
            }, HttpMethod.Get, OmniDefencePerms.AuthRead);

            // Settings (thresholds)
            await parent.CreateRouteAsync("/omnidefence/settings", async req =>
            {
                // In-memory settings. The API-key check in the fingerprint view notes an OmniSettings
                // read, so the response cache kept this reply, and nothing invalidated it on save:
                // the page showed the old thresholds after a successful update.
                CacheDeps.MarkUncacheable("live OmniDefence settings");
                var st = parent.Settings;
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    autoWatchScore = st.AutoWatchScore,
                    autoBlockScore = st.AutoBlockScore,
                    escalation2 = st.Escalation2,
                    escalation3 = st.Escalation3,
                    requestRetentionDays = st.RequestRetentionDays,
                    requestBodyRetentionDays = st.RequestBodyRetentionDays,
                    fingerprint = await FingerprintSettingsView(parent, st)
                }), "application/json");
            }, HttpMethod.Get, OmniDefencePerms.SettingsManage);

            await parent.CreateRouteAsync("/omnidefence/settings/update", async req =>
            {
                var body = ParseJsonBody(req);
                var next = parent.Settings.Clone();
                string? fieldError = null;
                int? autoWatchScore = TryReadOptionalInt32(body, "autoWatchScore", ref fieldError);
                int? autoBlockScore = TryReadOptionalInt32(body, "autoBlockScore", ref fieldError);
                int? escalation2 = TryReadOptionalInt32(body, "escalation2", ref fieldError);
                int? escalation3 = TryReadOptionalInt32(body, "escalation3", ref fieldError);
                int? requestRetentionDays = TryReadOptionalInt32(body, "requestRetentionDays", ref fieldError);
                int? requestBodyRetentionDays = TryReadOptionalInt32(body, "requestBodyRetentionDays", ref fieldError);
                if (fieldError != null) { await req.ReturnResponse("{\"error\":" + JsonConvert.SerializeObject(fieldError) + "}", "application/json", null, HttpStatusCode.BadRequest); return; }
                if (autoWatchScore != null) next.AutoWatchScore = autoWatchScore.Value;
                if (autoBlockScore != null) next.AutoBlockScore = autoBlockScore.Value;
                if (escalation2 != null) next.Escalation2 = escalation2.Value;
                if (escalation3 != null) next.Escalation3 = escalation3.Value;
                if (requestRetentionDays != null) next.RequestRetentionDays = OmniDefenceSettings.RetentionDays(requestRetentionDays.Value);
                if (requestBodyRetentionDays != null) next.RequestBodyRetentionDays = OmniDefenceSettings.RetentionDays(requestBodyRetentionDays.Value);
                ApplyFingerprintSettings(next, body);
                await parent.SaveSettingsAsync(next);
                await req.ReturnResponse("{\"ok\":true}", "application/json");
            }, HttpMethod.Post, OmniDefencePerms.SettingsManage);

            // Export
            await parent.CreateRouteAsync("/omnidefence/export", async req =>
            {
                string table = (req.userParameters.Get("table") ?? req.userParameters.Get("kind") ?? "requests").ToLowerInvariant();
                string format = (req.userParameters.Get("format") ?? "json").ToLowerInvariant();
                if (!new[] { "requests", "auth_events", "profile_actions", "ip_records", "ip_events", "ip_fingerprints", "ip_intel", "fp_devices" }.Contains(table))
                {
                    await req.ReturnResponse("Invalid table", "text/plain", null, HttpStatusCode.BadRequest);
                    return;
                }
                // Streamed row by row from a bounded read slot. Read whole, 50,000 request rows with
                // their bodies and headers came to hundreds of MB, held twice (rows, then one string).
                // Request bodies and headers only with includeBodies=1.
                bool includeBodies = req.userParameters.Get("includeBodies") is "1" or "true";
                string sql = table == "requests" && !includeBodies
                    ? $"SELECT {ExportRequestColumns} FROM requests ORDER BY rowid DESC LIMIT {ExportRowLimit}"
                    : $"SELECT * FROM {table} ORDER BY rowid DESC LIMIT {ExportRowLimit}";
                await SendExportAsync(parent.Store, req, sql, format, ExportDeadline,
                    (ex, message) => parent.ServiceLogError(ex, message));
            }, HttpMethod.Get, OmniDefencePerms.DataExport);

            await RegisterFingerprintRoutesAsync(parent);
            await RegisterConsoleRoutesAsync(parent);
        }

        /// <summary>
        /// Runs only on the overview refresh worker. Keep all aggregation and database
        /// access here, never in the HTTP handler above.
        /// </summary>
        internal static Task<string> BuildOverviewJsonAsync(OmniDefence parent, bool runningCounts)
            => BuildOverviewJsonAsync(parent.Store, parent.Tracker, parent.OverviewStep,
                parent.OverviewBuildMs, () => parent.Fingerprints?.Backlog ?? 0, runningCounts: runningCounts);

        /// <summary>
        /// The build itself, on nothing but the store and the IP records, so a test can run all of it
        /// against a real database. An earlier rework of this build was checked by tests that never
        /// ran it, and in production the overview then went unanswered for eleven days.
        /// <paramref name="runningCounts"/>: carry the windowed counts from the last build
        /// (<see cref="OmniDefenceOverviewCounts"/>), or walk the windows again. Same body either way.
        /// </summary>
        internal static async Task<string> BuildOverviewJsonAsync(OmniDefenceStore store, IpThreatTracker tracker,
            Action<string> reportStep, long lastBuildMs, Func<int> fingerprintBacklog, long? nowUtc = null, bool runningCounts = true)
        {
            long now = nowUtc ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long day = now - 86400;
            long week = now - 86400 * 7;

            // One step at a time, each named and timed. The timings go out in the overview's health
            // block and the name of the running step in /omnidefence/overview/status, so the next slow
            // build shows which step it is instead of an overview that never arrives. The in-memory
            // work is timed as well as the queries: the slow one has been guessed wrong before.
            var stepMs = new Dictionary<string, long>();
            async Task<T> Step<T>(string name, Func<Task<T>> run)
            {
                reportStep(name);
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try { return await run(); }
                finally { stepMs[name] = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
            }
            T StepNow<T>(string name, Func<T> run)
            {
                reportStep(name);
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try { return run(); }
                finally { stepMs[name] = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
            }

            // The running counts are all read in the first step, from one view of the log; the later
            // steps that would walk a window then only hand over what it found.
            // Without them, windowed counts come from the utc_ts index (the last 7 days only); all-time totals are
            // carried forward by the store. One aggregate over the whole table took ~17 s per
            // refresh in production and ran more than half of every minute.
            OmniDefenceOverviewCounts.View? counted = null;
            var window = await Step("requests in the last 7 days", async () =>
            {
                if (!runningCounts) return await ReadRequestWindowAsync(store, week, day);
                counted = await store.OverviewCounts.ReadAsync(week, day);
                return counted.Window;
            });
            var totals = await Step("all-time request totals", () => store.ReadAuditTotalsAsync());
            // The whole of auth_events on purpose: it held 1,741 rows on 10 Nov 2026.
            var authCountRows = await Step("auth events", () => counted != null
                ? Task.FromResult(counted.AuthCounts)
                : store.QueryAsync(OverviewAuthSql, new() { ["$day"] = day }));

            // Enumerate the concurrent tracker once instead of repeatedly sorting it.
            var ips = StepNow("IP records", () => tracker.All().ToArray());
            int blocked = ips.Count(r => r.Status == nameof(IpThreatTracker.IpStatus.Blocked));
            int watched = ips.Count(r => r.Status == nameof(IpThreatTracker.IpStatus.Watch));
            int honey = ips.Count(r => r.Status == nameof(IpThreatTracker.IpStatus.Honeypot));
            int tarpit = ips.Count(r => r.Status == nameof(IpThreatTracker.IpStatus.Tarpit));
            var attackers = ips.Where(r => string.IsNullOrWhiteSpace(r.AssociatedProfileId))
                .OrderByDescending(r => r.ThreatScore).Take(10).ToArray();
            var topAttackers = attackers.Select(r => new
            {
                ip = r.Ip, score = r.ThreatScore, status = r.Status,
                unauth = r.UnauthAttempts, country = r.Country, attacker = true
            });
            var topThreat = attackers.Take(1).Select(r => new
            {
                ip = r.Ip, score = r.ThreatScore, status = r.Status,
                unauth = r.UnauthAttempts, country = r.Country, asn = r.Asn, attacker = true
            }).FirstOrDefault();

            var topRoutes = await Step("busiest routes today", () => counted != null
                ? Task.FromResult(counted.TopRoutes)
                : store.QueryAsync(OverviewTopRoutesSql, new() { ["$t"] = day }));
            var originBreakdown = await Step("request origins today", () => counted != null
                ? Task.FromResult(counted.Origins)
                : store.QueryAsync(OverviewOriginsSql, new() { ["$t"] = day }));
            var classBreakdown = StepNow("class breakdown", () => ClassBreakdown(ips));
            var tagBreakdown = StepNow("tag breakdown", () => TagBreakdown(ips));
            var review = StepNow("review lists", () => JToken.FromObject(OmniDefenceReview.Build(ips, now), CamelCase));
            reportStep("writing the overview");
            var authCounts = authCountRows[0];
            long Count(Dictionary<string, object?> row, string key) => Convert.ToInt64(row[key] ?? 0);
            long reqs24h = window.Requests24h;
            long totalRequests = totals.Requests;
            long reqs7d = window.Requests7d;
            long denied24h = window.Denied24h;
            long totalDenied = totals.Denied;
            long unauth24h = Count(authCounts, "unauth24h");
            long totalAuthEvents = Count(authCounts, "totalAuthEvents");

            var resp = new
            {
                asOfUtc = DateTimeOffset.UtcNow,
                requests24h = reqs24h,
                totalRequests,
                requests7d = reqs7d,
                // The same seven days by hour, oldest first: h is the unix time the hour starts,
                // and hours with no requests are left out.
                hourly = window.Hourly.Select(hour => new { h = hour.H, requests = hour.Requests, denied = hour.Denied }),
                denied24h,
                totalDenied,
                authFailures24h = unauth24h,
                unauth24h,
                totalAuthEvents,
                blockedIps = blocked,
                watchedIps = watched,
                honeypotIps = honey,
                tarpitIps = tarpit,
                totalIps = ips.Length,
                knownIps = ips.Length,
                topThreat,
                topAttackers,
                topRoutes,
                originBreakdown,
                classBreakdown,
                tagBreakdown,
                review,
                // Engine health, so the next stall shows on the page instead of in a log dig.
                health = new
                {
                    overviewBuildMs = lastBuildMs,
                    // This build's time per step, in milliseconds. Writing the overview out is the
                    // one step not in here: the status route's lastBuildMs less this total.
                    buildSteps = stepMs,
                    auditQueue = store.PendingAuditRows,
                    auditRowsDropped = store.DroppedAuditRows,
                    auditFlushFailures = store.AuditFlushFailures,
                    lastAuditFlushError = store.LastAuditFlushError,
                    lastUpkeepError = store.LastUpkeepError,
                    readPoolTimeouts = store.ReadPoolTimeouts,
                    fingerprintBacklog = fingerprintBacklog()
                }
            };
            return JsonConvert.SerializeObject(resp);
        }

        // -------- Query builders --------

        private static List<IpRecord> FilterIpRecords(IEnumerable<IpRecord> records, string? status, double minScore, string? query, int limit, int offset)
        {
            var filtered = records.Where(r => r.ThreatScore >= minScore);
            if (!string.IsNullOrWhiteSpace(status)) filtered = filtered.Where(r => string.Equals(r.Status, status, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(query))
            {
                filtered = filtered.Where(r =>
                    Contains(r.Ip, query) ||
                    Contains(r.Country, query) ||
                    Contains(r.City, query) ||
                    Contains(r.Region, query) ||
                    Contains(r.Asn, query) ||
                    Contains(r.AsName, query) ||
                    Contains(r.Isp, query) ||
                    Contains(r.Org, query) ||
                    Contains(r.Notes, query) ||
                    Contains(r.AssociatedProfileId, query) ||
                    Contains(r.AssociatedProfileName, query));
            }

            return filtered
                .OrderByDescending(r => r.ThreatScore)
                .ThenByDescending(r => r.LastSeen)
                .Skip(offset)
                .Take(limit)
                .ToList();
        }

        private static bool Contains(string? source, string query) => source?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

        internal static void WarmDefaultRequests(OmniDefence parent)
        {
            var input = new NameValueCollection { ["limit"] = "250" };
            var (sql, parameters) = BuildRequestsQuery(input);
            parent.ReadSnapshots.GetOrQueue(RequestsKey(sql, parameters), false,
                async ct => JsonConvert.SerializeObject(RedactQueries(await parent.Store.QueryBoundedAsync(sql, parameters, ct))),
                pinned: true);
        }

        private static string RequestsKey(string sql, Dictionary<string, object?> parameters) =>
            OmniDefenceReadSnapshotCache.KeyFor("requests", sql + "|" + JsonConvert.SerializeObject(
                parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()));

        private static Task SendReadSnapshot(KliveAPI.KliveAPI.UserRequest req, ReadSnapshotReply reply)
        {
            if (reply.State == ReadSnapshotState.Ready)
                return req.ReturnResponse(reply.Json!, "application/json");
            var headers = new NameValueCollection { ["Retry-After"] = "1", ["Cache-Control"] = "no-store" };
            return req.ReturnResponse("{\"pending\":true}", "application/json", headers,
                reply.State == ReadSnapshotState.Pending ? HttpStatusCode.Accepted : HttpStatusCode.ServiceUnavailable);
        }

        /// <summary>
        /// A whole address is matched exactly, which reads ix_*_ip_ts (that address's rows, newest first) and
        /// answers at once. Part of an address is still matched anywhere in it, a scan of the log newest first.
        /// "Contains" for a whole address walked the entire log for a quiet address and overran the 12 s read deadline.
        /// </summary>
        internal static void AppendIpFilter(StringBuilder sb, Dictionary<string, object?> p, string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return;
            string text = ip.Trim();
            // A record's own address stands for its /64 on public IPv6, while the logs keep each caller's
            // full address: it finds them all. Any other address of the network finds its own rows only.
            if (string.Equals(text, IpThreatTracker.NetworkKey(text), StringComparison.OrdinalIgnoreCase)
                && IpThreatTracker.NetworkFilterSql(text, p) is { } network)
            {
                sb.Append(" AND ").Append(network);
            }
            else if (IsWholeAddress(text))
            {
                sb.Append(" AND ip = $ip");
                p["$ip"] = text.Contains(':') ? text.ToLowerInvariant() : text;
            }
            else
            {
                sb.Append(" AND ip LIKE $ip");
                p["$ip"] = "%" + text + "%";
            }
        }

        /// <summary>A full IPv4 (four parts) or IPv6 address; IPAddress.TryParse alone also takes "10.1" or "7".</summary>
        internal static bool IsWholeAddress(string text)
        {
            if (!IPAddress.TryParse(text, out var parsed)) return false;
            if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return text.Contains(':');
            return text.Count(c => c == '.') == 3;
        }

        private static (string sql, Dictionary<string, object?> p) BuildRequestsQuery(NameValueCollection input)
        {
            var sb = new StringBuilder(RequestSelectSql + " WHERE 1=1");
            var p = new Dictionary<string, object?>();
            string? ip = input.Get("ip");
            string? profile = input.Get("profile");
            string? route = input.Get("route");
            string? statusCode = input.Get("status");
            string? method = input.Get("method");
            string? origin = input.Get("origin");
            string? from = input.Get("from");
            string? to = input.Get("to");
            string? denyOnly = input.Get("denyOnly");
            int limit = int.TryParse(input.Get("limit"), out var l) ? Math.Clamp(l, 1, 5000) : 500;
            int offset = int.TryParse(input.Get("offset"), out var o) ? Math.Clamp(o, 0, 100_000) : 0;

            AppendIpFilter(sb, p, ip);
            if (!string.IsNullOrWhiteSpace(profile)) { sb.Append(" AND (profile_id=$pid OR profile_name LIKE $pname)"); p["$pid"] = profile; p["$pname"] = "%" + profile + "%"; }
            if (!string.IsNullOrWhiteSpace(route)) { sb.Append(" AND route LIKE $route"); p["$route"] = "%" + route + "%"; }
            if (!string.IsNullOrWhiteSpace(statusCode) && statusCode.EndsWith("xx", StringComparison.OrdinalIgnoreCase) && int.TryParse(statusCode[..1], out var statusHundreds))
            {
                sb.Append(" AND status_code >= $scFrom AND status_code < $scTo");
                p["$scFrom"] = statusHundreds * 100;
                p["$scTo"] = (statusHundreds + 1) * 100;
            }
            else if (!string.IsNullOrWhiteSpace(statusCode) && int.TryParse(statusCode, out var sc)) { sb.Append(" AND status_code=$sc"); p["$sc"] = sc; }
            if (!string.IsNullOrWhiteSpace(method)) { sb.Append(" AND method=$method"); p["$method"] = method.ToUpperInvariant(); }
            if (!string.IsNullOrWhiteSpace(origin)) { sb.Append(" AND ").Append(DerivedRequestOriginSql).Append("=$origin"); p["$origin"] = origin; }
            if (!string.IsNullOrWhiteSpace(from) && long.TryParse(from, out var f)) { sb.Append(" AND utc_ts >= $f"); p["$f"] = f; }
            if (!string.IsNullOrWhiteSpace(to) && long.TryParse(to, out var t)) { sb.Append(" AND utc_ts <= $t"); p["$t"] = t; }
            if (denyOnly == "1" || string.Equals(denyOnly, "true", StringComparison.OrdinalIgnoreCase)) sb.Append(" AND deny_reason IS NOT NULL");
            sb.Append(" ORDER BY utc_ts DESC LIMIT $lim OFFSET $off");
            p["$lim"] = limit;
            p["$off"] = offset;
            return (sb.ToString(), p);
        }

        private static (string sql, Dictionary<string, object?> p) BuildAuthEventsQuery(KliveAPI.KliveAPI.UserRequest req)
        {
            var sb = new StringBuilder("SELECT * FROM auth_events WHERE 1=1");
            var p = new Dictionary<string, object?>();
            string? ip = req.userParameters.Get("ip");
            string? profile = req.userParameters.Get("profile");
            string? type = req.userParameters.Get("type");
            string? from = req.userParameters.Get("from");
            string? to = req.userParameters.Get("to");
            int limit = int.TryParse(req.userParameters.Get("limit"), out var l) ? Math.Clamp(l, 1, 5000) : 500;
            int offset = int.TryParse(req.userParameters.Get("offset"), out var o) ? Math.Max(0, o) : 0;
            AppendIpFilter(sb, p, ip);
            if (!string.IsNullOrWhiteSpace(profile)) { sb.Append(" AND (profile_id=$pid OR profile_name LIKE $pname)"); p["$pid"] = profile; p["$pname"] = "%" + profile + "%"; }
            if (!string.IsNullOrWhiteSpace(type)) { sb.Append(" AND type=$type"); p["$type"] = type; }
            if (!string.IsNullOrWhiteSpace(from) && long.TryParse(from, out var f)) { sb.Append(" AND utc_ts >= $f"); p["$f"] = f; }
            if (!string.IsNullOrWhiteSpace(to) && long.TryParse(to, out var t)) { sb.Append(" AND utc_ts <= $t"); p["$t"] = t; }
            sb.Append(" ORDER BY utc_ts DESC LIMIT $lim OFFSET $off");
            p["$lim"] = limit;
            p["$off"] = offset;
            return (sb.ToString(), p);
        }

        private static (string sql, Dictionary<string, object?> p) BuildProfileActionsQuery(KliveAPI.KliveAPI.UserRequest req)
        {
            var sb = new StringBuilder("SELECT * FROM profile_actions WHERE 1=1");
            var p = new Dictionary<string, object?>();
            string? profile = req.userParameters.Get("profile");
            string? cat = req.userParameters.Get("category");
            string? from = req.userParameters.Get("from");
            string? to = req.userParameters.Get("to");
            int limit = int.TryParse(req.userParameters.Get("limit"), out var l) ? Math.Clamp(l, 1, 5000) : 500;
            int offset = int.TryParse(req.userParameters.Get("offset"), out var o) ? Math.Max(0, o) : 0;
            if (!string.IsNullOrWhiteSpace(profile)) { sb.Append(" AND (profile_id=$pid OR profile_name LIKE $pname)"); p["$pid"] = profile; p["$pname"] = "%" + profile + "%"; }
            if (!string.IsNullOrWhiteSpace(cat)) { sb.Append(" AND category=$cat"); p["$cat"] = cat; }
            if (!string.IsNullOrWhiteSpace(from) && long.TryParse(from, out var f)) { sb.Append(" AND utc_ts >= $f"); p["$f"] = f; }
            if (!string.IsNullOrWhiteSpace(to) && long.TryParse(to, out var t)) { sb.Append(" AND utc_ts <= $t"); p["$t"] = t; }
            sb.Append(" ORDER BY utc_ts DESC LIMIT $lim OFFSET $off");
            p["$lim"] = limit;
            p["$off"] = offset;
            return (sb.ToString(), p);
        }

        private static Dictionary<string, object?> ParseJsonBody(KliveAPI.KliveAPI.UserRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.userMessageContent)) return new();
                var dict = JsonConvert.DeserializeObject<Dictionary<string, object?>>(req.userMessageContent);
                return dict ?? new();
            }
            catch { return new(); }
        }


        /// <summary>Reads one optional whole-number field of an OmniDefence JSON body.
        /// Absent or null returns null (the caller leaves the setting alone). A number, or a numeric
        /// string, returns the value. Anything else (a non-numeric string, an object, an array, a
        /// boolean, a non-finite or out-of-range number) returns null AND leaves an error naming the
        /// field, so the route answers 400 instead of Convert.ToInt32 throwing into the generic 500.</summary>
        internal static int? TryReadOptionalInt32(Dictionary<string, object?> body, string field, ref string? error)
        {
            object? raw = body.GetValueOrDefault(field);
            if (raw == null) return null;
            if (raw is bool) { error ??= "Field '" + field + "' must be a whole number."; return null; }
            if (raw is int i) return i;
            if (raw is long l)
            {
                if (l < int.MinValue || l > int.MaxValue) { error ??= "Field '" + field + "' must be a whole number."; return null; }
                return (int)l;
            }
            if (raw is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d) || d < int.MinValue || d > int.MaxValue) { error ??= "Field '" + field + "' must be a whole number."; return null; }
                return (int)d;
            }
            if (raw is decimal m)
            {
                if (m < int.MinValue || m > int.MaxValue) { error ??= "Field '" + field + "' must be a whole number."; return null; }
                return (int)m;
            }
            if (raw is string s && int.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedInt)) return parsedInt;
            error ??= "Field '" + field + "' must be a whole number.";
            return null;
        }

        /// <summary>Reads one optional coordinate field of an OmniDefence JSON body.
        /// Absent or null returns null; a finite number, or a numeric string, returns the value;
        /// anything else (a non-numeric string, an object, an array, a boolean, NaN or Infinity such
        /// as a 1e309 literal) returns null AND leaves an error naming the field. Before this,
        /// Convert.ToDouble accepted 1e309 as Infinity and the Infinity then passed the bounds check.</summary>
        internal static double? TryReadOptionalDouble(Dictionary<string, object?> body, string field, ref string? error)
        {
            object? raw = body.GetValueOrDefault(field);
            if (raw == null) return null;
            if (raw is bool) { error ??= "Field '" + field + "' must be a finite number."; return null; }
            if (raw is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) { error ??= "Field '" + field + "' must be a finite number."; return null; }
                return d;
            }
            if (raw is long l) return (double)l;
            if (raw is int i) return (double)i;
            if (raw is decimal m) return (double)m;
            if (raw is string s && double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedDouble))
            {
                if (double.IsNaN(parsedDouble) || double.IsInfinity(parsedDouble)) { error ??= "Field '" + field + "' must be a finite number."; return null; }
                return parsedDouble;
            }
            error ??= "Field '" + field + "' must be a finite number.";
            return null;
        }

        private static bool ReadBoolean(Dictionary<string, object?> body, params string[] keys)
        {
            foreach (string key in keys)
            {
                if (!body.TryGetValue(key, out object? value) || value == null) continue;
                if (value is bool boolValue) return boolValue;
                string text = value.ToString()?.Trim() ?? string.Empty;
                if (bool.TryParse(text, out bool parsed)) return parsed;
                if (long.TryParse(text, out long numeric)) return numeric != 0;
            }
            return false;
        }

        private static async Task ResetIpToNormalAsync(OmniDefence parent, KliveAPI.KliveAPI.UserRequest req, string eventKind)
        {
            var body = ParseJsonBody(req);
            string ip = (body.GetValueOrDefault("ip") as string ?? "").Trim();
            string? detail = body.GetValueOrDefault("reason") as string ?? body.GetValueOrDefault("detail") as string;
            if (string.IsNullOrEmpty(ip))
            {
                await req.ReturnResponse("Missing ip", "text/plain", null, HttpStatusCode.BadRequest);
                return;
            }

            var rec = parent.Tracker.GetOrCreate(ip);
            lock (rec)
            {
                rec.Status = nameof(IpThreatTracker.IpStatus.Normal);
                rec.LastBlockReason = null;
                SettleScoreForManualStatus(rec, IpThreatTracker.IpStatus.Normal, parent.Tracker);
            }
            await parent.Tracker.PersistAsync(rec);
            await parent.RecordIpEventAsync(new IpEventRow
            {
                UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Ip = ip,
                Kind = eventKind,
                ActorProfileId = req.user?.UserID,
                ActorProfileName = req.user?.Name,
                Detail = detail
            });
            parent.ReadSnapshots.Invalidate(OmniDefenceReadSnapshotCache.KeyFor("ip", ip));
            await req.ReturnResponse("{\"ok\":true}", "application/json");
        }

        /// <summary>
        /// One CSV cell. A cell that opens with = + - @ or a tab or carriage return is prefixed with a
        /// quote so a spreadsheet shows it as text: user agents, queries and routes come from anyone.
        /// </summary>
        internal static string EscapeCsv(string? s)
        {
            s ??= "";
            if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') s = "'" + s;
            return QuoteCsv(s);
        }

        private static string QuoteCsv(string s)
        {
            if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            {
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }
            return s;
        }

        /// <summary>A stored value as a CSV cell: text is escaped (and neutralised), numbers are written as they are.</summary>
        internal static string CsvCell(object? value) => value switch
        {
            null or DBNull => "",
            string text => EscapeCsv(text),
            byte[] bytes => Convert.ToBase64String(bytes),
            _ => QuoteCsv(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "")
        };

        private const int ExportRowLimit = 50_000;
        private static readonly TimeSpan ExportDeadline = TimeSpan.FromMinutes(5);

        /// <summary>Widest window /omnidefence/profiles groups over: well short of the whole retained log.</summary>
        private const int MaxProfilesDays = 90;

        /// <summary>
        /// Streams one export. Once the body has started, a failure (the deadline, a database error)
        /// drops the connection: ending the body normally would hand over a short file that looks whole.
        /// </summary>
        internal static async Task SendExportAsync(OmniDefenceStore store, KliveAPI.KliveAPI.UserRequest req, string sql,
            string format, TimeSpan timeLimit, Func<Exception, string, Task> logError)
        {
            using var deadline = new CancellationTokenSource(timeLimit);
            bool started = false;
            try
            {
                await store.StreamBoundedAsync(sql, new(), (reader, ct) =>
                {
                    Stream output = req.PrepareStreamResponse(format == "csv" ? "text/csv" : "application/json", -1);
                    started = true;
                    return format == "csv" ? WriteCsvAsync(reader, output, ct) : WriteJsonAsync(reader, output, ct);
                }, deadline.Token);
            }
            catch (Exception ex) when (!started && (ex is TimeoutException || ex is OperationCanceledException))
            {
                await req.ReturnResponse("OmniDefence is busy; try the export again shortly.", "text/plain", null, HttpStatusCode.ServiceUnavailable);
            }
            catch (Exception ex) when (started)
            {
                try { req.context.Response.Abort(); } catch { }
                if (ex is HttpListenerException or IOException or ObjectDisposedException)
                {
                    if (req.Trace != null) req.Trace.ClientDisconnected = true; // the caller hung up
                    return;
                }
                await logError(ex, "OmniDefence export stopped partway; the download was cut off");
            }
        }

        /// <summary>The request log's columns without body_text and headers_json (up to 96 KB a row).</summary>
        private const string ExportRequestColumns = "id, utc_ts, ip, method, route, query, status_code, duration_ms, profile_id, profile_name, profile_rank, perm_required, perm_key, matched_route, body_hash, body_length, body_truncated, user_agent, deny_reason, request_origin, client_page";

        /// <summary>A stored value as it goes out: query strings have credential values blanked (rows older than that redaction).</summary>
        private static object? ExportValue(SqliteDataReader reader, int column, int queryColumn)
        {
            object value = reader.GetValue(column);
            if (value is DBNull) return null;
            if (column == queryColumn && value is string query) return OmniDefenceStore.RedactSensitiveQuery(query);
            return value;
        }

        private static int ColumnIndex(SqliteDataReader reader, string name)
        {
            for (int i = 0; i < reader.FieldCount; i++)
                if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        /// <summary>The rows as CSV, one line at a time; nothing at all when there are none (as before).
        /// The output is closed only once every row is written, never on a failure (see <see cref="SendExportAsync"/>).</summary>
        internal static async Task WriteCsvAsync(SqliteDataReader reader, Stream output, CancellationToken ct)
        {
            var writer = new StreamWriter(output, new UTF8Encoding(false), 64 * 1024);
            int queryColumn = ColumnIndex(reader, "query");
            var line = new StringBuilder();
            bool header = false;
            while (await reader.ReadAsync(ct))
            {
                if (!header)
                {
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        if (i > 0) line.Append(',');
                        line.Append(EscapeCsv(reader.GetName(i)));
                    }
                    await writer.WriteLineAsync(line, ct);
                    header = true;
                }
                line.Clear();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    if (i > 0) line.Append(',');
                    line.Append(CsvCell(ExportValue(reader, i, queryColumn)));
                }
                await writer.WriteLineAsync(line, ct);
            }
            await writer.DisposeAsync();
        }

        /// <summary>The rows as a JSON array of objects keyed by column name, written as they are read.
        /// As the CSV, closed only once whole: on a failure the open array is left open.</summary>
        internal static async Task WriteJsonAsync(SqliteDataReader reader, Stream output, CancellationToken ct)
        {
            var writer = new StreamWriter(output, new UTF8Encoding(false), 64 * 1024);
            using var json = new JsonTextWriter(writer) { AutoCompleteOnClose = false, CloseOutput = false };
            int queryColumn = ColumnIndex(reader, "query");
            await json.WriteStartArrayAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                await json.WriteStartObjectAsync(ct);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    await json.WritePropertyNameAsync(reader.GetName(i), ct);
                    await json.WriteValueAsync(ExportValue(reader, i, queryColumn), ct);
                }
                await json.WriteEndObjectAsync(ct);
            }
            await json.WriteEndArrayAsync(ct);
            await json.FlushAsync(ct);
            await writer.DisposeAsync();
        }

        /// <summary>The query column of each row with credential values blanked: rows logged before
        /// the store redacted them on the way in, until its upkeep pass has reached them.</summary>
        internal static List<Dictionary<string, object?>> RedactQueries(List<Dictionary<string, object?>> rows)
        {
            foreach (var row in rows)
            {
                if (row.TryGetValue("query", out var value) && value is string query)
                    row["query"] = OmniDefenceStore.RedactSensitiveQuery(query);
            }
            return rows;
        }

        /// <summary>
        /// An IP record as the overview permission alone may see it: the map, without who uses the
        /// address (linked profile, and the class and tag that say the same), Klives's notes and block
        /// reasons, reverse DNS, or coordinates finer than about 10 km. The whole record is
        /// traffic.read, as on /omnidefence/ips.
        /// </summary>
        internal static void OverviewOnly(JObject row)
        {
            foreach (string name in new[] { nameof(IpRecord.AssociatedProfileId), nameof(IpRecord.AssociatedProfileName),
                nameof(IpRecord.AssociatedProfileRank), nameof(IpRecord.AssociatedProfileLastSeenUtc), nameof(IpRecord.Notes),
                nameof(IpRecord.LastBlockReason), nameof(IpRecord.ReverseDns) })
            {
                if (row.ContainsKey(name)) row[name] = JValue.CreateNull();
            }
            foreach (string name in new[] { nameof(IpRecord.Latitude), nameof(IpRecord.Longitude) })
            {
                if (row[name] is JValue { Type: JTokenType.Float or JTokenType.Integer } value)
                    row[name] = Math.Round(value.Value<double>(), 1);
            }
            NeutralClassification(row, nameof(IpRecord.Classification), nameof(IpRecord.ClassConfidence), nameof(IpRecord.ClassTags));
        }

        /// <summary>
        /// A verdict without what it says about profiles. "Owner" means linked to a Klives-rank profile and
        /// the "Authenticated" tag means a profile has used the address. An owner reads as the class any
        /// person's browser gets (Human only with real input, as the classifier has it), and confidence is
        /// kept to one decimal and at most 0.9 for every address, because an owner's is always exactly 1.
        /// </summary>
        internal static (string? Classification, double? Confidence, string? Tags) NeutralClassification(
            string? classification, double? confidence, string? tags)
        {
            var kept = tags?.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "Authenticated").ToList();
            if (string.Equals(classification, nameof(IpClass.Owner), StringComparison.OrdinalIgnoreCase))
                classification = kept?.Contains("RealInput") == true ? nameof(IpClass.Human) : nameof(IpClass.LikelyHuman);
            double? rounded = confidence.HasValue ? Math.Min(0.9, Math.Round(confidence.Value, 1)) : null;
            return (classification, rounded, kept == null ? null : string.Join(",", kept));
        }

        private static void NeutralClassification(JObject row, string classField, string confidenceField, string tagsField)
        {
            var (cls, confidence, tags) = NeutralClassification(row.Value<string?>(classField),
                row.Value<double?>(confidenceField), row.Value<string?>(tagsField));
            row[classField] = cls;
            row[confidenceField] = confidence;
            row[tagsField] = tags;
        }

        /// <summary>The overview for a caller without traffic.read: the same, except that the addresses in its
        /// review lists carry no owner class, "Authenticated" tag or block reason (see <see cref="OverviewOnly"/>).</summary>
        internal static string OverviewWithoutOwners(string json)
        {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            JObject overview = JObject.Load(reader);
            foreach (string list in new[] { "hostileAnswered", "benignPenalised" })
            {
                foreach (var item in (overview["review"]?[list] as JArray ?? new JArray()).OfType<JObject>())
                {
                    NeutralClassification(item, "classification", "confidence", "tags");
                    item["reason"] = JValue.CreateNull();
                }
            }
            return overview.ToString(Formatting.None);
        }

        /// <summary>
        /// A scan target: a full IPv4 or IPv6 address, written back in its one canonical form (the
        /// scan rate limit is keyed on it), that is publicly routable. Hostnames, loopback, private,
        /// shared, link-local, multicast and reserved addresses are refused, and so are this machine's
        /// own addresses and its IPv6 neighbours (<paramref name="local"/>, see <see cref="IsOwnNetwork"/>).
        /// </summary>
        internal static bool TryParseScanTarget(string raw, IEnumerable<(IPAddress Address, int PrefixLength)> local, out string ip)
        {
            ip = "";
            string text = raw.Trim();
            if (!IsWholeAddress(text) || !IPAddress.TryParse(text, out var address)) return false;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (!IsPublicAddress(address) || IsOwnNetwork(address, local)) return false;
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) address.ScopeId = 0;
            ip = address.ToString();
            return true;
        }

        /// <summary>Every unicast address on this machine's interfaces, with its on-link prefix length.</summary>
        private static List<(IPAddress Address, int PrefixLength)> LocalAddresses() =>
            NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Select(unicast => (unicast.Address, unicast.PrefixLength))
                .ToList();

        /// <summary>
        /// Whether an address is one of <paramref name="local"/> or, for IPv6, on the same link as one.
        /// Devices on the home LAN hold public IPv6 addresses from the server's own prefix, and a scan
        /// from here reaches them without passing the router's inbound filter. A longer prefix than /64
        /// (a DHCPv6 address is reported as /128) still counts as the /64 it was given from.
        /// </summary>
        internal static bool IsOwnNetwork(IPAddress target, IEnumerable<(IPAddress Address, int PrefixLength)> local)
        {
            byte[] wanted = target.GetAddressBytes();
            foreach (var (address, prefixLength) in local)
            {
                byte[] own = address.GetAddressBytes(); // the bytes leave out the scope id
                if (own.Length != wanted.Length) continue;
                if (own.AsSpan().SequenceEqual(wanted)) return true;
                if (own.Length != 16) continue;
                int bits = prefixLength is > 0 and < 64 ? prefixLength : 64;
                int whole = bits / 8, rest = bits % 8;
                if (own.AsSpan(0, whole).SequenceEqual(wanted.AsSpan(0, whole))
                    && (rest == 0 || (own[whole] ^ wanted[whole]) >> (8 - rest) == 0)) return true;
            }
            return false;
        }

        internal static bool IsPublicAddress(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return IsPublicV4(b);
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return false;
            if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
            if ((b[0] & 0xFE) == 0xFC) return false; // fc00::/7, unique local
            if (b.Take(12).All(x => x == 0)) return false; // ::/96, IPv4-compatible and unspecified
            // 6to4 (2002::/16) and NAT64 (64:ff9b::/96) carry an IPv4 address; it must be public too.
            if (b[0] == 0x20 && b[1] == 0x02) return IsPublicV4(b.Skip(2).Take(4).ToArray());
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b.Skip(4).Take(8).All(x => x == 0))
                return IsPublicV4(b.Skip(12).ToArray());
            return true;
        }

        private static bool IsPublicV4(byte[] b) => !(
            b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // shared (CGNAT)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)
            || (b[0] == 198 && (b[1] == 18 || b[1] == 19)));

        /// <summary>
        /// A status set by hand also settles the score, or the next request undid it: scoring re-blocks
        /// any IP at or above the auto-block score (a success takes off only 0.1), so a released IP was
        /// blocked again on its very next request. Normal starts the score again from nothing; Watch and
        /// Tarpit keep it at most at the auto-watch score, so only new hostile requests can escalate them.
        /// Caller holds lock(rec).
        /// </summary>
        internal static void SettleScoreForManualStatus(IpRecord rec, IpThreatTracker.IpStatus status, IpThreatTracker tracker)
        {
            switch (status)
            {
                case IpThreatTracker.IpStatus.Normal:
                    rec.ThreatScore = 0;
                    break;
                case IpThreatTracker.IpStatus.Watch:
                case IpThreatTracker.IpStatus.Tarpit:
                    rec.ThreatScore = Math.Min(rec.ThreatScore, Math.Max(0, tracker.AutoWatchScore));
                    break;
            }
        }

        private static readonly TimeSpan BoundedReplyDeadline = TimeSpan.FromSeconds(12);

        /// <summary>Answers from a bounded read; a busy read pool or a read past the deadline is a 503 to retry, not a held slot.</summary>
        private static async Task ReplyBoundedAsync(KliveAPI.KliveAPI.UserRequest req, Func<CancellationToken, Task<string>> build)
        {
            using var deadline = new CancellationTokenSource(BoundedReplyDeadline);
            string json;
            try
            {
                json = await build(deadline.Token);
            }
            catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && deadline.IsCancellationRequested))
            {
                var headers = new NameValueCollection { ["Retry-After"] = "5", ["Cache-Control"] = "no-store" };
                await req.ReturnResponse("{\"error\":\"OmniDefence is busy; try again shortly.\"}", "application/json", headers, HttpStatusCode.ServiceUnavailable);
                return;
            }
            await req.ReturnResponse(json, "application/json");
        }

        /// <summary>Requests per profile since $since, from the utc_ts index.</summary>
        internal const string ProfilesSql = @"SELECT profile_id, profile_name,
                     COUNT(*) AS total_requests,
                     MAX(utc_ts) AS last_seen,
                     COUNT(DISTINCT ip) AS distinct_ips
              FROM requests INDEXED BY ix_requests_ts
              WHERE utc_ts >= $since AND profile_id IS NOT NULL
              GROUP BY profile_id, profile_name
              ORDER BY total_requests DESC
              LIMIT 500";
    }
}
