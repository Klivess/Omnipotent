using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.WorkQueue;

namespace Omnipotent.Tests.WorkQueueContract
{
    /// <summary>
    /// Contract facts for the platform Work Queue (Omnipotent/Services/WorkQueue/):
    /// WorkQueueRules, WorkQueueBody and the WorkItem / WorkQueueOutcome shapes.
    ///
    /// The queue lets any service hand off work that must be retried and dead-lettered, so every
    /// decision that needs no database, clock or socket is pure code and is pinned here: what a
    /// queue/handler name and a payload may be, the attempt cap, the exponential backoff, which
    /// state changes are legal, which item is claimed next, and what a JSON body may look like
    /// (a wrong-typed field is refused BY NAME, never coerced). No service instance, no HTTP.
    /// </summary>
    public class WorkQueueContractTests
    {
        private static DateTime Utc(int y, int m, int d, int h, int min, int s = 0) =>
            new DateTime(y, m, d, h, min, s, DateTimeKind.Utc);

        private static WorkItem Item(string id, string state = WorkItemStates.Queued, int priority = 5,
            DateTime? created = null, DateTime? notBefore = null, DateTime? leaseExpires = null,
            string queue = "klivemail", int attempts = 0, int maxAttempts = 5) =>
            new WorkItem
            {
                Id = id,
                Queue = queue,
                Handler = "noop",
                Priority = priority,
                State = state,
                CreatedAtUtc = created ?? Utc(2027, 1, 1, 0, 0),
                NotBeforeUtc = notBefore ?? Utc(2027, 1, 1, 0, 0),
                LeaseExpiresUtc = leaseExpires,
                Attempts = attempts,
                MaxAttempts = maxAttempts,
            };

        // ---- names ---------------------------------------------------------------------------

