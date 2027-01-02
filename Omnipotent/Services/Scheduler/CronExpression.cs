using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Omnipotent.Services.Scheduler
{
    /// <summary>
    /// A five-field cron expression (minute hour day-of-month month day-of-week) with the usual
    /// syntax: "*", a value, a list "a,b", a range "a-b", and a step "*/n" or "a-b/n". The macros
    /// @hourly/@daily/@weekly/@monthly/@yearly (and @midnight) are accepted. Everything is
    /// evaluated in UTC, so there is no daylight-saving skip or repeat.
    ///
    /// This is the piece Omnipotent had nowhere: a search of the tree for a cron parser found
    /// only a regex class named CamelAcronym (SpeechSegmenter.cs). TimeManager can hold a task
    /// for one DateTime only and retires it after it fires; KliveAgent's scheduler repeats a
    /// relative interval and only to fire an agent turn. Nothing could say "every weekday at
    /// 09:00".
    /// </summary>
    public sealed class CronExpression
    {
        /// <summary>How far ahead NextOccurrenceUtc will look (a leap-year's worth, plus slack).</summary>
        public const int MaxSearchDays = 366 * 4 + 1;

        private readonly bool[] minuteSet = new bool[60];
        private readonly bool[] hourSet = new bool[24];
        private readonly bool[] domSet = new bool[32];
        private readonly bool[] monthSet = new bool[13];
        private readonly bool[] dowSet = new bool[8];   // 7 is Sunday too; normalised in DayMatches
        private int[] minutes = Array.Empty<int>();     // ascending, filled by BuildIndexes after parsing
        private int[] hours = Array.Empty<int>();       // ascending, filled by BuildIndexes after parsing
        private readonly bool domRestricted;
        private readonly bool dowRestricted;

        /// <summary>The expression as parsed (macros expanded).</summary>
        public string Expression { get; }

        private CronExpression(string expression, bool domRestricted, bool dowRestricted)
        {
            Expression = expression;
            this.domRestricted = domRestricted;
            this.dowRestricted = dowRestricted;
        }

        /// <summary>Builds the ascending minute/hour index. Called once, after every field has
        /// been parsed: the constructor runs BEFORE TryParseField fills the sets, so the index
        /// must not be built there (a bug that made every expression answer "matches no time").</summary>
        private void BuildIndexes()
        {
            minutes = Enumerable.Range(0, 60).Where(i => minuteSet[i]).ToArray();
            hours = Enumerable.Range(0, 24).Where(i => hourSet[i]).ToArray();
        }

        // ---- parsing --------------------------------------------------------------------------

        public static bool TryParse(string? expression, out CronExpression? cron, out string? error)
        {
            cron = null;
            error = null;
            string text = (expression ?? "").Trim();
            if (text.Length == 0) { error = "A cron expression is required."; return false; }
            if (text.Length > 200) { error = "The cron expression is too long (200 characters at most)."; return false; }

            string? macro = Macro(text);
            if (macro != null) text = macro;

            string[] parts = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 5)
            {
                error = "A cron expression has 5 fields: minute hour day-of-month month day-of-week.";
                return false;
            }

            var cron0 = new CronExpression(text, parts[2].Trim() != "*", parts[4].Trim() != "*");
            if (!TryParseField(parts[0], 0, 59, cron0.minuteSet, "minute", out error)) return false;
            if (!TryParseField(parts[1], 0, 23, cron0.hourSet, "hour", out error)) return false;
            if (!TryParseField(parts[2], 1, 31, cron0.domSet, "day-of-month", out error)) return false;
            if (!TryParseField(parts[3], 1, 12, cron0.monthSet, "month", out error)) return false;
            if (!TryParseField(parts[4], 0, 7, cron0.dowSet, "day-of-week", out error)) return false;

            cron0.BuildIndexes();
            if (cron0.hours.Length == 0 || cron0.minutes.Length == 0)
            {
                error = "The cron expression matches no time.";
                return false;
            }
            if (!cron0.monthSet.Any(m => m) || !cron0.domSet.Any(d => d) || !cron0.dowSet.Any(d => d))
            {
                error = "The cron expression matches no day.";
                return false;
            }
            cron = cron0;
            return true;
        }

        private static string? Macro(string text)
        {
            switch (text.ToLowerInvariant())
            {
                case "@yearly":
                case "@annually": return "0 0 1 1 *";
                case "@monthly": return "0 0 1 * *";
                case "@weekly": return "0 0 * * 0";
                case "@daily":
                case "@midnight": return "0 0 * * *";
                case "@hourly": return "0 * * * *";
                default: return null;
            }
        }

        private static bool TryParseField(string field, int min, int max, bool[] set, string fieldName, out string? error)
        {
            error = null;
            foreach (string rawPiece in field.Split(','))
            {
                string piece = rawPiece.Trim();
                if (piece.Length == 0)
                {
                    error = $"The {fieldName} field has an empty list item.";
                    return false;
                }

                int step = 1;
                string range = piece;
                int slash = piece.IndexOf('/');
                if (slash >= 0)
                {
                    range = piece[..slash];
                    if (!int.TryParse(piece[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1)
                    {
                        error = $"The {fieldName} field has an invalid step '{piece}'.";
                        return false;
                    }
                    if (step > max - min + 1) step = max - min + 1;
                }

                int from, to;
                if (range == "*")
                {
                    from = min; to = max;
                }
                else
                {
                    int dash = range.IndexOf('-');
                    if (dash > 0)
                    {
                        if (!int.TryParse(range[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out from) ||
                            !int.TryParse(range[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out to))
                        {
                            error = $"The {fieldName} field has an invalid range '{piece}'.";
                            return false;
                        }
                    }
                    else
                    {
                        if (!int.TryParse(range, NumberStyles.None, CultureInfo.InvariantCulture, out from))
                        {
                            error = $"The {fieldName} field has an invalid value '{piece}'.";
                            return false;
                        }
                        // "5/15" means "from 5 to the end, every 15".
                        to = slash >= 0 ? max : from;
                    }
                }

                if (from < min || from > max || to < min || to > max)
                {
                    error = $"The {fieldName} field value in '{piece}' must be between {min} and {max}.";
                    return false;
                }
                if (to < from)
                {
                    error = $"The {fieldName} field range '{piece}' runs backwards.";
                    return false;
                }

                for (int value = from; value <= to; value += step) set[value] = true;
            }
            return true;
        }

        // ---- evaluation -----------------------------------------------------------------------

        private bool DayMatches(DateTime day)
        {
            bool domOk = domSet[day.Day];
            int weekday = (int)day.DayOfWeek;              // Sunday = 0
            bool dowOk = dowSet[weekday] || (weekday == 0 && dowSet[7]);
            // The usual cron rule: when both day fields are restricted either may match; when only
            // one is, that one decides.
            if (domRestricted && dowRestricted) return domOk || dowOk;
            if (domRestricted) return domOk;
            if (dowRestricted) return dowOk;
            return true;
        }

        /// <summary>The first minute this expression matches that is strictly after
        /// <paramref name="afterUtc"/>, or null when it matches nothing in the next four years.
        /// The result is a UTC DateTime on a whole minute.</summary>
        public DateTime? NextOccurrenceUtc(DateTime afterUtc)
        {
            DateTime start = DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc);
            DateTime cursor = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, DateTimeKind.Utc)
                .AddMinutes(1);
            DateTime firstDay = cursor.Date;
            for (int offset = 0; offset < MaxSearchDays; offset++)
            {
                DateTime day = firstDay.AddDays(offset);
                if (!monthSet[day.Month]) continue;
                if (!DayMatches(day)) continue;
                foreach (int hour in hours)
                {
                    DateTime hourStart = day.AddHours(hour);
                    foreach (int minute in minutes)
                    {
                        DateTime candidate = hourStart.AddMinutes(minute);
                        if (candidate >= cursor) return candidate;
                    }
                }
            }
            return null;
        }

        public override string ToString() => Expression;
    }
}
