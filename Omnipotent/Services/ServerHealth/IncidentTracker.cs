namespace Omnipotent.Services.ServerHealth
{
    /// <summary>
    /// Turns what the rules find, time after time, into incidents with a beginning and an end: one per kind and subject,
    /// however often it is found. What it knows is saved with the history, so a restart neither loses an incident nor
    /// tells the same one twice.
    /// </summary>
    internal sealed class IncidentTracker
    {
        private const long MinuteMs = 60_000, HourMs = 60 * MinuteMs, DayMs = 24 * HourMs;
        /// <summary>A rule in between "wrong" and "ok" says nothing. After this long that means it has passed.</summary>
        private const long SilenceMs = 10 * MinuteMs;
        /// <summary>As long as its rule has not said "ok", it may only be resting: what is back within this is the same one.</summary>
        private const long RestingMs = 2 * HourMs;
        /// <summary>Back so soon, it never really went away.</summary>
        private const long ReopenMs = 5 * MinuteMs;
        /// <summary>Two reports of a crash this close together are of the same one.</summary>
        private const long SameMomentMs = 2 * MinuteMs;
        /// <summary>The same hardware error of the same part again within a day is the same trouble going on.</summary>
        private const long SameTroubleMs = DayMs;
        /// <summary>A full or failing disk does not mend itself while the server is off, so what a restart cut short goes
        /// on afterwards. Otherwise every restart would report it anew.</summary>
        private const long LastsThroughRestartMs = DayMs;
        private const long RememberPastMs = 2 * DayMs;
        private const long RememberToldMs = HealthTelling.QuietMs + HourMs;
        /// <summary>The clock and the time that really passed never differ this much by themselves.</summary>
        private const long ClockPutRightMs = 2 * MinuteMs;
        /// <summary>How often an incident that goes on is written down as still going on.</summary>
        private const long NoteEveryMs = 30_000;
        /// <summary>Within this share of its worst it is as bad as it was: a full processor reads 99 or 100% by chance.</summary>
        private const double AboutAsBad = 0.02;
        /// <summary>After this long at a better level, what is said about an open incident follows. A drive that got most
        /// of its room back must not read "4 GB left" for weeks.</summary>
        private const long OldNewsMs = HourMs;
        private const int KeptWithoutFile = 500, Most = 5000;

        /// <summary>How an incident ended decides what may still be the same one.</summary>
        private enum Ending
        {
            /// <summary>Its rule said "ok".</summary>
            Fine,
            /// <summary>Its rule fell silent.</summary>
            Resting,
            /// <summary>By a restart, not because it was over.</summary>
            CutShort,
            /// <summary>Whatever comes now is another one.</summary>
            Final,
        }

        private sealed class Live
        {
            public required IncidentRow Row;
            /// <summary>What is said now. Null until the first finding of this run.</summary>
            public IncidentAccount? Now;
            /// <summary>The last time it was as bad as it ever got.</summary>
            public long WorstAtMs;
            public Ending Ending;
            public long FineAtMs;
            /// <summary>It began in a run before this one.</summary>
            public bool FromBefore;
            /// <summary>It was found in this run, so by this run's clock.</summary>
            public bool FoundNow;
            public long NotedMs;
            /// <summary>It went away for a while and came back.</summary>
            public bool OnAndOff => !Row.Past && Row.Times > 1;
        }

        private readonly HealthStore? store;
        private readonly Func<long> nowMs, tickMs;
        private long createdMs, lastMs, lastTickMs;
        private readonly object gate = new();
        private readonly Dictionary<string, Live> open = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Live> closed = new(StringComparer.Ordinal);
        /// <summary>Crashes, freezes and errors of the last two days, oldest first.</summary>
        private readonly List<Live> past = new();
        /// <summary>What Discord was told of in the last days.</summary>
        private readonly List<Live> told = new();
        /// <summary>Everything there was, when there is no file to ask.</summary>
        private readonly List<Incident> withoutFile = new();
        private long lastId;

        /// <summary>Why the incidents of before could not be read, or null.</summary>
        public string? LastError { get; private set; }

        /// <param name="tickMs">Time that passes whatever the clock says, the machine's sleep included.</param>
        public IncidentTracker(HealthStore? store, Func<long> nowMs, Func<long>? tickMs = null)
        {
            this.store = store;
            this.nowMs = nowMs;
            this.tickMs = tickMs ?? (() => Environment.TickCount64);
            createdMs = lastMs = nowMs();
            lastTickMs = this.tickMs();
            if (store == null) return;
            try
            {
                lastId = store.LastIncidentId();
                TakeUp(store.ReadIncidents(nowMs() - RememberToldMs, long.MaxValue, Most));
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        private void TakeUp(List<IncidentRow> rows)
        {
            foreach (var row in rows.OrderBy(row => row.Incident.StartedMs))
            {
                lastId = Math.Max(lastId, row.Incident.Id);
                var live = new Live { Row = Copy(row), FromBefore = true };
                if (row.Past) { past.Add(live); continue; }
                if (row.Told > 0) told.Add(live);
                string key = KeyOf(row.Incident.Kind, row.Incident.Subject);
                var saved = live.Row.Incident;
                live.Row.Worst ??= new IncidentAccount(saved.Title, saved.Severity, saved.Detail, saved.Advice, saved.Causes);
                // It was going on when Omnipotent went down. What happened since nobody saw.
                if (saved.EndedMs is not { } ended) { End(key, live, row.SeenMs, Ending.CutShort); continue; }
                // Ended where it was last seen: an earlier restart did that, and this one came before it was found again.
                live.Ending = ended == row.SeenMs ? Ending.CutShort : Ending.Fine;
                live.FineAtMs = ended;
                closed[key] = live;
            }
        }

        /// <summary>
        /// Takes in one round of findings. Something that was already over when it was found (a crash) comes back in
        /// Opened only, with its end filled in. Something that may only be resting comes in Closed when that is settled.
        /// </summary>
        public (List<Incident> Opened, List<Incident> Closed) Update(IReadOnlyList<Finding> findings)
        {
            var opened = new List<Live>();
            var ended = new List<Live>();
            lock (gate)
            {
                long now = nowMs(), ticks = tickMs(), passed = ticks - lastTickMs, off = now - lastMs - passed;
                if (Math.Abs(off) > ClockPutRightMs) MoveAlong(off);
                (lastMs, lastTickMs) = (now, ticks);
                foreach (var finding in findings)
                {
                    string key = KeyOf(finding.Kind, finding.Subject);
                    if (finding.HappenedMs is { } happened)
                    {
                        if (finding.Tone != HealthTone.Ok && TakePast(finding, happened, findings) is { } news) opened.Add(news);
                    }
                    else if (finding.Tone == HealthTone.Ok)
                    {
                        if (open.Remove(key, out var over)) { End(key, over, now, Ending.Fine); ended.Add(over); }
                        else if (closed.TryGetValue(key, out var gone) && gone.Ending is Ending.Resting or Ending.CutShort)
                        {
                            if (gone.Ending == Ending.Resting) ended.Add(gone);
                            gone.Ending = Ending.Fine;
                            gone.FineAtMs = now;
                            // Not exactly where it was last seen: that is how the next start knows that somebody said "ok".
                            gone.Row.Incident.EndedMs = Math.Max(gone.Row.Incident.StartedMs, gone.Row.SeenMs) + 1;
                            Save(gone);
                        }
                        // One that Discord was told of may have been over for long, or another came after it. That all was fine
                        // since then decides how soon the next is news.
                        foreach (var live in told.Where(live => KeyOf(live.Row.Incident.Kind, live.Row.Incident.Subject) == key && live.Row.Incident.EndedMs <= live.Row.SeenMs))
                        {
                            live.Row.Incident.EndedMs = live.Row.SeenMs + 1;
                            Save(live);
                        }
                    }
                    else if (Rank(finding.Tone) > 0)
                    {
                        if (!open.TryGetValue(key, out var live))
                        {
                            live = Again(key, now);
                            if (live == null) { live = Begin(finding, Began(finding, now), now); opened.Add(live); }
                            open[key] = live;
                        }
                        Take(live, finding, now);
                    }
                }

                foreach (var (key, live) in open.Where(entry => now - entry.Value.Row.SeenMs > SilenceMs).ToList())
                {
                    open.Remove(key);
                    // The machine slept. Whether it went on meanwhile nobody knows.
                    bool slept = passed > SilenceMs;
                    End(key, live, live.Row.SeenMs, slept ? Ending.Final : Ending.Resting);
                    if (slept) ended.Add(live);
                }
                foreach (var live in closed.Values.Where(live => live.Ending == Ending.Resting && now - live.Row.SeenMs > RestingMs))
                {
                    live.Ending = Ending.Final;
                    ended.Add(live);
                }
                past.RemoveAll(live => now - (live.Row.Incident.EndedMs ?? live.Row.Incident.StartedMs) > RememberPastMs);
                told.RemoveAll(live => now - live.Row.ToldMs > RememberToldMs);
                return (opened.Select(live => Copy(live.Row.Incident)).ToList(), ended.Select(live => Copy(live.Row.Incident)).ToList());
            }
        }

        /// <summary>The clock was wrong, after a power cut for instance, and has been put right: the times this run took from it
        /// move along. The others were read from the file or from Windows' log.</summary>
        private void MoveAlong(long by)
        {
            createdMs += by;
            foreach (var live in open.Values.Concat(closed.Values).Concat(past.Where(live => live.Row.Incident.Kind == "stall")).Where(live => live.FoundNow))
            {
                var (row, incident) = (live.Row, live.Row.Incident);
                if (!live.FromBefore) { incident.StartedMs += by; row.ToldMs += by; }
                row.SeenMs += by;
                live.WorstAtMs += by;
                live.FineAtMs += by;
                live.NotedMs = 0;
                if (incident.EndedMs is { } ended) incident.EndedMs = Math.Max(incident.StartedMs, ended + by);
                Save(live);
            }
        }

        /// <summary>A rule that looks back five minutes found something that is five minutes old, but nothing is known to be
        /// older than this run.</summary>
        private long Began(Finding finding, long now)
        {
            long began = now - (long)HealthRules.Lookback(finding.Kind, finding.Tone).TotalMilliseconds;
            return began < createdMs && createdMs <= now ? createdMs : began;
        }

        private Live Begin(Finding finding, long startedMs, long now) => new()
        {
            Row = new IncidentRow
            {
                Incident = new Incident { Id = ++lastId, Kind = finding.Kind, Subject = finding.Subject, Severity = finding.Tone, StartedMs = startedMs },
                SeenMs = now,
            },
            FoundNow = true,
        };

        /// <summary>The incident just closed, when this is the same one carrying on.</summary>
        private Live? Again(string key, long now)
        {
            if (!closed.TryGetValue(key, out var live) || live.Ending == Ending.Final) return null;
            bool cutShort = live.Ending == Ending.CutShort, lasting = cutShort && live.Row.Incident.Kind is "disk-space" or "disk-health";
            long unseen = now - live.Row.SeenMs, away = live.Ending == Ending.Fine ? now - live.FineAtMs : unseen;
            if (away < 0 || away > (live.Ending == Ending.Fine ? ReopenMs : lasting ? LastsThroughRestartMs : RestingMs)) return null;
            if (!lasting && unseen > (cutShort ? SpeechlessMs(live.Row.Incident.Kind) : SilenceMs)) live.Row.Times++;
            closed.Remove(key);
            live.NotedMs = 0;
            live.Row.Incident.EndedMs = null;
            return live;
        }

        /// <summary>How long a restart can keep a rule from speaking, so that its silence means nothing.</summary>
        private static long SpeechlessMs(string kind) => ReopenMs
            + (long)(HealthRules.Lookback(kind, HealthTone.Crit) + (kind is "cpu" or "gc" or "disk-busy" or "pool" ? HealthRules.SettlingIn : TimeSpan.Zero)).TotalMilliseconds;

        private void Take(Live live, Finding finding, long now)
        {
            var incident = live.Row.Incident;
            live.Row.SeenMs = now;
            live.FoundNow = true;
            string severity = incident.Severity;
            int worstRank = Rank(live.Row.Worst?.Tone ?? "");
            bool rose = Rank(finding.Tone) > worstRank;
            // Said as at the worst moment. While it stays about as bad, that is now.
            if (live.Row.Worst == null || rose || (Rank(finding.Tone) == worstRank && AsBad(incident, finding)))
            {
                if (incident.Unit != finding.Unit) incident.Peak = null;
                incident.Unit = finding.Unit;
                live.Now = live.Row.Worst = AccountOf(finding);
                live.WorstAtMs = now;
            }
            else if (live.Now == null || now - live.WorstAtMs > OldNewsMs) live.Now = AccountOf(finding);
            Say(live.Now, incident);
            if (finding.Value is { } value && double.IsFinite(value) && finding.Unit == incident.Unit)
                incident.Peak = incident.Peak is not { } worst ? value : HealthRules.LowerIsWorse(incident.Kind) ? Math.Min(worst, value) : Math.Max(worst, value);

            string title = HealthRules.Reword(live.Now.Title, incident.Kind, live.Now.Tone, TimeSpan.FromMilliseconds(now - incident.StartedMs), over: false, live.OnAndOff);
            bool changed = title != incident.Title || severity != incident.Severity;
            incident.Title = title;
            if (!changed && now - live.NotedMs < NoteEveryMs) return;
            live.NotedMs = now;
            Save(live);
        }

        private static bool AsBad(Incident incident, Finding finding)
        {
            if (finding.Value is not { } value || incident.Peak is not { } worst || incident.Unit != finding.Unit) return true;
            double slack = Math.Abs(worst) * AboutAsBad;
            return HealthRules.LowerIsWorse(incident.Kind) ? value <= worst + slack : value >= worst - slack;
        }

        private void End(string key, Live live, long endedMs, Ending how)
        {
            var (incident, worst) = (live.Row.Incident, live.Row.Worst!);
            incident.EndedMs = Math.Max(incident.StartedMs, endedMs);
            Say(worst, incident);
            incident.Title = HealthRules.Reword(worst.Title, incident.Kind, worst.Tone, TimeSpan.FromMilliseconds(incident.EndedMs.Value - incident.StartedMs), over: true, live.OnAndOff);
            live.Ending = how;
            live.FineAtMs = incident.EndedMs.Value;
            closed[key] = live;
            Save(live);
        }

        private static IncidentAccount AccountOf(Finding finding) => new(finding.Title, finding.Tone, finding.Detail, finding.Advice, finding.Causes.Select(Copy).ToList());

        private static void Say(IncidentAccount account, Incident incident)
        {
            incident.Severity = account.Tone;
            incident.Detail = account.Detail;
            incident.Advice = account.Advice;
            incident.Causes = account.Causes;
        }

        /// <summary>
        /// Something that had already happened. The same finding comes back for as long as its rule can see it, and after
        /// a restart again, so it is only news when nothing like it is known from that moment.
        /// </summary>
        private Live? TakePast(Finding finding, long happened, IReadOnlyList<Finding> round)
        {
            bool freeze = finding.Kind == "stall";
            // Read again, the same event may name its part otherwise: a dying disk loses its drive letter. It is only another one
            // when this round has the known one as well.
            var same = OfThatMoment(finding).LastOrDefault(live => Fit(live, finding) > 0 || !round.Any(other => Fit(live, other) > 0 && IsOfThatMoment(live, other)));
            // A longer freeze a moment later goes on. Anything else is the same event read again.
            if (same != null && !(freeze && finding.Value > same.Row.Incident.Peak * 1.05))
            {
                if (Fit(same, finding) == 0 || finding.Subject.Length <= same.Row.Incident.Subject.Length) return null;
                same.Row.Incident.Subject = finding.Subject;
                Say(AccountOf(finding), same.Row.Incident);
                Save(same);
                return null;
            }

            long within = finding.Kind switch { "stall" => ReopenMs, "hardware-error" or "out-of-memory" => SameTroubleMs, _ => -1 };
            same ??= past.FindLast(live => IsAlike(live.Row.Incident, finding) && Fit(live, finding) > 0 && happened - live.Row.Incident.EndedMs is >= 0 and var since && since <= within);
            if (same != null)
            {
                var incident = same.Row.Incident;
                same.Row.Times++;
                incident.EndedMs = Math.Max(incident.EndedMs ?? happened, happened);
                same.Row.SeenMs = Math.Max(same.Row.SeenMs, happened);
                // What knows the part less well must not take its name away.
                if (finding.Subject.Length >= incident.Subject.Length && (!freeze || finding.Value > incident.Peak || incident.Peak == null))
                {
                    incident.Subject = finding.Subject;
                    Say(AccountOf(finding), incident);
                    incident.Title = finding.Title;
                    incident.Peak = finding.Value ?? incident.Peak;
                }
                if (freeze) incident.Title = HealthRules.FrozeAgain(incident.Title, same.Row.Times);
                Save(same);
                return null;
            }

            var news = Begin(finding, happened, happened);
            news.Row.Past = true;
            var made = news.Row.Incident;
            Say(AccountOf(finding), made);
            made.EndedMs = Math.Max(happened, finding.OverMs ?? happened);
            made.Title = finding.Title;
            made.Peak = finding.Value is { } value && double.IsFinite(value) ? value : null;
            made.Unit = finding.Unit;
            past.Add(news);
            Save(news);
            return news;
        }

        /// <summary>One crash has several reports, each in its own words. Errors are only the same when they say the same, and
        /// what is more serious than what is known is something else.</summary>
        private static bool IsAlike(Incident incident, Finding finding) =>
            incident.Kind == finding.Kind
            && (finding.Kind == "stall" || (Rank(finding.Tone) <= Rank(incident.Severity) && (finding.Kind == "shutdown" || incident.Title == finding.Title)));

        private static bool IsAtThatMoment(Incident incident, long happened)
        {
            long started = incident.StartedMs, until = incident.EndedMs ?? started;
            // A server that goes down again a minute after it was back went down twice.
            return happened >= started - SameMomentMs && happened <= (incident.Kind == "shutdown" ? Math.Max(until - 1, started + SameMomentMs) : until + SameMomentMs);
        }

        /// <summary>2 when both are about the same part, 1 when they may be, 0 when they are about two.</summary>
        private static int Fit(Live live, Finding finding)
        {
            string known = live.Row.Incident.Subject, found = finding.Subject;
            return known == found ? 2 : MayBe(known, found) || MayBe(found, known) ? 1 : 0;
        }

        /// <summary>Not every entry knows the part by its full name: "" and "D:" may be "Samsung SSD 870 (D:)".</summary>
        private static bool MayBe(string less, string more) => less.Length == 0 || (less is [_, ':'] && more.Contains(less, StringComparison.Ordinal));

        private static bool IsOfThatMoment(Live live, Finding finding) =>
            finding.HappenedMs is { } happened && IsAlike(live.Row.Incident, finding) && IsAtThatMoment(live.Row.Incident, happened);

        /// <summary>What says the same about that moment, what fits the part best last.</summary>
        private IEnumerable<Live> OfThatMoment(Finding finding) => past.Where(live => IsOfThatMoment(live, finding)).OrderBy(live => Fit(live, finding));

        /// <summary>The incident a finding belongs to, as it stands now.</summary>
        public IncidentRow? Of(Finding finding)
        {
            lock (gate)
            {
                var live = finding.HappenedMs != null ? OfThatMoment(finding).LastOrDefault() : open.GetValueOrDefault(KeyOf(finding.Kind, finding.Subject));
                return live == null ? null : Copy(live.Row);
            }
        }

        /// <summary>The incident of this kind and subject that Discord was last told of, unless that is days ago.</summary>
        public IncidentRow? LastTold(string kind, string subject)
        {
            lock (gate)
            {
                var last = told.Where(live => live.Row.Incident.Kind == kind && live.Row.Incident.Subject == subject).MaxBy(live => live.Row.ToldMs);
                return last == null ? null : Copy(last.Row);
            }
        }

        /// <summary>What is wrong now, the worst first.</summary>
        public List<Incident> Open
        {
            get
            {
                lock (gate) return open.Values.Select(live => live.Row.Incident).OrderByDescending(incident => Rank(incident.Severity)).ThenBy(incident => incident.StartedMs).Select(Copy).ToList();
            }
        }

        /// <summary>What went on in the last days, newest first, open ones included.</summary>
        public List<Incident> Recent(int days, int limit) => LastDays(days, limit).Found;

        /// <summary>The same, and why some may be missing.</summary>
        public (List<Incident> Found, string? Unread) LastDays(int days, int limit)
        {
            long now = nowMs();
            return Between(now - Math.Clamp(days, 1, 730) * DayMs, now, Math.Clamp(limit, 1, Most));
        }

        /// <summary>Every incident that was going on at any moment between the two times, newest first. When the file cannot be
        /// read, those that memory has, and why.</summary>
        public (List<Incident> Found, string? Unread) Between(long fromMs, long toMs) => Between(fromMs, toMs, Most);

        private (List<Incident> Found, string? Unread) Between(long fromMs, long toMs, int limit)
        {
            string? unread = null;
            List<Incident> known;
            lock (gate) known = withoutFile.Concat(open.Values.Concat(closed.Values).Concat(past).Select(live => live.Row.Incident)).DistinctBy(incident => incident.Id).Select(Copy).ToList();
            if (store != null)
            {
                try
                {
                    // Memory has the newest word on what it knows; the file has the rest.
                    var ids = known.Select(incident => incident.Id).ToHashSet();
                    known.AddRange(store.ReadIncidents(fromMs, toMs, limit).Where(row => ids.Add(row.Incident.Id)).Select(row => Copy(row.Incident)));
                }
                catch (Exception ex) { unread = ex.Message; }
                LastError = unread;
            }
            return (known.Where(incident => incident.StartedMs <= toMs && !(incident.EndedMs < fromMs)).OrderByDescending(incident => incident.StartedMs).ThenByDescending(incident => incident.Id).Take(limit).ToList(), unread);
        }

        /// <summary>Over already, but recent enough to count in the verdict (see <see cref="HealthNow.Lately"/>), newest first.</summary>
        public List<Incident> Lately
        {
            get
            {
                lock (gate)
                {
                    long now = nowMs();
                    return past.Select(live => live.Row.Incident).Where(incident => now - incident.EndedMs <= CountsForMs(incident))
                        .OrderByDescending(incident => incident.EndedMs).Select(Copy).ToList();
                }
            }
        }

        private static long? CountsForMs(Incident incident) => incident.Kind switch
        {
            "stall" => HourMs,
            "shutdown" or "out-of-memory" or "omnipotent-crash" => DayMs,
            "hardware-error" when incident.Severity == HealthTone.Crit => DayMs,
            _ => null,
        };

        /// <summary>Discord was told about it, when it was this serious and stood at this figure.</summary>
        public void MarkTold(long id, string tone, double? value, string? unit = null)
        {
            try
            {
                lock (gate)
                {
                    var live = open.Values.Concat(closed.Values).Concat(past).Concat(told).FirstOrDefault(live => live.Row.Incident.Id == id);
                    if (live == null)
                    {
                        if (store?.ReadIncident(id) is not { } row) return;
                        live = new Live { Row = Copy(row), FromBefore = true };
                    }
                    live.Row.Told = Math.Max(live.Row.Told, Math.Max(1, Rank(tone)));
                    live.Row.ToldMs = nowMs();
                    if (value != null) (live.Row.ToldValue, live.Row.ToldUnit) = (value, unit);
                    live.Row.Incident.Notified = true;
                    if (!live.Row.Past && !told.Contains(live)) told.Add(live);
                    Save(live);
                }
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        private void Save(Live live)
        {
            if (store != null) { store.SaveSoon(Copy(live.Row)); return; }
            if (live.Row.Incident.EndedMs == null) return;
            withoutFile.RemoveAll(incident => incident.Id == live.Row.Incident.Id);
            withoutFile.Add(Copy(live.Row.Incident));
            if (withoutFile.Count > KeptWithoutFile) withoutFile.RemoveAt(0);
        }

        private static string KeyOf(string kind, string subject) => kind + "|" + subject;
        internal static int Rank(string tone) => tone switch { HealthTone.Crit => 2, HealthTone.Warn => 1, _ => 0 };

        // Handed out as copies: a page may be reading one while the next round changes it.
        private static IncidentRow Copy(IncidentRow row) => new()
        {
            Incident = Copy(row.Incident), SeenMs = row.SeenMs, Past = row.Past, Times = row.Times,
            Told = row.Told, ToldMs = row.ToldMs, ToldValue = row.ToldValue, ToldUnit = row.ToldUnit, Worst = row.Worst,
        };

        private static Incident Copy(Incident i) => new()
        {
            Id = i.Id, Kind = i.Kind, Subject = i.Subject, Severity = i.Severity, Title = i.Title, Detail = i.Detail, Advice = i.Advice,
            StartedMs = i.StartedMs, EndedMs = i.EndedMs, Peak = i.Peak, Unit = i.Unit, Notified = i.Notified, Causes = i.Causes.Select(Copy).ToList(),
        };

        private static IncidentCause Copy(IncidentCause c) => new() { Key = c.Key, Name = c.Name, Kind = c.Kind, Pct = c.Pct, Activity = c.Activity };
    }
}
