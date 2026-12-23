using System.Collections.Specialized;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.KliveBot_Discord;
using OmniDefenceService = Omnipotent.Services.OmniDefence.OmniDefence;

namespace Omnipotent.Services.Tripwires
{
    public sealed class TripwireService : OmniService
    {
        private readonly TripwireGeoResolver geoResolver;
        private readonly ConcurrentDictionary<string, byte> dirtySummaries = new(StringComparer.Ordinal);
        // One writer behind the redirect: the visitor is answered from memory, the database catches up here.
        // A new queue each start: the last one was completed when the service stopped.
        private volatile Channel<PendingWrite> writes = CreateWriteQueue();
        private int queued;
        private int overviewDirty = 1;
        private volatile TripwireOverviewModel? overview;
        // Link index and overview loads are numbered as they start, so one that read before a change can't land after it.
        private long refreshTicket, linksApplied, overviewApplied;
        private readonly object refreshGate = new();
        // Per-address counts group every retained event, so a dirty 5 s tick reuses the last read for up to a minute.
        private readonly TripwireIpCountCache ipCounts;
        // A public link can be scripted: these budgets keep a flood out of the queue and the DMs.
        private readonly TripwireVisitBudget visitBudget = new();
        private readonly TripwireRateLimiter alertLimiter = new(limit: 60, window: TimeSpan.FromHours(1), maxKeys: 10_000);
        private readonly SemaphoreSlim enrichGate = new(8, 8);
        private int enrichPending;
        private const int MaxPendingEnrichments = 1_000;
        private volatile OmniDefenceService? defence;
        private byte[] visitorKey = Array.Empty<byte>();

        public TripwireStore Store { get; private set; } = null!;
        public TripwireLinkIndex Links { get; } = new();
        public TripwireHealth Health { get; } = new();

        public TripwireService()
        {
            name = "Tripwires";
            threadAnteriority = ThreadAnteriority.Standard;
            geoResolver = new TripwireGeoResolver(Health);
            ipCounts = new TripwireIpCountCache(ct => Store.GetIpCountsAsync(ct));
        }

        protected override async void ServiceMain()
        {
            try
            {
                var store = new TripwireStore();
                Store = store;
                await store.InitialiseAsync(cancellationToken.Token);
                var queue = CreateWriteQueue();
                writes = queue;
                var writer = Task.Run(() => WriterLoopAsync(queue, store, cancellationToken.Token));
                // The writer finishes what is already queued before this run's store is closed.
                ServiceQuitRequest += () =>
                {
                    queue.Writer.TryComplete();
                    _ = writer.ContinueWith(_ => store.Dispose(), TaskScheduler.Default);
                };
                visitorKey = LoadOrCreateVisitorKey();
                await ReloadLinksAsync(cancellationToken.Token);
                await new TripwireRoutes(this).RegisterRoutes();
                // Saved snapshots answer the page meanwhile; the background loop brings them up to date.
                foreach (string id in await Store.ListTripwireIdsAsync(cancellationToken.Token)) MarkSummaryDirty(id);
                _ = Task.Run(() => CleanupLoopAsync(cancellationToken.Token));
                _ = Task.Run(() => SummaryRefreshLoopAsync(cancellationToken.Token));
                await ResolveDefenceAsync();
                await ServiceLog($"Tripwires ready. DB={Store.DbPath}; {Links.Count} live links; public redirect route=/t.");
            }
            catch (Exception ex) { await ServiceLogError(ex, "Tripwire service startup failed."); }
        }

        private sealed record PendingWrite(
            TripwireCount Kind, TripwireRecord Tripwire, TripwireTarget Target, DateTimeOffset At,
            TripwireEvent? Event = null, string? IpForGeo = null, string? IpForNetwork = null,
            TripwireGeoResult? HeaderGeo = null, string? Agent = null);

