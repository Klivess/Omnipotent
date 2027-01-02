using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.EventSubscriptions;

namespace Omnipotent.Tests.EventSubscriptions
{
    /// <summary>
    /// Contract facts for the Event Subscriptions service
    /// (Omnipotent/Services/EventSubscriptions/EventSubscriptionModels.cs, EventSubscriptionRules).
    ///
    /// A subscription is a URL Omnipotent will POST to, typed by a profile that holds
    /// eventsubscriptions.subscriptions.manage - so the URL rules (https only; never a loopback,
    /// private or internal target; no embedded credentials; no redirects), the event-kind matcher,
    /// the HMAC-SHA256 signature, the retry schedule and the bounded delivery log are all decided
    /// in pure code and pinned here. No network, no database, no service instance: every fact calls
    /// the same rule the service and the routes call.
    /// </summary>
    public class EventSubscriptionContractTests
    {
        private static readonly bool AllowPrivate = false;

        // ---- URLs: what is refused (SSRF) -----------------------------------------------------

        [Theory]
        [InlineData("http://example.com/hook")]                 // plain http
        [InlineData("ftp://example.com/hook")]                 // not http at all
        [InlineData("file:///etc/passwd")]
        [InlineData("/relative/path")]
        [InlineData("")]
        [InlineData("   ")]
        public void AUrlThatIsNotHttpsOrNotAbsolute_IsRefused(string url)
        {
            Assert.False(EventSubscriptionRules.TryValidateUrl(url, AllowPrivate, out string normalized, out string? error));
            Assert.Equal("", normalized);
            Assert.NotNull(error);
        }

        [Theory]
        [InlineData("https://localhost/hook")]
        [InlineData("https://127.0.0.1/hook")]
        [InlineData("https://127.1.2.3:8080/hook")]
        [InlineData("https://10.0.0.5/hook")]
        [InlineData("https://172.16.4.4/hook")]
        [InlineData("https://192.168.1.20/hook")]
        [InlineData("https://169.254.169.254/latest/meta-data")]
        [InlineData("https://[::1]/hook")]
        [InlineData("https://[fe80::1]/hook")]
        [InlineData("https://[::ffff:127.0.0.1]/hook")]
        [InlineData("https://metadata.google.internal/computeMetadata/v1")]
        [InlineData("https://printer.local/hook")]
        [InlineData("https://box.internal/hook")]
        [InlineData("https://api.localhost/hook")]
        public void AUrlPointingAtLoopbackPrivateOrInternal_IsRefused(string url)
        {
            Assert.False(EventSubscriptionRules.TryValidateUrl(url, AllowPrivate, out _, out string? error));
            Assert.Contains("loopback", error);
        }

        [Fact]
        public void AUrlWithEmbeddedCredentials_IsRefused()
        {
            Assert.False(EventSubscriptionRules.TryValidateUrl("https://user:pass@example.com/hook", AllowPrivate, out _, out string? error));
            Assert.Contains("credentials", error);
        }

        [Fact]
        public void AUrlLongerThanTheLimit_IsRefused()
        {
            string url = "https://example.com/" + new string('a', EventSubscriptionRules.MaxUrlLength);
            Assert.False(EventSubscriptionRules.TryValidateUrl(url, AllowPrivate, out _, out _));
        }

        // ---- URLs: what is accepted, and normalisation -----------------------------------------

        [Fact]
        public void APublicHttpsUrl_IsAcceptedAndNormalised()
        {
            Assert.True(EventSubscriptionRules.TryValidateUrl("https://example.com/hook", AllowPrivate, out string normalized, out string? error));
            Assert.Null(error);
            Assert.Equal("https://example.com/hook", normalized);
        }

        [Fact]
        public void TheQueryStringAndPortOfAnAcceptedUrl_SurviveNormalisation()
        {
            Assert.True(EventSubscriptionRules.TryValidateUrl("https://example.com:8443/hook?token=abc", AllowPrivate, out string normalized, out _));
            Assert.Equal("https://example.com:8443/hook?token=abc", normalized);
        }

