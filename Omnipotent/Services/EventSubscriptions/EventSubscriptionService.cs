using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Channels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;

namespace Omnipotent.Services.EventSubscriptions
{
    /// <summary>
    /// Outbound event subscriptions: a profile registers a URL and gets a signed HTTP POST when a
    /// platform event happens. This is the primitive Omnipotent lacked - Demiurge's hooks are
    /// inbound only and the one outbound push today is the WebSocket StewardEventBroadcaster,
    /// which a browser has to hold open (no persisted subscriber, no retry, no signature).
    ///
    /// Sources are existing in-process events, so no other service is edited:
    ///   * StewardEventLogStore.EventAppended  -> "steward.event"
    ///   * TimeManager.TaskDue                 -> "timemanager.taskdue"
    /// Delivery: one bounded channel and one writer loop per subscription (the
    /// StewardEventBroadcaster.cs:32-45 shape), an HMAC-SHA256 signature header over
    /// "&lt;timestamp&gt;.&lt;body&gt;", exponential backoff to a dead-letter, a bounded delivery log
    /// per subscription (50 entries), and no delivery at all to a disabled subscription.
    /// The URL rules (https only, no loopback/private/internal target, no redirects, re-checked at
    /// connect time) are in EventSubscriptionRules.TryValidateUrl / IsBlockedAddress.
    /// </summary>
    public sealed class EventSubscriptionService : OmniService
    {
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Include,
        };

        private sealed class Runtime
        {
            public EventSubscription Subscription = null!;
            public Channel<QueuedDelivery> Queue = null!;
            public BoundedDeliveryLog Log = new();
            public Task Loop = Task.CompletedTask;
        }

        private sealed class QueuedDelivery
        {
            public string Id { get; init; } = "";
            public string Kind { get; init; } = "";
            public DateTime OccurredAtUtc { get; init; }
            public string DataJson { get; init; } = "{}";
            /// <summary>Set when a dead-lettered delivery is re-enqueued by the retry route.</summary>
            public string? ReplayedBody { get; init; }
        }

        private readonly ConcurrentDictionary<string, Runtime> runtimes = new(StringComparer.Ordinal);
        private readonly object storeGate = new();
        private readonly string dataDirectory;
        private readonly string storePath;
        private readonly bool allowPrivateTargets;
        private readonly HttpClient http;
        private readonly CancellationTokenSource lifetime = new();

        private Omnipotent.Services.KliveAPI.KliveAPI? routeApi;
        private int routesRegistered;
        private Omnipotent.Services.Demiurge.StewardEventLogStore? attachedLog;
        private TimeManager? attachedTimeManager;

        /// <summary>Operator switch: when true (constructor flag only, never a request field) an
        /// http:// URL and a loopback/private target are accepted. Off by default - the URL is
        /// typed by any profile holding eventsubscriptions.subscriptions.manage.</summary>
        public bool AllowPrivateTargets => allowPrivateTargets;
        public int RoutesRegistered => routesRegistered;
        public string StorePath => storePath;
        public int SubscriptionCount => runtimes.Count;

