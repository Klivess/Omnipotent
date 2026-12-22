using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using static Omnipotent.Profiles.KMProfileManager;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.Omniscience
{
#pragma warning disable CS4014
    /// <summary>
    /// HTTP API for the Omniscience dashboard. Routes are intentionally narrow + stable
    /// so the Nuxt frontend can pin to them. Reads use a fresh connection per call;
    /// writes go through the matching subsystem (Discord ingester / scheduler).
    /// </summary>
    public class OmniscienceRoutes
    {
        private readonly Omniscience service;

        // Concurrency gate for read-heavy SQLite routes. The Omniscience dashboard fires
        // ~6 parallel requests on page load; each does synchronous ExecuteReader work that
        // pins a thread-pool worker for the entire query duration. Without this cap, a
        // single slow query on a large dataset (notably /omniscience/persons) plus the
        // burst was enough to starve the thread pool, queueing up /ping responses and
        // tripping the KliveAPI watchdog. We deliberately allow only a handful in flight
        // at once; remaining requests park asynchronously on the semaphore (no thread
        // held) until a slot frees.
        // SQLite WAL readers scale across cores, so allow a few more in flight on
        // bigger boxes while still capping thread-pool exposure. Clamped so tiny
        // hosts keep the original 3 and large ones never run away.
        private static readonly int ReadGateSize = Math.Clamp(Environment.ProcessorCount / 2, 3, 8);
        private static readonly SemaphoreSlim ReadGate = new(initialCount: ReadGateSize, maxCount: ReadGateSize);

        // The warmer gets its own single slot rather than sharing ReadGate. Sharing it
        // meant background refreshes competed with live requests for the same scarce
        // slots — and because a warm sweep of every target takes longer than the sweep
        // interval on a large DB, the warmer was effectively resident, permanently
        // holding a slot it was supposed to be freeing up for readers.
        private static readonly SemaphoreSlim WarmGate = new(initialCount: 1, maxCount: 1);

        // Nothing here waits indefinitely. Unbounded waits are what turned a slow query
        // into a 100-minute request: the browser gave up after 8s, but the server kept
        // the handler queued and holding its slot, so abandoned work crowded out live
        // work and the queue could never drain. Every wait now has a deadline, and
        // exceeding it returns "try again" instead of joining the back of the queue.
        private static readonly TimeSpan GateWaitBudget = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan ColdBuildBudget = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan PersonsBuildBudget = TimeSpan.FromSeconds(20);

        /// <summary>Raised when a read cannot be served inside its deadline. Surfaces as 503.</summary>
        internal sealed class ReadBusyException : Exception
        {
            public ReadBusyException(string message) : base(message) { }
        }

        // ── Per-route TTL response cache ──
        // The Omniscience DB grows into the millions of rows. The dashboard routes do
        // unavoidable full-table aggregates (COUNT(*) FROM messages, GROUP BY
        // conversation_id, etc.) which SQLite has no shortcut for: every call is an
        // O(n) scan that competes with the IngestPipeline writer for disk I/O. Even
        // gated to 3-in-flight, the dashboard re-running the same scans on every page
        // load is what was still stalling KliveAPI. We cache the raw response payload
        // per (route, query-string) for a short TTL so back-to-back loads, the
        // built-in poll loops, and the parallel burst from refreshAll() collapse onto
        // a single underlying query. Cached hits return synchronously without taking
        // a ReadGate slot or a worker thread at all.
        //
        // Single-flight: when the cache is cold we deduplicate concurrent requesters
        // for the same key onto a single Task, so the parallel burst issues exactly
        // one DB scan per route instead of N.
        private sealed class CacheEntry
        {
            public string? Payload;
            public long ExpiresAtTicks;
            public Task<string>? InFlight;
            public long LastUsedTicks;
        }
        private static readonly ConcurrentDictionary<string, CacheEntry> ResponseCache = new();

        // Keys carry caller-supplied search text, so without a cap every distinct query kept its
        // payload for the life of the process.
        internal const int MaxCachedResponses = 200;
        internal static int CachedResponseCount => ResponseCache.Count;

        /// <summary>Drops the least recently used payloads once the cache is over its cap. Warm targets and running builds stay.</summary>
        private static void TrimCache()
        {
            if (ResponseCache.Count <= MaxCachedResponses) return;
            var oldest = ResponseCache
                .Where(kv => kv.Value.InFlight == null && !WarmTargets.ContainsKey(kv.Key))
                .Select(kv => (kv.Key, Used: Volatile.Read(ref kv.Value.LastUsedTicks)))
                .OrderBy(x => x.Used)
                .Take(ResponseCache.Count - MaxCachedResponses * 3 / 4)
                .ToList();
            foreach (var (key, _) in oldest) ResponseCache.TryRemove(key, out _);
        }

        // Cached routes the background warmer keeps perpetually fresh. Keyed so a
        // service restart re-registering a route replaces (not duplicates) its target.
        private sealed record WarmTarget(string Key, TimeSpan Ttl, Func<string> Build);
        private static readonly ConcurrentDictionary<string, WarmTarget> WarmTargets = new();
        internal static void RegisterWarmTarget(string key, TimeSpan ttl, Func<string> build)
            => WarmTargets[key] = new WarmTarget(key, ttl, build);

        /// <summary>
        /// Drops cached payloads whose key starts with <paramref name="prefix"/>.
        /// Called by mutation routes so the next dashboard read reflects the write
        /// immediately instead of waiting out the TTL (or serving a stale entry).
        /// </summary>
        internal static void InvalidateCachePrefix(string prefix)
        {
            foreach (var key in ResponseCache.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    ResponseCache.TryRemove(key, out _);
                }
            }
        }

        // Must be called under lock(entry). Starts the single-flight rebuild task on the
        // given gate — ReadGate for live requests, WarmGate for background refreshes.
        private static Task<string> StartBuild(CacheEntry entry, TimeSpan ttl, Func<string> buildPayload, SemaphoreSlim gate)
        {
            var task = Task.Run(async () =>
            {
                if (!await gate.WaitAsync(GateWaitBudget))
                {
                    lock (entry) { entry.InFlight = null; }
                    throw new ReadBusyException("Omniscience read gate saturated.");
                }
                try
                {
                    string payload = buildPayload();
                    lock (entry)
                    {
                        entry.Payload = payload;
                        entry.ExpiresAtTicks = DateTime.UtcNow.Add(ttl).Ticks;
                        entry.InFlight = null;
                    }
                    return payload;
                }
                catch
                {
                    lock (entry) { entry.InFlight = null; }
                    throw;
                }
                finally { gate.Release(); }
            });
            entry.InFlight = task;
            return task;
        }

        internal static async Task<string> GetOrComputeAsync(string cacheKey, TimeSpan ttl, Func<string> buildPayload)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            if (ResponseCache.TryGetValue(cacheKey, out var hit) && hit.Payload != null && hit.ExpiresAtTicks > nowTicks)
            {
                Volatile.Write(ref hit.LastUsedTicks, nowTicks);
                return hit.Payload;
            }
            if (hit == null) TrimCache();

            // Reserve / claim the in-flight slot under a per-entry lock to dedupe.
            var entry = ResponseCache.GetOrAdd(cacheKey, _ => new CacheEntry());
            Task<string> task;
            Volatile.Write(ref entry.LastUsedTicks, nowTicks);
            lock (entry)
            {
                if (entry.Payload != null && entry.ExpiresAtTicks > DateTime.UtcNow.Ticks)
                {
                    return entry.Payload;
                }
                task = entry.InFlight ?? StartBuild(entry, ttl, buildPayload, ReadGate);

                // Stale-while-revalidate: an expired entry still holds the last good
                // payload — serve it instantly and let the refresh land in the
                // background. Only a truly cold key (first request after startup,
                // before the warmer has filled it) ever waits on the DB scan.
                if (entry.Payload != null)
                {
                    return entry.Payload;
                }
            }

            // Cold key: bounded wait. The build is deliberately NOT cancelled on timeout —
            // it keeps running so the next caller finds a warm entry — but this caller
            // stops waiting, which is what prevents abandoned requests from piling up.
            Task finished = await Task.WhenAny(task, Task.Delay(ColdBuildBudget));
            if (finished != task)
            {
                throw new ReadBusyException("Omniscience read still building; retry shortly.");
            }
            return await task;
        }

        /// <summary>Warmer path: rebuild an expired/cold entry, never serving stale.</summary>
        private static async Task EnsureFreshAsync(WarmTarget target)
        {
            var entry = ResponseCache.GetOrAdd(target.Key, _ => new CacheEntry());
            Task<string> task;
            lock (entry)
            {
                if (entry.Payload != null && entry.ExpiresAtTicks > DateTime.UtcNow.Ticks) return;
                task = entry.InFlight ?? StartBuild(entry, target.Ttl, target.Build, WarmGate);
            }
            await task;
        }

        // Helper: gate a synchronous-DB route body, run the blocking work on a dedicated
        // worker thread (Task.Run), then write the response on the original async path.
        // Use this for routes where caching is not appropriate (per-id detail lookups);
        // use GetOrComputeAsync for list/aggregate routes that re-run the same query.
        // A builder returning null means there is no such row: 404.
        internal static async Task GatedRead(UserRequest req, Func<string?> buildPayload)
        {
            bool acquired;
            using (req.Trace?.Span("gate-wait"))
            {
                acquired = await ReadGate.WaitAsync(GateWaitBudget);
            }
            if (!acquired)
            {
                await RespondBusy(req);
                return;
            }

            string? payload;
            try
            {
                using (req.Trace?.Span("query"))
                {
                    payload = await Task.Run(buildPayload);
                }
            }
            finally
            {
                // Released before writing the response: holding a scarce read slot while
                // streaming bytes to a possibly-slow client wastes it on socket I/O.
                ReadGate.Release();
            }
            if (payload == null)
            {
                await req.ReturnResponse("not found", code: HttpStatusCode.NotFound);
                return;
            }
            await req.ReturnResponse(payload);
        }

        internal static async Task CachedRead(UserRequest req, string cacheKey, TimeSpan ttl, Func<string> buildPayload)
        {
            string payload;
            try
            {
                payload = await GetOrComputeAsync(cacheKey, ttl, buildPayload);
            }
            catch (ReadBusyException)
            {
                await RespondBusy(req);
                return;
            }
            await req.ReturnResponse(payload);
        }

        /// <summary>
        /// Tells the caller to come back rather than holding the connection open. A short
        /// Retry-After is honest here: the work that would have served this request is
        /// usually still running and will have populated the cache by then.
        /// </summary>
        internal static async Task RespondBusy(UserRequest req)
        {
            var headers = new System.Collections.Specialized.NameValueCollection { { "Retry-After", "2" } };
            await req.ReturnResponse(
                "{\"error\":\"busy\",\"detail\":\"Omniscience read is warming; retry shortly.\"}",
                "application/json", headers, HttpStatusCode.ServiceUnavailable);
        }

        public OmniscienceRoutes(Omniscience service) { this.service = service; }

        public async Task RegisterRoutes()
        {
            await RegisterSourceRoutes();
            await RegisterPersonRoutes();
            await RegisterConversationRoutes();
            await RegisterStatRoutes();
            await RegisterScheduleRoutes();
            StartCacheWarmer();
        }

        // ── Cache warmer ──
        // Without this, the FIRST dashboard load after bot startup (or after the
        // TTL has expired with no traffic in between) still has to wait for the
        // full O(n) scans on the messages table. With millions of rows that easily
        // exceeds the website's 8s AbortController timeout, so the browser cancels
        // the request before the response can return — exactly what was happening
        // in the network tab. We pro-actively rebuild every registered warm target
        // in the background so a real user request always hits a warm entry, and
        // the stale-while-revalidate read path means even an unwarmed key only
        // ever blocks the very first requester.
        private void StartCacheWarmer()
        {
            // Keys must mirror the keys constructed in the matching routes. /omniscience/persons
            // and /omniscience/conversations are no longer warmed: the page moved to
            // /omniscience/workspace/directory (persons is only its fallback on a 404), neither
            // route had a single call in the week to 13 Nov 2026, and the persons build read
            // every person with two identity subqueries each, every 45 s, for nobody. Both
            // routes still answer on demand through GetOrComputeAsync.
            RegisterWarmTarget("sources", TimeSpan.FromSeconds(15), BuildSourcesPayload);
            service.RouteSnapshots.Register("stats/overview", "stats-overview.json",
                TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), BuildOverviewPayload);
            RegisterWarmTarget("profile-targets", TimeSpan.FromSeconds(30), BuildProfileTargetsPayload);

            var ct = service.LifetimeToken; // a restart starts its own warmer
            _ = Task.Run(async () =>
            {
                // Tiny initial delay so we don't fight the rest of service start-up.
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch { }
                while (!ct.IsCancellationRequested)
                {
                    // Only rebuild targets that have actually expired. The old loop swept
                    // every target every pass; on a large DB one sweep outlasts the sweep
                    // interval, so the warmer ran continuously and its entries were always
                    // expired anyway — pure background load for no freshness gain.
                    long now = DateTime.UtcNow.Ticks;
                    foreach (var target in WarmTargets.Values)
                    {
                        bool due = !ResponseCache.TryGetValue(target.Key, out var entry)
                                   || entry.Payload == null
                                   || entry.ExpiresAtTicks <= now;
                        if (!due) continue;

                        try { await EnsureFreshAsync(target); }
                        catch { /* swallow — next tick will retry */ }
                    }
                    // Refresh interval slightly under the shortest TTL we warm (sources=15s)
                    // so the cache is always pre-populated before it can expire.
                    try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { break; }
                }
            });
        }

        // ── Sources ──
        private async Task RegisterSourceRoutes()
        {
            await service.CreateAPIRoute("/omniscience/sources", async req =>
            {
                try
                {
                    await CachedRead(req, "sources", TimeSpan.FromSeconds(15), BuildSourcesPayload);
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.SourcesView);

            await service.CreateAPIRoute("/omniscience/sources/add", async req =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent ?? "{}");
                    string platform = (string?)body?.platform ?? "discord";
                    string token = (string?)body?.token ?? "";
                    string label = (string?)body?.label ?? "";
                    if (string.IsNullOrWhiteSpace(token))
                    {
                        await req.ReturnResponse("token is required", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    if (!string.Equals(platform, "discord", StringComparison.OrdinalIgnoreCase))
                    {
                        await req.ReturnResponse("Only 'discord' is supported in this build.", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    var (ok, selfId, selfName, error) = await service.Discord.AddSourceAsync(token, label, CancellationToken.None);
                    if (!ok)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { ok = false, error }), code: HttpStatusCode.BadRequest);
                        return;
                    }
                    InvalidateCachePrefix("sources");
                    service.RouteSnapshots.MarkDirty("stats/overview");
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { ok = true, self_id = selfId, self_username = selfName }));
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Post, OmnisciencePerms.SourcesManage);

            await service.CreateAPIRoute("/omniscience/sources/remove", async req =>
            {
                try
                {
                    string sourceId = req.userParameters?["sourceId"] ?? "";
                    if (string.IsNullOrWhiteSpace(sourceId))
                    {
                        await req.ReturnResponse("sourceId required", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    await service.Discord.RemoveSourceAsync(sourceId);
                    InvalidateCachePrefix("sources");
                    service.RouteSnapshots.MarkDirty("stats/overview");
                    await req.ReturnResponse("{\"ok\":true}");
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Post, OmnisciencePerms.SourcesManage);

            await service.CreateAPIRoute("/omniscience/sources/backfill", async req =>
            {
                try
                {
                    string sourceId = req.userParameters?["sourceId"] ?? "";
                    if (string.IsNullOrWhiteSpace(sourceId))
                    {
                        await req.ReturnResponse("sourceId required", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    await service.Discord.RequestBackfillAsync(sourceId, CancellationToken.None);
                    await req.ReturnResponse("{\"ok\":true}");
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Post, OmnisciencePerms.SourcesManage);
        }

        // ── Persons ──
        private async Task RegisterPersonRoutes()
        {
            await service.CreateAPIRoute("/omniscience/persons", async req =>
            {
                try
                {
                    string? search = req.userParameters?["search"];
                    string? platform = req.userParameters?["platform"];
                    string? relatedTo = req.userParameters?["relatedTo"];
                    int.TryParse(req.userParameters?["limit"] ?? "100", out int limit);
                    if (limit <= 0 || limit > 500) limit = 100;
                    int.TryParse(req.userParameters?["offset"] ?? "0", out int offset);
                    if (offset < 0) offset = 0;

                    string cacheKey = $"persons|s={search}|p={platform}|r={relatedTo}|l={limit}|o={offset}";
                    await CachedRead(req, cacheKey, TimeSpan.FromSeconds(45),
                        () => BuildPersonsPayload(search, platform, relatedTo, limit, offset));
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.PersonsRead);

            await service.CreateAPIRoute("/omniscience/persons/get", async req =>
            {
                try
                {
                    string personId = req.userParameters?["personId"] ?? "";
                    if (string.IsNullOrWhiteSpace(personId))
                    {
                        await req.ReturnResponse("personId required", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    await GatedRead(req, () => BuildDossier(personId)?.ToString(Formatting.None));
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.PersonsRead);

            await service.CreateAPIRoute("/omniscience/persons/messages", async req =>
            {
                try
                {
                    string personId = req.userParameters?["personId"] ?? "";
                    int.TryParse(req.userParameters?["limit"] ?? "200", out int limit);
                    if (limit <= 0 || limit > 1000) limit = 200;
                    int.TryParse(req.userParameters?["offset"] ?? "0", out int offset);
                    if (offset < 0) offset = 0;

                    await GatedRead(req, () =>
                    {
                        using var conn = service.Db.Open();
                        var idents = Analytics.AnalyticHelpers.GetPersonIdentityIds(conn, personId);
                        if (idents.Count == 0) return "[]";
                        string inC = string.Join(",", idents.Select((_, i) => "$i" + i));
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = $@"SELECT m.message_id, m.conversation_id, m.sent_at, m.content, c.title, c.kind, c.guild_name
                        FROM messages m LEFT JOIN conversations c ON c.conversation_id = m.conversation_id
                        WHERE m.author_identity_id IN ({inC})
                        ORDER BY m.sent_at DESC LIMIT {limit} OFFSET {offset}";
                        int idx = 0; foreach (var i in idents) cmd.Parameters.AddWithValue("$i" + idx++, i);
                        using var r = cmd.ExecuteReader();
                        var arr = new JArray();
                        while (r.Read())
                        {
                            arr.Add(new JObject(
                                new JProperty("message_id", r.GetString(0)),
                                new JProperty("conversation_id", r.GetString(1)),
                                new JProperty("sent_at", r.GetInt64(2)),
                                new JProperty("content", r.IsDBNull(3) ? "" : r.GetString(3)),
                                new JProperty("conversation_title", r.IsDBNull(4) ? null : r.GetString(4)),
                                new JProperty("conversation_kind", r.IsDBNull(5) ? null : r.GetString(5)),
                                new JProperty("guild_name", r.IsDBNull(6) ? null : r.GetString(6))
                            ));
                        }
                        return arr.ToString(Formatting.None);
                    });
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.MessagesRead);

            await service.CreateAPIRoute("/omniscience/persons/recompute", async req =>
            {
                try
                {
                    string personId = req.userParameters?["personId"] ?? "";
                    if (string.IsNullOrWhiteSpace(personId))
                    {
                        await req.ReturnResponse("personId required", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    var started = await service.Scheduler.StartPersonRecomputeAsync(personId, CancellationToken.None);
                    if (!started.Accepted)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { ok = false, accepted = false, run_id = started.RunId, message = started.Message }), code: HttpStatusCode.Conflict);
                        return;
                    }
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { ok = true, accepted = true, run_id = started.RunId, message = started.Message }));
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Post, OmnisciencePerms.AnalysisRun);

            await service.CreateAPIRoute("/omniscience/persons/profile-targets", async req =>
            {
                try
                {
                    await CachedRead(req, "profile-targets", TimeSpan.FromSeconds(30), BuildProfileTargetsPayload);
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.PersonsRead);

            await service.CreateAPIRoute("/omniscience/persons/profile-targets/set", async req =>
            {
                try
                {
                    string personId = req.userParameters?["personId"] ?? "";
                    if (string.IsNullOrWhiteSpace(personId))
                    {
                        await req.ReturnResponse("personId required", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    bool enabled = !string.Equals(req.userParameters?["enabled"], "false", StringComparison.OrdinalIgnoreCase)
                        && req.userParameters?["enabled"] != "0";
                    await service.Scheduler.SetProfileTargetAsync(personId, enabled, CancellationToken.None);
                    InvalidateCachePrefix("profile-targets");
                    InvalidateCachePrefix("persons|");
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { ok = true, person_id = personId, enabled }));
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Post, OmnisciencePerms.SourcesManage);

            await service.CreateAPIRoute("/omniscience/persons/merge", async req =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent ?? "{}");
                    string keep = (string?)body?.keep_person_id ?? "";
                    string drop = (string?)body?.merge_person_id ?? "";
                    if (string.IsNullOrWhiteSpace(keep) || string.IsNullOrWhiteSpace(drop) || keep == drop)
                    {
                        await req.ReturnResponse("keep_person_id and merge_person_id required and distinct", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    string? refused;
                    await service.Db.WriteLock.WaitAsync();
                    try
                    {
                        using var conn = service.Db.Open();
                        using var tx = conn.BeginTransaction();
                        refused = MergePersons(conn, tx, keep, drop, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        if (refused == null) tx.Commit();
                    }
                    finally { service.Db.WriteLock.Release(); }
                    if (refused != null)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { ok = false, error = refused }), code: HttpStatusCode.Conflict);
                        return;
                    }
                    InvalidateCachePrefix("persons|");
                    InvalidateCachePrefix("profile-targets");
                    InvalidateCachePrefix("stats/overview");
                    service.RouteSnapshots.MarkDirty("stats/overview");
                    await req.ReturnResponse("{\"ok\":true}");
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Post, OmnisciencePerms.SourcesManage);
        }

        // ── Conversations ──
        private async Task RegisterConversationRoutes()
        {
            await service.CreateAPIRoute("/omniscience/conversations", async req =>
            {
                try
                {
                    int.TryParse(req.userParameters?["limit"] ?? "200", out int limit);
                    if (limit <= 0 || limit > 1000) limit = 200;
                    string? platform = req.userParameters?["platform"];
                    string? kind = req.userParameters?["kind"];

                    string cacheKey = $"conversations|p={platform}|k={kind}|l={limit}";
                    await CachedRead(req, cacheKey, TimeSpan.FromSeconds(45),
                        () => BuildConversationsPayload(platform, kind, limit));
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.MessagesRead);

            await service.CreateAPIRoute("/omniscience/conversations/messages", async req =>
            {
                try
                {
                    string convId = req.userParameters?["conversationId"] ?? "";
                    if (string.IsNullOrWhiteSpace(convId))
                    {
                        await req.ReturnResponse("conversationId required", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    int.TryParse(req.userParameters?["limit"] ?? "200", out int limit);
                    if (limit <= 0 || limit > 1000) limit = 200;
                    int.TryParse(req.userParameters?["offset"] ?? "0", out int offset);
                    if (offset < 0) offset = 0;

                    await GatedRead(req, () =>
                    {
                        using var conn = service.Db.Open();
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = @"SELECT m.message_id, m.sent_at, m.content, m.author_identity_id,
                            pi.platform_username, pi.display_name, pi.person_id
                        FROM messages m LEFT JOIN platform_identities pi ON pi.identity_id=m.author_identity_id
                        WHERE m.conversation_id=$c
                        ORDER BY m.sent_at DESC LIMIT $l OFFSET $o";
                        cmd.Parameters.AddWithValue("$c", convId);
                        cmd.Parameters.AddWithValue("$l", limit);
                        cmd.Parameters.AddWithValue("$o", offset);
                        using var r = cmd.ExecuteReader();
                        var arr = new JArray();
                        while (r.Read())
                        {
                            arr.Add(new JObject(
                                new JProperty("message_id", r.GetString(0)),
                                new JProperty("sent_at", r.GetInt64(1)),
                                new JProperty("content", r.IsDBNull(2) ? "" : r.GetString(2)),
                                new JProperty("author_identity_id", r.GetString(3)),
                                new JProperty("author_username", r.IsDBNull(4) ? null : r.GetString(4)),
                                new JProperty("author_display_name", r.IsDBNull(5) ? null : r.GetString(5)),
                                new JProperty("author_person_id", r.IsDBNull(6) ? null : r.GetString(6))
                            ));
                        }
                        return arr.ToString(Formatting.None);
                    });
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.MessagesRead);
        }

        // ── Stats ──
        private async Task RegisterStatRoutes()
        {
            await service.CreateAPIRoute("/omniscience/stats/overview", async req =>
            {
                try
                {
                    CacheDeps.MarkUncacheable("overview has an age-bounded background snapshot");
                    string? payload = service.RouteSnapshots.TryGet("stats/overview");
                    if (payload == null) await RespondBusy(req);
                    else await req.ReturnResponse(payload);
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.OverviewView);
        }

        // ── Schedule control ──
        private async Task RegisterScheduleRoutes()
        {
            await service.CreateAPIRoute("/omniscience/schedule/status", async req =>
            {
                try
                {
                    await req.ReturnResponse(service.Scheduler.BuildStatusJson().ToString(Formatting.None));
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Get, OmnisciencePerms.OverviewView);

            await service.CreateAPIRoute("/omniscience/schedule/run-now", async req =>
            {
                try
                {
                    // fire-and-forget; UI polls /schedule/status
                    _ = Task.Run(() => service.Scheduler.RunNowAsync(CancellationToken.None));
                    await req.ReturnResponse("{\"ok\":true}");
                }
                catch (Exception ex) { await Err(req, ex); }
            }, HttpMethod.Post, OmnisciencePerms.AnalysisRun);
        }

        // ── cached payload builders ──
        // These build raw JSON strings for cached routes and background snapshots.
        // Overview runs only in the snapshot worker; other cached routes may still
        // use the general cache warmer or build on a cold request.

        private string BuildSourcesPayload()
        {
            var rows = new List<JObject>();
            using var conn = service.Db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT source_id, platform, label, status, last_status_message, self_username, self_platform_user_id,
                                       added_at, last_full_sync_at, last_event_at FROM harvest_sources ORDER BY added_at DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows.Add(new JObject(
                    new JProperty("source_id", r.GetString(0)),
                    new JProperty("platform", r.GetString(1)),
                    new JProperty("label", r.IsDBNull(2) ? null : r.GetString(2)),
                    new JProperty("status", r.GetString(3)),
                    new JProperty("last_status_message", r.IsDBNull(4) ? null : r.GetString(4)),
                    new JProperty("self_username", r.IsDBNull(5) ? null : r.GetString(5)),
                    new JProperty("self_platform_user_id", r.IsDBNull(6) ? null : r.GetString(6)),
                    new JProperty("added_at", r.GetInt64(7)),
                    new JProperty("last_full_sync_at", r.IsDBNull(8) ? (long?)null : r.GetInt64(8)),
                    new JProperty("last_event_at", r.IsDBNull(9) ? (long?)null : r.GetInt64(9))
                ));
            }
            return new JArray(rows).ToString(Formatting.None);
        }

        private string BuildOverviewPayload()
        {
            using var conn = service.Db.Open();
            return BuildOverviewPayload(conn, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        /// <summary>
        /// The overview's counters. The snapshot rebuilds this every 30 s around the clock (the site read it
        /// 69 times in the week to 13 Nov 2026), and through 6285052 every rebuild walked a whole index of the
        /// 5.7M-row messages table for its total and read every row of persons twice. Messages are never
        /// deleted or moved between conversations, and every insert bumps conversation_message_counts in the
        /// same transaction, so once the one-off backfill has run their sum is the exact total; the person
        /// counts read idx_persons_live_tier, which only a query saying "tier >= ''" can use.
        /// </summary>
        internal static string BuildOverviewPayload(SqliteConnection conn, long nowMs)
        {
            long Scalar(string sql)
            {
                using var c = conn.CreateCommand();
                c.CommandText = sql;
                var v = c.ExecuteScalar();
                return v == null || v is DBNull ? 0L : Convert.ToInt64(v);
            }
            // Deduction-era counters are wrapped in try/scalar-0 because a pre-v8 db won't
            // have the tables (the helper returns 0 on any error via the catch below).
            long SafeScalar(string sql) { try { return Scalar(sql); } catch { return 0L; } }
            bool summariesReady = SafeScalar($"SELECT COUNT(*) FROM omniscience_meta WHERE key='{Analytics.ActivitySummaryStore.BackfillMetaKey}'") > 0;
            var obj = new JObject(
                new JProperty("persons", Scalar("SELECT COUNT(*) FROM persons p INDEXED BY idx_persons_live_tier WHERE p.tier >= '' AND p.merged_into_person_id IS NULL")),
                new JProperty("identities", Scalar("SELECT COUNT(*) FROM platform_identities")),
                new JProperty("conversations", Scalar("SELECT COUNT(*) FROM conversations")),
                new JProperty("messages", Scalar(summariesReady
                    ? "SELECT COALESCE(SUM(message_count),0) FROM conversation_message_counts"
                    : "SELECT COUNT(*) FROM messages")),
                new JProperty("attachments", Scalar("SELECT COUNT(*) FROM attachments")),
                new JProperty("sources", Scalar("SELECT COUNT(*) FROM harvest_sources")),
                new JProperty("personality_profiles", Scalar("SELECT COUNT(DISTINCT person_id) FROM personality_profiles")),
                new JProperty("tracked", SafeScalar("SELECT COUNT(*) FROM persons p INDEXED BY idx_persons_live_tier WHERE p.tier >= '' AND p.tier='tracked' AND p.merged_into_person_id IS NULL")),
                new JProperty("facts_active", SafeScalar("SELECT COUNT(*) FROM person_facts WHERE status='active'")),
                new JProperty("relationships", SafeScalar("SELECT COUNT(*) FROM entity_relationships WHERE status='active'")),
                new JProperty("radar_alerts_24h", SafeScalar($"SELECT COUNT(*) FROM radar_alerts WHERE occurred_at >= {nowMs - 86_400_000L}"))
            );
            return obj.ToString(Formatting.None);
        }

        private string BuildProfileTargetsPayload()
        {
            return service.Scheduler.GetProfileTargetsJson().ToString(Formatting.None);
        }

        /// <summary>Every person id named in this person's social graph and mention affinity, read once from their own two rows.</summary>
        private static HashSet<string> LoadRelatedPersonIds(SqliteConnection conn, string personId)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM person_statistics WHERE person_id=$p AND module_name IN ('social_graph','mention_affinity')";
            cmd.Parameters.AddWithValue("$p", personId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                try
                {
                    foreach (var id in JObject.Parse(r.GetString(0)).Descendants().OfType<JProperty>().Where(x => x.Name == "person_id"))
                        if (id.Value.Type == JTokenType.String) ids.Add((string)id.Value!);
                }
                catch (JsonException) { /* an unreadable payload relates to nobody */ }
            }
            return ids;
        }

        private string BuildPersonsPayload(string? search, string? platform, string? relatedTo, int limit, int offset)
        {
            using var conn = service.Db.Open();
            // A caller gives up after ColdBuildBudget but the build keeps its ReadGate slot, so the build has a
            // deadline of its own. Declared after conn: the registration ends before the connection is pooled again.
            using var deadline = new CancellationTokenSource(PersonsBuildBudget);
            using var stop = deadline.Token.Register(() => { if (conn.Handle is { } h) SQLitePCL.raw.sqlite3_interrupt(h); });
            return BuildPersonsPayload(conn, search, platform, relatedTo, limit, offset);
        }

        internal static string BuildPersonsPayload(SqliteConnection conn, string? search, string? platform, string? relatedTo, int limit, int offset)
        {
            var rows = new List<JObject>();
            using var cmd = conn.CreateCommand();
            var where = new List<string> { "p.merged_into_person_id IS NULL" };
            if (!string.IsNullOrWhiteSpace(search))
            {
                where.Add(@"(
                    p.display_name LIKE $s
                    OR EXISTS (SELECT 1 FROM platform_identities pi WHERE pi.person_id=p.person_id AND (pi.platform_username LIKE $s OR pi.display_name LIKE $s))
                    OR EXISTS (SELECT 1 FROM identity_alt_names an JOIN platform_identities pi ON pi.identity_id=an.identity_id WHERE pi.person_id=p.person_id AND an.alt_name LIKE $s)
                )");
                cmd.Parameters.AddWithValue("$s", "%" + search + "%");
            }
            if (!string.IsNullOrWhiteSpace(platform))
            {
                where.Add("EXISTS (SELECT 1 FROM platform_identities pi WHERE pi.person_id=p.person_id AND pi.platform=$pl)");
                cmd.Parameters.AddWithValue("$pl", platform);
            }
            if (!string.IsNullOrWhiteSpace(relatedTo))
            {
                where.Add("p.person_id IN (SELECT value FROM json_each($rel))");
                cmd.Parameters.AddWithValue("$rel", new JArray(LoadRelatedPersonIds(conn, relatedTo)).ToString(Formatting.None));
            }
            // tier + completeness (from the deduction_summary stat) power the directory's
            // badges; COALESCE keeps it working on a pre-v5/v8 database.
            cmd.CommandText = $@"SELECT p.person_id, p.display_name, p.created_at, p.updated_at,
                    COALESCE(mc.message_count, 0) AS msg_count,
                    (SELECT GROUP_CONCAT(platform || ':' || COALESCE(platform_username,''), '|') FROM platform_identities WHERE person_id=p.person_id) AS handles,
                    (SELECT json_group_array(json_object('platform', platform, 'username', platform_username, 'display_name', display_name)) FROM platform_identities WHERE person_id=p.person_id) AS idents_json,
                    EXISTS(SELECT 1 FROM person_profile_targets t WHERE t.person_id=p.person_id AND t.enabled=1) AS profile_targeted,
                    COALESCE(p.tier, 'archive') AS tier,
                    (SELECT ps.payload_json FROM person_statistics ps WHERE ps.person_id=p.person_id AND ps.module_name='deduction_summary') AS dedu
                FROM persons p
                LEFT JOIN person_message_counts mc ON mc.person_id = p.person_id
                WHERE {string.Join(" AND ", where)}
                ORDER BY msg_count DESC, mc.last_message_at DESC, p.updated_at DESC
                LIMIT {limit} OFFSET {offset}";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                JArray idents;
                try { idents = string.IsNullOrEmpty(r.IsDBNull(6) ? null : r.GetString(6)) ? new JArray() : JArray.Parse(r.GetString(6)); }
                catch { idents = new JArray(); }
                double? completeness = null;
                if (!r.IsDBNull(9))
                {
                    try { completeness = JObject.Parse(r.GetString(9)).Value<double?>("completeness_score"); } catch { }
                }
                rows.Add(new JObject(
                    new JProperty("person_id", r.GetString(0)),
                    new JProperty("display_name", r.IsDBNull(1) ? "" : r.GetString(1)),
                    new JProperty("created_at", r.GetInt64(2)),
                    new JProperty("updated_at", r.GetInt64(3)),
                    new JProperty("message_count", r.GetInt64(4)),
                    new JProperty("handles", r.IsDBNull(5) ? "" : r.GetString(5)),
                    new JProperty("identities", idents),
                    new JProperty("profile_targeted", r.GetInt32(7) != 0),
                    new JProperty("tier", r.IsDBNull(8) ? "archive" : r.GetString(8)),
                    new JProperty("completeness", completeness)
                ));
            }
            return new JArray(rows).ToString(Formatting.None);
        }

        private string BuildConversationsPayload(string? platform, string? kind, int limit)
        {
            using var conn = service.Db.Open();
            return BuildConversationsPayload(conn, platform, kind, limit);
        }

        internal static string BuildConversationsPayload(SqliteConnection conn, string? platform, string? kind, int limit)
        {
            using var cmd = conn.CreateCommand();
            var where = new List<string>();
            if (!string.IsNullOrWhiteSpace(platform)) { where.Add("c.platform=$pl"); cmd.Parameters.AddWithValue("$pl", platform); }
            if (!string.IsNullOrWhiteSpace(kind)) { where.Add("c.kind=$k"); cmd.Parameters.AddWithValue("$k", kind); }
            string whereSql = where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);
            cmd.CommandText = $@"SELECT c.conversation_id, c.platform, c.kind, c.guild_name, c.title, c.first_seen, c.last_seen,
                    COALESCE(mc.message_count, 0) AS msg_count
                FROM conversations c
                LEFT JOIN conversation_message_counts mc ON mc.conversation_id = c.conversation_id
                {whereSql}
                ORDER BY msg_count DESC, mc.last_message_at DESC, c.last_seen DESC LIMIT {limit}";
            using var r = cmd.ExecuteReader();
            var arr = new JArray();
            while (r.Read())
            {
                arr.Add(new JObject(
                    new JProperty("conversation_id", r.GetString(0)),
                    new JProperty("platform", r.GetString(1)),
                    new JProperty("kind", r.GetString(2)),
                    new JProperty("guild_name", r.IsDBNull(3) ? null : r.GetString(3)),
                    new JProperty("title", r.IsDBNull(4) ? null : r.GetString(4)),
                    new JProperty("first_seen", r.IsDBNull(5) ? (long?)null : r.GetInt64(5)),
                    new JProperty("last_seen", r.IsDBNull(6) ? (long?)null : r.GetInt64(6)),
                    new JProperty("message_count", r.GetInt64(7))
                ));
            }
            return arr.ToString(Formatting.None);
        }

        // ── helpers ──
        private JObject? BuildDossier(string personId)
        {
            using var conn = service.Db.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT person_id, display_name, notes, created_at, updated_at, tier FROM persons WHERE person_id=$p AND merged_into_person_id IS NULL";
                cmd.Parameters.AddWithValue("$p", personId);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return null;

                var personObj = new JObject(
                    new JProperty("person_id", r.GetString(0)),
                    new JProperty("display_name", r.IsDBNull(1) ? "" : r.GetString(1)),
                    new JProperty("notes", r.IsDBNull(2) ? null : r.GetString(2)),
                    new JProperty("created_at", r.GetInt64(3)),
                    new JProperty("updated_at", r.GetInt64(4)),
                    new JProperty("tier", r.IsDBNull(5) ? "archive" : r.GetString(5))
                );
                r.Close();

                // identities
                var idents = new JArray();
                using (var cmd2 = conn.CreateCommand())
                {
                    cmd2.CommandText = @"SELECT identity_id, platform, platform_user_id, platform_username, display_name, avatar_path, bio, first_seen, last_seen
                        FROM platform_identities WHERE person_id=$p OR person_id IN (SELECT person_id FROM persons WHERE merged_into_person_id=$p)";
                    cmd2.Parameters.AddWithValue("$p", personId);
                    using var ir = cmd2.ExecuteReader();
                    while (ir.Read())
                    {
                        idents.Add(new JObject(
                            new JProperty("identity_id", ir.GetString(0)),
                            new JProperty("platform", ir.GetString(1)),
                            new JProperty("platform_user_id", ir.GetString(2)),
                            new JProperty("platform_username", ir.IsDBNull(3) ? null : ir.GetString(3)),
                            new JProperty("display_name", ir.IsDBNull(4) ? null : ir.GetString(4)),
                            new JProperty("avatar_path", ir.IsDBNull(5) ? null : ir.GetString(5)),
                            new JProperty("bio", ir.IsDBNull(6) ? null : ir.GetString(6)),
                            new JProperty("first_seen", ir.IsDBNull(7) ? (long?)null : ir.GetInt64(7)),
                            new JProperty("last_seen", ir.IsDBNull(8) ? (long?)null : ir.GetInt64(8))
                        ));
                    }
                }
                personObj["identities"] = idents;
                personObj["profile_targeted"] = service.Scheduler.IsProfileTarget(personId);

                // analytics bundle
                var analytics = new JObject();
                using (var cmd3 = conn.CreateCommand())
                {
                    cmd3.CommandText = "SELECT module_name, module_version, computed_at, payload_json FROM person_statistics WHERE person_id=$p";
                    cmd3.Parameters.AddWithValue("$p", personId);
                    using var ar = cmd3.ExecuteReader();
                    while (ar.Read())
                    {
                        var name = ar.GetString(0);
                        JToken payload;
                        try { payload = JToken.Parse(ar.GetString(3)); } catch { payload = ar.GetString(3); }
                        analytics[name] = new JObject(
                            new JProperty("version", ar.GetInt32(1)),
                            new JProperty("computed_at", ar.GetInt64(2)),
                            new JProperty("payload", payload)
                        );
                    }
                }
                personObj["analytics"] = analytics;

                // latest profile
                using (var cmd4 = conn.CreateCommand())
                {
                    cmd4.CommandText = @"SELECT generated_at, model_used, profile_markdown, traits_json, biographical_markdown FROM personality_profiles
                        WHERE person_id=$p AND era IS NULL ORDER BY generated_at DESC LIMIT 1";
                    cmd4.Parameters.AddWithValue("$p", personId);
                    using var pr = cmd4.ExecuteReader();
                    if (pr.Read())
                    {
                        JToken traits;
                        try { traits = JToken.Parse(pr.GetString(3)); } catch { traits = pr.IsDBNull(3) ? "" : pr.GetString(3); }
                        personObj["personality_profile"] = new JObject(
                            new JProperty("generated_at", pr.GetInt64(0)),
                            new JProperty("model", pr.IsDBNull(1) ? null : pr.GetString(1)),
                            new JProperty("narrative_markdown", pr.IsDBNull(2) ? "" : pr.GetString(2)),
                            new JProperty("traits", traits),
                            new JProperty("biographical_markdown", pr.IsDBNull(4) ? null : pr.GetString(4))
                        );
                    }
                    else
                    {
                        personObj["personality_profile"] = null;
                    }
                }

                // alt-names (nicknames, divergent global names) for the dossier
                using (var cmdAn = conn.CreateCommand())
                {
                    cmdAn.CommandText = @"SELECT DISTINCT an.alt_name, an.source
                        FROM identity_alt_names an
                        JOIN platform_identities pi ON pi.identity_id = an.identity_id
                        WHERE pi.person_id=$p OR pi.person_id IN (SELECT person_id FROM persons WHERE merged_into_person_id=$p)
                        ORDER BY an.last_seen DESC LIMIT 30";
                    cmdAn.Parameters.AddWithValue("$p", personId);
                    var arr = new JArray();
                    try
                    {
                        using var ar = cmdAn.ExecuteReader();
                        while (ar.Read())
                        {
                            arr.Add(new JObject(
                                new JProperty("alt_name", ar.GetString(0)),
                                new JProperty("source", ar.IsDBNull(1) ? null : ar.GetString(1))
                            ));
                        }
                    }
                    catch { /* table may not exist on very old databases */ }
                    personObj["alt_names"] = arr;
                }

                personObj["message_count"] = CountMessages(conn, personId);

                return personObj;
            }
        }

        /// <summary>
        /// The person's message total from the summaries every ingest keeps exact. Counting their rows in
        /// messages took as long as their history is long; that stays only until the one-off backfill has run.
        /// </summary>
        internal static long CountMessages(SqliteConnection conn, string personId)
        {
            using var ready = conn.CreateCommand();
            ready.CommandText = "SELECT 1 FROM omniscience_meta WHERE key=$k";
            ready.Parameters.AddWithValue("$k", Analytics.ActivitySummaryStore.BackfillMetaKey);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = ready.ExecuteScalar() != null
                ? @"SELECT COALESCE(SUM(message_count),0) FROM person_message_counts
                    WHERE person_id=$p OR person_id IN (SELECT person_id FROM persons WHERE merged_into_person_id=$p)"
                : @"SELECT COUNT(*) FROM messages m
                    JOIN platform_identities pi ON pi.identity_id=m.author_identity_id
                    WHERE pi.person_id=$p OR pi.person_id IN (SELECT person_id FROM persons WHERE merged_into_person_id=$p)";
            cmd.Parameters.AddWithValue("$p", personId);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        /// <summary>
        /// Moves <paramref name="drop"/> into <paramref name="keep"/> inside the caller's write transaction.
        /// Returns why it was refused, or null when merged. Both must be live people: merging into someone who
        /// is already merged away left the two pointing at each other, and every read hides merged people.
        /// </summary>
        internal static string? MergePersons(SqliteConnection conn, SqliteTransaction tx, string keep, string drop, long now)
        {
            if (keep == drop) return "A person cannot be merged into themselves.";
            bool? Merged(string id)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT merged_into_person_id IS NOT NULL FROM persons WHERE person_id=$p";
                cmd.Parameters.AddWithValue("$p", id);
                return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) != 0 : null;
            }
            switch (Merged(keep))
            {
                case null: return "The person to keep does not exist.";
                case true: return "The person to keep has already been merged into someone else. Reload and merge into that person.";
            }
            switch (Merged(drop))
            {
                case null: return "The person to merge does not exist.";
                case true: return "The person to merge has already been merged into someone else.";
            }

            void Exec(string sql)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$keep", keep);
                cmd.Parameters.AddWithValue("$drop", drop);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.ExecuteNonQuery();
            }
            Exec("UPDATE platform_identities SET person_id=$keep WHERE person_id=$drop");
            // People merged into drop earlier follow it: reads resolve one step only.
            Exec("UPDATE persons SET merged_into_person_id=$keep, updated_at=$now WHERE person_id=$drop OR merged_into_person_id=$drop");
            // Drop old person_statistics for the deprecated id (we'll recompute on the kept id).
            Exec("DELETE FROM person_statistics WHERE person_id=$drop");
            Analytics.ActivitySummaryStore.RebuildPerson(conn, tx, keep, now);
            Analytics.ActivitySummaryStore.RebuildPerson(conn, tx, drop, now);
            return null;
        }

        private static async Task Err(UserRequest req, Exception ex)
        {
            await req.ReturnResponse(JsonConvert.SerializeObject(new ErrorInformation(ex)),
                code: HttpStatusCode.InternalServerError);
        }
    }
#pragma warning restore CS4014
}