        [Fact]
        public void APrivateTarget_IsAcceptedOnlyWhenTheOperatorAllowsIt()
        {
            Assert.False(EventSubscriptionRules.TryValidateUrl("http://127.0.0.1:8080/hook", allowPrivateTargets: false, out _, out _));
            Assert.True(EventSubscriptionRules.TryValidateUrl("http://127.0.0.1:8080/hook", allowPrivateTargets: true, out string normalized, out _));
            Assert.Equal("http://127.0.0.1:8080/hook", normalized);
        }

        // ---- the address block list, directly ------------------------------------------------

        [Theory]
        [InlineData("127.0.0.1", true)]
        [InlineData("10.1.2.3", true)]
        [InlineData("172.31.0.1", true)]
        [InlineData("172.32.0.1", false)]
        [InlineData("192.168.0.1", true)]
        [InlineData("169.254.1.1", true)]
        [InlineData("100.64.0.1", true)]
        [InlineData("0.0.0.0", true)]
        [InlineData("8.8.8.8", false)]
        [InlineData("93.184.216.34", false)]
        public void IsBlockedAddress_ClassifiesIPv4(string address, bool blocked)
        {
            Assert.Equal(blocked, EventSubscriptionRules.IsBlockedAddress(IPAddress.Parse(address)));
        }

        [Theory]
        [InlineData("::1", true)]
        [InlineData("::", true)]
        [InlineData("fc00::1", true)]
        [InlineData("fd12:3456::1", true)]
        [InlineData("fe80::abcd", true)]
        [InlineData("::ffff:10.0.0.1", true)]
        [InlineData("2606:2800:220:1:248:1893:25c8:1946", false)]
        public void IsBlockedAddress_ClassifiesIPv6(string address, bool blocked)
        {
            Assert.Equal(blocked, EventSubscriptionRules.IsBlockedAddress(IPAddress.Parse(address)));
        }

        [Fact]
        public void ANullAddress_IsBlocked()
        {
            Assert.True(EventSubscriptionRules.IsBlockedAddress(null));
        }

        // ---- the event-kind matcher ----------------------------------------------------------

        [Fact]
        public void AnExactEventKindMatches()
        {
            Assert.True(EventSubscriptionRules.EventAllows(new[] { "steward.event" }, "steward.event"));
            Assert.False(EventSubscriptionRules.EventAllows(new[] { "steward.event" }, "other.event"));
        }

        [Fact]
        public void AWildcardCoversEverything()
        {
            Assert.True(EventSubscriptionRules.EventAllows(new[] { "*" }, "steward.event"));
            Assert.True(EventSubscriptionRules.EventAllows(new[] { "*" }, "other.event"));
        }

        [Fact]
        public void AFamilyWildcardCoversItsPrefixOnly()
        {
            Assert.True(EventSubscriptionRules.EventAllows(new[] { "steward.*" }, "steward.event"));
            Assert.False(EventSubscriptionRules.EventAllows(new[] { "steward.*" }, "other.event"));
        }

        [Fact]
        public void MatchingIgnoresCase_AndAnEmptyEventListMatchesNothing()
        {
            Assert.True(EventSubscriptionRules.EventAllows(new[] { "STEWARD.EVENT" }, "steward.event"));
            Assert.False(EventSubscriptionRules.EventAllows(new string[0], "steward.event"));
            Assert.False(EventSubscriptionRules.EventAllows(null, "steward.event"));
        }

        // ---- the disabled-subscription rule --------------------------------------------------

        private static EventSubscription Sub(bool enabled) => new()
        {
            Id = EventSubscriptionRules.NewId(),
            Url = "https://example.com/hook",
            Secret = EventSubscriptionRules.NewSecret(),
            Events = new List<string> { "steward.event" },
            Enabled = enabled,
        };

        private static EventSubject Event(string kind = "steward.event", string? stewardId = null, string? eventType = null, string? taskOwner = null)
            => new() { Kind = kind, StewardId = stewardId, StewardEventType = eventType, TaskOwner = taskOwner };

