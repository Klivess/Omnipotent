using System.Globalization;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.Demiurge;

/// <summary>When a milestone was reached, or when it is expected and what that date rests on.</summary>
public sealed record MilestoneTiming(DateTime? ReachedAt, DateTime? ExpectedAt, string? Basis, bool Overdue);

/// <summary>
/// Turns a plan without real dates into a dated road. A date the plan states is used as it is; every
/// other future date comes from the Steward's own pace so far and is only an estimate. A Steward that
/// has finished nothing yet has no pace, so it gets no invented dates.
/// </summary>
public static class StewardStoryTimeline
{
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(730);
    private static readonly TimeSpan MinimumPace = TimeSpan.FromHours(1);

    public static Dictionary<string, MilestoneTiming> Estimate(IReadOnlyList<PlanMilestone> milestones,
        DateTime planStart, DateTime planWritten, DateTime now, bool running)
    {
        var result = new Dictionary<string, MilestoneTiming>(StringComparer.OrdinalIgnoreCase);
        var reached = new List<DateTime>();
        foreach (var m in milestones.Where(m => m.Status == MilestoneStatus.Done))
        {
            var at = ReachedAt(m);
            if (at.HasValue) reached.Add(at.Value);
            result[m.ID] = new(at, null, null, false);
        }

        TimeSpan pace = TimeSpan.Zero;
        DateTime cursor = now;
        if (running && reached.Count > 0)
        {
            DateTime last = reached.Max();
            pace = Max((last - planStart) / reached.Count, MinimumPace);
            // Longer without a finish than usual means the pace has slowed: the current milestone moves
            // out with the wait, and the later ones use the slower pace too.
            TimeSpan waited = Max(now - last, TimeSpan.Zero);
            pace = Max(pace, (now - planStart) / (reached.Count + 1));
            cursor = last + Max(pace, waited * 1.25);
            if (cursor < now) cursor = now;
        }

        bool first = true;
        foreach (var m in InWorkingOrder(milestones.Where(m => m.Status != MilestoneStatus.Done).ToList()))
        {
            DateTime? stated = ParseTarget(m.Target, planStart, planWritten);
            bool overdue = running && stated < now;
            if (!running) { result[m.ID] = new(null, stated, stated == null ? null : "target", false); continue; }

            DateTime? expected = null;
            string? basis = null;
            if (stated is { } date && !overdue) { expected = date; basis = "target"; if (date > cursor) cursor = date; }
            else if (pace > TimeSpan.Zero)
            {
                if (!first) cursor += pace;
                expected = cursor;
                basis = "pace";
            }
            first = false;
            // Nothing can finish before what it depends on.
            foreach (string dep in m.DependsOn)
                if (result.TryGetValue(dep, out var before) && before.ExpectedAt > expected)
                {
                    expected = before.ExpectedAt;
                    basis = "pace";
                }
            if (expected > now + Horizon) { expected = null; basis = null; }
            result[m.ID] = new(null, expected, basis, overdue);
        }
        return result;
    }

    /// <summary>Done milestones first in the order they were reached, then the rest in working order.</summary>
    public static List<PlanMilestone> InRoadOrder(IReadOnlyList<PlanMilestone> milestones) =>
        milestones.Where(m => m.Status == MilestoneStatus.Done).OrderBy(m => ReachedAt(m) ?? DateTime.MinValue).ThenBy(m => m.Order)
            .Concat(InWorkingOrder(milestones.Where(m => m.Status != MilestoneStatus.Done).ToList())).ToList();

    /// <summary>The evidence that completed it, not a later edit of the plan.</summary>
    public static DateTime? ReachedAt(PlanMilestone m)
    {
        var evidence = m.Evidence.Where(e => m.UpdatedAt == null || e.RecordedAt <= m.UpdatedAt.Value.AddMinutes(1))
            .Select(e => (DateTime?)e.RecordedAt).DefaultIfEmpty(null).Max();
        return evidence ?? m.UpdatedAt;
    }

