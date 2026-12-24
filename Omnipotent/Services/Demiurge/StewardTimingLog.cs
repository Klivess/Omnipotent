using System.Diagnostics;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>One finished start or reply: how long it took, and which stage took it.</summary>
    public sealed class StewardTiming
    {
        /// <summary>One of <see cref="StewardTimingKinds"/>.</summary>
        public string Kind { get; set; } = "";
        /// <summary>Which case of it: a computer "created" or "woken", an agent started for Klives or by itself.</summary>
        public string Case { get; set; } = "";
        public string StewardID { get; set; } = "";
        public string? AgentID { get; set; }
        /// <summary>What the agent was called when it was timed; it may be gone by the time this is read.</summary>
        public string? AgentName { get; set; }
        public DateTime StartedAt { get; set; }
        public double TotalMs { get; set; }
        public bool Ok { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string? Error { get; set; }
        public List<StewardTimingStage> Stages { get; set; } = new();

        /// <summary>"start container 1.2 s, first screen 6.4 s", slowest first.</summary>
        public string DescribeStages(int max = 4) => string.Join(", ", Stages.OrderByDescending(s => s.Ms).Take(max)
            .Where(s => s.Ms >= 50).Select(s => $"{s.Name} {StewardTimingLog.Seconds(s.Ms)}"));
    }

    public sealed record StewardTimingStage(string Name, double Ms);

    public static class StewardTimingKinds
    {
        /// <summary>From the first tool that needs a computer until that computer can be used.</summary>
        public const string ComputerStart = "computer-start";
        /// <summary>One launch of the browser inside a computer that did not have it open.</summary>
        public const string BrowserStart = "browser-start";
        /// <summary>From an agent being due until the model's first answer.</summary>
        public const string AgentStart = "agent-start";
        /// <summary>From Klives' message until he is answered.</summary>
        public const string Reply = "reply";
    }

    /// <summary>
    /// Times one start as it happens. <see cref="Mark"/> closes the stage that ran since the previous mark.
    /// The run that is current for the calling code is ambient, so the container layer can name its stages
    /// without every signature carrying the run. Timing never throws into the work it measures.
    /// </summary>
    public sealed class StewardTimingRun : IDisposable
    {
        private static readonly AsyncLocal<StewardTimingRun?> ambient = new();
        /// <summary>The unfinished run of the calling code.</summary>
        public static StewardTimingRun? Current => ambient.Value is { finished: false } run ? run : null;

        private readonly StewardTimingLog? owner;
        private readonly object sync = new();
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly StewardTiming timing;
        private long lastMark;
        private double headStartMs;
        private volatile bool finished;

        internal StewardTimingRun(StewardTimingLog? owner, string kind, string stewardID, string? agentID, bool makeCurrent)
        {
            this.owner = owner;
            lastMark = started;
            timing = new StewardTiming { Kind = kind, StewardID = stewardID, AgentID = agentID, StartedAt = DateTime.UtcNow };
            if (makeCurrent) ambient.Value = this;
        }

        /// <summary>Which case this turned out to be. A run that never gets one is not recorded: nothing had to start.</summary>
        public string? Case { get; set; }
        /// <summary>Set while only the groundwork ran; whoever does the real start then finishes the run.</summary>
        internal bool Groundwork { get; set; }
        internal string Kind => timing.Kind;
        internal string[] StageNames { get { lock (sync) return timing.Stages.Select(s => s.Name).ToArray(); } }

        /// <summary>Closes the current stage of the ambient run, if there is one.</summary>
        public static void Mark(string stage, double ignoreBelowMs = 0) => Current?.MarkStage(stage, ignoreBelowMs);

        /// <param name="ignoreBelowMs">A shorter stage did not really happen: its time goes to the next one.</param>
        public void MarkStage(string stage, double ignoreBelowMs = 0)
        {
            lock (sync)
            {
                if (finished) return;
                long now = Stopwatch.GetTimestamp();
                double ms = Ms(now - lastMark);
                if (ms < ignoreBelowMs) return;
                lastMark = now;
                Add(stage, ms);
            }
        }

        /// <summary>Splits a wait someone else measured off the time since the last mark.</summary>
        public void MarkWithin(string stage, double ms)
        {
            lock (sync)
            {
                if (finished) return;
                ms = Math.Clamp(ms, 0, Ms(Stopwatch.GetTimestamp() - lastMark));
                if (ms <= 0) return;
                lastMark += (long)(ms * Stopwatch.Frequency / 1000);
                Add(stage, ms);
            }
        }

        /// <summary>Counts a wait that lay before this run began.</summary>
        public void AddEarlier(string stage, TimeSpan wait)
        {
            if (wait <= TimeSpan.Zero) return;
            lock (sync)
            {
                if (finished) return;
                headStartMs += wait.TotalMilliseconds;
                timing.StartedAt -= wait;
                Add(stage, wait.TotalMilliseconds);
            }
        }

        private void Add(string stage, double ms)
        {
            int i = timing.Stages.FindIndex(s => s.Name == stage);
            if (i >= 0) timing.Stages[i] = new(stage, Math.Round(timing.Stages[i].Ms + ms, 1));
            else timing.Stages.Add(new(stage, Math.Round(ms, 1)));
        }

        /// <summary>Ends the run and records it. Only the first call counts.</summary>
        public void Finish(bool ok, string? error = null, string restStage = "other")
        {
            lock (sync)
            {
                if (finished) return;
                double rest = Ms(Stopwatch.GetTimestamp() - lastMark);
                if (rest >= 1) Add(restStage, rest);
                finished = true;
                timing.TotalMs = Math.Round(headStartMs + Ms(Stopwatch.GetTimestamp() - started), 1);
                timing.Ok = ok;
                timing.Case = Case ?? "";
                timing.Error = string.IsNullOrWhiteSpace(error) ? null : error.Length > 300 ? error[..300] + "…" : error;
            }
            if (Case != null) owner?.Record(timing);
        }

        /// <summary>Drops a run nobody finished.</summary>
        public void Dispose() => finished = true;

        private static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;
    }

    /// <summary>
    /// Where the time goes when something in Demiurge starts or answers.
    ///
    /// The event log says that a computer was created or an agent woke, but not how long that took nor what it
    /// was waiting for, so "how long do the computers take to start?" could only be answered by guessing from
    /// the timeouts in the code. Every start is now kept with its stages: one JSON line each, in a file per
    /// month, two months back.
    /// </summary>
    public sealed class StewardTimingLog
    {
        private const int MaxInMemory = 20_000;
        private readonly string dir;
        private readonly Action<string> log;
        private readonly object sync = new();
        private readonly LinkedList<StewardTiming> recent = new();
        private readonly Dictionary<string, List<DateTime>> asked = new(StringComparer.Ordinal);
        // What a Commander did while a message was open: what its wait was spent on. Empty when nobody waits.
        private readonly record struct Work(string Stage, DateTime FromUtc, DateTime ToUtc, DateTime? ReadUpToUtc);
        private const int MaxWork = 4_000;
        private readonly Dictionary<string, List<Work>> work = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> held = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> resumedAt = new(StringComparer.Ordinal);
        private bool writeFailed;

        /// <summary>Gives an agent's name for (Steward, agent).</summary>
        internal Func<string, string, string?>? NameOf { get; set; }

        /// <summary>Raised after a timing was recorded.</summary>
        public event Action<StewardTiming>? Recorded;

        public StewardTimingLog(Action<string> log)
            : this(Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Timings"), log) { }

        internal StewardTimingLog(string dir, Action<string> log)
        {
            this.dir = dir;
            this.log = log ?? (_ => { });
            try
            {
                Directory.CreateDirectory(dir);
                string oldest = FileName(DateTime.UtcNow.AddMonths(-2));
                foreach (string file in Directory.GetFiles(dir, "timings-????-??.jsonl").OrderBy(f => f, StringComparer.Ordinal))
                {
                    if (string.CompareOrdinal(Path.GetFileName(file), oldest) < 0) { File.Delete(file); continue; }
                    foreach (string line in File.ReadLines(file))
                    {
                        // The last line can be cut short by a crash.
                        try { if (JsonConvert.DeserializeObject<StewardTiming>(line) is { } t) Keep(t); }
                        catch (JsonException) { }
                    }
                }
                // The next record must not be glued to a line that was cut short.
                string current = Path.Combine(dir, FileName(DateTime.UtcNow));
                if (File.Exists(current) && File.ReadAllText(current) is { Length: > 0 } text && !text.EndsWith('\n'))
                    File.AppendAllText(current, "\n");
            }
            catch (Exception ex) { this.log($"Demiurge timings: earlier records could not be read ({ex.Message}); new ones are still kept."); }
        }

        private static string FileName(DateTime utc) => $"timings-{utc:yyyy-MM}.jsonl";
        internal static string Seconds(double ms) =>
            (ms / 1000).ToString(ms < 10_000 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " s";

        /// <summary>Starts timing and makes the run ambient for the calling method and everything it awaits.</summary>
        public StewardTimingRun Begin(string kind, string stewardID, string? agentID) => new(this, kind, stewardID, agentID, makeCurrent: true);

        /// <summary>Starts timing a run that is handed over explicitly instead.</summary>
        public StewardTimingRun BeginDetached(string kind, string stewardID, string? agentID) => new(this, kind, stewardID, agentID, makeCurrent: false);

        // Agents and containers are known to people by name; error texts carry their IDs.
        private static readonly System.Text.RegularExpressions.Regex Ids = new(
            @"\b(Agent |Desktop |Container )?(?:[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}|(?=[0-9a-f]*[0-9])[0-9a-f]{12,64})\b ?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        internal void Record(StewardTiming timing)
        {
            if (timing.Error != null) timing.Error = Ids.Replace(timing.Error, "$1").Trim();
            try
            {
                if (timing.AgentID != null)
                    timing.AgentName ??= timing.AgentID switch
                    {
                        "commander" => "Commander", "shared" => "Shared desktop",
                        _ => NameOf?.Invoke(timing.StewardID, timing.AgentID),
                    };
            }
            catch { /* the time still counts without the name */ }
            lock (sync)
            {
                Keep(timing);
                try
                {
                    File.AppendAllText(Path.Combine(dir, FileName(DateTime.UtcNow)), JsonConvert.SerializeObject(timing, Formatting.None) + "\n");
                    writeFailed = false;
                }
                catch (Exception ex)
                {
                    if (!writeFailed) log($"Demiurge timings: could not write a record ({ex.Message}); it is kept in memory only.");
                    writeFailed = true;
                }
            }
            try { Recorded?.Invoke(timing); } catch { /* a listener must not break the start it hears about */ }
        }

        private void Keep(StewardTiming timing)
        {
            recent.AddLast(timing);
            if (recent.Count > MaxInMemory) recent.RemoveFirst();
        }

        /// <summary>Klives wrote to the Commander; the clock runs from his first unanswered message.</summary>
        public void NoteAsked(string stewardID, DateTime atUtc)
        {
            lock (sync)
            {
                if (!asked.TryGetValue(stewardID, out var open)) asked[stewardID] = open = new();
                open.Add(atUtc);
            }
        }

        /// <summary>The Steward was paused until now; that is no waiting time.</summary>
        public void NoteResumed(string stewardID)
        {
            lock (sync) { resumedAt[stewardID] = DateTime.UtcNow; asked.Remove(stewardID); work.Remove(stewardID); }
        }

        /// <summary>A worker that is due was held back; the first refusal starts its wait.</summary>
        public void NoteHeld(string stewardID, string agentID)
        {
            lock (sync) held.TryAdd(stewardID + "/" + agentID, DateTime.UtcNow);
        }

        /// <summary>How long the worker that starts now was held back.</summary>
        public TimeSpan TakeHeld(string stewardID, string agentID)
        {
            DateTime since;
            lock (sync) if (!held.Remove(stewardID + "/" + agentID, out since)) return TimeSpan.Zero;
            return WaitSince(stewardID, since);
        }

        /// <summary>How long something due since then has waited, not counting a pause.</summary>
        public TimeSpan WaitSince(string stewardID, DateTime dueAtUtc)
        {
            lock (sync) if (resumedAt.TryGetValue(stewardID, out var resumed) && resumed > dueAtUtc) dueAtUtc = resumed;
            return DateTime.UtcNow - dueAtUtc;
        }

        /// <summary>The Commander spent this time on something. Kept only while a message of Klives is open.</summary>
        public void NoteWork(string stewardID, string stage, DateTime fromUtc, DateTime toUtc)
            => NoteWork(stewardID, new Work(stage, fromUtc, toUtc, null));

        /// <summary>One model turn: the wait for a slot, then the model.</summary>
        /// <param name="readUpToUtc">The turn had the messages up to here. For a later one it is the turn in progress.</param>
        public void NoteModelTurn(string stewardID, DateTime readUpToUtc, DateTime askedAtUtc, long queuedMs, DateTime answeredAtUtc)
        {
            DateTime sentAt = askedAtUtc.AddMilliseconds(Math.Max(0, queuedMs));
            if (sentAt > answeredAtUtc) sentAt = answeredAtUtc;
            NoteWork(stewardID, new Work("waiting for an LLM slot", askedAtUtc, sentAt, null));
            NoteWork(stewardID, new Work("model", sentAt, answeredAtUtc, readUpToUtc));
        }

        private void NoteWork(string stewardID, Work done)
        {
            if (done.ToUtc <= done.FromUtc) return;
            lock (sync)
            {
                if (!asked.ContainsKey(stewardID)) return;
                if (!work.TryGetValue(stewardID, out var list)) work[stewardID] = list = new();
                if (list.Count >= MaxWork) list.RemoveRange(0, MaxWork / 2);
                list.Add(done);
            }
        }

        /// <summary>The wait from <paramref name="since"/> to <paramref name="until"/> by what the Commander did in it.</summary>
        private List<StewardTimingStage> StagesLocked(string stewardID, DateTime since, DateTime until)
        {
            var stages = new List<StewardTimingStage>();
            if (!work.TryGetValue(stewardID, out var list)) return stages;
            void Add(string name, double ms)
            {
                int i = stages.FindIndex(s => s.Name == name);
                if (i < 0) stages.Add(new(name, Math.Round(ms, 1)));
                else stages[i] = new(name, Math.Round(stages[i].Ms + ms, 1));
            }
            double rest = (until - since).TotalMilliseconds;
            foreach (var done in list)
            {
                double ms = ((done.ToUtc < until ? done.ToUtc : until) - (done.FromUtc > since ? done.FromUtc : since)).TotalMilliseconds;
                if (ms <= 0) continue;
                rest -= ms;
                Add(done.ReadUpToUtc < since ? "the turn in progress" : done.Stage, ms);
            }
            if (stages.Count > 0 && rest >= 1) Add("other", rest);
            return stages;
        }

        /// <summary>The Commander itself answered (not the instant reply), or its wake ended in trouble instead.</summary>
        /// <param name="readUpToUtc">The Commander had read messages up to here; a later one is still unanswered.</param>
        public void NoteAnswered(string stewardID, DateTime readUpToUtc, DateTime atUtc, string? trouble = null)
        {
            DateTime since;
            List<StewardTimingStage> stages;
            lock (sync)
            {
                if (!asked.TryGetValue(stewardID, out var open)) return;
                var read = open.Where(t => t <= readUpToUtc).ToList();
                if (read.Count == 0) return;
                since = read.Min();
                stages = StagesLocked(stewardID, since, atUtc);
                open.RemoveAll(t => t <= readUpToUtc);
                if (open.Count == 0) { asked.Remove(stewardID); work.Remove(stewardID); }
            }
            double ms = Math.Max(0, (atUtc - since).TotalMilliseconds);
            Record(new StewardTiming
            {
                Kind = StewardTimingKinds.Reply, Case = "Commander's own answer", StewardID = stewardID, AgentID = "commander",
                StartedAt = since, TotalMs = Math.Round(ms, 1), Ok = trouble == null, Error = trouble, Stages = stages,
            });
        }

        public List<StewardTiming> Read(DateTime sinceUtc, string? stewardID = null, string? kind = null)
        {
            lock (sync)
                return recent.Where(t => t.StartedAt >= sinceUtc
                    && (string.IsNullOrWhiteSpace(stewardID) || t.StewardID == stewardID)
                    && (string.IsNullOrWhiteSpace(kind) || t.Kind == kind)).ToList();
        }

        /// <summary>Per kind and case: how often, the usual and the slow total, and the same per stage. Failures are
        /// counted apart, because a start that gave up after its time limit is no start-up time.</summary>
        public static List<StewardTimingSummary> Summarise(IEnumerable<StewardTiming> timings) => timings
            .GroupBy(t => (t.Kind, t.Case))
            .Select(g =>
            {
                var ok = g.Where(t => t.Ok).ToList();
                var totals = ok.Select(t => t.TotalMs).ToList();
                return new StewardTimingSummary
                {
                    Kind = g.Key.Kind, Case = g.Key.Case, Count = ok.Count, Failed = g.Count() - ok.Count,
                    MedianMs = Percentile(totals, 0.5), P95Ms = Percentile(totals, 0.95), MaxMs = totals.Count == 0 ? 0 : totals.Max(),
                    // A stage that a start did not have took it no time.
                    Stages = ok.SelectMany(t => t.Stages.Select(s => s.Name)).Distinct().Select(name =>
                    {
                        var ms = ok.Select(t => t.Stages.FirstOrDefault(s => s.Name == name)?.Ms ?? 0).ToList();
                        return new StewardTimingStageSummary { Name = name, MeanMs = Math.Round(ms.Average(), 1), MedianMs = Percentile(ms, 0.5), P95Ms = Percentile(ms, 0.95) };
                    }).OrderByDescending(s => s.MeanMs).ToList(),
                };
            })
            .OrderBy(s => s.Kind, StringComparer.Ordinal).ThenByDescending(s => s.Count).ToList();

        internal static double Percentile(List<double> values, double p)
        {
            if (values.Count == 0) return 0;
            var sorted = values.OrderBy(v => v).ToList();
            return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
        }
    }

    public sealed class StewardTimingSummary
    {
        public string Kind { get; set; } = "";
        public string Case { get; set; } = "";
        public int Count { get; set; }
        public int Failed { get; set; }
        public double MedianMs { get; set; }
        public double P95Ms { get; set; }
        public double MaxMs { get; set; }
        public List<StewardTimingStageSummary> Stages { get; set; } = new();
    }

    public sealed class StewardTimingStageSummary
    {
        public string Name { get; set; } = "";
        public double MeanMs { get; set; }
        public double MedianMs { get; set; }
        public double P95Ms { get; set; }
    }
}
