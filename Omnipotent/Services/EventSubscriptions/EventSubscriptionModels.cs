using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.EventSubscriptions
{
    /// <summary>One client-registered outbound subscription: "POST this URL when one of these
    /// event kinds happens". The secret is the HMAC-SHA256 key the receiver verifies with; it is
    /// stored here and never returned by a route.</summary>
    public sealed class EventSubscription
    {
        public string Id { get; set; } = "";
        public string Url { get; set; } = "";
        public string Secret { get; set; } = "";
        /// <summary>Event kinds subscribed to: an exact kind ("steward.event"), a trailing
        /// wildcard ("steward.*") or "*" for everything.</summary>
        public List<string> Events { get; set; } = new();
        public EventSubscriptionFilter Filter { get; set; } = new();
        public bool Enabled { get; set; } = true;
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime? LastDeliveryAtUtc { get; set; }
        public string? LastStatus { get; set; }
        public int ConsecutiveFailures { get; set; }
        public long DeliveredOk { get; set; }
        public long DeliveredFailed { get; set; }
        public long Dropped { get; set; }
        public string? CreatedBy { get; set; }
    }

    /// <summary>Optional narrowing inside a subscription. Every non-empty field must match the
    /// event subject or the event is not delivered.</summary>
    public sealed class EventSubscriptionFilter
    {
        public string? StewardId { get; set; }
        public string? StewardEventType { get; set; }
        public string? TaskOwner { get; set; }
    }

    /// <summary>What an event looks like to the matcher, independent of where it came from.</summary>
    public sealed class EventSubject
    {
        public string Kind { get; set; } = "";
        public string? StewardId { get; set; }
        public string? StewardEventType { get; set; }
        public string? TaskOwner { get; set; }
    }

    /// <summary>One delivery attempt, as it appears in the bounded per-subscription delivery log.</summary>
    public sealed class EventDeliveryRecord
    {
        public string Id { get; set; } = "";
        public string SubscriptionId { get; set; } = "";
        public string Event { get; set; } = "";
        public int Attempt { get; set; }
        public DateTime AtUtc { get; set; }
        public int? StatusCode { get; set; }
        public bool Ok { get; set; }
        public bool DeadLettered { get; set; }
        public string? Error { get; set; }
        public long DurationMs { get; set; }
        /// <summary>The exact JSON body that was (or is to be) POSTed. Kept so a dead-lettered
        /// delivery can be retried, and so a receiver can reproduce the signature. Not echo back
        /// by the list route.</summary>
        [JsonIgnore]
        public string Body { get; set; } = "";
    }

    /// <summary>
    /// Every rule of the Event Subscriptions service that can be decided without a socket, a
    /// clock or a database: URL safety (SSRF), the event-kind matcher, the HMAC signature, the
    /// retry schedule and the JSON body shape rules. The service, the routes and the contract
    /// tests all call these - one implementation, no copies.
    /// </summary>
    public static class EventSubscriptionRules
    {
        /// <summary>Attempts per delivery before it is dead-lettered (1 initial + 4 retries).</summary>
        public const int MaxAttempts = 5;
        /// <summary>Consecutive failed deliveries after which a subscription disables itself.</summary>
        public const int MaxConsecutiveFailuresBeforeDisable = 20;
        /// <summary>Delivery-log entries kept per subscription (oldest dropped first).</summary>
        public const int MaxDeliveryLogPerSubscription = 50;
        public const int MaxSubscriptions = 200;
        public const int MaxEventsPerSubscription = 16;
        public const int MinSecretLength = 32;
        public const int MaxSecretLength = 512;
        public const int MaxUrlLength = 2048;
        public const int MaxBodyBytes = 64 * 1024;
        /// <summary>Signature header name and the header that carries the unix timestamp.</summary>
        public const string SignatureHeader = "X-Omni-Signature";
        public const string TimestampHeader = "X-Omni-Timestamp";
        public const string EventHeader = "X-Omni-Event";
        public const string DeliveryHeader = "X-Omni-Delivery";
        public const string UserAgent = "Omnipotent-EventSubscriptions/1.0";

        /// <summary>Event kinds this build can emit. A subscription may name one of these, a
        /// trailing wildcard over them ("steward.*") or "*".</summary>
        /// <remarks>"timemanager.taskdue" is deliberately NOT listed: TimeManager.TaskBecameDue
        /// (TimeManager.cs:377) delivers a due task only to a handler whose owner equals
        /// task.agentName (IsOwner, TimeManager.cs:422-423), so this service - whose name is
        /// "Event Subscriptions" - never receives an ordinary task's due event. The kind comes
        /// back together with a subscribe-all hook in TimeManager (review F5.1, option a).</remarks>
        public static readonly string[] KnownEventKinds = { "steward.event" };

        private static readonly TimeSpan[] BackoffSchedule =
        {
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(10),
        };

        public static string NewId()
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(12);
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        public static string NewSecret()
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(32);
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        // ---- event-kind filter ---------------------------------------------------------------

        public static bool IsKnownEventKind(string? kind) =>
            !string.IsNullOrWhiteSpace(kind) && KnownEventKinds.Contains(kind.Trim(), StringComparer.OrdinalIgnoreCase);

        /// <summary>True when the subscription's event list covers this kind: "*" covers all; a
        /// trailing "*." / ".*" prefix covers the family ("steward.*"); otherwise exact, ignoring
        /// case.</summary>
        public static bool EventAllows(IEnumerable<string>? events, string? kind)
        {
            if (events == null || string.IsNullOrWhiteSpace(kind)) return false;
            string wanted = kind.Trim();
            foreach (string raw in events)
            {
                string pattern = (raw ?? "").Trim();
                if (pattern.Length == 0) continue;
                if (pattern == "*") return true;
                if (string.Equals(pattern, wanted, StringComparison.OrdinalIgnoreCase)) return true;
                if (pattern.EndsWith("*", StringComparison.Ordinal) && pattern.Length > 1)
                {
                    string prefix = pattern[..^1].TrimEnd('.');
                    if (prefix.Length > 0 && wanted.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        /// <summary>A published event is delivered to a subscription only when the subscription is
        /// enabled, its event list covers the kind, and every filter field it sets matches.</summary>
        public static bool Matches(EventSubscription? subscription, EventSubject? subject)
        {
            if (subscription == null || subject == null) return false;
            if (!subscription.Enabled) return false;
            if (!EventAllows(subscription.Events, subject.Kind)) return false;
            EventSubscriptionFilter? filter = subscription.Filter;
            if (filter == null) return true;
            if (!string.IsNullOrWhiteSpace(filter.StewardId)
                && !string.Equals(filter.StewardId.Trim(), subject.StewardId, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(filter.StewardEventType)
                && !string.Equals(filter.StewardEventType.Trim(), subject.StewardEventType, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(filter.TaskOwner)
                && !string.Equals(filter.TaskOwner.Trim(), subject.TaskOwner, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        // ---- retry schedule ------------------------------------------------------------------

        /// <summary>How long to wait after the given number of failed attempts. 0 when there is no
        /// next attempt (the delivery is dead-lettered at <see cref="MaxAttempts"/>).</summary>
        public static TimeSpan BackoffDelay(int failedAttempts)
        {
            if (failedAttempts <= 0) return TimeSpan.Zero;
            if (failedAttempts >= MaxAttempts) return TimeSpan.Zero;
            int index = Math.Min(failedAttempts - 1, BackoffSchedule.Length - 1);
            return BackoffSchedule[index];
        }

        public static bool ShouldDisable(int consecutiveFailures) =>
            consecutiveFailures >= MaxConsecutiveFailuresBeforeDisable;

        // ---- signature -----------------------------------------------------------------------

        public static string TimestampFor(DateTime utcNow) =>
            new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds()
                .ToString(CultureInfo.InvariantCulture);

        /// <summary>"sha256=" + lowercase hex HMAC-SHA256 over "<unix timestamp>.<body>". Signing
        /// the timestamp with the body lets the receiver reject a replayed delivery.</summary>
        public static string ComputeSignature(string? secret, string? timestamp, string? body)
        {
            byte[] key = Encoding.UTF8.GetBytes(secret ?? "");
            byte[] payload = Encoding.UTF8.GetBytes((timestamp ?? "") + "." + (body ?? ""));
            byte[] mac = HMACSHA256.HashData(key, payload);
            return "sha256=" + Convert.ToHexString(mac).ToLowerInvariant();
        }

        // ---- URL safety (SSRF) ---------------------------------------------------------------

        public static bool IsBlockedHostName(string? host)
        {
            string name = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (name.Length == 0) return true;
            if (name == "localhost" || name == "metadata" || name == "metadata.google.internal") return true;
            if (name.EndsWith(".localhost", StringComparison.Ordinal)) return true;
            if (name.EndsWith(".local", StringComparison.Ordinal)) return true;
            if (name.EndsWith(".internal", StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>Loopback, private, link-local, carrier-grade NAT, multicast and reserved
        /// addresses, IPv4-mapped IPv6 included.</summary>
        public static bool IsBlockedAddress(IPAddress? address)
        {
            if (address == null) return true;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                if (b[0] == 0) return true;                                   // 0.0.0.0/8
                if (b[0] == 10) return true;                                  // 10.0.0.0/8
                if (b[0] == 127) return true;                                 // 127.0.0.0/8
                if (b[0] == 169 && b[1] == 254) return true;                  // 169.254.0.0/16
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;     // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return true;                  // 192.168.0.0/16
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;    // 100.64.0.0/10
                if (b[0] >= 224) return true;                                 // multicast + reserved
                return false;
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any)) return true;
                byte[] b = address.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC) return true;                       // fc00::/7 unique local
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;       // fe80::/10 link-local
                if (b[0] == 0xFF) return true;                                // multicast
                return false;
            }
            return true;
        }

        /// <summary>
        /// Validates and normalises a subscription target URL. By default only https is allowed
        /// and no host that is, or names, a loopback/private/internal address is accepted. The
        /// operator can pass allowPrivateTargets=true, which permits http and private targets -
        /// never change that default: this URL is typed by any profile holding the manage key.
        /// </summary>
        public static bool TryValidateUrl(string? raw, bool allowPrivateTargets, out string normalized, out string? error)
        {
            normalized = "";
            error = null;
            string text = (raw ?? "").Trim();
            if (text.Length == 0) { error = "'url' is required."; return false; }
            if (text.Length > MaxUrlLength) { error = $"'url' must be at most {MaxUrlLength} characters."; return false; }
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
            {
                error = "'url' must be an absolute http or https URL.";
                return false;
            }
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            {
                error = "'url' must be an https URL.";
                return false;
            }
            string host = uri.Host;
            if (host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal))
                host = host[1..^1];
            if (string.IsNullOrWhiteSpace(host)) { error = "'url' must name a host."; return false; }
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                error = "'url' must not contain embedded credentials.";
                return false;
            }
            if (!allowPrivateTargets)
            {
                if (uri.Scheme != Uri.UriSchemeHttps)
                {
                    error = "'url' must be an https URL.";
                    return false;
                }
                if (IsBlockedHostName(host))
                {
                    error = "'url' must not point at a loopback, private or internal address.";
                    return false;
                }
                if (IPAddress.TryParse(host, out IPAddress? literal) && IsBlockedAddress(literal))
                {
                    error = "'url' must not point at a loopback, private or internal address.";
                    return false;
                }
            }
            normalized = uri.AbsoluteUri;
            return true;
        }

        // ---- body shape rules ----------------------------------------------------------------

        /// <summary>Parses a JSON body with DateParseHandling.None, so a string that happens to
        /// look like a timestamp stays a string instead of becoming a Date token. Returns true with
        /// body == null when the text is empty.</summary>
        public static bool TryParseBody(string? text, out JObject? body, out string? error)
        {
            body = null;
            error = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            try
            {
                using var reader = new JsonTextReader(new StringReader(text))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Decimal,
                };
                JToken token = JToken.ReadFrom(reader);
                // A body that holds more than one JSON value is not a body this route understands.
                if (reader.Read() && reader.TokenType != JsonToken.Comment)
                {
                    error = "The request body must be a single JSON object.";
                    return false;
                }
                if (token is not JObject obj)
                {
                    error = "The request body must be a JSON object.";
                    return false;
                }
                body = obj;
                return true;
            }
            catch (JsonException)
            {
                error = "The request body is not valid JSON.";
                return false;
            }
        }

        /// <summary>Reads one string field. Absent/null -> fallback (or error when required). Any
        /// other JSON type (object, array, number, boolean) is REJECTED naming the field, so a
        /// wrong-typed field answers 400 instead of a .NET cast error.</summary>
        public static bool TryReadText(JObject? body, string field, bool required, out string? value, out string? error)
        {
            value = null;
            error = null;
            JToken? token = body?[field];
            if (token == null || token.Type == JTokenType.Null)
            {
                if (required) { error = $"'{field}' is required."; return false; }
                return true;
            }
            if (token.Type != JTokenType.String)
            {
                error = $"'{field}' must be a string.";
                return false;
            }
            string text = token.Value<string>() ?? "";
            value = text.Trim();
            if (required && value.Length == 0) { error = $"'{field}' is required."; return false; }
            return true;
        }

        public static bool TryReadFlag(JObject? body, string field, bool fallback, out bool value, out string? error)
        {
            value = fallback;
            error = null;
            JToken? token = body?[field];
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type != JTokenType.Boolean)
            {
                error = $"'{field}' must be true or false.";
                return false;
            }
            value = token.Value<bool>();
            return true;
        }

        /// <summary>Reads the `events` field: a JSON array of kind strings, at least one, at most
        /// <see cref="MaxEventsPerSubscription"/>, each "*", a known kind or a "<family>.*"
        /// wildcard over a known kind. Duplicates are dropped. Anything else is rejected naming the
        /// field.</summary>
        public static bool TryNormalizeEvents(JObject? body, out List<string> events, out string? error)
        {
            events = new List<string>();
            error = null;
            JToken? token = body?["events"];
            if (token == null || token.Type == JTokenType.Null)
            {
                error = "'events' is required: a list of event kinds, or [\"*\"] for every kind.";
                return false;
            }
            if (token.Type == JTokenType.String)
            {
                token = new JArray(token.Value<string>() ?? "");
            }
            if (token.Type != JTokenType.Array)
            {
                error = "'events' must be a list of event kinds.";
                return false;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken element in (JArray)token)
            {
                if (element == null || element.Type != JTokenType.String)
                {
                    error = "'events' must be a list of event kinds.";
                    return false;
                }
                string kind = (element.Value<string>() ?? "").Trim();
                if (kind.Length == 0) { error = "'events' must be a list of event kinds."; return false; }
                if (!IsAcceptablePattern(kind))
                {
                    error = $"'events' contains an unknown event kind '{kind}'. Known kinds: {string.Join(", ", KnownEventKinds)}.";
                    return false;
                }
                if (seen.Add(kind)) events.Add(kind);
            }
            if (events.Count == 0)
            {
                error = "'events' must name at least one event kind.";
                return false;
            }
            if (events.Count > MaxEventsPerSubscription)
            {
                error = $"'events' may name at most {MaxEventsPerSubscription} event kinds.";
                return false;
            }
            return true;
        }

        /// <summary>"*", a known kind, or "<family>.*" where the family is the prefix of at least
        /// one known kind.</summary>
        public static bool IsAcceptablePattern(string? pattern)
        {
            string text = (pattern ?? "").Trim();
            if (text.Length == 0) return false;
            if (text == "*") return true;
            if (IsKnownEventKind(text)) return true;
            if (text.EndsWith("*", StringComparison.Ordinal) && text.Length > 1)
            {
                string prefix = text[..^1].TrimEnd('.');
                if (prefix.Length == 0) return true;
                return KnownEventKinds.Any(k => k.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase));
            }
            return false;
        }

        /// <summary>A supplied secret must be 32-512 printable ASCII characters. An omitted or
        /// empty secret mints a fresh 64-hex one, returned once in the create response.</summary>
        public static bool TryNormalizeSecret(string? raw, out string secret, out bool generated, out string? error)
        {
            secret = "";
            generated = false;
            error = null;
            if (raw == null)
            {
                secret = NewSecret();
                generated = true;
                return true;
            }
            string text = raw.Trim();
            if (text.Length == 0)
            {
                secret = NewSecret();
                generated = true;
                return true;
            }
            if (text.Length < MinSecretLength || text.Length > MaxSecretLength)
            {
                error = $"'secret' must be {MinSecretLength}-{MaxSecretLength} characters.";
                return false;
            }
            foreach (char c in text)
            {
                if (c < 0x20 || c > 0x7E) { error = "'secret' must be printable ASCII characters."; return false; }
            }
            secret = text;
            return true;
        }

        /// <summary>Reads the optional `secret` field: absent/null/empty mints a fresh one;
        /// anything that is not a string is rejected naming the field; a string must be 32-512
        /// printable ASCII characters.</summary>
        public static bool TryReadSecret(JObject? body, out string secret, out bool generated, out string? error)
        {
            secret = "";
            generated = false;
            error = null;
            JToken? token = body?["secret"];
            if (token == null || token.Type == JTokenType.Null)
            {
                secret = NewSecret();
                generated = true;
                return true;
            }
            if (token.Type != JTokenType.String)
            {
                error = "'secret' must be a string.";
                return false;
            }
            return TryNormalizeSecret(token.Value<string>(), out secret, out generated, out error);
        }

        public static bool TryNormalizeFilter(JObject? body, out EventSubscriptionFilter filter, out string? error)
        {
            filter = new EventSubscriptionFilter();
            error = null;
            JToken? token = body?["filter"];
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type != JTokenType.Object)
            {
                error = "'filter' must be an object like {\"stewardId\": \"...\"}.";
                return false;
            }
            var obj = (JObject)token;
            if (!TryReadText(obj, "stewardId", false, out string? stewardId, out error) ||
                !TryReadText(obj, "stewardEventType", false, out string? stewardEventType, out error) ||
                !TryReadText(obj, "taskOwner", false, out string? taskOwner, out error))
            {
                error = "'filter' " + (error ?? "is invalid.");
                return false;
            }
            filter.StewardId = string.IsNullOrWhiteSpace(stewardId) ? null : stewardId;
            filter.StewardEventType = string.IsNullOrWhiteSpace(stewardEventType) ? null : stewardEventType;
            filter.TaskOwner = string.IsNullOrWhiteSpace(taskOwner) ? null : taskOwner;
            return true;
        }

        /// <summary>The exact JSON body of one delivery: a stable envelope both the receiver and
        /// the signature use.</summary>
        public static string BuildDeliveryBody(string deliveryId, string eventKind, DateTime occurredAtUtc, string subscriptionId, string dataJson)
        {
            var envelope = new JObject
            {
                ["id"] = deliveryId,
                ["event"] = eventKind,
                ["occurredAtUtc"] = DateTime.SpecifyKind(occurredAtUtc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                ["subscriptionId"] = subscriptionId,
            };
            try { envelope["data"] = JToken.Parse(string.IsNullOrWhiteSpace(dataJson) ? "{}" : dataJson); }
            catch (JsonException) { envelope["data"] = new JObject { ["raw"] = dataJson ?? "" }; }
            return envelope.ToString(Formatting.None);
        }
    }

    /// <summary>A fixed-capacity, oldest-first-out list for one subscription's delivery log.</summary>
    public sealed class BoundedDeliveryLog
    {
        private readonly int capacity;
        private readonly List<EventDeliveryRecord> items = new();
        private readonly object gate = new();

        public BoundedDeliveryLog(int capacity = EventSubscriptionRules.MaxDeliveryLogPerSubscription)
        {
            this.capacity = capacity < 1 ? 1 : capacity;
        }

        public int Capacity => capacity;
        public int Count { get { lock (gate) return items.Count; } }

        /// <summary>Appends one attempt; when the log is full the oldest entry is dropped.</summary>
        public void Add(EventDeliveryRecord record)
        {
            if (record == null) return;
            lock (gate)
            {
                items.Add(record);
                while (items.Count > capacity) items.RemoveAt(0);
            }
        }

        /// <summary>Newest first, a copy: the caller can serialize it while the log keeps moving.</summary>
        public List<EventDeliveryRecord> Snapshot(int limit = int.MaxValue)
        {
            lock (gate)
            {
                var copy = new List<EventDeliveryRecord>(items);
                copy.Reverse();
                if (limit >= 0 && copy.Count > limit) copy.RemoveRange(limit, copy.Count - limit);
                return copy;
            }
        }

        /// <summary>The newest record for one delivery id (one delivery has one record per
        /// attempt), or null.</summary>
        public EventDeliveryRecord? Latest(string? deliveryId)
        {
            if (string.IsNullOrWhiteSpace(deliveryId)) return null;
            lock (gate)
            {
                for (int i = items.Count - 1; i >= 0; i--)
                    if (string.Equals(items[i].Id, deliveryId, StringComparison.Ordinal)) return items[i];
                return null;
            }
        }

        public void Clear()
        {
            lock (gate) items.Clear();
        }
    }
}
