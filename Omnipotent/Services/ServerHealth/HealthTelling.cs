using System.Globalization;

namespace Omnipotent.Services.ServerHealth
{
    /// <summary>
    /// Decides what Klives hears about on Discord, and when. Never makes the rules wait: a message is on its way on its
    /// own, at most one at a time. What was told is kept with the incidents, so a restart does not tell it again.
    /// </summary>
    internal sealed class HealthTelling
    {
        private const long MinuteMs = 60_000, DayMs = 24 * 60 * MinuteMs;
        /// <summary>Memory fills up and empties all day. Once told, the same is no news for this long unless it is clearly worse.</summary>
        internal const long QuietMs = 3 * DayMs;
        /// <summary>A drive that was fine in between has filled up anew, which does not happen by the hour.</summary>
        private const long DriveQuietMs = DayMs;
        /// <summary>A crash is news for a day. Older ones are on the page.</summary>
        private const long EventIsNewsMs = DayMs;
        private const long GiveUpAfterMs = 3 * MinuteMs;
        /// <summary>KliveBot is up a minute or two after Omnipotent starts, and asking costs nothing.</summary>
        private const long NobodyThereMs = MinuteMs / 2;
        private static readonly long[] AfterFailureMs = { MinuteMs, 5 * MinuteMs, 15 * MinuteMs, 60 * MinuteMs };
        private const double HotterByC = 5;
        /// <summary>Errors a disk counts never go back, and a few more are no news.</summary>
        private const double TimesTheErrors = 10, MoreErrors = 10;
        private const int MostThings = 8, MostText = 3500;
        /// <summary>Discord takes 256 and refuses the whole message beyond that.</summary>
        private const int MostTitle = 220;

        private readonly IncidentTracker incidents;
        private readonly Func<string, string, bool, CancellationToken, Task<bool>> send;
        private readonly Func<long> nowMs;
        private readonly object gate = new();
        private CancellationTokenSource giveUp = new();
        private long sendingSinceMs, notBeforeMs;
        private int failures;
        private bool sent, stopped;

        /// <summary>An urgent finding and the incident it belongs to.</summary>
        private sealed record Matter(Finding Finding, IncidentRow Row, bool IsNews);

        /// <param name="send">Title, text, whether it is critical. True once it has really gone out, false when there is nobody
        /// to give it to yet. It throws when Discord would not take it.</param>
        public HealthTelling(IncidentTracker incidents, Func<string, string, bool, CancellationToken, Task<bool>> send, Func<long> nowMs)
        {
            this.incidents = incidents;
            this.send = send;
            this.nowMs = nowMs;
        }

        /// <summary>The message on its way, or the last one.</summary>
        internal Task Sending { get; private set; } = Task.CompletedTask;

        /// <summary>Called after every round of the rules, with everything they found.</summary>
        public void Consider(IReadOnlyList<Finding> findings)
        {
            try
            {
                long now = nowMs();
                lock (gate)
                {
                    if (stopped) return;
                    if (!Sending.IsCompleted)
                    {
                        // Asked to stop, but not replaced: it may still go out, and then there would be two.
                        if (Math.Abs(now - sendingSinceMs) > GiveUpAfterMs) _ = giveUp.CancelAsync();
                        return;
                    }
                    // A wait longer than the longest there is comes from a clock that was put right.
                    if (now < notBeforeMs && notBeforeMs - now <= AfterFailureMs[^1]) return;
                    var things = News(findings, now);
                    if (things.Count == 0) return;
                    var (title, text) = Write(things, now);
                    var told = things.SelectMany(thing => thing).ToList();
                    var cancel = (giveUp = new CancellationTokenSource()).Token;
                    sendingSinceMs = now;
                    Sending = Task.Run(() => SendAsync(title, text, told, cancel), CancellationToken.None);
                }
            }
            catch { /* The history is saved on this thread. No message is worth that. */ }
        }