    private static List<PlanMilestone> InWorkingOrder(List<PlanMilestone> open)
    {
        var waiting = open.OrderByDescending(m => m.Status is MilestoneStatus.InProgress or MilestoneStatus.Blocked)
            .ThenBy(m => m.Order).ToList();
        var ordered = new List<PlanMilestone>();
        while (waiting.Count > 0)
        {
            // The plan store refuses cycles; the fallback keeps an old plan from looping here.
            var next = waiting.FirstOrDefault(m => !m.DependsOn.Any(dep =>
                waiting.Any(w => w != m && string.Equals(w.ID, dep, StringComparison.OrdinalIgnoreCase)))) ?? waiting[0];
            waiting.Remove(next);
            ordered.Add(next);
        }
        return ordered;
    }

    /// <summary>
    /// A date from a free-text target, or null when it states a condition ("after the data feed") or
    /// anything not certain. Relative wording counts from when the plan was written; "day 5" and
    /// "week 2" count from the start of the plan.
    /// </summary>
    public static DateTime? ParseTarget(string? target, DateTime planStart, DateTime planWritten)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        string text = Regex.Replace(target.Trim().TrimEnd('.').ToLowerInvariant(), @"^(?:by|before|due|on|target:?|eta:?|around|about|~)\s+", "");
        text = Regex.Replace(text, @"^(?:the\s+)", "");
        text = Regex.Replace(text, @"(?<=\d)(?:st|nd|rd|th)\b", "");

        string[] full = ["yyyy-MM-dd", "yyyy/MM/dd", "d MMM yyyy", "d MMMM yyyy", "MMM d yyyy", "MMMM d yyyy", "MMM d, yyyy", "MMMM d, yyyy",
            "yyyy-MM-dd'T'HH:mm'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd HH:mm"];
        if (DateTime.TryParseExact(text.ToUpperInvariant(), full, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var exact))
            return EndOfDay(exact, text);
        string[] yearless = ["d MMM", "d MMMM", "MMM d", "MMMM d"];
        if (DateTime.TryParseExact(text + " " + planWritten.Year, yearless.Select(f => f + " yyyy").ToArray(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var partial))
            // A January date written in December means next January.
            return EndOfDay(partial < planWritten.Date.AddDays(-31) ? partial.AddYears(1) : partial, text);

        var within = Regex.Match(text, @"^(?:within|in)\s+(\d{1,3})\s*(hour|day|week|month)s?$");
        if (within.Success) return Add(planWritten, int.Parse(within.Groups[1].Value, CultureInfo.InvariantCulture), within.Groups[2].Value);
        var counted = Regex.Match(text, @"^(?:end of\s+)?(day|week|month)\s+(\d{1,3})$");
        if (counted.Success) return Add(planStart, int.Parse(counted.Groups[2].Value, CultureInfo.InvariantCulture), counted.Groups[1].Value);
        return text switch
        {
            "today" or "end of day" or "eod" => planWritten.Date.AddDays(1),
            "tomorrow" => planWritten.Date.AddDays(2),
            "end of week" or "end of the week" or "end of this week" or "this week" =>
                planWritten.Date.AddDays((7 - (int)planWritten.DayOfWeek) % 7 + 1),
            "end of month" or "end of the month" or "end of this month" or "this month" =>
                new DateTime(planWritten.Year, planWritten.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1),
            _ => null,
        };
    }

    private static DateTime EndOfDay(DateTime date, string text) => text.Contains(':') ? date : date.Date.AddDays(1).AddMinutes(-1);

    private static DateTime Add(DateTime from, int n, string unit) => unit switch
    {
        "hour" => from.AddHours(n),
        "day" => from.AddDays(n),
        "week" => from.AddDays(7 * n),
        _ => from.AddMonths(n),
    };

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