        [Theory]
        [InlineData("klivemail")]
        [InlineData("omnitrader")]
        [InlineData("my-queue")]
        [InlineData("a")]
        [InlineData("queue_1.2")]
        public void AWellFormedQueueName_IsAccepted(string raw)
        {
            Assert.True(WorkQueueRules.TryNormalizeQueue(raw, out string queue, out string? error), error);
            Assert.Equal(raw, queue);
            Assert.Null(error);
            Assert.True(WorkQueueRules.IsValidQueue(queue));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("has space")]
        [InlineData("-starts-with-dash")]
        [InlineData("_under")]
        [InlineData("has/slash")]
        [InlineData("has:colon")]
        public void AMalformedQueueName_IsRefusedWithAMessage(string? raw)
        {
            Assert.False(WorkQueueRules.TryNormalizeQueue(raw, out string queue, out string? error));
            Assert.Equal("", queue);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void AQueueNameIsLowerCasedAndTrimmed()
        {
            Assert.True(WorkQueueRules.TryNormalizeQueue("  KliveMail  ", out string queue, out _));
            Assert.Equal("klivemail", queue);
        }

        [Fact]
        public void AQueueNameOverTheLimit_IsRefused()
        {
            string tooLong = new string('a', WorkQueueRules.MaxQueueNameLength + 1);
            Assert.False(WorkQueueRules.TryNormalizeQueue(tooLong, out _, out string? error));
            Assert.Contains("too long", error);
        }

        [Theory]
        [InlineData("noop", true)]
        [InlineData("timemanager.prefire", true)]
        [InlineData("klivemail.sweep", true)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("Bad Name", false)]
        [InlineData("-x", false)]
        public void AHandlerName_IsValidatedTheSameWay(string? raw, bool ok)
        {
            Assert.Equal(ok, WorkQueueRules.TryNormalizeHandler(raw, out _, out _));
            Assert.Equal(ok, WorkQueueRules.IsValidHandler(raw));
        }

        [Fact]
        public void AHandlerNameOverTheLimit_IsRefused()
        {
            string tooLong = new string('h', WorkQueueRules.MaxHandlerNameLength + 1);
            Assert.False(WorkQueueRules.TryNormalizeHandler(tooLong, out _, out string? error));
            Assert.Contains("too long", error);
        }

        // ---- payload and dedupe key ----------------------------------------------------------

        [Fact]
        public void AnEmptyPayload_IsAccepted()
        {
            Assert.True(WorkQueueRules.TryValidatePayload(null, out string payload, out string? error));
            Assert.Equal("", payload);
            Assert.Null(error);
        }

        [Fact]
        public void APayloadMayContainNewlinesAndTabs()
        {
            string text = "line 1\nline 2\tcol\r\n";
            Assert.True(WorkQueueRules.TryValidatePayload(text, out string payload, out _));
            Assert.Equal(text, payload);
        }

        [Fact]
        public void APayloadWithAControlCharacter_IsRefused()
        {
            Assert.False(WorkQueueRules.TryValidatePayload("bad\u0001here", out _, out string? error));
            Assert.Contains("control character", error);
        }

        [Fact]
        public void APayloadOverTheLimit_IsRefused()
        {
            string tooLong = new string('p', WorkQueueRules.MaxPayloadLength + 1);
            Assert.False(WorkQueueRules.TryValidatePayload(tooLong, out _, out string? error));
            Assert.Contains("too long", error);
            Assert.True(WorkQueueRules.TryValidatePayload(new string('p', WorkQueueRules.MaxPayloadLength), out _, out _));
        }

        [Fact]
        public void AnAbsentOrBlankDedupeKey_IsNoKey()
        {
            Assert.True(WorkQueueRules.TryNormalizeDedupeKey(null, out string? k1, out _)); Assert.Null(k1);
            Assert.True(WorkQueueRules.TryNormalizeDedupeKey("   ", out string? k2, out _)); Assert.Null(k2);
        }

        [Fact]
        public void ADedupeKey_IsTrimmedAndLengthChecked()
        {
            Assert.True(WorkQueueRules.TryNormalizeDedupeKey("  msg-42 ", out string? key, out _));
            Assert.Equal("msg-42", key);
            Assert.False(WorkQueueRules.TryNormalizeDedupeKey(new string('k', WorkQueueRules.MaxDedupeKeyLength + 1), out _, out string? error));
            Assert.Contains("too long", error);
        }

        // ---- limits --------------------------------------------------------------------------

        [Theory]
        [InlineData(0, true)]
        [InlineData(5, true)]
        [InlineData(9, true)]
        [InlineData(-1, false)]
        [InlineData(10, false)]
        public void APriorityIsBetweenZeroAndNine(int priority, bool ok) =>
            Assert.Equal(ok, WorkQueueRules.IsValidPriority(priority));

        [Theory]
        [InlineData(0, false)]
        [InlineData(1, true)]
        [InlineData(5, true)]
        [InlineData(20, true)]
        [InlineData(21, false)]
        public void AMaxAttemptsIsBetweenOneAndTheCap(int maxAttempts, bool ok) =>
            Assert.Equal(ok, WorkQueueRules.IsValidMaxAttempts(maxAttempts));

        // ---- states --------------------------------------------------------------------------

        [Theory]
        [InlineData("queued", true, false)]
        [InlineData("leased", true, false)]
        [InlineData("succeeded", false, true)]
        [InlineData("dead", false, true)]
        [InlineData("cancelled", false, true)]
        [InlineData("", false, false)]
        public void OnlyQueuedAndLeasedCountAsLive(string state, bool live, bool final)
        {
            Assert.Equal(live, WorkQueueRules.IsLiveState(state));
            Assert.Equal(final, WorkQueueRules.IsFinalState(state));
        }

        [Theory]
        [InlineData("queued", true)]
        [InlineData("leased", false)]
        [InlineData("succeeded", false)]
        [InlineData("dead", false)]
        [InlineData("cancelled", false)]
        public void OnlyAQueuedItemCanBeCancelled(string state, bool ok) =>
            Assert.Equal(ok, WorkQueueRules.CanCancel(state));

        [Theory]
        [InlineData("dead", true)]
        [InlineData("cancelled", true)]
        [InlineData("queued", false)]
        [InlineData("leased", false)]
        [InlineData("succeeded", false)]
        public void OnlyADeadOrCancelledItemCanBeRetried(string state, bool ok) =>
            Assert.Equal(ok, WorkQueueRules.CanRetry(state));

        // ---- backoff -------------------------------------------------------------------------

        [Theory]
        [InlineData(0, 30)]
        [InlineData(1, 30)]
        [InlineData(2, 60)]
        [InlineData(3, 120)]
        [InlineData(4, 240)]
        [InlineData(5, 480)]
        [InlineData(6, 960)]
        [InlineData(7, 1920)]
        [InlineData(8, 3600)]
        [InlineData(9, 3600)]
        [InlineData(20, 3600)]
        public void TheBackoffDoublesFromThirtySecondsAndCapsAtAnHour(int attempt, int expected)
        {
            Assert.Equal(expected, WorkQueueRules.BackoffSecondsFor(attempt));
            Assert.True(WorkQueueRules.BackoffSecondsFor(attempt) <= WorkQueueRules.BackoffMaxSeconds);
        }

        [Fact]
        public void NoJitter_GivesExactlyTheBackoff()
        {
            DateTime failedAt = Utc(2027, 1, 1, 12, 0);
            DateTime next = WorkQueueRules.NextNotBeforeUtc(failedAt, 3, 0.0);
            Assert.Equal(failedAt.AddSeconds(120), next);
            Assert.Equal(DateTimeKind.Utc, next.Kind);
        }

        [Fact]
        public void JitterIsAddedNeverSubtracted()
        {
            DateTime failedAt = Utc(2027, 1, 1, 12, 0);
            DateTime none = WorkQueueRules.NextNotBeforeUtc(failedAt, 2, 0.0);
            DateTime some = WorkQueueRules.NextNotBeforeUtc(failedAt, 2, 0.2);
            Assert.True(some > none);
            Assert.True(some <= failedAt.AddSeconds(60 + 60 * 0.25));
        }

        [Fact]
        public void JitterIsBoundedToAQuarterOfTheBackoff()
        {
            DateTime failedAt = Utc(2027, 1, 1, 12, 0);
            DateTime max = WorkQueueRules.NextNotBeforeUtc(failedAt, 1, 99.0);
            Assert.Equal(failedAt.AddSeconds(30 + 30 * 0.25), max);
        }

        // ---- due / lease ---------------------------------------------------------------------

        [Fact]
        public void AnItemIsDueOnlyWhenItIsQueuedAndItsNotBeforeHasPassed()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            Assert.True(WorkQueueRules.IsDue(Item("a", notBefore: now.AddSeconds(-1)), now));
            Assert.True(WorkQueueRules.IsDue(Item("a", notBefore: now), now));
            Assert.False(WorkQueueRules.IsDue(Item("a", notBefore: now.AddSeconds(1)), now));
            Assert.False(WorkQueueRules.IsDue(Item("a", state: WorkItemStates.Leased), now));
            Assert.False(WorkQueueRules.IsDue(Item("a", state: WorkItemStates.Dead), now));
        }