        private async Task SendAsync(string title, string text, List<Matter> told, CancellationToken cancel)
        {
            bool gone = false, failed = false;
            try
            {
                cancel.ThrowIfCancellationRequested();
                gone = await send(title, text, told.Exists(matter => matter.Finding.Tone == HealthTone.Crit), cancel).ConfigureAwait(false);
            }
            catch { failed = true; }
            if (gone) foreach (var matter in told) incidents.MarkTold(matter.Row.Incident.Id, matter.Finding.Tone, matter.Finding.Value, matter.Finding.Unit);
            lock (gate)
            {
                if (gone) { failures = 0; sent = true; }
                else if (failed || cancel.IsCancellationRequested) notBeforeMs = nowMs() + AfterFailureMs[Math.Min(failures++, AfterFailureMs.Length - 1)];
                else notBeforeMs = nowMs() + NobodyThereMs;
            }
        }

        /// <summary>True once after a message has gone out, so that the caller saves at once that it did.</summary>
        public bool TakeSent()
        {
            lock (gate)
            {
                bool was = sent;
                sent = false;
                return was;
            }
        }

        /// <summary>Nothing new is sent afterwards. What Discord has been handed already may still go out: once
        /// <see cref="Sending"/> is done that is known, and noted when it did.</summary>
        public void Stop()
        {
            lock (gate)
            {
                stopped = true;
                _ = giveUp.CancelAsync();
            }
        }

        // ───────────────────────── what is news ─────────────────────────

        /// <summary>What Klives should hear now, the most serious first. What belongs to one thing is together.</summary>
        private List<List<Matter>> News(IReadOnlyList<Finding> findings, long now) => findings
            .Where(finding => finding.Urgent && IncidentTracker.Rank(finding.Tone) > 0)
            .Select(finding => incidents.Of(finding) is { } row ? new Matter(finding, row, IsNews(finding, row, now)) : null).OfType<Matter>()
            .GroupBy(matter => matter.Finding.HappenedMs != null ? matter.Row.Incident.Id.ToString(CultureInfo.InvariantCulture) : ThingOf(matter.Finding))
            .Where(thing => thing.Any(matter => matter.IsNews))
            .Select(thing => thing.First().Finding.HappenedMs != null ? new List<Matter> { LastOf(thing) }
                : thing.OrderByDescending(matter => matter.IsNews).ThenByDescending(matter => IncidentTracker.Rank(matter.Finding.Tone)).ToList())
            .OrderByDescending(thing => IncidentTracker.Rank(thing[0].Finding.Tone))
            .ToList();

        /// <summary>Several reports of one crash, or an error that came back: the one its incident speaks of.</summary>
        private static Matter LastOf(IEnumerable<Matter> thing) => thing.OrderBy(matter => matter.Finding.Title == matter.Row.Incident.Title).ThenBy(matter => matter.Finding.HappenedMs).Last();

        /// <summary>Memory that is full and a page file that is full are one shortage.</summary>
        private static string ThingOf(Finding finding) => IsMemory(finding.Kind) ? "memory" : finding.Kind + "|" + finding.Subject;
        private static bool IsMemory(string kind) => kind is "memory" or "commit";

        private bool IsNews(Finding finding, IncidentRow row, long now)
        {
            if (finding.HappenedMs is { } happened) return row.Told == 0 && now - (finding.OverMs ?? happened) < EventIsNewsMs;

            var last = row.Told > 0 ? row : LastToldOfThing(finding);
            if (last == null || IncidentTracker.Rank(finding.Tone) > last.Told) return true;
            bool worse = (row.Told > 0 ? row : incidents.LastTold(finding.Kind, finding.Subject)) is { } same && IsClearlyWorse(finding, same);
            // He knows already. Memory can run out within minutes of being told, and he should not hear of every step.
            if (row.Told > 0) return worse && !IsMemory(finding.Kind);
            bool drive = finding.Kind == "disk-space" && last.Incident.EndedMs > last.SeenMs;
            return worse || now - last.ToldMs > (drive ? DriveQuietMs : QuietMs);
        }

        private IncidentRow? LastToldOfThing(Finding finding) => IsMemory(finding.Kind)
            ? new[] { incidents.LastTold("memory", ""), incidents.LastTold("commit", "") }.MaxBy(row => row?.ToldMs)
            : incidents.LastTold(finding.Kind, finding.Subject);

