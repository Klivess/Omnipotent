using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge.Stimulus
{
    /// <summary>
    /// The timers of a Steward that go off within a day, for the brief of a waking agent. Agents made timers and forgot
    /// them: nothing they saw on waking said that one existed, so they set a second or sat waiting for a moment
    /// that was already taken care of.
    /// </summary>
    internal static class UpcomingTimers
    {
        private const int Shown = 12;

        /// <summary>When a timer first goes off and how often after that. False for a start time that is no time.</summary>
        internal static bool TryReadSpec(StimulusHookRecord hook, out DateTime firstRunUtc, out TimeSpan period)
        {
            JObject spec;
            try { spec = JObject.Parse(string.IsNullOrWhiteSpace(hook.SourceSpecJson) ? "{}" : hook.SourceSpecJson); }
            catch { spec = new JObject(); }
            int seconds = Math.Clamp(spec["intervalSeconds"]?.Value<int?>() ?? 3600, 5, 365 * 24 * 60 * 60);
            period = TimeSpan.FromSeconds(seconds);
            firstRunUtc = hook.CreatedAt.ToUniversalTime().AddSeconds(seconds);
            if (spec["firstRunUtc"] is not JToken first) return true;
            if (first.Type == JTokenType.Date) { firstRunUtc = first.Value<DateTime>().ToUniversalTime(); return true; }
            if (first.Type != JTokenType.String || !DateTimeOffset.TryParse(first.Value<string>(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return false;
            firstRunUtc = parsed.UtcDateTime;
            return true;
        }

        /// <summary>One line for each timer due within a day, the soonest first; empty when there is none. Times are
        /// absolute, and one that goes off all the time has no time at all, so the text changes only when something did.</summary>
        /// <param name="agentID">Only the timers that wake this agent; null for those of the whole Steward.</param>
        public static string Describe(IEnumerable<StimulusHookRecord> hooks, DateTime now, string? agentID = null)
        {
            var due = new List<(DateTime Next, TimeSpan Period, StimulusHookRecord Hook)>();
            foreach (var hook in hooks)
            {
                if (!hook.Enabled || !hook.SourceKind.Equals("timer", StringComparison.OrdinalIgnoreCase)) continue;
                if (agentID != null && !string.Equals(hook.DestinationAgentID, agentID, StringComparison.OrdinalIgnoreCase)) continue;
                if (!TryReadSpec(hook, out var first, out var period)) continue;
                DateTime next = now < first ? first : first.AddTicks(((now - first).Ticks / period.Ticks + 1) * period.Ticks);
                if (next - now <= TimeSpan.FromDays(1)) due.Add((next, period, hook));
            }
            if (due.Count == 0) return "";
            var text = new StringBuilder();
            foreach (var (next, period, hook) in due.OrderBy(d => d.Next).ThenBy(d => d.Hook.HookID, StringComparer.Ordinal).Take(Shown))
            {
                string what = string.Join(" ", hook.RecognitionCriterion.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                text.Append("- ").Append(period < TimeSpan.FromHours(1) ? $"every {Length(period)}" : $"{TemporalFormat.StampMinute(next)}, then every {Length(period)}")
                    .Append(agentID == null && hook.DestinationAgentID != "commander" ? $" (wakes {hook.DestinationAgentID})" : "")
                    .Append(": ").AppendLine(what.Length == 0 ? "(no purpose was written down)" : what.Length <= 200 ? what : what[..200] + "…");
            }
            if (due.Count > Shown) text.AppendLine($"- and {due.Count - Shown} more: list your hooks to see them");
            return text.ToString().TrimEnd();
        }

        private static string Length(TimeSpan period) =>
            period.TotalDays >= 1 && period.TotalDays % 1 == 0 ? Count((int)period.TotalDays, "day")
            : period.TotalHours >= 1 && period.TotalHours % 1 == 0 ? Count((int)period.TotalHours, "hour")
            : period.TotalMinutes >= 1 ? Count((int)Math.Round(period.TotalMinutes), "minute") : Count((int)period.TotalSeconds, "second");

        private static string Count(int n, string unit) => n == 1 ? unit : $"{n} {unit}s";
    }
}