        public EventSubscriptionService(Omnipotent.Services.KliveAPI.KliveAPI? api = null, string? dataDirectory = null,
            bool allowPrivateTargets = false)
        {
            name = "Event Subscriptions";
            threadAnteriority = ThreadAnteriority.Standard;
            this.allowPrivateTargets = allowPrivateTargets;
            routeApi = api;
            this.dataDirectory = string.IsNullOrWhiteSpace(dataDirectory)
                ? Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.SavedDataDirectory), "EventSubscriptions")
                : dataDirectory;
            storePath = Path.Combine(this.dataDirectory, "subscriptions.json");
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(10),
            };
        }

        protected override async void ServiceMain()
        {
            try
            {
                Directory.CreateDirectory(dataDirectory);
                LoadSubscriptions();
                ServiceQuitRequest += StopAll;
                await new EventSubscriptionRoutes(this).RegisterRoutes();
                AttachEventSources();
                await ServiceLog($"Event Subscriptions ready. {SubscriptionCount} subscription(s); " +
                                 $"https-only={!allowPrivateTargets}; store={storePath}.");
            }
            catch (Exception ex) { await ServiceLogError(ex, "Event Subscriptions service startup failed."); }
        }

        private void StopAll()
        {
            try { lifetime.Cancel(); } catch { }
            foreach (var rt in runtimes.Values)
            {
                try { rt.Queue.Writer.TryComplete(); } catch { }
            }
            try { if (attachedLog != null) attachedLog.EventAppended -= OnStewardEvent; } catch { }
            try { if (attachedTimeManager != null) attachedTimeManager.TaskDue -= OnTaskDue; } catch { }
            try { http.Dispose(); } catch { }
        }

        // ---- route registration (typed KliveAPI: fails loudly, names the route) ---------------

        private async Task<Omnipotent.Services.KliveAPI.KliveAPI> ResolveRouteApiAsync()
        {
            if (routeApi != null) return routeApi;
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (true)
            {
                var api = GetActiveServices().OfType<Omnipotent.Services.KliveAPI.KliveAPI>().FirstOrDefault();
                if (api != null) return routeApi = api;
                if (DateTime.UtcNow >= deadline)
                    throw new InvalidOperationException("KliveAPI did not become active within 90s; Event Subscriptions routes cannot register.");
                await Task.Delay(250);
            }
        }

        internal async Task RegisterRouteAsync(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, PermissionDef permission)
        {
            var api = await ResolveRouteApiAsync();
            try
            {
                await api.CreateRoute(path, handler, method, permission);
                Interlocked.Increment(ref routesRegistered);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Event Subscriptions: failed to register route {path}");
                throw;
            }
        }

        internal async Task RegisterBufferedRouteAsync(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, PermissionDef permission, long maxBodyBytes)
        {
            var api = await ResolveRouteApiAsync();
            try
            {
                await api.CreateBufferedRoute(path, handler, method, permission, maxBodyBytes);
                Interlocked.Increment(ref routesRegistered);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Event Subscriptions: failed to register route {path}");
                throw;
            }
        }

        // ---- the two initial event sources (existing events, no service edited) ----------------

        private void AttachEventSources()
        {
            var token = lifetime.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        // Demiurge opens its event log during its own startup, which may be after
                        // this service starts; the service is looked up by name (never blocks).
                        var demiurge = GetServiceByName("Demiurge") as Omnipotent.Services.Demiurge.Demiurge;
                        var log = demiurge?.EventLog;
                        if (log != null && !ReferenceEquals(attachedLog, log))
                        {
                            if (attachedLog != null) attachedLog.EventAppended -= OnStewardEvent;
                            log.EventAppended += OnStewardEvent;
                            attachedLog = log;
                            _ = ServiceLog("Event Subscriptions: attached to the Steward event log (steward.event).");
                        }
                        var timeManager = GetServiceByName("Time Management") as TimeManager;
                        if (timeManager != null && !ReferenceEquals(attachedTimeManager, timeManager))
                        {
                            if (attachedTimeManager != null) attachedTimeManager.TaskDue -= OnTaskDue;
                            timeManager.TaskDue += OnTaskDue;
                            attachedTimeManager = timeManager;
                            _ = ServiceLog("Event Subscriptions: attached to TimeManager due tasks (timemanager.taskdue).");
                        }
                    }
                    catch (Exception ex)
                    {
                        _ = ServiceLogError(ex, "Event Subscriptions: event source attach pass failed.");
                    }
                    try { await Task.Delay(TimeSpan.FromSeconds(5), token); } catch (OperationCanceledException) { return; }
                }
            }, token);
        }

        private void OnStewardEvent(Omnipotent.Services.Demiurge.StewardEvent e)
        {
            try
            {
                if (e == null || runtimes.IsEmpty) return;
                string text = e.Text ?? "";
                if (text.Length > 2048) text = text[..2048];
                var data = new JObject
                {
                    ["stewardId"] = e.StewardID ?? "",
                    ["sequence"] = e.Sequence,
                    ["eventId"] = e.EventID ?? "",
                    ["type"] = e.Type ?? "",
                    ["author"] = e.Author ?? "",
                    ["agentId"] = e.AgentID,
                    ["wakeId"] = e.WakeID,
                    ["toolName"] = e.ToolName,
                    ["text"] = text,
                    ["timestamp"] = e.Timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
                };
                Publish("steward.event", e.StewardID, e.Type, null, data.ToString(Formatting.None));
            }
            catch (Exception ex) { _ = ServiceLogError(ex, "Event Subscriptions: steward.event fan-out failed."); }
        }

        private void OnTaskDue(object? sender, TimeManager.ScheduledTask task)
        {
            try
            {
                if (task == null || runtimes.IsEmpty) return;
                var data = new JObject
                {
                    ["taskName"] = task.taskName ?? "",
                    ["agentName"] = task.agentName ?? "",
                    ["topic"] = task.topic ?? "",
                    ["reason"] = task.reason ?? "",
                    ["important"] = task.isImportant,
                    ["prefired"] = task.prefired,
                    ["dueUtc"] = task.dateTimeDue.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
                };
                Publish("timemanager.taskdue", null, null, task.agentName, data.ToString(Formatting.None));
            }
            catch (Exception ex) { _ = ServiceLogError(ex, "Event Subscriptions: timemanager.taskdue fan-out failed."); }
        }

        // ---- fan-out -------------------------------------------------------------------------

        /// <summary>Hands one event to every matching, enabled subscription. Never blocks: a full
        /// per-subscription channel drops the delivery and counts it.</summary>
        public void Publish(string kind, string? stewardId, string? stewardEventType, string? taskOwner, string dataJson)
        {
            if (runtimes.IsEmpty) return;
            var subject = new EventSubject
            {
                Kind = kind ?? "",
                StewardId = stewardId,
                StewardEventType = stewardEventType,
                TaskOwner = taskOwner,
            };
            DateTime now = DateTime.UtcNow;
            foreach (var rt in runtimes.Values)
            {
                if (!EventSubscriptionRules.Matches(rt.Subscription, subject)) continue;
                var queued = new QueuedDelivery
                {
                    Id = EventSubscriptionRules.NewId(),
                    Kind = subject.Kind,
                    OccurredAtUtc = now,
                    DataJson = string.IsNullOrWhiteSpace(dataJson) ? "{}" : dataJson,
                };
                if (!rt.Queue.Writer.TryWrite(queued)) rt.Subscription.Dropped++;
            }
        }

        // ---- subscription store ---------------------------------------------------------------

        private void LoadSubscriptions()
        {
            try
            {
                if (!File.Exists(storePath)) return;
                string text = File.ReadAllText(storePath);
                var list = JsonConvert.DeserializeObject<List<EventSubscription>>(text) ?? new();
                foreach (var sub in list)
                {
                    if (sub == null || string.IsNullOrWhiteSpace(sub.Id)) continue;
                    sub.Enabled = sub.Enabled && !EventSubscriptionRules.ShouldDisable(sub.ConsecutiveFailures);
                    Attach(sub);
                }
            }
            catch (Exception ex) { _ = ServiceLogError(ex, "Event Subscriptions: the subscription store could not be read."); }
        }

        private void SaveSubscriptions()
        {
            lock (storeGate)
            {
                try
                {
                    Directory.CreateDirectory(dataDirectory);
                    var list = runtimes.Values.Select(rt => rt.Subscription).ToList();
                    string json = JsonConvert.SerializeObject(list, Formatting.Indented);
                    File.WriteAllText(storePath, json, new UTF8Encoding(false));
                }
                catch (Exception ex) { _ = ServiceLogError(ex, "Event Subscriptions: the subscription store could not be written."); }
            }
        }

        private Runtime Attach(EventSubscription sub)
        {
            var queue = Channel.CreateBounded<QueuedDelivery>(new BoundedChannelOptions(128)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite,
            });
            var rt = new Runtime { Subscription = sub, Queue = queue };
            runtimes[sub.Id] = rt;
            var token = lifetime.Token;
            rt.Loop = Task.Run(() => DeliveryLoopAsync(rt, token), token);
            return rt;
        }

        public List<EventSubscription> ListSubscriptions()
        {
            var list = runtimes.Values.Select(rt => rt.Subscription).ToList();
            list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            return list;
        }

        public EventSubscription? FindSubscription(string? id) =>
            !string.IsNullOrWhiteSpace(id) && runtimes.TryGetValue(id!, out var rt) ? rt.Subscription : null;

        /// <summary>Adds and starts a subscription. <paramref name="generatedSecret"/> is true when
        /// the service minted the secret (the caller returns it once).</summary>
        public EventSubscription? AddSubscription(string url, List<string> events, string secret, bool generatedSecret,
            EventSubscriptionFilter filter, bool enabled, string? createdBy, out string? error)
        {
            error = null;
            if (runtimes.Count >= EventSubscriptionRules.MaxSubscriptions)
            {
                error = $"At most {EventSubscriptionRules.MaxSubscriptions} subscriptions are allowed.";
                return null;
            }
            if (!EventSubscriptionRules.TryValidateUrl(url, allowPrivateTargets, out string normalized, out error)) return null;
            var sub = new EventSubscription
            {
                Id = EventSubscriptionRules.NewId(),
                Url = normalized,
                Secret = secret,
                Events = events,
                Filter = filter,
                Enabled = enabled,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedBy = createdBy,
            };
            Attach(sub);
            SaveSubscriptions();
            _ = ServiceLog($"Event Subscriptions: created {sub.Id} -> {sub.Url} ({string.Join(",", sub.Events)}); secret {(generatedSecret ? "generated" : "supplied")}.");
            return sub;
        }

        public bool DeleteSubscription(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || !runtimes.TryRemove(id!, out var rt)) return false;
            try { rt.Queue.Writer.TryComplete(); } catch { }
            SaveSubscriptions();
            _ = ServiceLog($"Event Subscriptions: deleted {id}.");
            return true;
        }

        // ---- delivery ------------------------------------------------------------------------

        private async Task DeliveryLoopAsync(Runtime rt, CancellationToken token)
        {
            try
            {
                while (await rt.Queue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (rt.Queue.Reader.TryRead(out var queued))
                    {
                        // A disabled subscription receives nothing, including what was already queued.
                        if (!rt.Subscription.Enabled) continue;
                        await DeliverAsync(rt, queued, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _ = ServiceLogError(ex, $"Event Subscriptions: delivery loop for {rt.Subscription.Id} stopped."); }
        }

        private async Task DeliverAsync(Runtime rt, QueuedDelivery queued, CancellationToken token)
        {
            var sub = rt.Subscription;
            string body = queued.ReplayedBody ?? EventSubscriptionRules.BuildDeliveryBody(queued.Id, queued.Kind, queued.OccurredAtUtc,
                sub.Id, queued.DataJson);
            for (int attempt = 1; attempt <= EventSubscriptionRules.MaxAttempts; attempt++)
            {
                if (token.IsCancellationRequested || !sub.Enabled) return;
                var record = new EventDeliveryRecord
                {
                    Id = queued.Id,
                    SubscriptionId = sub.Id,
                    Event = queued.Kind,
                    Attempt = attempt,
                    AtUtc = DateTime.UtcNow,
                    Body = body,
                };
                (bool delivered, int? status, string? error) = await PostOnceAsync(sub, queued.Kind, queued.Id, body, token).ConfigureAwait(false);
                record.Ok = delivered;
                record.StatusCode = status;
                record.Error = error;
                record.DurationMs = (long)(DateTime.UtcNow - record.AtUtc).TotalMilliseconds;
                sub.LastDeliveryAtUtc = record.AtUtc;
                sub.LastStatus = delivered ? "ok" : "failed";
                if (delivered)
                {
                    sub.DeliveredOk++;
                    sub.ConsecutiveFailures = 0;
                    rt.Log.Add(record);
                    return;
                }
                sub.DeliveredFailed++;
                sub.ConsecutiveFailures++;
                if (EventSubscriptionRules.ShouldDisable(sub.ConsecutiveFailures))
                {
                    sub.Enabled = false;
                    record.Error = (record.Error ?? "delivery failed") +
                                   $" - disabled after {sub.ConsecutiveFailures} consecutive failed deliveries.";
                    SaveSubscriptions();
                    _ = ServiceLog($"Event Subscriptions: {sub.Id} disabled after {sub.ConsecutiveFailures} consecutive failed deliveries.");
                }
                TimeSpan delay = EventSubscriptionRules.BackoffDelay(attempt);
                if (delay <= TimeSpan.Zero)
                {
                    record.DeadLettered = true;
                    rt.Log.Add(record);
                    _ = ServiceLogError($"Event Subscriptions: delivery {queued.Id} to {sub.Id} dead-lettered after {attempt} attempts ({record.Error}).");
                    return;
                }
                rt.Log.Add(record);
                try { await Task.Delay(delay, token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }

        private async Task<(bool Ok, int? Status, string? Error)> PostOnceAsync(EventSubscription sub, string kind, string deliveryId,
            string body, CancellationToken token)
        {
            string? host = null;
            try
            {
                if (!EventSubscriptionRules.TryValidateUrl(sub.Url, allowPrivateTargets, out string normalized, out string? vex))
                    return (false, null, vex ?? "the subscription URL is not allowed.");
                var uri = new Uri(normalized);
                host = uri.Host;
                if (host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal)) host = host[1..^1];
                if (!allowPrivateTargets)
                {
                    // Re-checked at connect time, so a DNS record that flipped to a private address
                    // since the subscription was created cannot be reached.
                    if (!IPAddress.TryParse(host, out IPAddress? literal))
                    {
                        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
                        if (addresses.Length == 0) return (false, null, "the target host did not resolve.");
                        foreach (var address in addresses)
                            if (EventSubscriptionRules.IsBlockedAddress(address))
                                return (false, null, "the target host resolved to a loopback, private or internal address.");
                    }
                    else if (EventSubscriptionRules.IsBlockedAddress(literal))
                    {
                        return (false, null, "the target host is a loopback, private or internal address.");
                    }
                }
                string timestamp = EventSubscriptionRules.TimestampFor(DateTime.UtcNow);
                using var message = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                message.Headers.TryAddWithoutValidation("User-Agent", EventSubscriptionRules.UserAgent);
                message.Headers.TryAddWithoutValidation(EventSubscriptionRules.EventHeader, kind);
                message.Headers.TryAddWithoutValidation(EventSubscriptionRules.DeliveryHeader, deliveryId);
                message.Headers.TryAddWithoutValidation(EventSubscriptionRules.TimestampHeader, timestamp);
                message.Headers.TryAddWithoutValidation(EventSubscriptionRules.SignatureHeader,
                    EventSubscriptionRules.ComputeSignature(sub.Secret, timestamp, body));
                using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                bool ok = status >= 200 && status < 300;
                return (ok, status, ok ? null : $"target answered HTTP {status}.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return (false, null, "cancelled."); }
            catch (TaskCanceledException) { return (false, null, "the target did not answer within 10s."); }
            catch (HttpRequestException ex) { return (false, null, "request failed: " + (ex.InnerException?.Message ?? ex.Message)); }
            catch (Exception ex) { return (false, null, "request failed: " + ex.Message); }
        }

        // ---- delivery log / retry ------------------------------------------------------------

        public List<EventDeliveryRecord> ListDeliveries(string? subscriptionId, int limit)
        {
            if (limit <= 0) limit = 50;
            if (limit > 200) limit = 200;
            var all = new List<EventDeliveryRecord>();
            foreach (var rt in runtimes.Values)
            {
                if (!string.IsNullOrWhiteSpace(subscriptionId) && !string.Equals(rt.Subscription.Id, subscriptionId, StringComparison.Ordinal)) continue;
                all.AddRange(rt.Log.Snapshot());
            }
            all.Sort((a, b) => b.AtUtc.CompareTo(a.AtUtc));
            return all.Count > limit ? all.GetRange(0, limit) : all;
        }

        /// <summary>Re-enqueues one dead-lettered delivery. A subscription that disabled itself is
        /// re-enabled (consecutiveFailures reset) - a human asked for the retry.</summary>
        public (bool Found, bool Requeued, string Message) RetryDelivery(string? deliveryId)
        {
            if (string.IsNullOrWhiteSpace(deliveryId)) return (false, false, "A delivery id is required.");
            foreach (var rt in runtimes.Values)
            {
                var record = rt.Log.Latest(deliveryId);
                if (record == null) continue;
                if (record.Ok) return (true, false, "That delivery already succeeded.");
                if (!rt.Subscription.Enabled)
                {
                    rt.Subscription.Enabled = true;
                    rt.Subscription.ConsecutiveFailures = 0;
                    SaveSubscriptions();
                }
                bool queued = rt.Queue.Writer.TryWrite(new QueuedDelivery
                {
                    Id = record.Id,
                    Kind = record.Event,
                    OccurredAtUtc = record.AtUtc,
                    ReplayedBody = record.Body,
                });
                return (true, queued, queued ? "Delivery re-queued." : "That subscription's queue is full; try again shortly.");
            }
            return (false, false, "Delivery not found.");
        }

        /// <summary>Re-enqueues the newest dead-lettered delivery of every subscription that has
        /// one (or of one subscription), and re-enables any that disabled itself.</summary>
        public int RetryDeadLettered(string? subscriptionId)
        {
            int requeued = 0;
            foreach (var rt in runtimes.Values)
            {
                if (!string.IsNullOrWhiteSpace(subscriptionId) && !string.Equals(rt.Subscription.Id, subscriptionId, StringComparison.Ordinal)) continue;
                var dead = rt.Log.Snapshot().FirstOrDefault(r => r.DeadLettered && !r.Ok);
                if (dead == null) continue;
                if (!rt.Subscription.Enabled)
                {
                    rt.Subscription.Enabled = true;
                    rt.Subscription.ConsecutiveFailures = 0;
                    SaveSubscriptions();
                }
                if (rt.Queue.Writer.TryWrite(new QueuedDelivery
                {
                    Id = dead.Id,
                    Kind = dead.Event,
                    OccurredAtUtc = dead.AtUtc,
                    ReplayedBody = dead.Body,
                })) requeued++;
            }
            return requeued;
        }

        internal static string Json(object value) => JsonConvert.SerializeObject(value, JsonSettings);
    }
}