        /// <summary>Only a quarter is left of what was left when it was told, it is five degrees hotter, or there are ten times the errors.</summary>
        private static bool IsClearlyWorse(Finding finding, IncidentRow told)
        {
            // A figure that could not be read this time says nothing.
            if (finding.Value is not { } value) return false;
            // A disk that was only worn, or said no more than that something is wrong, now has errors.
            if (finding.Unit == "errors" && told.ToldUnit != "errors") return true;
            if (told.ToldValue is not { } before || told.ToldUnit != finding.Unit) return false;
            return finding.Unit switch
            {
                "errors" => value >= before * TimesTheErrors && value >= before + MoreErrors,
                "°C" => value >= before + HotterByC,
                "%" => IsQuarter(100 - value, 100 - before),
                _ => HealthRules.LowerIsWorse(finding.Kind) && IsQuarter(value, before),
            };
        }

        private static bool IsQuarter(double left, double before) => before > 0 && left <= before / 4;

        // ───────────────────────── how it is said ─────────────────────────

        private static (string Title, string Text) Write(List<List<Matter>> things, long now)
        {
            var first = things[0];
            string title = TitleOf(first[0], now);
            if (things.Count == 1) return (Shorten(title), CutAtSentence(TextOf(first, now), MostText));

            int others = things.Count - 1;
            bool standsOut = IncidentTracker.Rank(first[0].Finding.Tone) > IncidentTracker.Rank(things[1][0].Finding.Tone);
            var parts = new List<string>();
            int room = MostText - 20;
            foreach (var thing in things.Take(MostThings))
            {
                string part = $"**{TitleOf(thing[0], now)}**\n{TextOf(thing, now)}";
                if (part.Length + 2 > room)
                {
                    if (parts.Count > 0) break;
                    part = CutAtSentence(part, room);
                }
                parts.Add(part);
                room -= part.Length + 2;
            }
            if (things.Count > parts.Count) parts.Add($"And {things.Count - parts.Count} more.");
            return (Shorten(!standsOut ? $"{things.Count} things need attention on the server" : $"{title}, and {(others == 1 ? "one other thing needs" : $"{others} other things need")} attention"),
                string.Join("\n\n", parts));
        }

        /// <summary>The rule knows only the last minutes; the incident knows for how long it has gone on.</summary>
        private static string TitleOf(Matter matter, long now) => matter.Finding.HappenedMs != null ? matter.Finding.Title
            : HealthRules.Reword(matter.Finding.Title, matter.Finding.Kind, matter.Finding.Tone, TimeSpan.FromMilliseconds(now - matter.Row.Incident.StartedMs), over: false, onAndOff: matter.Row.Times > 1);

        private static string TextOf(List<Matter> thing, long now)
        {
            var finding = thing[0].Finding;
            int times = thing[0].Row.Times;
            string detail = finding.HappenedMs is { } happened ? $"It happened {(times > 1 ? $"{times} times, the last time " : "")}{When(happened, now)}. {finding.Detail}" : finding.Detail;
            return string.Join("\n", new[] { detail.Trim() }.Concat(thing.Skip(1).Select(matter => $"{TitleOf(matter, now)}.")).Append(finding.Advice).Where(line => !string.IsNullOrWhiteSpace(line)));
        }

        /// <summary>"at 12:03", by the server's own clock on the wall, with the day when that was not today.</summary>
        private static string When(long ms, long nowMs)
        {
            DateTime at = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime, today = DateTimeOffset.FromUnixTimeMilliseconds(nowMs).LocalDateTime.Date;
            string time = at.ToString("HH:mm", CultureInfo.InvariantCulture);
            return at.Date == today ? $"at {time}" : at.Date == today.AddDays(-1) ? $"yesterday at {time}" : $"on {at.ToString("dddd d MMMM", CultureInfo.InvariantCulture)} at {time}";
        }

        private static string Shorten(string title)
        {
            if (title.Length <= MostTitle) return title;
            int space = title.LastIndexOf(' ', MostTitle - 1);
            return title[..(space > 0 ? space : MostTitle - 1)].TrimEnd(',') + "…";
        }

        private static string CutAtSentence(string text, int most)
        {
            if (text.Length <= most) return text;
            for (int i = most - 1; i > 0; i--)
                if (text[i] is '.' or '!' or '?' && char.IsWhiteSpace(text[i + 1])) return text[..(i + 1)];
            return text[..(most - 1)] + "…";
        }
    }
}