        internal async Task HandlePublicTripAsync(Services.KliveAPI.KliveAPI.UserRequest req)
        {
            CacheDeps.MarkUncacheable("tripwire redirects must record every request");
            long started = Stopwatch.GetTimestamp();
            string token = (req.userParameters?.Get("key") ?? "").Trim();
            TripwireLink? link = null;
            if (token.Length is >= 16 and <= 128)
            {
                link = Links.Find(token);
                if (link == null && !Links.Loaded)
                {
                    var resolved = await Store.ResolveTokenAsync(token, cancellationToken.Token);
                    if (resolved.HasValue) link = new TripwireLink(resolved.Value.Tripwire, resolved.Value.Target);
                }
            }

            string ua = Limit(req.req.UserAgent, 2048) ?? "";
            bool isBot = TripwireUserAgent.IsBot(ua);
            var now = DateTimeOffset.UtcNow;
            var verdict = TripwireGate.Decide(link, isBot, now, link == null ? 0 : Links.Trips(link.Tripwire.Id));
            if (!verdict.Found)
            {
                Health.NotFound();
                await ReturnPageAsync(req, HttpStatusCode.NotFound, TripwirePages.NotFound());
                Health.Answered(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return;
            }

            var (tripwire, target) = link!;
            var settings = tripwire.Settings;
            string ip = OmniDefenceService.ExtractClientIp(req.req);
            // Over budget: the visitor is still sent on, but nothing is queued, looked up or alerted.
            string? spent = visitBudget.TryTake(tripwire.Id, ip, now);
            bool record = spent == null;
            if (!record)
            {
                Health.RateLimited();
                if (visitBudget.ShouldReport(tripwire.Id, now))
                    _ = ServiceLog($"Visits to tripwire {tripwire.Name} are being sent on without being recorded: its budget of {spent} is spent.");
            }
            // Two visitors racing for the last trip: the one that loses is a visit to a closed tripwire.
            else if (verdict.Count == TripwireCount.Trip && !Links.TryReserve(tripwire))
                verdict = verdict with { ClosedReason = "limit", Count = TripwireCount.Closed };

            if (record) switch (verdict.Count)
            {
                case TripwireCount.Preview:
                    Health.Preview();
                    Enqueue(new PendingWrite(TripwireCount.Preview, tripwire, target, now, Agent: TripwireGate.PreviewAgent(ua)));
                    break;
                case TripwireCount.Closed:
                    Health.ClosedVisit();
                    Enqueue(new PendingWrite(TripwireCount.Closed, tripwire, target, now));
                    break;
                case TripwireCount.Trip:
                    var write = BuildTrip(req, tripwire, target, ip, ua, isBot, now);
                    if (!Enqueue(write)) Links.Release(tripwire.Id);
                    break;
            }

            if (verdict.Closed && settings.ClosedBehaviour != TripwireSettings.ClosedRedirect)
                await ReturnPageAsync(req, HttpStatusCode.Gone, TripwirePages.Unavailable());
            else
                await ReturnRedirectAsync(req, target.DestinationUrl, settings.RedirectStatusCode);
            Health.Answered(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        private PendingWrite BuildTrip(Services.KliveAPI.KliveAPI.UserRequest req, TripwireRecord tripwire, TripwireTarget target,
            string? ip, string ua, bool isBot, DateTimeOffset now)
        {
            var settings = tripwire.Settings;
            bool dnt = IsDoNotTrack(req.req.Headers);
            bool restrictCollection = settings.HonourDoNotTrack && dnt;
            var device = TripwireUserAgent.Parse(ua);
            var headerGeo = !restrictCollection && settings.CaptureLocation
                ? geoResolver.FromHeaders(req.req.Headers, TripwireGeoResolver.IsTrustedProxy(req.req.RemoteEndPoint?.Address))
                : new TripwireGeoResult();
            var item = new TripwireEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                TripwireId = tripwire.Id,
                TargetId = target.Id,
                TargetLabel = target.Label,
                DestinationUrl = target.DestinationUrl,
                TrippedUtc = now,
                DoNotTrack = dnt,
                IsBot = isBot,
                VisitorHash = restrictCollection ? null : VisitorHash(ip, ua),
                IpAddress = !restrictCollection && settings.CaptureIpAddress ? Limit(ip, 64) : null,
                CountryCode = headerGeo.CountryCode,
                Country = headerGeo.Country,
                Region = headerGeo.Region,
                City = headerGeo.City,
                Latitude = headerGeo.Latitude,
                Longitude = headerGeo.Longitude,
                Timezone = headerGeo.Timezone,
                UserAgent = !restrictCollection && settings.CaptureUserAgent ? Limit(ua, 2048) : null,
                Browser = !restrictCollection && settings.CaptureDeviceDetails ? device.Browser : null,
                OperatingSystem = !restrictCollection && settings.CaptureDeviceDetails ? device.OperatingSystem : null,
                DeviceType = !restrictCollection && settings.CaptureDeviceDetails ? device.DeviceType : null,
                Referrer = !restrictCollection && settings.CaptureReferrer ? Limit(req.req.UrlReferrer?.ToString(), 2048) : null,
                Language = !restrictCollection && settings.CaptureLanguage ? Limit(req.req.Headers["Accept-Language"], 256) : null,
                QueryParametersJson = !restrictCollection && settings.CaptureQueryParameters ? CaptureQuery(req.userParameters) : null,
            };
            return new PendingWrite(TripwireCount.Trip, tripwire, target, now, item,
                IpForGeo: restrictCollection || !settings.CaptureLocation ? null : ip,
                IpForNetwork: restrictCollection ? null : ip,
                HeaderGeo: headerGeo);
        }

        private static Channel<PendingWrite> CreateWriteQueue() => Channel.CreateBounded<PendingWrite>(
            new BoundedChannelOptions(4_096) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

        private bool Enqueue(PendingWrite write)
        {
            var queue = writes;
            if (queue.Writer.TryWrite(write))
            {
                Interlocked.Increment(ref queued);
                return true;
            }
            Health.Dropped();
            _ = ServiceLogError(new InvalidOperationException("Tripwire write queue is full or stopping."),
                $"A {write.Kind} for {write.Tripwire.Name} was not recorded: {queue.Reader.Count} writes are waiting.", false);
            return false;
        }

        /// <summary>
        /// Runs until the queue is completed on stop and everything in it is written: a stop doesn't throw away the
        /// visits already answered. The service token only stops the lookups and alerts that follow a write.
        /// </summary>
        private async Task WriterLoopAsync(Channel<PendingWrite> queue, TripwireStore store, CancellationToken ct)
        {
            await foreach (var write in queue.Reader.ReadAllAsync())
            {
                Interlocked.Decrement(ref queued);
                try { await ApplyAsync(write, store, ct); }
                catch (Exception ex)
                {
                    if (write.Kind == TripwireCount.Trip) Links.Release(write.Tripwire.Id);
                    Health.RecordFailed(Limit(ex.Message, 300) ?? ex.GetType().Name);
                    _ = ServiceLogError(ex, $"Failed to persist a tripwire {write.Kind} for {write.Tripwire.Name}.", false);
                }
            }
        }

        private async Task ApplyAsync(PendingWrite write, TripwireStore store, CancellationToken ct)
        {
            string id = write.Tripwire.Id;
            switch (write.Kind)
            {
                case TripwireCount.Trip:
                    var recorded = await store.RecordEventAsync(write.Tripwire, write.Target, write.Event!,
                        write.Tripwire.Settings.DeduplicateWindowMinutes);
                    if (!recorded.Accepted)
                    {
                        Links.Release(id);
                        if (recorded.LimitReached)
                        {
                            Health.ClosedVisit();
                            await store.RecordClosedVisitAsync(id, write.At);
                            MarkSummaryDirty(id);
                        }
                        return;
                    }
                    Health.Recorded();
                    MarkSummaryDirty(id);
                    StartEnrichment(write, store, ct);
                    break;
                case TripwireCount.Closed:
                    await store.RecordClosedVisitAsync(id, write.At);
                    MarkSummaryDirty(id);
                    break;
                case TripwireCount.Preview:
                    await store.RecordPreviewAsync(id, write.At, write.Agent);
                    MarkSummaryDirty(id);
                    break;
            }
        }

        /// <summary>Geo lookup and alert for a recorded trip, a few at a time; past the backlog cap the trip stays as recorded.</summary>
        private void StartEnrichment(PendingWrite write, TripwireStore store, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return;
            if (Interlocked.Increment(ref enrichPending) > MaxPendingEnrichments)
            {
                Interlocked.Decrement(ref enrichPending);
                Health.RateLimited();
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await enrichGate.WaitAsync(ct);
                    try
                    {
                        await EnrichAndNotifyAsync(store, write.Tripwire, write.Target, write.Event!,
                            write.IpForGeo, write.IpForNetwork, write.HeaderGeo ?? new TripwireGeoResult(), ct);
                    }
                    finally { enrichGate.Release(); }
                }
                catch (OperationCanceledException) { }
                finally { Interlocked.Decrement(ref enrichPending); }
            });
        }

        internal int QueuedWrites => Math.Max(0, Volatile.Read(ref queued));

        private async Task EnrichAndNotifyAsync(
            TripwireStore store,
            TripwireRecord tripwire,
            TripwireTarget target,
            TripwireEvent item,
            string? ipForGeo,
            string? ipForNetwork,
            TripwireGeoResult headerGeo,
            CancellationToken ct)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(ipForGeo))
                {
                    var resolved = await geoResolver.ResolveAsync(ipForGeo, headerGeo, ct);
                    if (resolved.HasValue)
                    {
                        item.CountryCode = resolved.CountryCode; item.Country = resolved.Country;
                        item.Region = resolved.Region; item.City = resolved.City;
                        item.Latitude = resolved.Latitude; item.Longitude = resolved.Longitude;
                        item.Timezone = resolved.Timezone;
                        await store.UpdateGeoAsync(item.Id, resolved, ct);
                        MarkSummaryDirty(tripwire.Id);
                    }
                }