        [Fact]
        public void ADisabledSubscription_ReceivesNothing()
        {
            Assert.False(EventSubscriptionRules.Matches(Sub(enabled: false), Event()));
            Assert.True(EventSubscriptionRules.Matches(Sub(enabled: true), Event()));
        }

        [Fact]
        public void AFilterNarrowsByStewardIdEventTypeAndTaskOwner()
        {
            var sub = Sub(enabled: true);
            sub.Filter = new EventSubscriptionFilter { StewardId = "steward-1" };
            Assert.True(EventSubscriptionRules.Matches(sub, Event(stewardId: "steward-1")));
            Assert.False(EventSubscriptionRules.Matches(sub, Event(stewardId: "steward-2")));
            Assert.False(EventSubscriptionRules.Matches(sub, Event(stewardId: null)));

            var byType = Sub(enabled: true);
            byType.Filter = new EventSubscriptionFilter { StewardEventType = "agent-message" };
            Assert.True(EventSubscriptionRules.Matches(byType, Event(eventType: "agent-message")));
            Assert.False(EventSubscriptionRules.Matches(byType, Event(eventType: "wake")));

            var byOwner = Sub(enabled: true);
            byOwner.Events = new List<string> { "other.event" };
            byOwner.Filter = new EventSubscriptionFilter { TaskOwner = "OmniTrader" };
            Assert.True(EventSubscriptionRules.Matches(byOwner, Event("other.event", taskOwner: "OmniTrader")));
            Assert.False(EventSubscriptionRules.Matches(byOwner, Event("other.event", taskOwner: "KliveRAG")));
        }

        [Fact]
        public void AnEmptyFilterMatchesEverythingOfThatKind()
        {
            var sub = Sub(enabled: true);
            sub.Filter = new EventSubscriptionFilter();
            Assert.True(EventSubscriptionRules.Matches(sub, Event(stewardId: "anything")));
        }

        [Fact]
        public void TheKindMustStillMatchWhenAFilterIsSet()
        {
            var sub = Sub(enabled: true);
            sub.Filter = new EventSubscriptionFilter { StewardId = "steward-1" };
            Assert.False(EventSubscriptionRules.Matches(sub, Event(kind: "other.event", stewardId: "steward-1")));
        }

        // ---- the signature -------------------------------------------------------------------

        [Fact]
        public void TheSignatureIsSha256PrefixedLowercaseHex_AndIsDeterministic()
        {
            string secret = new('s', 32);
            string body = "{\"id\":\"abc\",\"event\":\"steward.event\"}";
            string first = EventSubscriptionRules.ComputeSignature(secret, "1700000000", body);
            string second = EventSubscriptionRules.ComputeSignature(secret, "1700000000", body);
            Assert.StartsWith("sha256=", first);
            Assert.Equal(64, first.Length - "sha256=".Length);
            Assert.Equal(first, second);
            Assert.Equal(first.ToLowerInvariant(), first);
        }

        [Fact]
        public void TheSignatureIsKnownGood_HMAC_SHA256_over_timestamp_dot_body()
        {
            // RFC 4231 test case 1 key/data adapted to our "<timestamp>.<body>" layout:
            // key = 20 bytes of 0x0b, message = "0." + "what do ya want for nothing?" is NOT used;
            // instead this is the literal HMAC-SHA256 of the concatenation, computed independently:
            //   key   = 32 x 's'
            //   input = "1700000000." + "{\"event\":\"steward.event\"}"
            string secret = new('s', 32);
            string body = "{\"event\":\"steward.event\"}";
            string expected = IndependentHmac(secret, "1700000000." + body);
            Assert.Equal(expected, EventSubscriptionRules.ComputeSignature(secret, "1700000000", body));
        }

