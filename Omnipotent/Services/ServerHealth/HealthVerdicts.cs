namespace Omnipotent.Services.ServerHealth
{
    internal static class HealthVerdicts
    {
        private static readonly TimeSpan SettlingIn = TimeSpan.FromMinutes(2);

        /// <summary>The state of the machine in one line, from the worst thing going on.</summary>
        internal static HealthVerdict For(HealthNow look, TimeSpan up)
        {
            var worst = look.Open
                .OrderBy(incident => incident.Severity == HealthTone.Crit ? 0 : 1)
                .ThenBy(incident => incident.StartedMs)
                .FirstOrDefault();
            if (worst != null)
            {
                int others = look.Open.Count - 1;
                return new HealthVerdict
                {
                    Tone = worst.Severity,
                    Title = worst.Title,
                    Detail = others > 0 ? $"{worst.Detail} {(others == 1 ? "One other thing needs" : $"{others} other things need")} attention." : worst.Detail,
                };
            }

            string figures = $"Processor {Figure(look.Cpu.Avg5mPct)}, memory {Figure(look.Memory.UsedPct)}.";
            var lately = Lately(look);
            if (lately.Count > 0)
                return new HealthVerdict
                {
                    Tone = lately[0].Tone,
                    Title = lately[0].Title,
                    Detail = string.Join(' ', lately.Skip(1).Select(other => other.Title + ".").Prepend(lately[0].Detail).Append(figures).Where(text => text.Length > 0)),
                };
            if (up < SettlingIn)
                return new HealthVerdict { Title = "Omnipotent is starting up", Detail = $"Busy is normal for the first few minutes. {figures}" };

            var top = look.Consumers.FirstOrDefault();
            if (look.Cpu.Avg5mPct >= 75 && top != null)
                return new HealthVerdict
                {
                    Title = $"Busy but healthy, {(top.Cpu5mPct >= look.Cpu.Avg5mPct / 2 ? "mostly" : "shared by many, led by")} {HealthRules.InSentence(top.Key, top.Name)}",
                    Detail = $"{HealthRules.AtStart(top.Key, top.Name)} used {Figure(top.Cpu5mPct)} of the processor over the last five minutes. {figures}",
                };
            return new HealthVerdict { Title = "The server is healthy", Detail = figures };
        }

        /// <summary>What is over already but too recent for "healthy": one line for each kind of thing, the most serious first, then the newest.</summary>
        private static List<(string Tone, string Title, string Detail)> Lately(HealthNow look) => look.Lately
            .GroupBy(incident => incident.Kind switch
            {
                "stall" => incident.Title.StartsWith("Omnipotent", StringComparison.Ordinal) ? "Omnipotent froze" : "The server froze",
                "shutdown" => "The server went down without warning",
                "out-of-memory" => "Windows ran out of memory",
                "omnipotent-crash" => incident.Title,
                _ => incident.Title + ", reported",
            })
            .Select(same => Line(same.Key, same.ToList(), look.AtMs))
            .OrderBy(line => line.Tone == HealthTone.Crit ? 0 : 1)
            .ToList();

        /// <param name="same">Newest first.</param>
        private static (string Tone, string Title, string Detail) Line(string what, List<Incident> same, long nowMs)
        {
            var newest = same[0];
            string tone = same.Exists(incident => incident.Severity == HealthTone.Crit) ? HealthTone.Crit : HealthTone.Warn;
            string within = Within(nowMs - same.Min(incident => incident.StartedMs));
            if (newest.Kind == "stall")
            {
                // Several freezes shortly after one another are one incident, which ended with the last of them.
                int times = same.Sum(incident => HealthRules.TimesFroze(incident.Title));
                string last = Ago(newest.EndedMs ?? newest.StartedMs, nowMs), longest = HealthRules.Seconds(same.Max(incident => incident.Peak) ?? 0);
                return times == 1 ? (tone, $"{what} for {longest}, {last}", newest.Detail)
                    : (tone, $"{what} {HealthRules.Times(times)} {within}", $"The longest took {longest}, and the last was {last}.");
            }
            // An error that keeps coming back is one incident too. Only the server going down is told by when it began.
            string when = Ago(newest.Kind == "shutdown" ? newest.StartedMs : newest.EndedMs ?? newest.StartedMs, nowMs), detail = newest.Kind == "shutdown" ? $"{newest.Title}. {newest.Detail}".TrimEnd() : newest.Detail;
            return same.Count == 1 ? (tone, $"{what} {when}", detail)
                : (tone, $"{what} {HealthRules.Times(same.Count)} {within}", $"The last time was {when}. {detail}".TrimEnd());
        }

        private static string Ago(long atMs, long nowMs) => HealthRules.Span(TimeSpan.FromMilliseconds(Math.Max(0, nowMs - atMs))) + " ago";

        private static string Within(long ms)
        {
            double hours = Math.Ceiling(ms / 3_600_000.0);
            return "in the last " + (hours <= 1 ? "hour" : hours <= 12 ? $"{hours:0} hours" : hours <= 24 ? "day" : $"{Math.Ceiling(hours / 24):0} days");
        }

        private static string Figure(double pct) => double.IsFinite(pct) ? $"{pct:0}%" : "not known";
    }
}