                if (!tripwire.Settings.DiscordNotifications) return;
                var network = await WaitForNetworkAsync(ipForNetwork, ct);
                if (tripwire.Settings.DiscordSkipKnownProfiles && !string.IsNullOrWhiteSpace(network?.Profile))
                {
                    Health.DiscordSkipped();
                    return;
                }
                var claimedAt = DateTimeOffset.UtcNow;
                var (claimed, previous) = await store.TryClaimDiscordNotificationAsync(
                    tripwire.Id, tripwire.Settings.NotificationCooldownSeconds, claimedAt, ct);
                if (!claimed) return;
                // Even with no cooldown, a scripted flood of one link can't turn into a flood of DMs.
                if (!alertLimiter.TryTake(tripwire.Id, claimedAt))
                {
                    Health.DiscordSkipped();
                    await store.RestoreDiscordClaimAsync(tripwire.Id, claimedAt, previous, ct);
                    await store.MarkNotificationAsync(item.Id, false, "Alert limit for this tripwire reached; not sent.", ct);
                    return;
                }

                try
                {
                    var services = await GetServicesByType<KliveBotDiscord>();
                    if (services == null || services.Length == 0) throw new InvalidOperationException("KliveBot Discord is not running.");
                    var bot = (KliveBotDiscord)services[0];
                    var message = await bot.SendMessageToKlives(BuildDiscordMessage(tripwire, target, item, network))
                        .WaitAsync(TimeSpan.FromSeconds(15), ct);
                    bool sent = message != null;
                    if (sent) Health.DiscordSent(); else Health.DiscordFailed("KliveBot returned no Discord message.");
                    // A failed send hands the cooldown back, so the next trip still alerts.
                    if (!sent) await store.RestoreDiscordClaimAsync(tripwire.Id, claimedAt, previous, ct);
                    await store.MarkNotificationAsync(item.Id, sent, sent ? null : "KliveBot returned no Discord message.", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    Health.DiscordFailed(Limit(ex.Message, 300) ?? ex.GetType().Name);
                    await store.RestoreDiscordClaimAsync(tripwire.Id, claimedAt, previous, ct);
                    await store.MarkNotificationAsync(item.Id, false, Limit(ex.Message, 500), ct);
                    _ = ServiceLogError(ex, $"Tripwire Discord notification failed for {tripwire.Name}.", false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _ = ServiceLogError(ex, $"Tripwire enrichment failed for {tripwire.Name}.", false); }
        }

        /// <summary>
        /// OmniDefence looks a new address up on the same request; give it a moment so the Discord message can say
        /// whether the visitor is on a VPN, a phone network or an address that has signed in to KM.
        /// </summary>
        private async Task<TripwireNetwork?> WaitForNetworkAsync(string? ip, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(ip)) return null;
            TripwireNetwork? network = LookupNetwork(ip);
            for (int i = 0; i < 4 && network != null && network.Hosting == null && network.Isp == null; i++)
            {
                await Task.Delay(500, ct);
                network = LookupNetwork(ip);
            }
            return network;
        }

