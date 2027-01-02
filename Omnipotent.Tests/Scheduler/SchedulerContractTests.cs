using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Scheduler;

namespace Omnipotent.Tests.Scheduler
{
    /// <summary>
    /// Contract facts for the platform scheduler (Omnipotent/Services/Scheduler/):
    /// CronExpression, SchedulerRules, SchedulerBody and BoundedRunLog.
    ///
    /// The scheduler turns a cron line typed by a profile into a job that fires on its own, so
    /// every decision that does not need a clock, a socket or a database is pure code and is
    /// pinned here: how a cron expression is parsed and evaluated, what a task name and payload
    /// may be, what a JSON body may look like (a wrong-typed field is refused by NAME, never
    /// coerced), and the bounded run log. No service instance, no HTTP, no TimeManager.
    /// </summary>
    public class SchedulerContractTests
    {
        private static DateTime Utc(int y, int m, int d, int h, int min, int s = 0) =>
            new DateTime(y, m, d, h, min, s, DateTimeKind.Utc);

        private static DateTime Next(string cron, DateTime after)
        {
            Assert.True(CronExpression.TryParse(cron, out CronExpression? parsed, out string? error), error);
            Assert.NotNull(parsed);
            DateTime? next = parsed!.NextOccurrenceUtc(after);
            Assert.True(next.HasValue, $"'{cron}' matched nothing after {after:O}");
            return next!.Value;
        }

        // ---- cron: what parses, what is refused ----------------------------------------------

        [Theory]
        [InlineData("* * * * *")]
        [InlineData("*/5 * * * *")]
        [InlineData("0 9 * * 1-5")]
        [InlineData("0 0 1 * *")]
        [InlineData("15,45 * * * *")]
        [InlineData("0 0 1 1 *")]
        [InlineData("0 0 * * 0")]
        [InlineData("0 0 * * 7")]
        [InlineData("30 2 1-15/2 * *")]
        [InlineData("5/15 * * * *")]
        [InlineData("@hourly")]
        [InlineData("@daily")]
        [InlineData("@midnight")]
        [InlineData("@weekly")]
        [InlineData("@monthly")]
        [InlineData("@yearly")]
        public void AWellFormedCronExpression_Parses(string cron)
        {
            Assert.True(CronExpression.TryParse(cron, out CronExpression? parsed, out string? error), error);
            Assert.NotNull(parsed);
            Assert.False(string.IsNullOrWhiteSpace(parsed!.Expression));
        }