        private static string IndependentHmac(string key, string message)
        {
            using var h = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(key));
            return "sha256=" + Convert.ToHexString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(message))).ToLowerInvariant();
        }

        [Fact]
        public void ChangingTheTimestampOrTheBodyOrTheSecret_ChangesTheSignature()
        {
            string secret = new('a', 40);
            string body = "{\"event\":\"steward.event\"}";
            string baseline = EventSubscriptionRules.ComputeSignature(secret, "1700000000", body);
            Assert.NotEqual(baseline, EventSubscriptionRules.ComputeSignature(secret, "1700000001", body));
            Assert.NotEqual(baseline, EventSubscriptionRules.ComputeSignature(secret, "1700000000", body + " "));
            Assert.NotEqual(baseline, EventSubscriptionRules.ComputeSignature(new string('b', 40), "1700000000", body));
        }

        [Fact]
        public void TheTimestampHeaderIsUnixSeconds()
        {
            string stamp = EventSubscriptionRules.TimestampFor(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Assert.Equal("1704067200", stamp);
        }

        // ---- the retry schedule --------------------------------------------------------------

        [Fact]
        public void TheBackoffScheduleGrows_AndStopsAtTheAttemptCap()
        {
            Assert.Equal(TimeSpan.Zero, EventSubscriptionRules.BackoffDelay(0));
            Assert.Equal(TimeSpan.FromSeconds(5), EventSubscriptionRules.BackoffDelay(1));
            Assert.Equal(TimeSpan.FromSeconds(30), EventSubscriptionRules.BackoffDelay(2));
            Assert.Equal(TimeSpan.FromMinutes(2), EventSubscriptionRules.BackoffDelay(3));
            Assert.Equal(TimeSpan.FromMinutes(10), EventSubscriptionRules.BackoffDelay(4));
            // 5 attempts is the cap: no delay after the last one -> the delivery is dead-lettered.
            Assert.Equal(TimeSpan.Zero, EventSubscriptionRules.BackoffDelay(5));
            Assert.Equal(TimeSpan.Zero, EventSubscriptionRules.BackoffDelay(6));
            Assert.Equal(EventSubscriptionRules.MaxAttempts, 5);
        }

        [Fact]
        public void TheScheduleNeverShrinks()
        {
            TimeSpan previous = TimeSpan.Zero;
            for (int attempt = 1; attempt < EventSubscriptionRules.MaxAttempts; attempt++)
            {
                TimeSpan delay = EventSubscriptionRules.BackoffDelay(attempt);
                Assert.True(delay > previous, $"attempt {attempt} delay {delay} must be greater than {previous}");
                previous = delay;
            }
        }

        [Fact]
        public void ASubscriptionDisablesItselfOnlyAtTheConfiguredFailureCount()
        {
            Assert.False(EventSubscriptionRules.ShouldDisable(0));
            Assert.False(EventSubscriptionRules.ShouldDisable(EventSubscriptionRules.MaxConsecutiveFailuresBeforeDisable - 1));
            Assert.True(EventSubscriptionRules.ShouldDisable(EventSubscriptionRules.MaxConsecutiveFailuresBeforeDisable));
            Assert.True(EventSubscriptionRules.ShouldDisable(EventSubscriptionRules.MaxConsecutiveFailuresBeforeDisable + 5));
        }

        // ---- the bounded delivery log --------------------------------------------------------

        [Fact]
        public void TheDeliveryLogKeepsAtMostItsCapacity_AndDropsTheOldestFirst()
        {
            var log = new BoundedDeliveryLog(capacity: 50);
            Assert.Equal(50, log.Capacity);
            for (int i = 1; i <= 60; i++)
            {
                log.Add(new EventDeliveryRecord { Id = "d" + i, SubscriptionId = "s1", Event = "steward.event", Attempt = 1, AtUtc = DateTime.UtcNow });
            }
            Assert.Equal(50, log.Count);
            var snapshot = log.Snapshot();                 // newest first
            Assert.Equal("d60", snapshot[0].Id);
            Assert.Equal("d11", snapshot[^1].Id);
            Assert.DoesNotContain(snapshot, r => r.Id == "d10");
        }

        [Fact]
        public void TheDeliveryLogSnapshotHonoursItsLimit_AndIsACopy()
        {
            var log = new BoundedDeliveryLog(capacity: 10);
            for (int i = 1; i <= 5; i++) log.Add(new EventDeliveryRecord { Id = "d" + i, AtUtc = DateTime.UtcNow.AddSeconds(i) });
            var two = log.Snapshot(2);
            Assert.Equal(2, two.Count);
            Assert.Equal("d5", two[0].Id);
            Assert.Equal("d4", two[1].Id);
            two.Clear();
            Assert.Equal(5, log.Count);
        }

        [Fact]
        public void TheNewestRecordForOneDeliveryIdIsFound()
        {
            var log = new BoundedDeliveryLog(capacity: 10);
            log.Add(new EventDeliveryRecord { Id = "x", Attempt = 1, Ok = false, Error = "HTTP 500" });
            log.Add(new EventDeliveryRecord { Id = "y", Attempt = 1, Ok = true });
            log.Add(new EventDeliveryRecord { Id = "x", Attempt = 2, Ok = true });
            Assert.Equal(2, log.Latest("x")!.Attempt);
            Assert.True(log.Latest("x")!.Ok);
            Assert.Null(log.Latest("nope"));
            Assert.Null(log.Latest(null));
        }

        // ---- event kinds this build knows ----------------------------------------------------

        [Fact]
        public void OnlyTheStewardEventKindIsAdvertisedAsKnown()
        {
            Assert.Equal(new[] { "steward.event" }, EventSubscriptionRules.KnownEventKinds);
            Assert.True(EventSubscriptionRules.IsKnownEventKind("steward.event"));
            Assert.False(EventSubscriptionRules.IsKnownEventKind("not.a.kind"));
            // F5.1: TimeManager.TaskBecameDue (TimeManager.cs:377) delivers a due task only to a
            // handler whose owner equals task.agentName (IsOwner, TimeManager.cs:422-423) and this
            // service is named "Event Subscriptions", so the kind is not advertised until
            // TimeManager gains a subscribe-all hook.
            Assert.False(EventSubscriptionRules.IsKnownEventKind("timemanager.taskdue"));
            Assert.DoesNotContain("timemanager.taskdue", EventSubscriptionRules.KnownEventKinds);
        }

        [Fact]
        public void ASubscriptionOnTheTaskDueKind_IsRejectedNamingTheField()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{\"events\":[\"timemanager.taskdue\"]}", out JObject? body, out _));
            Assert.False(EventSubscriptionRules.TryNormalizeEvents(body, out _, out string? error));
            Assert.Contains("unknown event kind 'timemanager.taskdue'", error);
            Assert.Contains("steward.event", error);
            Assert.False(EventSubscriptionRules.IsAcceptablePattern("timemanager.*"));
            Assert.True(EventSubscriptionRules.IsAcceptablePattern("steward.*"));
        }

        // ---- the request body rules (the shared-reader standard: 400, never a cast error) -----

        [Fact]
        public void AGoodBody_ParsesWithEventKindsAndNormalisesThem()
        {
            Assert.True(EventSubscriptionRules.TryParseBody(
                "{\"url\":\"https://example.com/hook\",\"events\":[\"steward.event\"]}", out JObject? body, out string? error));
            Assert.Null(error);
            Assert.True(EventSubscriptionRules.TryNormalizeEvents(body, out List<string> events, out error));
            Assert.Null(error);
            Assert.Equal(new[] { "steward.event" }, events);
        }

        [Fact]
        public void ANonObjectBody_IsABadRequest()
        {
            Assert.False(EventSubscriptionRules.TryParseBody("[1,2,3]", out _, out string? error));
            Assert.Contains("JSON object", error);
            Assert.False(EventSubscriptionRules.TryParseBody("\"just a string\"", out _, out _));
            Assert.False(EventSubscriptionRules.TryParseBody("{not json", out _, out _));
        }

        [Fact]
        public void AnEmptyBody_IsNoBody_NotAnError()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("", out JObject? body, out string? error));
            Assert.Null(error);
            Assert.Null(body);
        }

        [Fact]
        public void ATimestampShapedStringStaysAString_NotADateToken()
        {
            // The fault Klives called out on PRs #51/#52/#54: JObject.Parse turns a bare timestamp
            // into a Date token. These reads must never do that.
            Assert.True(EventSubscriptionRules.TryParseBody("{\"url\":\"2026-12-30T10:00:00Z\"}", out JObject? body, out _));
            Assert.Equal(JTokenType.String, body!["url"]!.Type);
            Assert.True(EventSubscriptionRules.TryReadText(body, "url", true, out string? url, out string? error));
            Assert.Null(error);
            Assert.Equal("2026-12-30T10:00:00Z", url);
        }

        [Theory]
        [InlineData("{\"url\":{\"a\":1}}")]
        [InlineData("{\"url\":[1]}")]
        [InlineData("{\"url\":123}")]
        [InlineData("{\"url\":true}")]
        public void AWrongTypedUrl_IsRejectedNamingTheField(string json)
        {
            Assert.True(EventSubscriptionRules.TryParseBody(json, out JObject? body, out _));
            Assert.False(EventSubscriptionRules.TryReadText(body, "url", true, out _, out string? error));
            Assert.Contains("'url' must be a string", error);
        }

        [Fact]
        public void AMissingOrBlankUrl_IsRequired()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{}", out JObject? body, out _));
            Assert.False(EventSubscriptionRules.TryReadText(body, "url", true, out _, out string? error));
            Assert.Contains("'url' is required", error);
            Assert.True(EventSubscriptionRules.TryParseBody("{\"url\":\"   \"}", out body, out _));
            Assert.False(EventSubscriptionRules.TryReadText(body, "url", true, out _, out _));
        }

        [Fact]
        public void AnAbsentSecretIsGenerated_AndAHandedOneIsKept()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{}", out JObject? body, out _));
            Assert.True(EventSubscriptionRules.TryReadSecret(body, out string generated, out bool wasGenerated, out string? error));
            Assert.Null(error);
            Assert.True(wasGenerated);
            Assert.Equal(64, generated.Length);

            string supplied = new('k', 40);
            Assert.True(EventSubscriptionRules.TryParseBody("{\"secret\":\"" + supplied + "\"}", out body, out _));
            Assert.True(EventSubscriptionRules.TryReadSecret(body, out string kept, out wasGenerated, out error));
            Assert.False(wasGenerated);
            Assert.Equal(supplied, kept);
        }

        [Fact]
        public void AWrongTypedOrTooShortSecret_IsRejected()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{\"secret\":123}", out JObject? body, out _));
            Assert.False(EventSubscriptionRules.TryReadSecret(body, out _, out _, out string? error));
            Assert.Contains("'secret' must be a string", error);

            Assert.True(EventSubscriptionRules.TryParseBody("{\"secret\":\"too-short\"}", out body, out _));
            Assert.False(EventSubscriptionRules.TryReadSecret(body, out _, out _, out error));
            Assert.Contains("32-512", error);
        }

        [Theory]
        [InlineData("{\"events\":[]}", "at least one")]
        [InlineData("{\"events\":[\"nope.nope\"]}", "unknown event kind")]
        [InlineData("{\"events\":[{\"a\":1}]}", "must be a list of event kinds")]
        [InlineData("{\"events\":123}", "must be a list of event kinds")]
        [InlineData("{}", "'events' is required")]
        public void ABadEventsList_IsRejectedNamingTheField(string json, string expected)
        {
            Assert.True(EventSubscriptionRules.TryParseBody(json, out JObject? body, out _));
            Assert.False(EventSubscriptionRules.TryNormalizeEvents(body, out _, out string? error));
            Assert.Contains(expected, error);
        }

        [Fact]
        public void AWildcardAndAFamilyWildcardAreAcceptedEvents()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{\"events\":[\"*\",\"steward.*\"]}", out JObject? body, out _));
            Assert.True(EventSubscriptionRules.TryNormalizeEvents(body, out List<string> events, out string? error));
            Assert.Null(error);
            Assert.Equal(2, events.Count);
            Assert.True(EventSubscriptionRules.IsAcceptablePattern("steward.*"));
            Assert.False(EventSubscriptionRules.IsAcceptablePattern("nope.*"));
        }

        [Fact]
        public void AWrongTypedFilter_IsRejectedNamingTheField()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{\"filter\":{\"stewardId\":123}}", out JObject? body, out _));
            Assert.False(EventSubscriptionRules.TryNormalizeFilter(body, out _, out string? error));
            Assert.Contains("filter", error);
            Assert.Contains("stewardId", error);

            Assert.True(EventSubscriptionRules.TryParseBody("{\"filter\":\"steward-1\"}", out body, out _));
            Assert.False(EventSubscriptionRules.TryNormalizeFilter(body, out _, out error));
            Assert.Contains("'filter' must be an object", error);
        }

        [Fact]
        public void AValidFilterIsKept_AndABlankFieldMeansNoFilterField()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{\"filter\":{\"stewardId\":\" steward-1 \",\"taskOwner\":\"  \"}}", out JObject? body, out _));
            Assert.True(EventSubscriptionRules.TryNormalizeFilter(body, out EventSubscriptionFilter filter, out string? error));
            Assert.Null(error);
            Assert.Equal("steward-1", filter.StewardId);
            Assert.Null(filter.TaskOwner);
        }

        [Fact]
        public void AFlagOfTheWrongType_IsRejected_AndAnAbsentOne_KeepsTheDefault()
        {
            Assert.True(EventSubscriptionRules.TryParseBody("{\"enabled\":\"yes\"}", out JObject? body, out _));
            Assert.False(EventSubscriptionRules.TryReadFlag(body, "enabled", true, out _, out string? error));
            Assert.Contains("'enabled' must be true or false", error);
            Assert.True(EventSubscriptionRules.TryParseBody("{\"enabled\":false}", out body, out _));
            Assert.True(EventSubscriptionRules.TryReadFlag(body, "enabled", true, out bool enabled, out _));
            Assert.False(enabled);
            Assert.True(EventSubscriptionRules.TryParseBody("{}", out body, out _));
            Assert.True(EventSubscriptionRules.TryReadFlag(body, "enabled", true, out bool fallback, out _));
            Assert.True(fallback);
        }

        // ---- the delivery envelope -----------------------------------------------------------

        /// <summary>Parses a JSON string WITHOUT Newtonsoft's date coercion, so a timestamp
        /// string in the body is read back as the string that was sent.</summary>
        private static JObject ParseNoDates(string json)
        {
            using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(json))
            {
                DateParseHandling = Newtonsoft.Json.DateParseHandling.None,
            };
            return JObject.Load(reader);
        }

        [Fact]
        public void TheDeliveryBodyIsAStableEnvelopeCarryingTheEventData()
        {
            string body = EventSubscriptionRules.BuildDeliveryBody("del1", "steward.event",
                new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), "sub1", "{\"stewardId\":\"s1\",\"type\":\"wake\"}");
            var parsed = ParseNoDates(body);
            Assert.Equal(JTokenType.String, parsed["occurredAtUtc"]!.Type);
            Assert.Equal("del1", (string?)parsed["id"]);
            Assert.Equal("steward.event", (string?)parsed["event"]);
            Assert.Equal("2024-01-01T00:00:00.000Z", (string?)parsed["occurredAtUtc"]);
            Assert.Equal("sub1", (string?)parsed["subscriptionId"]);
            Assert.Equal("s1", (string?)parsed["data"]!["stewardId"]);
            Assert.Equal(body, EventSubscriptionRules.BuildDeliveryBody("del1", "steward.event",
                new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), "sub1", "{\"stewardId\":\"s1\",\"type\":\"wake\"}"));
        }

        [Fact]
        public void AnUnparseableEventDataIsStillABody_Raw()
        {
            string body = EventSubscriptionRules.BuildDeliveryBody("d", "k", DateTime.UtcNow, "s", "not json");
            var parsed = ParseNoDates(body);
            Assert.Equal("not json", (string?)parsed["data"]!["raw"]);
        }
    }
}