        /// <summary>What OmniDefence's in-memory address book says about an IP; null when it has no record yet.</summary>
        internal TripwireNetwork? LookupNetwork(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return null;
            var records = defence?.Tracker;
            var rec = records?.Get(ip);
            if (rec == null) return null;
            lock (rec)
            {
                return new TripwireNetwork
                {
                    Isp = rec.Isp, Org = rec.Org, Asn = rec.AsName ?? rec.Asn,
                    Proxy = rec.IsProxy, Hosting = rec.IsHosting, Mobile = rec.IsMobile,
                    Classification = rec.Classification, Tags = rec.ClassTags,
                    Profile = rec.AssociatedProfileName, ProfileRank = rec.AssociatedProfileRank,
                    ProfileSeenUtc = rec.AssociatedProfileLastSeenUtc is long seen ? DateTimeOffset.FromUnixTimeSeconds(seen) : null,
                    DefenceStatus = rec.Status,
                };
            }
        }

        internal bool NetworkAvailable => defence?.Tracker != null;

        private async Task ResolveDefenceAsync()
        {
            if (defence != null) return;
            try { defence = (await GetServicesByType<OmniDefenceService>())?.FirstOrDefault() as OmniDefenceService; }
            catch { defence = null; }
        }

        internal async Task<bool> DiscordAvailableAsync()
        {
            try { return (await GetServicesByType<KliveBotDiscord>())?.Length > 0; }
            catch { return false; }
        }