        [Theory]
        [InlineData("")]                       // empty
        [InlineData("   ")]
        [InlineData("* * * *")]                // four fields
        [InlineData("* * * * * *")]            // six fields (no seconds: this is not Quartz)
        [InlineData("60 * * * *")]             // minute out of range
        [InlineData("* 24 * * *")]             // hour out of range
        [InlineData("* * 0 * *")]              // day-of-month 0
        [InlineData("* * 32 * *")]
        [InlineData("* * * 13 *")]             // month 13
        [InlineData("* * * * 8")]              // day-of-week 8
        [InlineData("*/0 * * * *")]            // step 0
        [InlineData("*/x * * * *")]            // non-numeric step
        [InlineData("abc * * * *")]
        [InlineData("5-1 * * * *")]            // backwards range
        [InlineData("1,,2 * * * *")]           // empty list item
        [InlineData("@reboot")]                // not a supported macro
        public void AMalformedCronExpression_IsRefusedWithAMessage(string cron)
        {
            Assert.False(CronExpression.TryParse(cron, out CronExpression? parsed, out string? error));
            Assert.Null(parsed);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void AnOverlongCronExpression_IsRefused()
        {
            string cron = "0 0 1 1 " + new string('1', 250);
            Assert.False(CronExpression.TryParse(cron, out _, out string? error));
            Assert.Contains("too long", error!, StringComparison.OrdinalIgnoreCase);
        }

        // ---- cron: when it fires -------------------------------------------------------------

        [Fact]
        public void EveryMinute_FiresOneMinuteAfterTheAfterTime()
        {
            Assert.Equal(Utc(2027, 1, 1, 10, 31), Next("* * * * *", Utc(2027, 1, 1, 10, 30)));
        }

        [Fact]
        public void EveryFiveMinutes_IsAlignedToTheClock_AndNeverFiresAtOrBeforeTheAfterTime()
        {
            Assert.Equal(Utc(2027, 1, 1, 10, 35), Next("*/5 * * * *", Utc(2027, 1, 1, 10, 30)));
            // Exactly on a firing minute: the NEXT one, so a first arm immediately after a firing
            // cannot re-fire the same minute.
            Assert.Equal(Utc(2027, 1, 1, 10, 35), Next("*/5 * * * *", Utc(2027, 1, 1, 10, 30, 0).AddSeconds(0)));
            Assert.Equal(Utc(2027, 1, 1, 10, 35), Next("*/5 * * * *", Utc(2027, 1, 1, 10, 31)));
        }

        [Fact]
        public void SecondsAreDropped_SoASecondPastTheMinuteStillGivesTheNextMinute()
        {
            Assert.Equal(Utc(2027, 1, 1, 10, 31), Next("* * * * *", Utc(2027, 1, 1, 10, 30, 59)));
        }

        [Fact]
        public void WeekdayMorning_FiresMondayToFridayOnly_AndCrossesTheWeekend()
        {
            // 2027-01-01 is a Friday.
            Assert.Equal(Utc(2027, 1, 1, 9, 0), Next("0 9 * * 1-5", Utc(2027, 1, 1, 8, 30)));
            // After Friday 09:00 the next is Monday 2027-01-04 09:00.
            Assert.Equal(Utc(2027, 1, 4, 9, 0), Next("0 9 * * 1-5", Utc(2027, 1, 1, 9, 0)));
            Assert.Equal(Utc(2027, 1, 4, 9, 0), Next("0 9 * * 1-5", Utc(2027, 1, 2, 12, 0)));   // Saturday
            Assert.Equal(Utc(2027, 1, 4, 9, 0), Next("0 9 * * 1-5", Utc(2027, 1, 3, 23, 59)));  // Sunday
        }

        [Fact]
        public void SundayIsBothZeroAndSeven()
        {
            DateTime from = Utc(2027, 1, 4, 10, 0); // Monday
            Assert.Equal(Utc(2027, 1, 10, 3, 0), Next("0 3 * * 0", from));
            Assert.Equal(Utc(2027, 1, 10, 3, 0), Next("0 3 * * 7", from));
        }

        [Fact]
        public void MonthlyFirst_FiresOnTheFirstOfTheNextMonth()
        {
            Assert.Equal(Utc(2027, 2, 1, 0, 0), Next("0 0 1 * *", Utc(2027, 1, 31, 23, 59)));
            Assert.Equal(Utc(2028, 1, 1, 0, 0), Next("@yearly", Utc(2027, 6, 1, 0, 0)));
        }

        [Fact]
        public void ALateMonthDay_FallsBackToTheNextMonthThatHasIt()
        {
            // 31st of the month: February has no 31st, so from 30 Jan the next is 31 March.
            Assert.Equal(Utc(2027, 3, 31, 0, 0), Next("0 0 31 * *", Utc(2027, 1, 31, 0, 0)));
        }

        [Fact]
        public void ALeapDay_FiresOnTheNextLeapYear()
        {
            Assert.Equal(Utc(2028, 2, 29, 0, 0), Next("0 0 29 2 *", Utc(2027, 1, 1, 0, 0)));
        }

        [Fact]
        public void AMacroExpandsToItsFields()
        {
            Assert.Equal("0 * * * *", CronExpression.TryParse("@hourly", out CronExpression? h, out _) ? h!.Expression : "");
            Assert.Equal("0 0 * * *", CronExpression.TryParse("@daily", out CronExpression? d, out _) ? d!.Expression : "");
            Assert.Equal(Utc(2027, 1, 1, 11, 0), Next("@hourly", Utc(2027, 1, 1, 10, 30)));
        }

        [Fact]
        public void WhenBothDayFieldsAreRestricted_EitherMayMatch()
        {
            // 13th of the month OR any Friday. From 2027-01-01 (Friday) the next match is Friday the 1st itself at 00:00...
            DateTime from = Utc(2027, 1, 1, 0, 0);
            Assert.Equal(Utc(2027, 1, 1, 0, 0).AddDays(0), Next("0 0 13 * 5", from.AddMinutes(-1)));
            // ... and after that, Friday the 8th (a Friday, not the 13th).
            Assert.Equal(Utc(2027, 1, 8, 0, 0), Next("0 0 13 * 5", Utc(2027, 1, 1, 0, 0)));
        }

        [Fact]
        public void WhenOnlyDayOfMonthIsRestricted_OnlyThatDayMatches()
        {
            // 13th only: from 1 Jan the next is 13 Jan (a Wednesday in 2027), not a Friday.
            Assert.Equal(Utc(2027, 1, 13, 0, 0), Next("0 0 13 * *", Utc(2027, 1, 1, 0, 0)));
        }

        [Fact]
        public void AnExpressionThatNeverFires_ReportsNoOccurrenceRatherThanSpinning()
        {
            // 30 February: valid syntax, no such day in any year.
            Assert.True(CronExpression.TryParse("0 0 30 2 *", out CronExpression? parsed, out _));
            Assert.Null(parsed!.NextOccurrenceUtc(Utc(2027, 1, 1, 0, 0)));
        }

        [Fact]
        public void TryNextDueUtc_ReportsAnUnusableExpressionAndAUsableOne()
        {
            Assert.True(SchedulerRules.TryNextDueUtc("0 9 * * *", Utc(2027, 1, 1, 8, 0), out DateTime next, out string? error));
            Assert.Null(error);
            Assert.Equal(Utc(2027, 1, 1, 9, 0), next);
            Assert.Equal(DateTimeKind.Utc, next.Kind);

            Assert.False(SchedulerRules.TryNextDueUtc("0 0 30 2 *", Utc(2027, 1, 1, 0, 0), out _, out error));
            Assert.Contains("never fires", error!, StringComparison.OrdinalIgnoreCase);
            Assert.False(SchedulerRules.TryNextDueUtc("nonsense", Utc(2027, 1, 1, 0, 0), out _, out error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void CountOccurrences_CountsTheFiringsInAWindow()
        {
            Assert.Equal(24, SchedulerRules.CountOccurrences("0 * * * *", Utc(2027, 1, 1, 0, 0), 1));
            Assert.Equal(1, SchedulerRules.CountOccurrences("0 9 * * *", Utc(2027, 1, 1, 0, 0), 1));
            Assert.Equal(0, SchedulerRules.CountOccurrences("not a cron", Utc(2027, 1, 1, 0, 0), 1));
        }

        // ---- task names and payloads ---------------------------------------------------------

        [Theory]
        [InlineData("nightly-digest")]
        [InlineData("MiXeD-Case.1")]            // case is lower-cased
        [InlineData("omni.trader.screen")]
        [InlineData("a")]
        [InlineData("  padded  ")]              // padded is trimmed
        public void AReasonableTaskName_IsAcceptedAndNormalised(string raw)
        {
            Assert.True(SchedulerRules.TryNormalizeName(raw, out string name, out string? error), error);
            Assert.Equal(raw.Trim().ToLowerInvariant(), name);
            Assert.True(SchedulerRules.IsValidName(name));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("-starts-with-a-dash")]
        [InlineData("has/a/slash")]
        [InlineData("Mail Sweep")]              // a space is not allowed in a name
        [InlineData("has space?no")]            // '?' is not allowed
        [InlineData("semi;colon")]
        [InlineData("quote\"inside")]
        public void AnUnusableTaskName_IsRefusedWithAMessage(string raw)
        {
            Assert.False(SchedulerRules.TryNormalizeName(raw, out string name, out string? error));
            Assert.Equal("", name);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void AnOverlongTaskName_IsRefused()
        {
            Assert.False(SchedulerRules.TryNormalizeName(new string('a', SchedulerRules.MaxNameLength + 1), out _, out string? error));
            Assert.Contains("too long", error!, StringComparison.OrdinalIgnoreCase);
            Assert.True(SchedulerRules.TryNormalizeName(new string('a', SchedulerRules.MaxNameLength), out _, out _));
        }

        [Fact]
        public void APayloadIsText_EmptyIsFine_LongAndControlCharactersAreNot()
        {
            Assert.True(SchedulerRules.TryValidatePayload(null, out string empty, out string? error));
            Assert.Equal("", empty);
            Assert.Null(error);

            Assert.True(SchedulerRules.TryValidatePayload("task=nightly\ntopic: digest", out string text, out error));
            Assert.Equal("task=nightly\ntopic: digest", text);
            Assert.Null(error);

            Assert.False(SchedulerRules.TryValidatePayload(new string('x', SchedulerRules.MaxPayloadLength + 1), out _, out error));
            Assert.Contains("too long", error!, StringComparison.OrdinalIgnoreCase);

            Assert.False(SchedulerRules.TryValidatePayload("bad\u0007bell", out _, out error));
            Assert.Contains("control character", error!, StringComparison.OrdinalIgnoreCase);
        }

        // ---- the clock name a schedule owns in TimeManager -----------------------------------

        [Fact]
        public void EveryScheduleOwnsExactlyOneNamespacedTimeManagerTask()
        {
            string name = SchedulerRules.TimeTaskName("abc123def456");
            Assert.Equal("scheduler-abc123def456", name);
            Assert.True(SchedulerRules.IsOwnTimeTask(name));
            Assert.True(SchedulerRules.IsOwnTimeTask("SCHEDULER-ABC"));
        }

        [Theory]
        [InlineData("omniscience-nightly")]
        [InlineData("scheduler")]
        [InlineData("schedulerish")]
        [InlineData("")]
        [InlineData(null)]
        public void ATaskNameThatIsNotThisServices_IsNotClaimed(string? other)
        {
            Assert.False(SchedulerRules.IsOwnTimeTask(other));
        }

        [Fact]
        public void AnIdIsShortLowercaseHex_AndUnique()
        {
            var ids = Enumerable.Range(0, 200).Select(_ => SchedulerRules.NewId()).ToList();
            Assert.All(ids, id => Assert.Matches("^[0-9a-f]{12}$", id));
            Assert.Equal(ids.Count, ids.Distinct().Count());
        }

        // ---- the JSON body reader: no field can become a 500 cast error ----------------------

        [Fact]
        public void ABodyThatIsNotAJsonObject_IsRefusedByNameOfTheProblem()
        {
            Assert.False(SchedulerBody.TryParse("[1,2,3]", out JObject? body, out string? error));
            Assert.Null(body);
            Assert.Contains("JSON object", error!, StringComparison.OrdinalIgnoreCase);

            Assert.False(SchedulerBody.TryParse("", out _, out error));
            Assert.Contains("required", error!, StringComparison.OrdinalIgnoreCase);

            Assert.False(SchedulerBody.TryParse("{not json", out _, out error));
            Assert.Contains("not valid JSON", error!, StringComparison.OrdinalIgnoreCase);

            Assert.True(SchedulerBody.TryParse("{\"a\":1}", out body, out error));
            Assert.NotNull(body);
            Assert.Null(error);
        }

        [Fact]
        public void ATextField_RefusesANumberOrABoolean_NamingTheField()
        {
            SchedulerBody.TryParse("{\"cron\":5}", out JObject? body, out _);
            Assert.False(SchedulerBody.Text(body, "cron", true, out _, out string? error));
            Assert.Contains("'cron'", error!);
            Assert.Contains("string", error!, StringComparison.OrdinalIgnoreCase);

            SchedulerBody.TryParse("{\"cron\":true}", out body, out _);
            Assert.False(SchedulerBody.Text(body, "cron", true, out _, out error));
            Assert.Contains("'cron'", error!);

            SchedulerBody.TryParse("{\"cron\":[\"a\"]}", out body, out _);
            Assert.False(SchedulerBody.Text(body, "cron", true, out _, out error));
            Assert.Contains("'cron'", error!);
        }

        [Fact]
        public void ARequiredTextFieldThatIsMissingOrNull_IsRefused_AnOptionalOneIsEmpty()
        {
            SchedulerBody.TryParse("{}", out JObject? body, out _);
            Assert.False(SchedulerBody.Text(body, "name", true, out string value, out string? error));
            Assert.Equal("", value);
            Assert.Contains("'name'", error!);
            Assert.Contains("required", error!, StringComparison.OrdinalIgnoreCase);

            Assert.True(SchedulerBody.Text(body, "payload", false, out string optional, out error));
            Assert.Equal("", optional);
            Assert.Null(error);

            SchedulerBody.TryParse("{\"name\":null}", out body, out _);
            Assert.False(SchedulerBody.Text(body, "name", true, out _, out error));
            Assert.Contains("required", error!, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ATimestampStandingAloneAsATextField_StaysTheStringItWasTypedAs()
        {
            // The JObject.Parse date-token fault Klives named on PRs #51/#52/#54: a string that is
            // only a timestamp must be delivered exactly as typed, not turned into a Date token.
            const string raw = "{\"payload\":\"2026-12-30T10:00:00Z\"}";
            Assert.True(SchedulerBody.TryParse(raw, out JObject? body, out string? error), error);
            Assert.True(SchedulerBody.Text(body, "payload", false, out string value, out error));
            Assert.Null(error);
            Assert.Equal("2026-12-30T10:00:00Z", value);
            Assert.Equal(JTokenType.String, body!["payload"]!.Type);
        }

        [Fact]
        public void ADateTokenFromABodyParsedElsewhere_IsRenderedBackToIsoText_NeverRefused()
        {
            // Defence in depth: if a JObject was built by another parser (a Date token), the text
            // is its round-trip ISO form rather than "not a string".
            var body = new JObject { ["payload"] = new JValue(new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc)) };
            Assert.True(SchedulerBody.Text(body, "payload", false, out string value, out string? error), error);
            Assert.Contains("2026-12-30", value);
        }

        [Fact]
        public void AFlagFieldAcceptsOnlyARealJsonBoolean()
        {
            SchedulerBody.TryParse("{\"enabled\":true}", out JObject? body, out _);
            Assert.True(SchedulerBody.Flag(body, "enabled", false, out bool flag, out string? error));
            Assert.Null(error);
            Assert.True(flag);

            SchedulerBody.TryParse("{}", out body, out _);
            Assert.True(SchedulerBody.Flag(body, "enabled", true, out flag, out error));
            Assert.True(flag);   // the fallback
            Assert.Null(error);

            foreach (string raw in new[] { "{\"enabled\":\"true\"}", "{\"enabled\":1}", "{\"enabled\":0}", "{\"enabled\":[true]}" })
            {
                SchedulerBody.TryParse(raw, out body, out _);
                Assert.False(SchedulerBody.Flag(body, "enabled", true, out _, out error), raw);
                Assert.Contains("'enabled'", error!);
                Assert.Contains("true or false", error!, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void AnIntegerFieldRefusesAFloatOrANumericString()
        {
            SchedulerBody.TryParse("{\"count\":3}", out JObject? body, out _);
            Assert.True(SchedulerBody.Int32(body, "count", 5, out int value, out string? error));
            Assert.Equal(3, value);
            Assert.Null(error);

            SchedulerBody.TryParse("{}", out body, out _);
            Assert.True(SchedulerBody.Int32(body, "count", 5, out value, out error));
            Assert.Equal(5, value);

            foreach (string raw in new[] { "{\"count\":1.5}", "{\"count\":\"3\"}", "{\"count\":true}" })
            {
                SchedulerBody.TryParse(raw, out body, out _);
                Assert.False(SchedulerBody.Int32(body, "count", 5, out _, out error), raw);
                Assert.Contains("'count'", error!);
                Assert.Contains("whole number", error!, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ---- the bounded run log -------------------------------------------------------------

        [Fact]
        public void TheRunLogKeepsTheNewestEntries_NewestFirst_AndStaysBounded()
        {
            var log = new BoundedRunLog(capacity: 3);
            for (int i = 1; i <= 5; i++)
            {
                log.Add(new SchedulerRunRecord { Id = "r" + i, TaskId = i % 2 == 0 ? "even" : "odd", TaskName = "t" + i, Ok = true });
            }

            Assert.Equal(3, log.Count);
            var all = log.Snapshot(null, 10);
            Assert.Equal(new[] { "r5", "r4", "r3" }, all.Select(r => r.Id).ToArray());

            var even = log.Snapshot("even", 10);
            Assert.Equal(new[] { "r4" }, even.Select(r => r.Id).ToArray());
        }

        [Fact]
        public void AnEmptyOrNullRecordIsIgnored_AndTheDefaultDefaultIsTheHouseCap()
        {
            var log = new BoundedRunLog();
            log.Add(null!);
            Assert.Equal(0, log.Count);
            for (int i = 0; i < SchedulerRules.MaxRunsRetained + 20; i++) log.Add(new SchedulerRunRecord { Id = "r" + i });
            Assert.Equal(SchedulerRules.MaxRunsRetained, log.Count);
            Assert.Equal(SchedulerRules.MaxRunsRetained, log.Snapshot(null, 100000).Count);
        }

        // ---- ISO text ------------------------------------------------------------------------

        [Fact]
        public void EveryTimestampIsWrittenAsIsoUtc_AndANullOneAsNull()
        {
            Assert.Equal("2027-01-01T10:30:00.000Z", SchedulerRules.Iso(Utc(2027, 1, 1, 10, 30)));
            Assert.Null(SchedulerRules.Iso((DateTime?)null));
            Assert.Equal("2027-01-01T10:30:00.000Z", SchedulerRules.Iso((DateTime?)Utc(2027, 1, 1, 10, 30)));
        }
    }
}