        [Fact]
        public void ALeaseIsExpiredOnlyWhenLeasedAndPastItsExpiry()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            Assert.True(WorkQueueRules.IsLeaseExpired(
                Item("a", state: WorkItemStates.Leased, leaseExpires: now.AddSeconds(-1)), now));
            Assert.False(WorkQueueRules.IsLeaseExpired(
                Item("a", state: WorkItemStates.Leased, leaseExpires: now.AddSeconds(1)), now));
            Assert.False(WorkQueueRules.IsLeaseExpired(Item("a", state: WorkItemStates.Leased), now));
            Assert.False(WorkQueueRules.IsLeaseExpired(Item("a", state: WorkItemStates.Queued), now));
        }

        // ---- selection -----------------------------------------------------------------------

        [Fact]
        public void TheHighestPriorityDueItemIsClaimedFirst()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            var items = new[]
            {
                Item("low", priority: 1, created: Utc(2027, 1, 1, 0, 0)),
                Item("high", priority: 9, created: Utc(2027, 1, 1, 0, 50)),
                Item("mid", priority: 5, created: Utc(2027, 1, 1, 0, 10)),
            };
            WorkItem? next = WorkQueueRules.SelectNext(items, now, out bool reclaimed);
            Assert.NotNull(next);
            Assert.Equal("high", next!.Id);
            Assert.False(reclaimed);
        }

        [Fact]
        public void AtTheSamePriorityTheOldestItemIsClaimedFirst()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            var items = new[]
            {
                Item("newer", created: Utc(2027, 1, 1, 0, 30)),
                Item("older", created: Utc(2027, 1, 1, 0, 5)),
            };
            Assert.Equal("older", WorkQueueRules.SelectNext(items, now, out _)!.Id);
        }

        [Fact]
        public void AnItemWhoseNotBeforeIsInTheFutureIsNotClaimed()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            var items = new[] { Item("later", priority: 9, notBefore: now.AddMinutes(5)), Item("now", priority: 1, notBefore: now) };
            Assert.Equal("now", WorkQueueRules.SelectNext(items, now, out _)!.Id);
        }

        [Fact]
        public void AnExpiredLeaseIsReclaimedWhenNothingIsDue()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            var items = new[]
            {
                Item("leased", state: WorkItemStates.Leased, priority: 9, leaseExpires: now.AddSeconds(-5)),
                Item("future", notBefore: now.AddMinutes(10)),
            };
            WorkItem? next = WorkQueueRules.SelectNext(items, now, out bool reclaimed);
            Assert.NotNull(next);
            Assert.Equal("leased", next!.Id);
            Assert.True(reclaimed);
        }

        [Fact]
        public void ALiveLeaseIsNotReclaimed()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            var items = new[] { Item("leased", state: WorkItemStates.Leased, leaseExpires: now.AddSeconds(30)) };
            Assert.Null(WorkQueueRules.SelectNext(items, now, out _));
        }

        [Fact]
        public void ADeadOrSucceededItemIsNeverClaimed()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            var items = new[] { Item("dead", state: WorkItemStates.Dead), Item("ok", state: WorkItemStates.Succeeded), Item("c", state: WorkItemStates.Cancelled) };
            Assert.Null(WorkQueueRules.SelectNext(items, now, out _));
        }

        [Fact]
        public void AQueueFilterRestrictsWhatCanBeClaimed()
        {
            DateTime now = Utc(2027, 1, 1, 1, 0);
            var items = new[] { Item("mail", queue: "klivemail", priority: 9), Item("trader", queue: "omnitrader", priority: 1) };
            Assert.Equal("trader", WorkQueueRules.SelectNext(items, now, out _, queue: "omnitrader")!.Id);
            Assert.Equal("mail", WorkQueueRules.SelectNext(items, now, out _, queue: "klivemail")!.Id);
            Assert.Null(WorkQueueRules.SelectNext(items, now, out _, queue: "nosuch"));
        }

        [Fact]
        public void ANullListYieldsNoItem()
        {
            Assert.Null(WorkQueueRules.SelectNext(Array.Empty<WorkItem>(), DateTime.UtcNow, out bool reclaimed));
            Assert.False(reclaimed);
        }

        // ---- counts / formatting -------------------------------------------------------------

        [Fact]
        public void CountsByStateCountsEveryState()
        {
            var items = new[]
            {
                Item("a"), Item("b"), Item("c", state: WorkItemStates.Leased),
                Item("d", state: WorkItemStates.Succeeded), Item("e", state: WorkItemStates.Dead),
            };
            var counts = WorkQueueRules.CountsByState(items);
            Assert.Equal(2, counts["queued"]);
            Assert.Equal(1, counts["leased"]);
            Assert.Equal(1, counts["succeeded"]);
            Assert.Equal(1, counts["dead"]);
        }

        [Fact]
        public void TheIsoStampIsUtcWithMilliseconds()
        {
            Assert.Equal("2027-01-01T00:00:00.000Z", WorkQueueRules.Iso(Utc(2027, 1, 1, 0, 0)));
            Assert.Equal("2027-01-01T12:34:00.789Z", WorkQueueRules.Iso(Utc(2027, 1, 1, 12, 34).AddMilliseconds(789)));
            Assert.Equal("2027-01-01T12:34:56.789Z", WorkQueueRules.Iso(Utc(2027, 1, 1, 12, 34, 56).AddMilliseconds(789)));
            Assert.Null(WorkQueueRules.Iso((DateTime?)null));
        }

        [Fact]
        public void ClampTruncatesToTheLimitAndKeepsShorterText()
        {
            Assert.Equal("abc", WorkQueueRules.Clamp("abc", 10));
            Assert.Equal("abcd", WorkQueueRules.Clamp("abcdefgh", 4));
            Assert.Equal("", WorkQueueRules.Clamp(null, 10));
        }

        [Fact]
        public void ANewIdIsSixteenLowercaseHexCharsAndUnique()
        {
            string a = WorkQueueRules.NewId();
            string b = WorkQueueRules.NewId();
            Assert.Equal(16, a.Length);
            Assert.Matches("^[0-9a-f]{16}$", a);
            Assert.NotEqual(a, b);
        }

        // ---- outcomes ------------------------------------------------------------------------

        [Fact]
        public void TheThreeOutcomeFactoriesSayWhatTheyMean()
        {
            Assert.True(WorkQueueOutcome.Success("done").Ok);
            Assert.False(WorkQueueOutcome.Success("done").Transient);

            var later = WorkQueueOutcome.RetryLater("busy");
            Assert.False(later.Ok);
            Assert.True(later.Transient);

            var failed = WorkQueueOutcome.Failed("no such task");
            Assert.False(failed.Ok);
            Assert.False(failed.Transient);
        }

        // ---- the JSON body reader ------------------------------------------------------------

        [Fact]
        public void AValidJsonObjectBody_Parses()
        {
            Assert.True(WorkQueueBody.TryParse("{\"queue\":\"klivemail\",\"handler\":\"noop\"}", out JObject? body, out string? error));
            Assert.Null(error);
            Assert.NotNull(body);
            Assert.Equal("klivemail", (string?)body!["queue"]);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void AnAbsentBody_IsRefusedWithAMessage(string? raw)
        {
            Assert.False(WorkQueueBody.TryParse(raw, out JObject? body, out string? error));
            Assert.Null(body);
            Assert.Contains("JSON request body is required", error);
        }

        [Theory]
        [InlineData("[1,2,3]")]
        [InlineData("\"a string\"")]
        [InlineData("42")]
        [InlineData("not json at all")]
        [InlineData("{unclosed")]
        public void ANonObjectOrMalformedBody_IsRefusedWithAMessage(string raw)
        {
            Assert.False(WorkQueueBody.TryParse(raw, out JObject? body, out string? error));
            Assert.Null(body);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void ARequiredTextFieldThatIsMissing_IsRefusedByName()
        {
            var body = new JObject();
            Assert.False(WorkQueueBody.Text(body, "queue", true, out string value, out string? error));
            Assert.Equal("", value);
            Assert.Contains("'queue' is required", error);
        }

        [Fact]
        public void AnOptionalTextFieldThatIsMissing_IsEmptyAndNoError()
        {
            var body = new JObject();
            Assert.True(WorkQueueBody.Text(body, "payload", false, out string value, out string? error));
            Assert.Equal("", value);
            Assert.Null(error);
        }

        [Theory]
        [InlineData("123")]
        [InlineData("true")]
        [InlineData("[]")]
        [InlineData("{}")]
        public void ATextFieldOfTheWrongType_IsRefusedByNameAndNeverCoerced(string jsonValue)
        {
            var body = new JObject { ["payload"] = JToken.Parse(jsonValue) };
            Assert.False(WorkQueueBody.Text(body, "payload", false, out string value, out string? error));
            Assert.Equal("", value);
            Assert.Contains("'payload' must be a string", error);
        }

        [Fact]
        public void ATimestampOnlyStringStaysText()
        {
            // The reason the reader parses with DateParseHandling.None: JObject.Parse would turn
            // this string into a Date token and a String-only reader would wrongly refuse it.
            Assert.True(WorkQueueBody.TryParse("{\"payload\":\"2026-12-30T10:00:00Z\"}", out JObject? body, out _));
            Assert.True(WorkQueueBody.Text(body, "payload", false, out string value, out string? error));
            Assert.Null(error);
            Assert.Equal("2026-12-30T10:00:00Z", value);
        }

        [Fact]
        public void AFlagAcceptsOnlyARealBoolean()
        {
            var good = new JObject { ["enabled"] = true };
            Assert.True(WorkQueueBody.Flag(good, "enabled", false, out bool flag, out _));
            Assert.True(flag);

            var bad = new JObject { ["enabled"] = "yes" };
            Assert.False(WorkQueueBody.Flag(bad, "enabled", false, out _, out string? error));
            Assert.Contains("'enabled' must be true or false", error);

            Assert.True(WorkQueueBody.Flag(new JObject(), "enabled", true, out bool fallback, out _));
            Assert.True(fallback);
        }

        [Fact]
        public void AnIntFieldAcceptsAJsonIntegerOnly()
        {
            var good = new JObject { ["priority"] = 7 };
            Assert.True(WorkQueueBody.Int32(good, "priority", 5, out int value, out _));
            Assert.Equal(7, value);

            var floatValue = new JObject { ["priority"] = 7.5 };
            Assert.False(WorkQueueBody.Int32(floatValue, "priority", 5, out _, out string? error));
            Assert.Contains("'priority' must be a whole number", error);

            var text = new JObject { ["priority"] = "7" };
            Assert.False(WorkQueueBody.Int32(text, "priority", 5, out _, out string? error2));
            Assert.Contains("'priority' must be a whole number", error2);

            var missing = new JObject();
            Assert.True(WorkQueueBody.Int32(missing, "priority", 5, out int fallback, out _));
            Assert.Equal(5, fallback);
        }

        [Fact]
        public void AnIntFieldOutOfRange_IsRefused()
        {
            var huge = new JObject { ["priority"] = 999999999999L };
            Assert.False(WorkQueueBody.Int32(huge, "priority", 5, out _, out string? error));
            Assert.Contains("out of range", error);
        }

        // ---- the item shape ------------------------------------------------------------------

        [Fact]
        public void ANewItemStartsQueuedWithTheDefaultPriorityAndAttempts()
        {
            var item = new WorkItem();
            Assert.Equal(WorkItemStates.Queued, item.State);
            Assert.Equal(5, item.Priority);
            Assert.Equal(5, item.MaxAttempts);
            Assert.Equal(0, item.Attempts);
            Assert.True(item.IsLive);
        }

        [Fact]
        public void IsLiveFollowsTheState()
        {
            Assert.True(new WorkItem { State = WorkItemStates.Leased }.IsLive);
            Assert.False(new WorkItem { State = WorkItemStates.Dead }.IsLive);
            Assert.False(new WorkItem { State = WorkItemStates.Succeeded }.IsLive);
            Assert.False(new WorkItem { State = WorkItemStates.Cancelled }.IsLive);
        }
    }
}