        internal static DiscordMessageBuilder BuildDiscordMessage(TripwireRecord tripwire, TripwireTarget target, TripwireEvent item, TripwireNetwork? network)
        {
            var description = new StringBuilder();
            description.Append("**Link:** ").AppendLine(EscapeDiscord(target.Label));
            description.Append("**Time:** ").AppendLine($"<t:{item.TrippedUtc.ToUnixTimeSeconds()}:F>");
            string destination = target.DestinationUrl.Length > 1000 ? target.DestinationUrl[..997] + "…" : target.DestinationUrl;
            description.Append("**Destination:** ").AppendLine($"<{destination}>");
            if (!string.IsNullOrWhiteSpace(network?.Profile))
                description.Append("**Known address:** signed in to KM as ").AppendLine(EscapeDiscord(network!.Profile));
            if (item.DoNotTrack && tripwire.Settings.HonourDoNotTrack) description.AppendLine("**Privacy:** Do Not Track honoured; optional visitor details were not stored.");
            if (tripwire.Settings.DiscordIncludeSensitiveDetails)
            {
                if (!string.IsNullOrWhiteSpace(item.IpAddress)) description.Append("**IP:** `").Append(PlainDiscord(item.IpAddress)).AppendLine("`");
                string location = string.Join(", ", new[] { item.City, item.Region, item.Country ?? item.CountryCode }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (!string.IsNullOrWhiteSpace(location))
                {
                    description.Append("**Location:** ").Append(EscapeDiscord(location));
                    if (network?.Proxy == true) description.Append(" (VPN or proxy exit, not the person)");
                    description.AppendLine();
                }
                string? kind = NetworkKind(network);
                string? carrier = network?.Isp ?? network?.Org;
                if (kind != null || !string.IsNullOrWhiteSpace(carrier))
                    description.Append("**Network:** ").AppendLine(EscapeDiscord(string.Join(" · ", new[] { carrier, kind }.Where(x => !string.IsNullOrWhiteSpace(x)))));
                if (!string.IsNullOrWhiteSpace(item.DeviceType)) description.Append("**Device:** ").Append(EscapeDiscord(item.DeviceType))
                    .Append(" · ").Append(EscapeDiscord(item.OperatingSystem)).Append(" · ").AppendLine(EscapeDiscord(item.Browser));
                if (!string.IsNullOrWhiteSpace(item.Referrer)) description.Append("**Referrer:** ").AppendLine(EscapeDiscord(Limit(item.Referrer, 1000)));
            }
            description.Append("**Visit:** ").Append(item.IsUnique ? "Unique" : "Repeat");
            string body = description.ToString();
            if (body.Length > 3900) body = body[..3897] + "…";
            return KliveBotDiscord.MakeSimpleEmbed($"⚡ Tripwire tripped: {PlainDiscord(tripwire.Name)}", body, new DiscordColor(0xF5A623));
        }

        internal static string? NetworkKind(TripwireNetwork? network)
        {
            if (network == null) return null;
            if (network.Proxy == true) return "VPN or proxy";
            if (network.Hosting == true) return "datacenter";
            if (network.Mobile == true) return "mobile network";
            if (network.Hosting == false) return "home or office";
            return null;
        }

        private string? VisitorHash(string? ip, string? ua)
        {
            if (string.IsNullOrWhiteSpace(ip) && string.IsNullOrWhiteSpace(ua)) return null;
            using var hmac = new HMACSHA256(visitorKey);
            byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ip}\n{ua}"));
            return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
        }

        private static string? CaptureQuery(NameValueCollection? query)
        {
            if (query == null || query.Count == 0) return null;
            var values = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string? key in query.AllKeys)
            {
                if (string.IsNullOrWhiteSpace(key) || key.Equals("key", StringComparison.OrdinalIgnoreCase)) continue;
                if (values.Count >= 50) break;
                values[Limit(key, 128)!] = (query.GetValues(key) ?? Array.Empty<string>())
                    .Take(20).Select(value => Limit(value, 1024) ?? "").ToArray();
            }
            return values.Count == 0 ? null : JsonConvert.SerializeObject(values);
        }

        private static bool IsDoNotTrack(NameValueCollection headers)
            => headers["DNT"] == "1" || headers["Sec-GPC"] == "1";

        private static async Task ReturnRedirectAsync(Services.KliveAPI.KliveAPI.UserRequest req, string destination, int status)
        {
            var headers = new NameValueCollection
            {
                { "Location", destination }, { "Cache-Control", "no-store, no-cache, max-age=0" },
                { "Pragma", "no-cache" }, { "Referrer-Policy", "no-referrer" }, { "X-Robots-Tag", "noindex, nofollow" },
            };
            string safe = WebUtility.HtmlEncode(destination);
            string html = $"<!doctype html><meta charset=\"utf-8\"><meta name=\"robots\" content=\"noindex,nofollow\"><title>Redirecting…</title><p>Redirecting to <a href=\"{safe}\">{safe}</a>…</p>";
            await req.ReturnResponse(html, "text/html; charset=utf-8", headers, (HttpStatusCode)status);
        }

