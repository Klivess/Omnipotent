namespace Omnipotent.Data_Handling
{
    /// <summary>
    /// One shared vocabulary for rendering time to LLM agents. Every message an agent reads and
    /// every event/artifact/memory it is shown carries a timestamp in THIS format, so the model
    /// builds a consistent temporal picture: absolute wall-clock is always UTC and marked as such,
    /// and long-lived items also carry a human-scale relative age ("3h ago") so the model doesn't
    /// have to do date arithmetic to notice staleness.
    /// </summary>
    public static class TemporalFormat
    {
        /// <summary>Current wall-clock, second precision: "2026-07-12 18:04:33 UTC".</summary>
        public static string NowStamp() => Stamp(DateTime.UtcNow);

        /// <summary>Absolute stamp, second precision: "2026-07-12 18:04:33 UTC". Unspecified kinds are
        /// treated as UTC (every store in this codebase writes DateTime.UtcNow).</summary>
        public static string Stamp(DateTime value) => AsUtc(value).ToString("yyyy-MM-dd HH:mm:ss") + " UTC";

        /// <summary>Absolute stamp, minute precision, for dense line-per-item renderings: "2026-07-12 18:04 UTC".</summary>
        public static string StampMinute(DateTime value) => AsUtc(value).ToString("yyyy-MM-dd HH:mm") + " UTC";

        /// <summary>Human-scale age relative to now: "just now", "5m ago", "3h 20m ago", "12d 4h ago".
        /// A future instant renders as "in 5m" etc. (used for retry/expiry times).</summary>
        public static string Age(DateTime value) => Age(value, DateTime.UtcNow);

        internal static string Age(DateTime value, DateTime nowUtc)
        {
            var delta = nowUtc - AsUtc(value);
            bool future = delta < TimeSpan.Zero;
            if (future) delta = -delta;
            string span = delta < TimeSpan.FromSeconds(60)
                ? (future ? "under 1m" : "just now")
                : Span(delta);
            if (!future) return span == "just now" ? span : span + " ago";
            return "in " + span;
        }

        /// <summary>A bare human-scale duration ("3h 20m", "12d 4h", "45m") with no ago/in framing —
        /// for lateness notes, elapsed-time reports and trend windows.</summary>
        public static string Span(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero) delta = -delta;
            if (delta < TimeSpan.FromMinutes(1)) return $"{Math.Max(1, (int)delta.TotalSeconds)}s";
            if (delta < TimeSpan.FromHours(1)) return $"{(int)delta.TotalMinutes}m";
            if (delta < TimeSpan.FromHours(48)) return $"{(int)delta.TotalHours}h {delta.Minutes}m";
            return $"{(int)delta.TotalDays}d {delta.Hours}h";
        }

        /// <summary>Absolute + relative in one: "2026-07-12 18:04 UTC (3h 20m ago)".</summary>
        public static string StampWithAge(DateTime value) => $"{StampMinute(value)} ({Age(value)})";

        /// <summary>The current-time header line agents get at the top of a turn/wake:
        /// "Saturday 2026-07-12 18:04:33 UTC". Includes the weekday because scheduling
        /// reasoning ("is it a weekend?") is otherwise a silent failure mode.</summary>
        public static string ClockLine() => DateTime.UtcNow.ToString("dddd yyyy-MM-dd HH:mm:ss") + " UTC";

        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    /// <summary>
    /// The parsing counterpart of <see cref="TemporalFormat"/>: turns the time expressions agents
    /// naturally produce ("in 2h30m", "45m", "7d", "2026-07-15 09:00") into UTC instants and
    /// durations. One shared grammar so schedule_task, recall since/until and query_events all
    /// accept the same forms.
    /// </summary>
    public static class TemporalParse
    {
        private static readonly System.Text.RegularExpressions.Regex DurationRegex = new(
            @"^\s*(?:in\s+)?(?:(\d+)\s*d)?\s*(?:(\d+)\s*h)?\s*(?:(\d+)\s*m)?\s*(?:(\d+)\s*s)?\s*(?:ago)?\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>Parses a duration like "2h30m", "45m", "1d 6h", "90s" (units d/h/m/s; at least one required).</summary>
        public static bool TryParseDuration(string? text, out TimeSpan duration)
        {
            duration = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var m = DurationRegex.Match(text);
            if (!m.Success || (!m.Groups[1].Success && !m.Groups[2].Success && !m.Groups[3].Success && !m.Groups[4].Success))
                return false;
            // \d+ is unbounded: a number or total too large for a TimeSpan is "could not parse",
            // never an exception thrown into the agent tool that asked.
            long days = 0, hours = 0, minutes = 0, seconds = 0;
            if ((m.Groups[1].Success && !long.TryParse(m.Groups[1].Value, out days))
                || (m.Groups[2].Success && !long.TryParse(m.Groups[2].Value, out hours))
                || (m.Groups[3].Success && !long.TryParse(m.Groups[3].Value, out minutes))
                || (m.Groups[4].Success && !long.TryParse(m.Groups[4].Value, out seconds)))
                return false;
            try
            {
                long totalSeconds = checked(days * 86_400 + hours * 3_600 + minutes * 60 + seconds);
                if (totalSeconds > (long)TimeSpan.MaxValue.TotalSeconds) return false;
                duration = TimeSpan.FromTicks(checked(totalSeconds * TimeSpan.TicksPerSecond));
            }
            catch (OverflowException) { return false; }
            return duration > TimeSpan.Zero;
        }

        /// <summary>
        /// Parses a FUTURE instant for scheduling: "in 2h30m"/"45m" (relative to now), or an absolute
        /// date-time treated as UTC ("2026-07-15 09:00"). A time-of-day ("09:00") or a month and day
        /// with no year ("Jan 5 09:00") that falls in the past rolls forward to its next occurrence
        /// (tomorrow, or that date next year); an explicitly dated past instant
        /// is returned as-is for the caller to reject with a useful message.
        /// </summary>
        public static bool TryParseFutureInstant(string? text, DateTime nowUtc, out DateTime instantUtc)
        {
            instantUtc = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (TryParseDuration(text, out var span))
            {
                if (span > DateTime.MaxValue - nowUtc) return false;
                instantUtc = nowUtc + span;
                return true;
            }
            // The digits of a UTC offset ("09:00-05:00", "09:00 -0500") are not a date or a year.
            string undated = TimeZoneRegex.Replace(text, " ", 1);
            // A 4-digit year, or a third two-digit date part ("1/5/27"), names the year.
            bool hasExplicitYear = System.Text.RegularExpressions.Regex.IsMatch(undated, @"\d{4}")
                || System.Text.RegularExpressions.Regex.IsMatch(undated, @"\d{1,2}\s*[-/]\s*\d{1,2}\s*[-/]\s*\d{2}\b");
            bool hasDateComponent = hasExplicitYear
                || System.Text.RegularExpressions.Regex.IsMatch(undated, @"\d{1,2}\s*[-/]\s*\d{1,2}")
                || System.Text.RegularExpressions.Regex.IsMatch(undated, @"(?i)\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)");
            if (hasDateComponent && !hasExplicitYear)
            {
                // Month and day with no year ("Jan 5 09:00", "01/05 09:00"). DateTime.TryParse is no
                // guide here: it reads "Jan 5 09:00" as 05:09 today and refuses "01/05 09:00". Read
                // the exact forms instead; the next occurrence is that date in the caller's year or a
                // later one, never the past date walked forward a day at a time to tomorrow.
                if (!TryParseMonthDay(undated, out int month, out int day, out TimeSpan timeOfDay)
                    || !TryReadUtcOffset(text, out TimeSpan offset)) return false;
                // From last year: "Dec 31 23:00-05:00" is already 1 January in UTC.
                for (int year = Math.Max(2, nowUtc.Year - 1); year <= nowUtc.Year + 8 && year <= DateTime.MaxValue.Year; year++)
                {
                    if (day > DateTime.DaysInMonth(year, month)) continue; // 29 Feb
                    var candidate = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc) + timeOfDay - offset;
                    if (candidate > nowUtc) { instantUtc = candidate; return true; }
                }
                return false;
            }
            if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed))
            {
                if (!hasDateComponent)
                {
                    // Bare time-of-day: DateTime.TryParse resolves "09:00" against the
                    // machine's real today, but the instant must be anchored to the
                    // caller's reference date (they can differ — tests, replays).
                    parsed = DateTime.SpecifyKind(nowUtc.Date + parsed.TimeOfDay, DateTimeKind.Utc);
                    while (parsed <= nowUtc) parsed = parsed.AddDays(1);
                }
                instantUtc = parsed;
                return true;
            }
            return false;
        }

        /// <summary>A UTC offset or UTC marker directly after a time: "09:00-05:00", "9pm -0500", "09:00Z".
        /// An hours-only offset counts only at the end of the text, so a day number is never taken for one.</summary>
        private static readonly System.Text.RegularExpressions.Regex TimeZoneRegex = new(
            @"(?<=\d:\d{2}(?::\d{2}(?:\.\d+)?)?(?:\s*[ap]m)?|\d\s*[ap]m)\s*(?:(?:z|utc|gmt)\b|(?<sign>[+-])(?:(?<h>\d{2}):?(?<m>\d{2})(?=[\s,]|$)|(?<h>\d{1,2})\s*$))",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>The UTC offset written after the time, zero when there is none; false when it is out of range.</summary>
        private static bool TryReadUtcOffset(string text, out TimeSpan offset)
        {
            offset = TimeSpan.Zero;
            var m = TimeZoneRegex.Match(text);
            if (!m.Success || !m.Groups["sign"].Success) return true;
            int minutes = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : 0;
            offset = new TimeSpan(int.Parse(m.Groups["h"].Value), minutes, 0);
            if (minutes > 59 || offset > TimeSpan.FromHours(14)) return false;
            if (m.Groups["sign"].Value == "-") offset = -offset;
            return true;
        }

        private static readonly string[] MonthDayFormats = BuildMonthDayFormats();

        private static string[] BuildMonthDayFormats()
        {
            string[] dates = { "MMM d", "MMMM d", "d MMM", "d MMMM", "M/d", "M-d" };
            string[] times = { "", " H:mm", " H:mm:ss", " h:mm tt", " h:mmtt", " htt", " h tt" };
            var formats = new List<string>();
            foreach (var d in dates)
                foreach (var t in times)
                {
                    formats.Add("yyyy " + d + t);
                    if (t.Length > 0) formats.Add("yyyy" + t + " " + d);
                }
            return formats.ToArray();
        }

        /// <summary>Reads a month and day with no year ("Jan 5", "5 January 09:00", "01/05 9:30 pm", "09:00 Jan 5").</summary>
        private static bool TryParseMonthDay(string text, out int month, out int day, out TimeSpan timeOfDay)
        {
            month = day = 0;
            timeOfDay = default;
            string normal = System.Text.RegularExpressions.Regex.Replace(text.Replace(',', ' '), @"(?i)\bat\b", " ");
            normal = System.Text.RegularExpressions.Regex.Replace(normal, @"\s+", " ").Trim();
            // A leap year, so "Feb 29" reads; the caller picks the real year.
            if (!DateTime.TryParseExact("2000 " + normal, MonthDayFormats, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var value))
                return false;
            month = value.Month;
            day = value.Day;
            timeOfDay = value.TimeOfDay;
            return true;
        }

        /// <summary>
        /// Parses a PAST instant for time filters (since/until): a bare duration means "that long
        /// ago" ("7d" → now-7d), or an absolute date-time treated as UTC.
        /// </summary>
        public static bool TryParsePastInstant(string? text, DateTime nowUtc, out DateTime instantUtc)
        {
            instantUtc = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (TryParseDuration(text, out var span))
            {
                if (span > nowUtc - DateTime.MinValue) return false;
                instantUtc = nowUtc - span;
                return true;
            }
            if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed))
            {
                instantUtc = parsed;
                return true;
            }
            return false;
        }
    }
}
