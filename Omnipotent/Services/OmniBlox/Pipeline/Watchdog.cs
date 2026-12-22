using System.Security.Cryptography;
using System.Text;
using Omnipotent.Services.OmniBlox.Core;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    /// <summary>
    /// Keeps a game moving without giving up on it. The first studio counted cycles and failures (8 test cycles,
    /// 6 failures) and abandoned the game on the second strike, so all three of its games died on a test-harness
    /// bug the agents could not fix. This watchdog measures progress instead: a cycle that changes the game's
    /// files, checklist, milestones or store page is progress; the same failure again with nothing changed is a
    /// stall. Stalls climb a ladder, and the top rung asks the owner. Nothing is ever abandoned automatically.
    ///
    /// 1. Rethink (3 stalls): the agents are told plainly that the approach is not working, shown the repeated
    ///    failure word for word, and reason harder (high effort).
    /// 2. Deep dive (5): the next cycle is a diagnosis: read the failing check's own source, question every
    ///    assumption, prove the cause before changing anything. A repeated failure inside the Game Kit's own
    ///    checks triggers a control run of the kit on its own to tell a kit bug from a game bug.
    /// 3. Ask the owner (8 in a row with nothing good in between): the game pauses with an owner task explaining
    ///    what keeps failing and what was tried. Resuming (or steering) clears the ladder.
    ///
    /// A test or launch step that fails the same way 8 times with working builder cycles in between never pauses
    /// the game: it stays at the deep dive, the owner is told once, and the retries slow down (6 h, then up to 24 h)
    /// until the failure changes, the owner gives a direction or the Game Kit changes.
    ///
    /// Failures that change every time count at half weight and stop at the deep dive: the agents are getting
    /// somewhere new each time, so the owner is told about a long run of them but the game carries on.
    /// </summary>
    public static class Watchdog
    {
        public const int RethinkAt = 3;
        public const int DeepDiveAt = 5;
        public const int AskOwnerAt = 8;
        public const int HistoryKept = 12;
        /// <summary>The wait after the eighth identical failure in a bounce; it doubles with each further one.</summary>
        public static readonly TimeSpan SlowRetry = TimeSpan.FromHours(6);
        public static readonly TimeSpan SlowestRetry = TimeSpan.FromHours(24);

        public static string LevelName(int level) => level switch { <= 0 => "moving", 1 => "rethink", 2 => "deep dive", _ => "waiting for the owner" };

        /// <summary>What progress looks like right now: any change to it means the game moved.</summary>
        public static string Mark(StudioContext ctx, GameDossier g)
        {
            var sb = new StringBuilder();
            sb.Append(g.Stage).Append('|');
            sb.Append(StageGates.Checklist(g, ctx).Count(c => c.Met)).Append('|');
            sb.Append(g.Milestones.Count(m => m.Done)).Append('|');
            sb.Append(g.Concepts.Count).Append('|').Append(g.Brief?.Title).Append('|');
            sb.Append(g.Store.Title).Append(g.Store.Description.Length).Append(g.Store.ThumbnailFiles.Count).Append(g.Store.IconFile).Append(g.Store.ComplianceOk).Append('|');
            sb.Append(g.Products.Count).Append('|');
            try
            {
                var ws = ctx.Workspace(g.GameId);
                if (ws.Exists) sb.Append(ws.ContentFingerprint());
            }
            catch (IOException) { }
            return Hash(sb.ToString());
        }

        /// <summary>A stable name for a set of failures, so "the same failure again" can be recognised.</summary>
        public static string? Signature(IEnumerable<string> failures)
        {
            var list = failures.Select(f => Normalize(f)).Where(f => f.Length > 0).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList();
            return list.Count == 0 ? null : Hash(string.Join("\n", list));
        }

        private static string Normalize(string failure)
        {
            // Revision numbers, times and counts change between runs of the same failure.
            var s = System.Text.RegularExpressions.Regex.Replace(failure.ToLowerInvariant(), @"\b(r|rev|revision )\d+\b", "r#");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\d{4}-\d\d-\d\d[ t]\d\d:\d\d(:\d\d)?", "time");
            return s.Trim();
        }

        /// <summary>
        /// Called after every cycle and every test run. <paramref name="failures"/> are this attempt's blocking
        /// problems (empty when it went well); <paramref name="what"/> names the kind of attempt ("a test run",
        /// "a builder cycle"…). Each kind keeps its own counts: a failing test sends the game back to Build, and the
        /// builder's clean cycle in between used to clear the test's failure and reset the ladder, so the same test
        /// failure bounced between Test and Build forever without the watchdog ever stepping in.
        /// Returns the ladder level the game is now on.
        /// </summary>
        public static int Observe(StudioContext ctx, string gameId, IEnumerable<string> failures, string what)
        {
            var game = ctx.Game(gameId);
            if (game == null) return 0;
            var failureList = failures.ToList();
            string mark = Mark(ctx, game);
            string? signature = Signature(failureList);
            string source = what.Trim().ToLowerInvariant();
            int level = 0;
            string? newDirective = null;
            bool askOwner = false;
            int tellOwner = 0;
            int tellRepeats = 0;
            TimeSpan slowed = TimeSpan.Zero;
            string summary = "";
            ctx.Update(gameId, g =>
            {
                var p = g.Progress;
                // Attempts of an earlier stage are behind the game now (the builder's, once a test runs; the test's, once it launches).
                foreach (var key in p.Tracks.Where(kv => kv.Value.Stage < g.Stage).Select(kv => kv.Key).ToList()) p.Tracks.Remove(key);
                if (!p.Tracks.TryGetValue(source, out var t)) p.Tracks[source] = t = new FailureTrack();
                // Moved is measured against the last attempt of the same kind: Test and Build alternate, and their marks always differ.
                bool moved = t.LastMark != mark;
                t.LastMark = mark;
                t.Stage = g.Stage;
                // Only these counts, shared by every kind of attempt, can pause the game: anything that goes well in between clears them.
                p.RepeatsInARow = signature == null ? 0 : signature == p.RepeatSignature ? p.RepeatsInARow + 1 : 1;
                p.RepeatSignature = signature;
                p.StalledInARow = p.LastMark != mark ? 0 : p.StalledInARow + 1;
                p.LastMark = mark;
                bool pause = Math.Max(p.RepeatsInARow, p.StalledInARow) >= AskOwnerAt;
                bool newFailure = signature != null && signature != t.Signature;
                if (signature == null)
                {
                    t.Signature = null;
                    t.Same = 0;
                    t.FailedInARow = 0;
                    t.Failures.Clear();
                }
                else
                {
                    if (signature == t.Signature) t.Same++;
                    else
                    {
                        t.Signature = signature;
                        t.Same = 1;
                    }
                    t.FailedInARow++;
                    t.Failures = failureList.Take(6).Select(f => Clip(f, 300)).ToList();
                }
                t.Stalled = moved ? 0 : t.Stalled + 1;
                bool wentWell = moved && signature == null;
                // The game moved: a kind of attempt that is not failing has nothing left to hold against it.
                if (wentWell)
                    foreach (var x in p.Tracks.Values.Where(x => x.Signature == null)) x.Stalled = 0;
                var worst = p.Tracks.Values.OrderByDescending(Warrants).ThenByDescending(Attempts).First();
                p.StalledCycles = p.Tracks.Values.Max(x => x.Stalled);
                p.SameFailureCount = worst.Same;
                p.LastFailureSignature = worst.Signature;
                int wanted = pause ? 3 : Warrants(worst);
                if (wentWell)
                {
                    p.LastProgressUtc = ctx.Clock();
                    t.ToldSignature = null;
                    // What was just fixed lets go of the game; only what another kind of attempt still fails on holds it.
                    if (wanted < p.Level)
                    {
                        Note(p, $"{ctx.Clock():MM-dd HH:mm} moving again after {what}; {(wanted == 0 ? "ladder reset" : $"back to level {wanted} for {Clip(Summary(worst), 200)}")}");
                        p.Level = wanted;
                    }
                    if (p.Level == 0) p.Directive = null;
                }
                if (wanted > p.Level)
                {
                    p.Level = wanted;
                    summary = Summary(pause ? t : worst);
                    newDirective = DirectiveFor(wanted, worst);
                    if (newDirective != null) p.Directive = newDirective;
                    Note(p, $"{ctx.Clock():MM-dd HH:mm} level {wanted} after {what}: {Clip(summary, 300)}");
                    askOwner = wanted == 3;
                }
                else if (p.Level > 0 && (wentWell || newFailure && worst == t && Attempts(worst) >= RethinkAt))
                {
                    // Same rung, but the directive may quote a failure that is gone: quote the one that is left.
                    p.Directive = DirectiveFor(p.Level, worst) ?? p.Directive;
                }
                p.SlowedUntilUtc = null;
                p.SlowedKit = null;
                if (Repeats(t) >= AskOwnerAt && p.Level < 3)
                {
                    if (signature != null)
                    {
                        slowed = TimeSpan.FromHours(Math.Min(SlowestRetry.TotalHours, SlowRetry.TotalHours * Math.Pow(2, Math.Min(8, Repeats(t) - AskOwnerAt))));
                        p.SlowedUntilUtc = g.NextAttemptUtc = ctx.Clock() + slowed;
                        p.SlowedKit = Build.GameKit.Fingerprint;
                    }
                    if (t.ToldSignature != (signature ?? NoProgress))
                    {
                        t.ToldSignature = signature ?? NoProgress;
                        tellRepeats = Repeats(t);
                        summary = Summary(t);
                        if (worst == t) p.Directive = DirectiveFor(p.Level, t) ?? p.Directive;
                        Note(p, $"{ctx.Clock():MM-dd HH:mm} {tellRepeats} times the same after {what}; the owner was told, the game carries on more slowly");
                    }
                }
                else if (signature != null && t.FailedInARow == AskOwnerAt * 2 && p.Level < 3)
                {
                    tellOwner = t.FailedInARow;
                    summary = Summary(t);
                    Note(p, $"{ctx.Clock():MM-dd HH:mm} {tellOwner} failures in a row, in changing ways, after {what}; the owner was told, the game carries on");
                }
                level = p.Level;
            });

            if (newDirective != null)
                ctx.Event(EventLevel.Warning, "watchdog", $"\"{game.DisplayTitle}\" is stalling ({what}); the watchdog {(level == 1 ? "asked for a new approach" : "started a deep dive")}.", gameId);
            if (askOwner)
                AskOwner(ctx, gameId, summary);
            if (tellRepeats > 0)
            {
                string next = slowed > TimeSpan.Zero ? $"The studio keeps working on it, more slowly (next try in {slowed.TotalHours:0} h)" : "The studio keeps working on it";
                ctx.Event(EventLevel.Warning, "watchdog.failing", $"\"{game.DisplayTitle}\" keeps ending the same way ({what}, {tellRepeats} times). {next}. Latest: {Clip(summary, 300)}", gameId);
                _ = ctx.Alert($"OmniBlox: \"{game.DisplayTitle}\" keeps ending the same way ({what}, {tellRepeats} times). {next}; nothing waits for you. Latest: {Clip(summary, 200)}");
            }
            if (tellOwner > 0)
            {
                ctx.Event(EventLevel.Warning, "watchdog.failing", $"\"{game.DisplayTitle}\" has failed {tellOwner} times in a row ({what}), in changing ways; the studio keeps working on it. Latest: {Clip(summary, 300)}", gameId);
                _ = ctx.Alert($"OmniBlox: \"{game.DisplayTitle}\" has failed {tellOwner} times in a row ({what}), in changing ways. The studio keeps working on it; nothing waits for you. Latest: {Clip(summary, 200)}");
            }
            return level;
        }

        /// <summary>Moving a game to another stage clears its wait; a bounce the watchdog slowed down keeps it.</summary>
        public static void KeepSlowed(StudioContext ctx, string gameId) => ctx.Update(gameId, g =>
        {
            if (!g.Paused && g.Progress.SlowedUntilUtc > ctx.Clock()) g.NextAttemptUtc = g.Progress.SlowedUntilUtc;
        });

        /// <summary>
        /// A slowed game whose failures were seen on another Game Kit starts over at once: the kit may have been the
        /// cause. Returns whether anything changed.
        /// </summary>
        public static bool KitChanged(GameDossier g, DateTime now)
        {
            if (g.Paused || g.Progress.SlowedKit is not { } kit || kit == Build.GameKit.Fingerprint) return false;
            if (g.NextAttemptUtc == g.Progress.SlowedUntilUtc) g.NextAttemptUtc = null;
            Reset(g, now, "the Game Kit changed");
            return true;
        }

        /// <summary>
        /// The game went live: every attempt on the way there is behind it. Nothing observes a live game, so what is
        /// left here would brief every maintainer with an old failure and count towards the next launch.
        /// </summary>
        public static void LaunchDone(GameDossier g, DateTime now)
        {
            var p = g.Progress;
            if (p.Level > 0) Note(p, $"{now:MM-dd HH:mm} launched; ladder reset");
            p.Level = 0;
            p.StalledCycles = 0;
            p.SameFailureCount = 0;
            p.LastFailureSignature = null;
            p.Directive = null;
            p.Tracks.Clear();
            ClearShared(p);
        }

        private static void ClearShared(ProgressState p)
        {
            p.RepeatsInARow = 0;
            p.StalledInARow = 0;
            p.SlowedUntilUtc = null;
            p.SlowedKit = null;
        }

        private const string NoProgress = "no progress";

        /// <summary>The same failure in a row, or nothing changing: what the ladder was built for.</summary>
        private static int Repeats(FailureTrack t) => Math.Max(t.Same, t.Stalled);

        /// <summary>True when what counts against this kind of attempt is a run of failures that keep changing.</summary>
        private static bool Changing(FailureTrack t) => t.FailedInARow / 2 > Repeats(t);

        private static int Attempts(FailureTrack t) => Changing(t) ? t.FailedInARow : Repeats(t);

        /// <summary>The rung one kind of attempt warrants. Never the owner's: that takes the counts every kind shares.</summary>
        private static int Warrants(FailureTrack t)
        {
            int pressure = Math.Max(Repeats(t), t.FailedInARow / 2);
            return pressure >= DeepDiveAt ? 2 : pressure >= RethinkAt ? 1 : 0;
        }

        private static string Summary(FailureTrack t) =>
            t.Failures.Count > 0 ? string.Join("; ", t.Failures) : "no visible progress (the game's files, checklist and milestones did not change)";

        private static string? DirectiveFor(int level, FailureTrack t)
        {
            string how = Changing(t) ? "failed, in changing ways" : "ended the same way";
            return level switch
            {
                1 => $"WATCHDOG (rethink): the last {Attempts(t)} attempts {how} — {Clip(Summary(t), 700)}. The approach so far is not working. Re-read the exact failure, find the code that produces it (diagnose_failure shows the failing check's own source), and change approach instead of repeating it.",
                2 => $"WATCHDOG (deep dive): {Attempts(t)} attempts in a row {how} — {Clip(Summary(t), 700)}. Spend this cycle on diagnosis only until you have PROVED the cause: run diagnose_failure, read the check and the code it exercises, run run_tests after each single change, and write down what each experiment showed. Do not declare anything complete until the failure is gone.",
                _ => null,
            };
        }

        private static void Note(ProgressState p, string line)
        {
            p.History.Add(line);
            if (p.History.Count > HistoryKept) p.History.RemoveRange(0, p.History.Count - HistoryKept);
        }

        /// <summary>The top of the ladder: pause and ask, with everything the owner needs to decide.</summary>
        public static void AskOwner(StudioContext ctx, string gameId, string why)
        {
            var now = ctx.Clock();
            string title = "";
            ctx.Store.Mutate(s =>
            {
                var g = s.Game(gameId)!;
                title = g.DisplayTitle;
                g.Paused = true;
                g.WaitingReason = "paused by the watchdog: the same problem kept coming back — see the owner task";
                g.Escalations++;
                var tried = g.Cycles.TakeLast(4).Select(c => $"- {c.Utc:MM-dd HH:mm} {c.Role}: {Clip(c.Done, 260)}");
                s.FileOwnerTask(OwnerTaskKind.Escalation, "stuck:" + gameId, $"OmniBlox is stuck on \"{g.DisplayTitle}\" ({g.Stage})",
                    $"The same problem kept coming back and the agents could not get past it on their own:\n{Clip(why, 900)}\n\nWhat the last cycles tried:\n{string.Join("\n", tried)}\n\n" +
                    "Resume to let it try again (the watchdog starts over), steer it with a direction, or abandon the game. Nothing is lost while it waits.", gameId, now);
                s.Touch(g, now);
                s.AddEvent(EventLevel.Error, "watchdog.paused", $"Paused \"{g.DisplayTitle}\": the same problem kept coming back. It waits for you.", gameId, now);
            });
            _ = ctx.Alert($"OmniBlox paused \"{title}\": the same problem kept coming back ({Clip(why, 200)}). It is waiting for you on the dashboard.");
        }

        /// <summary>The owner resumed or steered: the ladder starts over.</summary>
        public static void Reset(GameDossier g, DateTime now, string reason)
        {
            g.Progress.Level = 0;
            g.Progress.StalledCycles = 0;
            g.Progress.SameFailureCount = 0;
            g.Progress.Directive = null;
            g.Progress.Tracks.Clear();
            ClearShared(g.Progress);
            Note(g.Progress, $"{now:MM-dd HH:mm} reset: {reason}");
        }

        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20].ToLowerInvariant();

        private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
    }
}