        private static async Task ReturnPageAsync(Services.KliveAPI.KliveAPI.UserRequest req, HttpStatusCode status, string html)
        {
            var headers = new NameValueCollection
            {
                { "Cache-Control", "no-store" }, { "X-Robots-Tag", "noindex, nofollow" }, { "Referrer-Policy", "no-referrer" },
            };
            await req.ReturnResponse(html, "text/html; charset=utf-8", headers, status);
        }

        private byte[] LoadOrCreateVisitorKey()
        {
            string path = OmniPaths.GetPath(OmniPaths.GlobalPaths.TripwireVisitorKeyFile);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
            {
                try
                {
                    byte[] existing = Convert.FromBase64String(File.ReadAllText(path).Trim());
                    if (existing.Length >= 32) return existing;
                }
                catch { }
            }
            byte[] key = RandomNumberGenerator.GetBytes(32);
            string temp = path + ".tmp";
            File.WriteAllText(temp, Convert.ToBase64String(key));
            File.Move(temp, path, true);
            return key;
        }

        private async Task CleanupLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Store.CleanupExpiredEventsAsync(ct);
                    foreach (string id in await Store.ListTripwireIdsAsync(ct)) MarkSummaryDirty(id);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { _ = ServiceLogError(ex, "Tripwire retention cleanup failed.", false); }
                try { await Task.Delay(TimeSpan.FromHours(6), ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        internal void MarkSummaryDirty(string tripwireId)
        {
            dirtySummaries[tripwireId] = 0;
            Interlocked.Exchange(ref overviewDirty, 1);
        }

        /// <summary>
        /// After a change from the page: the change's summary, the link index and the overview are rebuilt before
        /// the route answers, so the next read already shows it and the redirect already obeys it.
        /// </summary>
        internal async Task AfterChangeAsync(string? tripwireId, CancellationToken ct = default)
        {
            if (!string.IsNullOrWhiteSpace(tripwireId) && await Store.ExistsAsync(tripwireId, ct))
            {
                try { await Store.RefreshSummarySnapshotAsync(tripwireId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    MarkSummaryDirty(tripwireId);
                    _ = ServiceLogError(ex, $"Tripwire summary refresh failed for {tripwireId}.", false);
                }
            }
            await ReloadLinksAsync(ct);
            Interlocked.Exchange(ref overviewDirty, 1);
            // Before the overview takes its ticket, so no overview numbered after this one can be built from older counts.
            await ipCounts.GetAsync(refresh: true, ct);
            await RebuildOverviewAsync(ct);
        }

        /// <summary>Reloads the redirect's link index; a load that started before a newer one finished is dropped.</summary>
        private async Task ReloadLinksAsync(CancellationToken ct)
        {
            long ticket = Interlocked.Increment(ref refreshTicket);
            var tripwires = await Store.ListAsync(ct);
            lock (refreshGate)
            {
                if (ticket < linksApplied) return;
                linksApplied = ticket;
                Links.Load(tripwires);
            }
        }

        internal async Task<TripwireOverviewModel> GetOverviewAsync(CancellationToken ct = default)
            => overview ?? await RebuildOverviewAsync(ct);

        private async Task<TripwireOverviewModel> RebuildOverviewAsync(CancellationToken ct)
        {
            long ticket = Interlocked.Increment(ref refreshTicket);
            Interlocked.Exchange(ref overviewDirty, 0);
            var tripwires = await Store.ListAsync(ct);
            var summaries = new Dictionary<string, TripwireSummary>(StringComparer.Ordinal);
            foreach (var tripwire in tripwires)
            {
                var summary = await Store.GetSummarySnapshotAsync(tripwire.Id, ct) ?? await Store.GetSummaryAsync(tripwire.Id, ct);
                summaries[tripwire.Id] = summary;
            }
            var model = new TripwireOverviewModel
            {
                GeneratedUtc = DateTimeOffset.UtcNow,
                Tripwires = tripwires,
                Summaries = summaries,
                Recent = await Store.GetRecentEventsAsync(TripwireOverviewModel.RecentLimit, ct),
                IpCounts = await ipCounts.GetAsync(refresh: false, ct),
                DiscordAvailable = await DiscordAvailableAsync(),
            };
            lock (refreshGate)
            {
                if (ticket < overviewApplied) return overview ?? model;
                overviewApplied = ticket;
                overview = model;
            }
            return model;
        }

        /// <summary>
        /// The minute's refresh: every tripwire but the quiet ones, whose summary would come out the same. A quiet one
        /// that is tripped while the others are worked through is still taken in its turn.
        /// </summary>
        private async Task<IEnumerable<string>> StaleSummariesAsync(CancellationToken ct)
        {
            var all = await Store.ListTripwireIdsAsync(ct);
            try
            {
                var quiet = await Store.KeepQuietSummariesAsync(all.Where(id => !dirtySummaries.ContainsKey(id)).ToList(), ct);
                return all.Where(id => !quiet.Contains(id) || dirtySummaries.ContainsKey(id));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _ = ServiceLogError(ex, "Tripwire quiet summaries could not be kept; all are refreshed.", false);
                return all;
            }
        }

        private async Task SummaryRefreshLoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            DateTimeOffset nextFullRefresh = DateTimeOffset.UtcNow.AddMinutes(1);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try
                    {
                        bool full = DateTimeOffset.UtcNow >= nextFullRefresh;
                        if (full) nextFullRefresh = DateTimeOffset.UtcNow.AddMinutes(1);
                        IEnumerable<string> ids = full
                            ? await StaleSummariesAsync(ct)
                            : dirtySummaries.Keys.ToArray();
                        foreach (string id in ids)
                        {
                            // Remove before computing so a hit during the refresh remains queued.
                            dirtySummaries.TryRemove(id, out _);
                            try { await Store.RefreshSummarySnapshotAsync(id, ct); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                            catch (Exception ex)
                            {
                                MarkSummaryDirty(id);
                                _ = ServiceLogError(ex, $"Tripwire summary refresh failed for {id}.", false);
                            }
                        }
                        if (full)
                        {
                            // Expiry and limits are read from the index, and settings may have been changed elsewhere.
                            await ReloadLinksAsync(ct);
                            await ResolveDefenceAsync();
                            geoResolver.PruneCache();
                            var now = DateTimeOffset.UtcNow;
                            visitBudget.Prune(now); alertLimiter.Prune(now);
                            await ipCounts.GetAsync(refresh: true, ct);
                        }
                        if (full || Volatile.Read(ref overviewDirty) == 1) await RebuildOverviewAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex) { _ = ServiceLogError(ex, "Tripwire summary scheduler failed.", false); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        internal static bool TryNormalizeDestination(string? value, out string destination)
        {
            destination = (value ?? "").Trim();
            if (destination.Length is < 8 or > 4096 || !Uri.TryCreate(destination, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
            destination = uri.AbsoluteUri;
            return true;
        }

        /// <summary>
        /// Visitor text (location, referrer, device) is shown in Klives's DM: it is kept to one line and its markdown is
        /// escaped, so it can't add lines, masked links, mentions or formatting of its own.
        /// </summary>
        internal static string EscapeDiscord(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 8);
            foreach (char c in value)
            {
                if (char.IsControl(c) || c is '\u2028' or '\u2029') sb.Append(' ');
                else if (c == '`') sb.Append('\'');
                else if (c == '@') sb.Append("@\u200B");
                else if (c is '\\' or '*' or '_' or '~' or '|' or '[' or ']' or '(' or ')' or '<' or '>' or '#' or ':') sb.Append('\\').Append(c);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>For code spans and the embed title, where a backslash would show: one line, no backticks or mentions.</summary>
        private static string PlainDiscord(string? value)
            => new string((value ?? "").Select(c => char.IsControl(c) ? ' ' : c == '`' ? '\'' : c).ToArray())
                .Replace("@", "@\u200B", StringComparison.Ordinal);
        private static string? Limit(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, max)];
    }

    /// <summary>
    /// A fixed-window budget per key. Expired windows are pruned from the minute loop; when the key table is full of
    /// live windows a new key is refused rather than grown, so an address-rotating flood can't use it to eat memory.
    /// </summary>
    internal sealed class TripwireRateLimiter
    {
        private sealed class Window { public DateTimeOffset Start; public int Count; }
        private readonly ConcurrentDictionary<string, Window> windows = new(StringComparer.Ordinal);
        private readonly int limit;
        private readonly TimeSpan window;
        private readonly int maxKeys;
        private long lastPruneTicks;

        public TripwireRateLimiter(int limit, TimeSpan window, int maxKeys)
        {
            this.limit = limit;
            this.window = window;
            this.maxKeys = maxKeys;
        }

        public bool TryTake(string key, DateTimeOffset now)
        {
            if (!windows.TryGetValue(key, out var current))
            {
                if (windows.Count >= maxKeys)
                {
                    long last = Interlocked.Read(ref lastPruneTicks);
                    if (now.UtcTicks - last >= TimeSpan.TicksPerSecond * 5 && Interlocked.CompareExchange(ref lastPruneTicks, now.UtcTicks, last) == last)
                        Prune(now);
                    if (windows.Count >= maxKeys) return false;
                }
                current = windows.GetOrAdd(key, _ => new Window { Start = now });
            }
            lock (current)
            {
                if (now - current.Start >= window) { current.Start = now; current.Count = 0; }
                if (current.Count >= limit) return false;
                current.Count++;
                return true;
            }
        }

        /// <summary>Whether the key has budget left, without taking any or adding the key.</summary>
        public bool HasRoom(string key, DateTimeOffset now)
        {
            if (!windows.TryGetValue(key, out var current)) return true;
            lock (current) return now - current.Start >= window || current.Count < limit;
        }

        public void Prune(DateTimeOffset now)
        {
            foreach (var pair in windows)
            {
                bool expired;
                lock (pair.Value) expired = now - pair.Value.Start >= window;
                if (expired) windows.TryRemove(pair);
            }
        }

        /// <summary>IPv6 visitors are counted by /64, the block one subscriber can rotate through freely.</summary>
        public static string AddressKey(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out var address)) return "?";
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !address.IsIPv4MappedToIPv6)
                return Convert.ToHexString(address.GetAddressBytes(), 0, 8) + "/64";
            return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        }

        /// <summary>The wider block one network can send from: IPv6 /48, IPv4 /24.</summary>
        public static string NetworkKey(string? ip)
        {
            if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out var address)) return "?";
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !address.IsIPv4MappedToIPv6)
                return Convert.ToHexString(address.GetAddressBytes(), 0, 6) + "/48";
            return Convert.ToHexString((address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes(), 0, 3) + "/24";
        }
    }

    /// <summary>
    /// How many visits to one tripwire are recorded a minute: per address, per network and in all. The network budget
    /// is a fifth of the whole, so one network rotating through its addresses can't crowd out everyone else.
    /// </summary>
    internal sealed class TripwireVisitBudget
    {
        public const int PerAddress = 20, PerNetwork = 60, PerTripwire = 300;
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
        private readonly TripwireRateLimiter addresses = new(PerAddress, Window, maxKeys: 50_000);
        private readonly TripwireRateLimiter networks = new(PerNetwork, Window, maxKeys: 50_000);
        private readonly TripwireRateLimiter tripwires = new(PerTripwire, Window, maxKeys: 10_000);
        private readonly TripwireRateLimiter reports = new(1, Window, maxKeys: 10_000);

        /// <summary>Takes one visit; null when it may be recorded, otherwise the budget that refused it.</summary>
        public string? TryTake(string tripwireId, string? ip, DateTimeOffset now)
        {
            string network = tripwireId + "|" + TripwireRateLimiter.NetworkKey(ip);
            string networkSpent = $"{PerNetwork} visits a minute from one network";
            // Looked at before the address is counted: a spent network can't go on filling the address table.
            if (!networks.HasRoom(network, now)) return networkSpent;
            if (!addresses.TryTake(tripwireId + "|" + TripwireRateLimiter.AddressKey(ip), now)) return $"{PerAddress} visits a minute from one address";
            if (!networks.TryTake(network, now)) return networkSpent;
            return tripwires.TryTake(tripwireId, now) ? null : $"{PerTripwire} visits a minute in all";
        }

        /// <summary>True for the first refused visit to a tripwire in a minute, so a flood writes one log line and not thousands.</summary>
        public bool ShouldReport(string tripwireId, DateTimeOffset now) => reports.TryTake(tripwireId, now);

        public void Prune(DateTimeOffset now)
        {
            addresses.Prune(now); networks.Prune(now); tripwires.Prune(now); reports.Prune(now);
        }
    }

    /// <summary>
    /// The last read of the per-address counts. Reads are numbered as they start, so one that began before a change
    /// can't replace the counts read after it.
    /// </summary>
    internal sealed class TripwireIpCountCache
    {
        private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);
        private readonly Func<CancellationToken, Task<List<TripwireIpCount>>> read;
        private readonly object gate = new();
        private long started, applied;
        private List<TripwireIpCount>? counts;
        private DateTimeOffset readUtc;

        public TripwireIpCountCache(Func<CancellationToken, Task<List<TripwireIpCount>>> read) => this.read = read;

        public async Task<List<TripwireIpCount>> GetAsync(bool refresh, CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            long ticket;
            lock (gate)
            {
                if (!refresh && counts != null && now - readUtc < MaxAge) return counts;
                ticket = ++started;
            }
            var fresh = await read(ct);
            lock (gate)
            {
                if (ticket < applied) return counts!;
                applied = ticket;
                counts = fresh;
                readUtc = now;
                return fresh;
            }
        }
    }

    /// <summary>Everything the page's first screen needs, rebuilt in the background and answered from memory.</summary>
    internal sealed class TripwireOverviewModel
    {
        public const int RecentLimit = 60;
        public DateTimeOffset GeneratedUtc { get; init; }
        public List<TripwireRecord> Tripwires { get; init; } = new();
        public Dictionary<string, TripwireSummary> Summaries { get; init; } = new(StringComparer.Ordinal);
        public List<TripwireEvent> Recent { get; init; } = new();
        public List<TripwireIpCount> IpCounts { get; init; } = new();
        public bool DiscordAvailable { get; init; }
    }
}
