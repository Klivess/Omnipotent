namespace Omnipotent.Services.ServerHealth
{
    /// <summary>
    /// What the machine did, from the last reading to two years ago. The last hour is kept reading by reading in
    /// memory; everything older is minutes, five-minute usage and hours in <see cref="HealthStore"/>.
    /// <para>
    /// <see cref="Add"/> only adds numbers up. <see cref="Flush"/> does all the writing, and what it could not write
    /// stays in memory and is tried again (a day of it at most), so a chart never depends on a write having worked.
    /// </para>
    /// </summary>
    internal sealed class HealthHistory
    {
        private const long SecondMs = 1000, MinuteMs = 60_000, BlockMs = 5 * MinuteMs, HourMs = 60 * MinuteMs, DayMs = 24 * HourMs;
        /// <summary>A little over an hour, so the oldest point of the 1h chart is always there.</summary>
        private const long LiveMs = HourMs + 3 * MinuteMs;
        private const int LiveMinutes = 63;
        /// <summary>The longest time one reading can speak for. A reading that comes after a longer silence (the machine
        /// slept) says nothing about most of it.</summary>
        private const double MaxReadingSeconds = 60;
        /// <summary>Who keeps their name when a block is saved: this many of Omnipotent's own and as many of all others,
        /// the busiest first, and the others that hold the most memory. That is nearly everyone, so whoever is named in one
        /// block is named in the next as well and a table is right about them. An hour names fewer: two years of them are
        /// kept, and a chart reads a whole year at once.</summary>
        private const int NamedInBlock = 40, NamedInHour = 25, NamedByMemory = 15;
        private const int MaxUnsavedMinutes = 24 * 60, MaxUnsavedBlocks = 24 * 12;
        private const int KeepRunHours = 72;
        private const int HoursPerFlush = 48;
        /// <summary>After a power cut the clock can be years out until Windows has asked the network. Nothing is
        /// deleted for being old before that has had time to happen.</summary>
        private const long FirstPruneMs = 10 * MinuteMs;
        private const int NamedSeries = 10, MaxTotals = 40, MaxIncidents = 300;

        private readonly HealthStore? store;
        private readonly int stepSeconds;
        private readonly Func<long> nowMs;
        private readonly UsageNames names;
        private readonly object gate = new();
        private readonly object flushing = new();
        private readonly long createdMs;
        private long lastPruneMs;

        // ── under the gate ──
        private readonly List<Beat> beats = new();
        private int firstBeat;
        private readonly MetricSums minute = new();
        private readonly MetricSums runHour = new();
        private readonly List<MetricRow> runHours = new();
        private readonly List<MetricRow> unsavedMinutes = new();
        private readonly UsageSums minuteUsage = new();
        private readonly UsageSums blockUsage = new();
        private readonly List<UsageBlock> liveUsage = new();
        private readonly List<UsageBlock> unsavedUsage = new();
        private readonly List<long> starts = new(), unsavedStarts = new();
        private long minuteTs = -1, blockTs = -1;
        /// <summary>The minute of the reading before, also across a change of the clock. At first, when this run began.</summary>
        private long lastMinuteTs;
        /// <summary>Where the clock jumped to, until the file has been asked about the time before that.</summary>
        private long? jumpedTo;
        /// <summary>Minutes before this are in the file as whole hours.</summary>
        private long hoursUpTo;
        /// <summary>The minute and the five minutes in which this run began, as the run before left them.</summary>
        private MetricRow? beforeMinute;
        private UsageBlock? before;

        /// <summary>One reading. It speaks for the time since the one before it.</summary>
        private readonly record struct Beat(long EndMs, double Seconds, float[] Values)
        {
            public long StartMs => EndMs - (long)(Seconds * 1000);
            public long MiddleMs => EndMs - (long)(Seconds * 500);
        }

        /// <summary>Why the last save failed, or null when it did not.</summary>
        public string? LastError { get; private set; }

        /// <summary>What of the file could not be read, and why, in full sentences. Each stands until the same can be read or
        /// there is a new file, however well saving goes: that touches other parts of the file.</summary>
        public string[] ReadErrors
        {
            get { lock (readErrors) return readErrors.Values.Distinct().ToArray(); }
        }
        private readonly Dictionary<(string What, string Range), string> readErrors = new();
        private readonly List<string> newReadErrors = new();

        /// <summary>Those that came up since this was last asked, also when the same could be read again since.</summary>
        public string[] TakeNewReadErrors()
        {
            lock (readErrors)
            {
                var taken = newReadErrors.ToArray();
                newReadErrors.Clear();
                return taken;
            }
        }
        /// <summary>The damaged file the errors about reading were last cleared for.</summary>
        private string? forgotten;

        /// <summary>Every incident that touches the time between the two, newest first, and why some may be missing. Without it
        /// only those in the file are known.</summary>
        public Func<long, long, (List<Incident> Found, string? Unread)>? IncidentsBetween { get; set; }
        public IHealthWindow Window { get; }

        /// <param name="store">Null keeps a day in memory and nothing longer.</param>
        public HealthHistory(HealthStore? store, int stepSeconds, Func<long> nowMs)
        {
            this.store = store;
            this.stepSeconds = Math.Max(1, stepSeconds);
            this.nowMs = nowMs;
            names = store?.Names ?? new UsageNames();
            forgotten = store?.SetAside;
            Window = new LiveWindow(this);
            ranges = Ranges(this.stepSeconds);
            createdMs = lastMinuteTs = nowMs();
            lastPruneMs = createdMs - HourMs + FirstPruneMs;
            hoursUpTo = Floor(createdMs, HourMs);
            TakeUp(createdMs);
        }

        /// <summary>What the file says about the time before <paramref name="at"/>, where this run begins.</summary>
        private void TakeUp(long at)
        {
            FromFile("What was saved just before this start", file =>
            {
                var from = file.LastHourBefore(at) + HourMs ?? file.FirstMinute();
                long block = Floor(at, BlockMs), began = Floor(at, MinuteMs);
                var usage = file.ReadUsage(HealthStore.Usage5, block, block + 1).FirstOrDefault();
                var metrics = file.ReadMetrics(HealthStore.Minutes, began, began + 1).FirstOrDefault();
                lock (gate)
                {
                    if (from is { } ts) hoursUpTo = Math.Min(Floor(ts, HourMs), Floor(at, HourMs));
                    before = usage;
                    beforeMinute = metrics;
                    // Asked again after the clock was put right, this run is already in the middle of them.
                    if (before != null && before.Ts == blockTs) blockUsage.Add(before, before.Seconds);
                    if (beforeMinute != null && beforeMinute.Ts == minuteTs) minute.Add(beforeMinute, beforeMinute.Seconds);
                }
            });
            FromFile("The free space of the last week", file =>
            {
                var week = file.ReadVolumes(at - TrendMs - DayMs, at + 1);
                lock (gate)
                {
                    long now = nowMs();
                    var seen = volumeWeek.Values.SelectMany(points => points).Where(point => point.Ts <= now);
                    week = week.Concat(seen).DistinctBy(point => (point.Ts, point.Drive)).OrderBy(point => point.Ts).ToList();
                    volumeWeek.Clear();
                    trends.Clear();
                    foreach (var point in week) VolumesOf(point.Drive).Add(point);
                }
            });
            FromFile("The last folder sizes", file =>
            {
                var scan = file.ReadScan(at, at - 365 * DayMs, at);
                lock (gate)
                {
                    long now = nowMs();
                    latestScan = new[] { latestScan, scan }.Where(one => one?.AtMs <= now).MaxBy(one => one!.AtMs);
                }
                FindWeekOldScan();
            });
        }

        // ───────────────────────── taking readings in ─────────────────────────

        /// <summary>Every beat, from one thread. No disk, and nothing kept of what is passed in.</summary>
        public void Add(FastReading reading, IReadOnlyList<Consumer> consumers)
        {
            double seconds = double.IsFinite(reading.Seconds) && reading.Seconds > 0 ? Math.Min(reading.Seconds, MaxReadingSeconds) : stepSeconds;
            var values = new float[HealthMetrics.Count];
            for (int i = 0; i < values.Length; i++)
            {
                double value = i < reading.Values.Length ? reading.Values[i] : double.NaN;
                values[i] = double.IsFinite(value) ? (float)value : float.NaN;
            }
            var beat = new Beat(reading.AtMs, seconds, values);
            long at = Floor(beat.MiddleMs, MinuteMs);

            lock (gate)
            {
                if (at < minuteTs)
                {
                    // A second or two back is the clock being kept right. More than that and it was set to another time:
                    // readings from "later" would stand in the way of everything until then.
                    if (minuteTs - at <= 2 * MinuteMs) at = minuteTs;
                    else { FinishMinute(); ForgetLive(at); }
                }
                if (at != minuteTs)
                {
                    FinishMinute();
                    if (Math.Abs(at - lastMinuteTs) > HourMs)
                    {
                        // The machine slept, or a clock that was years out has been put right. Then the file was asked about
                        // the wrong time, and the minutes from there would hide what it has about the last hour.
                        liveUsage.Clear();
                        jumpedTo = at;
                    }
                    lastMinuteTs = at;
                    StartMinute(at);
                }

                beats.Add(beat);
                TrimBeats(beat.EndMs - LiveMs);
                minute.Add(values, seconds);
                // No list is not the same as nobody using anything.
                if (consumers.Count > 0) minuteUsage.Add(consumers, names, seconds);
            }
        }

        private void StartMinute(long ts)
        {
            minuteTs = ts;
            // Omnipotent was restarted within this minute, or these five: they stay one, not two halves of which the
            // second replaces the first.
            if (beforeMinute?.Ts == ts) minute.Add(beforeMinute, beforeMinute.Seconds);
            long block = Floor(ts, BlockMs);
            if (block == blockTs) return;
            FinishBlock();
            blockTs = block;
            if (before?.Ts == block) blockUsage.Add(before, before.Seconds);
        }

        private void FinishMinute()
        {
            if (minuteTs < 0 || minute.Seconds <= 0) return;
            var row = minute.ToRow(minuteTs);
            minute.Clear();
            unsavedMinutes.Add(row);
            if (unsavedMinutes.Count > MaxUnsavedMinutes) unsavedMinutes.RemoveRange(0, unsavedMinutes.Count - MaxUnsavedMinutes);

            long hour = Floor(row.Ts, HourMs);
            if (runHour.Seconds > 0 && hour != runHourTs) FinishRunHour();
            runHourTs = hour;
            runHour.Add(row, row.Seconds);

            if (minuteUsage.Seconds > 0)
            {
                var usage = minuteUsage.ToBlock(minuteTs);
                minuteUsage.Clear();
                liveUsage.Add(usage);
                if (liveUsage.Count > LiveMinutes) liveUsage.RemoveRange(0, liveUsage.Count - LiveMinutes);
                blockUsage.Add(usage, usage.Seconds);
            }
        }

        private long runHourTs = -1;

        private void FinishRunHour()
        {
            runHours.Add(runHour.ToRow(runHourTs));
            runHour.Clear();
            if (runHours.Count > KeepRunHours) runHours.RemoveAt(0);
        }

        private void FinishBlock()
        {
            if (blockTs < 0 || blockUsage.Seconds <= 0) return;
            unsavedUsage.Add(blockUsage.Largest(NamedInBlock, names).ToBlock(blockTs));
            if (unsavedUsage.Count > MaxUnsavedBlocks) unsavedUsage.RemoveRange(0, unsavedUsage.Count - MaxUnsavedBlocks);
            blockUsage.Clear();
        }

        /// <summary>The five minutes going on, as far as they have come.</summary>
        private UsageBlock? BlockSoFar()
        {
            if (blockTs < 0 || blockUsage.Seconds + minuteUsage.Seconds <= 0) return null;
            var sum = new UsageSums();
            foreach (var part in new[] { blockUsage, minuteUsage })
                if (part.Seconds > 0) sum.Add(part.ToBlock(blockTs), part.Seconds);
            return sum.Largest(NamedInBlock, names).ToBlock(blockTs);
        }

        private void TrimBeats(long olderThanMs)
        {
            while (firstBeat < beats.Count - 1 && beats[firstBeat].EndMs < olderThanMs) firstBeat++;
            if (firstBeat < 256) return;
            beats.RemoveRange(0, firstBeat);
            firstBeat = 0;
        }

        private void ForgetLive(long at)
        {
            FinishBlock();
            hoursUpTo = Math.Min(hoursUpTo, Floor(at, HourMs));
            beats.Clear();
            firstBeat = 0;
            liveUsage.Clear();
            runHours.Clear();
            runHour.Clear();
            minuteTs = blockTs = runHourTs = -1;
        }

        /// <summary>Omnipotent started.</summary>
        public void NoteStart(long startedMs)
        {
            lock (gate) { starts.Add(startedMs); unsavedStarts.Add(startedMs); }
        }

        /// <summary>When watching first began, as far as the file goes back. Null when there is a file and it would not say.</summary>
        public long? SinceMs
        {
            get
            {
                long? since;
                lock (gate) since = starts.Append(createdMs).Min();
                if (store == null) return since;
                bool answered = false;
                FromFile("The day watching began", file => { since = file.FirstWatched() ?? since; answered = true; });
                return answered ? since : null;
            }
        }

        // ───────────────────────── saving ─────────────────────────

        /// <summary>Writes what is new, about once a minute, from a background thread. Never throws: see <see cref="LastError"/>.</summary>
        public void Flush()
        {
            if (store == null || !Monitor.TryEnter(flushing)) return;
            try
            {
                long? jumped;
                lock (gate) (jumped, jumpedTo) = (jumpedTo, null);
                if (jumped is { } to) TakeUp(to);

                MetricRow[] minutes;
                MetricRow? openMinute;
                UsageBlock[] blocks;
                UsageBlock? openBlock;
                VolumePoint[] volumes;
                FolderScan[] scans;
                long[] started;
                long wholeUntil, hoursFrom;
                lock (gate)
                {
                    minutes = unsavedMinutes.ToArray();
                    blocks = unsavedUsage.ToArray();
                    // What is still going on is saved as far as it has come and written over next time, so stopping
                    // costs nothing and a crash only what came after the last save.
                    openMinute = minute.Seconds > 0 ? minute.ToRow(minuteTs) : null;
                    openBlock = BlockSoFar();
                    volumes = unsavedVolumes.ToArray();
                    scans = unsavedScans.ToArray();
                    started = unsavedStarts.ToArray();
                    hoursFrom = hoursUpTo;
                    // An hour is added up once its last minute is over, and a minute is over once the next has begun.
                    wholeUntil = Floor(minuteTs >= 0 ? minuteTs : nowMs(), HourMs);
                }

                long hoursTo = hoursFrom;
                store.Write(writer =>
                {
                    foreach (var row in minutes) writer.Metrics(HealthStore.Minutes, row);
                    if (openMinute != null) writer.Metrics(HealthStore.Minutes, openMinute);
                    foreach (var block in blocks) writer.Usage(HealthStore.Usage5, block);
                    if (openBlock != null) writer.Usage(HealthStore.Usage5, openBlock);
                    foreach (var point in volumes) writer.Volume(point);
                    foreach (var scan in scans) writer.Scan(scan);
                    foreach (long start in started) writer.Start(start);
                    hoursTo = AddUpHours(writer, hoursFrom, wholeUntil);
                });

                lock (gate)
                {
                    RemoveSaved(unsavedMinutes, minutes);
                    RemoveSaved(unsavedUsage, blocks);
                    RemoveSaved(unsavedScans, scans);
                    unsavedVolumes.RemoveAll(point => volumes.Contains(point));
                    unsavedStarts.RemoveAll(start => started.Contains(start));
                    hoursUpTo = hoursTo;
                }

                long now = nowMs();
                // Before the last time: the clock was years ahead then.
                if (Math.Abs(now - lastPruneMs) >= HourMs)
                {
                    lastPruneMs = now;
                    store.Prune(now);
                }
                LastError = null;
                ForgetTheOldFile();
            }
            catch (Exception ex)
            {
                LastError = Reason(ex);
                if (HealthStore.IsDamage(ex)) StartAfresh();
                // Opened while something else had the file, a connection stays unable to write after that is over.
                else if (HealthStore.IsHeld(ex)) store.CloseConnections();
            }
            finally { Monitor.Exit(flushing); }
        }

        private static void RemoveSaved<T>(List<T> waiting, T[] saved) where T : class
        {
            if (saved.Length == 0) return;
            var done = new HashSet<T>(saved, ReferenceEqualityComparer.Instance);
            waiting.RemoveAll(done.Contains);
        }

        /// <summary>Hours are made from the minutes in the file, never from memory, so an hour with a restart in it is whole.</summary>
        private long AddUpHours(HealthStore.Writer writer, long from, long until)
        {
            var metrics = new MetricSums();
            var usage = new UsageSums();
            for (int done = 0; done < HoursPerFlush && from < until; done++)
            {
                // Straight to the next hour with anything in it: the server may have been off for weeks.
                if (writer.FirstMinute(from) is not { } first || first >= until) return until;
                long hour = Floor(first, HourMs);
                metrics.Clear();
                foreach (var row in writer.ReadMetrics(HealthStore.Minutes, hour, hour + HourMs)) metrics.Add(row, row.Seconds);
                writer.Metrics(HealthStore.Hours, metrics.ToRow(hour));
                usage.Clear();
                foreach (var block in writer.ReadUsage(HealthStore.Usage5, hour, hour + HourMs)) usage.Add(block, block.Seconds);
                if (usage.Seconds > 0) writer.Usage(HealthStore.UsageHours, usage.Largest(NamedInHour, names).ToBlock(hour));
                from = hour + HourMs;
            }
            return from;
        }

        private void StartAfresh()
        {
            string? setAside = store!.SetAside;
            try
            {
                if (!store.TryStartAfresh()) return;
                LastError = $"The history file was damaged. It was kept as {Path.GetFileName(store.SetAside)} and a new one was started.";
                ForgetTheOldFile();
                lock (gate)
                {
                    before = null;
                    beforeMinute = null;
                    hoursUpTo = Floor(unsavedMinutes.Count > 0 ? unsavedMinutes[0].Ts : nowMs(), HourMs);
                }
            }
            catch (Exception ex)
            {
                LastError = store.SetAside == setAside ? Reason(ex)
                    : $"The history file was damaged. It was kept as {Path.GetFileName(store.SetAside)}, and a new one could not be started yet: {Reason(ex)}";
            }
        }

        /// <summary>What could not be read of a file that was set aside says nothing about the one in its place.</summary>
        private void ForgetTheOldFile()
        {
            if (store!.SetAside == forgotten) return;
            forgotten = store.SetAside;
            lock (readErrors)
            {
                readErrors.Clear();
                newReadErrors.Clear();
            }
        }

        private static string Reason(Exception ex) => ex.Message;

        // ───────────────────────── looking back a few minutes ─────────────────────────

        private sealed class LiveWindow(HealthHistory history) : IHealthWindow
        {
            private const double EnoughOfIt = 0.8;

            public double? Average(HealthMetric metric, TimeSpan span)
            {
                var seen = Look(metric, span);
                return seen.Seconds > 0 ? seen.Sum / seen.Seconds : null;
            }

            public double? Highest(HealthMetric metric, TimeSpan span)
            {
                var seen = Look(metric, span);
                return seen.Seconds > 0 ? seen.Highest : null;
            }

            public double? Lowest(HealthMetric metric, TimeSpan span)
            {
                var seen = Look(metric, span);
                return seen.Seconds > 0 ? seen.Lowest : null;
            }

            private (double Seconds, double Sum, double Highest, double Lowest) Look(HealthMetric metric, TimeSpan span)
            {
                double seconds = 0, sum = 0, highest = double.MinValue, lowest = double.MaxValue;
                lock (history.gate)
                {
                    long from = history.nowMs() - (long)span.TotalMilliseconds;
                    for (int i = history.beats.Count - 1; i >= history.firstBeat; i--)
                    {
                        var beat = history.beats[i];
                        if (beat.EndMs <= from) break;
                        float value = beat.Values[(int)metric];
                        if (float.IsNaN(value)) continue;
                        double part = Math.Min(beat.Seconds, (beat.EndMs - from) / 1000.0);
                        seconds += part;
                        sum += value * part;
                        highest = Math.Max(highest, value);
                        lowest = Math.Min(lowest, value);
                    }
                }
                return seconds >= span.TotalSeconds * EnoughOfIt ? (seconds, sum, highest, lowest) : default;
            }

            /// <summary>Whole hours of the clock in one unbroken row. The hour Omnipotent started in and the one going on
            /// are left out: neither is a whole hour, and the first is mostly starting up.</summary>
            public IReadOnlyList<double> Hourly(HealthMetric metric, int hours)
            {
                var found = new List<double>();
                lock (history.gate)
                {
                    long next = history.runHourTs;
                    for (int i = history.runHours.Count - 1; i >= 0 && found.Count < hours; i--)
                    {
                        var row = history.runHours[i];
                        float value = row.Avg[(int)metric];
                        if (row.Ts != next - HourMs || row.Seconds < 3600 * EnoughOfIt || float.IsNaN(value)) break;
                        found.Add(value);
                        next = row.Ts;
                    }
                }
                found.Reverse();
                return found;
            }
        }

        // ───────────────────────── reading a range ─────────────────────────

        private enum From { Readings, Minutes, Hours }

        private sealed record Range(string Name, long SpanMs, long StepMs, long UsageStepMs, From Source, long GoodForMs)
        {
            public readonly object Building = new();
            public HistoryReport? Built;
            public long BuiltMs;
        }

        private readonly Range[] ranges;

        private static Range[] Ranges(int stepSeconds) =>
        [
            // 720 points at most, and never finer than there are readings.
            new("1h", HourMs, Math.Max(stepSeconds, 5) * SecondMs, MinuteMs, From.Readings, 4 * SecondMs),
            new("6h", 6 * HourMs, MinuteMs, BlockMs, From.Minutes, 5 * SecondMs),
            new("24h", DayMs, BlockMs, BlockMs, From.Minutes, 10 * SecondMs),
            new("7d", 7 * DayMs, 30 * MinuteMs, 30 * MinuteMs, From.Minutes, 30 * SecondMs),
            new("30d", 30 * DayMs, 2 * HourMs, 2 * HourMs, From.Hours, 30 * SecondMs),
            new("1y", 365 * DayMs, DayMs, DayMs, From.Hours, 60 * SecondMs),
        ];

        /// <summary>
        /// A range on an even grid; each time is where its step begins. Null is where nothing was watched. The report
        /// is shared by everyone who asks within a few seconds, so it must not be changed.
        /// </summary>
        public HistoryReport Read(string range)
        {
            var asked = ranges.FirstOrDefault(known => known.Name == range) ?? ranges[2];
            // One at a time per range: several open pages asking at once must not do the same work several times.
            lock (asked.Building)
            {
                long now = nowMs();
                if (asked.Built != null && now >= asked.BuiltMs && now - asked.BuiltMs < asked.GoodForMs) return asked.Built;
                asked.Built = Build(asked, now);
                asked.BuiltMs = now;
                return asked.Built;
            }
        }

        private HistoryReport Build(Range range, long now)
        {
            // Memory first, the file second: what is saved in between is then met twice (and taken once), never missed.
            Beat[] readings = [];
            MetricRow[] fresh;
            var freshUsage = new List<UsageBlock>();
            UsageBlock[] minuteBlocks = [];
            UsageBlock? running;
            long lastStep = now, hoursUntil, fileUsageUntil;
            lock (gate)
            {
                if (range.Source == From.Readings)
                {
                    readings = beats.GetRange(firstBeat, beats.Count - firstBeat).ToArray();
                    minuteBlocks = liveUsage.ToArray();
                }
                // The grid ends at the last step a reading fills, so the newest point is not an empty one every time a
                // new step begins. When readings have stopped coming it ends now, and the silence shows.
                if (beats.Count > firstBeat && now - beats[^1].EndMs < 3 * stepSeconds * SecondMs)
                {
                    var last = beats[^1];
                    lastStep = range.Source == From.Readings ? last.EndMs - (long)Math.Min(range.StepMs, last.Seconds * 1000) / 2 : last.MiddleMs;
                }
                fresh = minute.Seconds > 0 ? [.. unsavedMinutes, minute.ToRow(minuteTs)] : [.. unsavedMinutes];
                freshUsage.AddRange(unsavedUsage);
                if (BlockSoFar() is { } soFar) freshUsage.Add(soFar);
                running = minuteUsage.Seconds > 0 ? minuteUsage.ToBlock(minuteTs) : null;
                hoursUntil = store == null ? long.MinValue : hoursUpTo;
                fileUsageUntil = minuteBlocks.Length > 0 ? minuteBlocks[0].Ts : running?.Ts ?? long.MaxValue;
            }

            int count = (int)(range.SpanMs / range.StepMs);
            long first = Floor(lastStep, range.StepMs) - (count - 1) * range.StepMs;
            var grid = new Grid(first, range.StepMs, count);

            long firstUsage = Ceiling(first, range.UsageStepMs);
            int usageCount = (int)((Floor(lastStep, range.UsageStepMs) - firstUsage) / range.UsageStepMs) + 1;
            var usage = new UsageGrid(firstUsage, range.UsageStepMs, usageCount);

            Fill(grid, range, first, now, readings, fresh, hoursUntil);
            FillUsage(usage, range, firstUsage, now, minuteBlocks, freshUsage, running, hoursUntil, fileUsageUntil);

            var report = new HistoryReport
            {
                Range = range.Name,
                FromMs = first,
                ToMs = now,
                StepSeconds = (int)(range.StepMs / SecondMs),
                T = grid.Times(),
                Usage = usage.Report(grid, names),
            };
            foreach (var metric in Enum.GetValues<HealthMetric>())
            {
                string name = JsonName(metric);
                report.Avg[name] = grid.Averages((int)metric);
                report.Peak[name] = grid.Peaks((int)metric);
            }

            lock (gate) report.Starts = starts.Where(start => start >= first && start <= now).ToArray();
            FromFile("The list of starts", file => report.Starts = report.Starts.Concat(file.ReadStarts(first, now)).Distinct().Order().ToArray(), range.Name);

            List<Incident> incidents = [];
            if (IncidentsBetween == null) FromFile(WhatWentWrong, file => incidents = file.ReadIncidents(first, now, int.MaxValue).Select(row => row.Incident).ToList(), range.Name);
            else
            {
                (incidents, string? unread) = IncidentsBetween(first, now);
                NoteRead(WhatWentWrong, range.Name, unread);
                report.IncidentsUnread = unread != null;
            }
            (report.Incidents, report.IncidentsFromMs) = MostTelling(incidents, first, now);
            return report;
        }

        /// <summary>
        /// As many as a chart takes: every critical one, then of the others the longest. Up to half of the room goes first to
        /// those in parts of the range that would otherwise have none, so that no part looks free of trouble when it was not.
        /// </summary>
        /// <param name="all">Newest first, and so is what comes back.</param>
        private static (List<Incident> Kept, long? CompleteFromMs) MostTelling(IReadOnlyList<Incident> all, long first, long now)
        {
            if (all.Count <= MaxIncidents) return (all.ToList(), null);
            var kept = all.Where(incident => incident.Severity == HealthTone.Crit).Take(MaxIncidents).ToHashSet();
            if (kept.Count < MaxIncidents)
            {
                var others = all.Where(incident => !kept.Contains(incident)).OrderByDescending(incident => (incident.EndedMs ?? now) - incident.StartedMs).ToList();
                var marked = new bool[(MaxIncidents - kept.Count + 1) / 2];
                int PartOf(long ms) => (int)((Math.Clamp(ms, first, now) - first) * marked.Length / (now - first + 1));
                bool MarksMore(Incident incident)
                {
                    var parts = marked.AsSpan(PartOf(incident.StartedMs)..(PartOf(incident.EndedMs ?? now) + 1));
                    bool more = parts.Contains(false);
                    parts.Fill(true);
                    return more;
                }
                foreach (var incident in kept) MarksMore(incident);
                foreach (var incident in others) if (MarksMore(incident)) kept.Add(incident);
                foreach (var incident in others) if (kept.Count < MaxIncidents) kept.Add(incident);
            }
            return (all.Where(kept.Contains).ToList(), all.Where(incident => !kept.Contains(incident)).Max(incident => incident.EndedMs ?? now));
        }

        private void Fill(Grid grid, Range range, long first, long now, Beat[] readings, MetricRow[] fresh, long hoursUntil)
        {
            if (range.Source == From.Readings)
            {
                foreach (var reading in readings) grid.Add(grid.IndexOf(reading.MiddleMs), reading.Values, reading.Values, reading.Seconds);
                // Readings a hair over their step apart leave an empty step now and then, and a reading that came late
                // speaks for several. Only a step nothing covers is a gap.
                foreach (var reading in readings) grid.Cover(reading.StartMs, reading.EndMs, reading.Values, reading.Values);

                long live = readings.Length > 0 ? readings[0].StartMs : now;
                if (live <= first) return;
                // Only minutes from before this run: its own are here reading by reading. Of the one it began in, only what
                // the run before left of it, or it would stretch over the time in between.
                long began = readings.Length > 0 ? Floor(readings[0].MiddleMs, MinuteMs) : now;
                var older = new List<MetricRow>(fresh.Where(row => row.Ts < began));
                if (beforeMinute?.Ts == began) older.Add(beforeMinute);
                var known = older.Select(row => row.Ts).ToHashSet();
                FromFile(EachMinute, file => older.AddRange(file.ReadMetrics(HealthStore.Minutes, first - MinuteMs, began).Where(row => known.Add(row.Ts))), range.Name);
                long[] restarts;
                lock (gate) restarts = starts.ToArray();
                FromFile("The list of starts", file => restarts = [.. restarts, .. file.ReadStarts(first - MinuteMs, began)], range.Name);
                older.Sort((a, b) => a.Ts.CompareTo(b.Ts));
                long lastTs = long.MinValue;
                bool stopped = false;
                foreach (var row in older)
                {
                    long from = row.Ts, to = row.Ts + MinuteMs, watched = (long)(row.Seconds * 1000);
                    bool follows = lastTs == row.Ts - MinuteMs && !stopped;
                    lastTs = row.Ts;
                    stopped = false;
                    if (watched < MinuteMs * 9 / 10)
                    {
                        // Partly watched: Omnipotent stopped in it, started in it, or both. This run's own start says
                        // nothing about what the run before left.
                        long start = ReferenceEquals(row, beforeMinute) ? to : restarts.Where(time => time >= row.Ts && time < row.Ts + MinuteMs).DefaultIfEmpty(to).Max();
                        long after = follows ? Math.Min(watched, to - start) : watched;
                        stopped = after == 0;
                        grid.Cover(from, Math.Min(from + watched - after, live), row.Avg, row.Peak);
                        from = to - after;
                    }
                    grid.Cover(from, Math.Min(to, live), row.Avg, row.Peak);
                }
                return;
            }

            var seen = new HashSet<long>();
            foreach (var row in fresh) if (seen.Add(row.Ts)) grid.Add(grid.IndexOf(row.Ts), row.Avg, row.Peak, row.Seconds);
            // From where the hours end. When a damaged spot ends them early, the minutes still have the last two weeks.
            long minutesFrom = first;
            if (range.Source == From.Hours)
                FromFile("The figures of each hour", file =>
                {
                    foreach (var row in file.ReadMetrics(HealthStore.Hours, first, Math.Min(now, hoursUntil)))
                    {
                        grid.Add(grid.IndexOf(row.Ts), row.Avg, row.Peak, row.Seconds);
                        minutesFrom = row.Ts + HourMs;
                    }
                    minutesFrom = Math.Max(first, hoursUntil);
                }, range.Name);
            FromFile(EachMinute, file =>
            {
                foreach (var row in file.ReadMetrics(HealthStore.Minutes, minutesFrom, now))
                    if (seen.Add(row.Ts)) grid.Add(grid.IndexOf(row.Ts), row.Avg, row.Peak, row.Seconds);
            }, range.Name);
        }

        private void FillUsage(UsageGrid usage, Range range, long first, long now, UsageBlock[] minuteBlocks, List<UsageBlock> fresh, UsageBlock? running, long hoursUntil, long fileUntil)
        {
            if (range.Source == From.Readings)
            {
                if (running != null) usage.Add(running.Ts, running, running.Seconds);
                foreach (var block in minuteBlocks) usage.Add(block.Ts, block, block.Seconds);
                if (fileUntil <= first) return;
                // Before this run there are only five-minute averages.
                var older = new List<UsageBlock>(fresh.Where(block => block.Ts < fileUntil));
                var known = older.Select(block => block.Ts).ToHashSet();
                FromFile(EachFiveMinutes, file => older.AddRange(file.ReadUsage(HealthStore.Usage5, first - BlockMs, Math.Min(now, fileUntil)).Where(block => known.Add(block.Ts))), range.Name);
                foreach (var found in older)
                {
                    var block = found;
                    if (found.Ts + BlockMs > fileUntil)
                    {
                        // This run began in it, and what it did since is in minutes already. Only the part from before counts.
                        if (before?.Ts != found.Ts) continue;
                        block = before;
                    }
                    // Minutes of it nobody watched must not make it count for more than it saw.
                    long until = Math.Min(block.Ts + BlockMs, fileUntil);
                    double each = block.Seconds * MinuteMs / Math.Max(MinuteMs, until - block.Ts);
                    for (long at = block.Ts; at < until; at += MinuteMs) usage.Add(at, block, each, average: true);
                }
                return;
            }

            var seen = new HashSet<long>();
            foreach (var block in fresh) if (seen.Add(block.Ts)) usage.Add(block.Ts, block, block.Seconds);
            long blocksFrom = first;
            if (range.Source == From.Hours)
                FromFile("Who used the server in each hour", file =>
                {
                    foreach (var block in file.ReadUsage(HealthStore.UsageHours, first, Math.Min(now, hoursUntil)))
                    {
                        usage.Add(block.Ts, block, block.Seconds);
                        blocksFrom = block.Ts + HourMs;
                    }
                    blocksFrom = Math.Max(first, hoursUntil);
                }, range.Name);
            FromFile(EachFiveMinutes, file =>
            {
                foreach (var block in file.ReadUsage(HealthStore.Usage5, blocksFrom, now))
                    if (seen.Add(block.Ts)) usage.Add(block.Ts, block, block.Seconds);
            }, range.Name);
        }

        internal const string WhatWentWrong = "The list of what went wrong";
        private const string EachMinute = "The figures of each minute", EachFiveMinutes = "Who used the server in every five minutes";

        /// <summary>A file that cannot be read leaves what memory has, and what was read of it until then.</summary>
        /// <param name="what">Begins the sentence in <see cref="ReadErrors"/>.</param>
        /// <param name="range">A shorter one that can be read says nothing about a longer one.</param>
        private void FromFile(string what, Action<HealthStore> read, string range = "")
        {
            if (store == null) return;
            string? error = null;
            try { read(store); }
            catch (Exception ex) { error = Reason(ex); }
            NoteRead(what, range, error);
        }

        /// <param name="error">Why it could not be read, or null when it could.</param>
        internal void NoteRead(string what, string range, string? error)
        {
            lock (readErrors)
            {
                if (error == null) { readErrors.Remove((what, range)); return; }
                string says = $"{what} could not be read: {error}";
                if (readErrors.GetValueOrDefault((what, range)) != says && !newReadErrors.Contains(says)) newReadErrors.Add(says);
                readErrors[(what, range)] = says;
            }
        }

        internal static string JsonName(HealthMetric metric)
        {
            string name = metric.ToString();
            return char.ToLowerInvariant(name[0]) + name[1..];
        }

        // ───────────────────────── drives ─────────────────────────

        private const long TrendMs = 7 * DayMs;
        /// <summary>Hours: a day, and some for a copy that takes a while.</summary>
        private const int LongestCopy = 30;
        private const double SmallestGrowthGB = 0.01, FurthestDays = 3650;
        private const int VolumePointsPerChart = 400;

        private readonly Dictionary<string, List<VolumePoint>> volumeWeek = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (long AtMs, double? Growth)> trends = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<VolumePoint> unsavedVolumes = new();
        private List<VolumeNow> lastVolumes = new();
        private (int Days, long AtMs, List<VolumeHistory> Found)? volumeCharts;

        private List<VolumePoint> VolumesOf(string drive)
        {
            if (!volumeWeek.TryGetValue(drive, out var points)) volumeWeek[drive] = points = new();
            return points;
        }

        /// <summary>The first look of each hour is kept.</summary>
        public void AddVolumes(IReadOnlyList<VolumeNow> volumes)
        {
            long now = nowMs(), hour = Floor(now, HourMs);
            lock (gate)
            {
                lastVolumes = volumes.ToList();
                foreach (var volume in volumes)
                {
                    if (volume.Drive.Length == 0 || volume.TotalGB <= 0) continue;
                    var points = VolumesOf(volume.Drive);
                    if (points.Count > 0 && points[^1].Ts >= hour && points[^1].Ts <= now) continue;
                    var point = new VolumePoint(hour, volume.Drive, volume.TotalGB, volume.FreeGB);
                    points.Add(point);
                    points.RemoveAll(old => old.Ts < hour - TrendMs - DayMs);
                    if (store != null) unsavedVolumes.Add(point);
                }
            }
        }

        public void FillForecast(List<VolumeNow> volumes)
        {
            lock (gate)
            {
                foreach (var volume in volumes)
                {
                    volume.GrowthGBPerDay = GrowthOf(volume.Drive);
                    volume.FullInDays = volume.GrowthGBPerDay is { } growth && growth >= SmallestGrowthGB && volume.FreeGB / growth <= FurthestDays
                        ? Math.Max(0, volume.FreeGB / growth) : null;
                }
            }
        }

        private double? GrowthOf(string drive)
        {
            if (!volumeWeek.TryGetValue(drive, out var points) || points.Count == 0) return null;
            if (trends.TryGetValue(drive, out var known) && known.AtMs == points[^1].Ts) return known.Growth;
            double? growth = Growth(points);
            trends[drive] = (points[^1].Ts, growth);
            return growth;
        }

        /// <summary>
        /// What a usual day adds, GB: the used space of every hour against the same hour the day before, leaving out the
        /// <see cref="LongestCopy"/> largest and smallest. One big copy or clean-up touches 24 of those hours, so a single
        /// film collection does not become "full in three days". Not known until half a day of hours is left after that,
        /// four days in all. Comparing like hours cancels what comes and goes within a day.
        /// </summary>
        internal static double? Growth(IReadOnlyList<VolumePoint> points)
        {
            long from = points[^1].Ts - TrendMs;
            var used = new Dictionary<long, double>();
            foreach (var point in points) if (point.Ts >= from) used[point.Ts] = point.TotalGB - point.FreeGB;
            var changes = new List<double>();
            foreach (var (ts, gb) in used) if (used.TryGetValue(ts - DayMs, out double dayBefore)) changes.Add(gb - dayBefore);
            if (changes.Count < 2 * LongestCopy + 12) return null;
            changes.Sort();
            return changes.Skip(LongestCopy).SkipLast(LongestCopy).Average();
        }

        public List<VolumeHistory> VolumeHistory(int days)
        {
            days = Math.Clamp(days, 1, 730);
            long now = nowMs(), from = now - days * DayMs;
            List<VolumeNow> present;
            List<VolumePoint> points;
            lock (gate)
            {
                if (volumeCharts is { } made && made.Days == days && now >= made.AtMs && now - made.AtMs < MinuteMs) return made.Found;
                present = lastVolumes;
                points = volumeWeek.Values.SelectMany(week => week).Where(point => point.Ts >= from).ToList();
            }
            var known = points.Select(point => (point.Ts, point.Drive)).ToHashSet();
            if (days > 8) FromFile("The free space of the last months", file => points.AddRange(file.ReadVolumes(from, now + 1).Where(point => known.Add((point.Ts, point.Drive)))));
            long step = Math.Max(HourMs, Ceiling(days * DayMs / VolumePointsPerChart, HourMs));

            // Before the first look of this run, the drives are those last written down.
            if (present.Count == 0)
                present = points.GroupBy(point => point.Drive, StringComparer.OrdinalIgnoreCase).Select(group => group.MaxBy(point => point.Ts)).OrderBy(point => point.Drive)
                    .Select(point => new VolumeNow { Drive = point.Drive, TotalGB = point.TotalGB, FreeGB = point.FreeGB, UsedPct = point.TotalGB > 0 ? 100 * (1 - point.FreeGB / point.TotalGB) : 0 }).ToList();

            var found = new List<VolumeHistory>();
            foreach (var volume in present)
            {
                var chart = points.Where(point => string.Equals(point.Drive, volume.Drive, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(point => Floor(point.Ts, step)).OrderBy(group => group.Key).Select(group => group.MaxBy(point => point.Ts))
                    .Select(point => (point.Ts, point.FreeGB)).ToList();
                if (chart.Count == 0 || now - chart[^1].Ts > MinuteMs) chart.Add((now, volume.FreeGB));
                found.Add(new VolumeHistory { Now = volume, T = chart.Select(point => point.Ts).ToArray(), FreeGB = chart.Select(point => point.FreeGB).ToArray() });
            }
            lock (gate) volumeCharts = (days, now, found);
            return found;
        }

        // ───────────────────────── folders ─────────────────────────

        private readonly List<FolderScan> unsavedScans = new();
        private FolderScan? latestScan, weekOldScan;

        public void SaveFolders(List<FolderSize> folders, long atMs, double seconds, int skipped)
        {
            var scan = new FolderScan
            {
                AtMs = atMs,
                Seconds = seconds,
                Skipped = skipped,
                Folders = folders.OrderByDescending(folder => folder.SizeGB).Select(folder => new FolderSize { Name = folder.Name, SizeGB = folder.SizeGB, Files = folder.Files }).ToList(),
            };
            lock (gate)
            {
                latestScan = scan;
                if (store != null) unsavedScans.Add(scan);
            }
            FromFile("The folder sizes of a week ago", _ => FindWeekOldScan());
        }

        private void FindWeekOldScan()
        {
            if (latestScan is not { } latest) return;
            var found = store!.ReadScan(latest.AtMs - 7 * DayMs, latest.AtMs - 10 * DayMs, latest.AtMs - 5 * DayMs);
            lock (gate) weekOldScan = found;
        }

        public void FillFolders(StorageReport report)
        {
            FolderScan? scan, old;
            lock (gate) { scan = latestScan; old = weekOldScan; }
            if (scan == null) return;
            var sizes = old?.Folders.ToDictionary(folder => folder.Name, folder => folder.SizeGB, StringComparer.OrdinalIgnoreCase);
            report.FoldersAtMs = scan.AtMs;
            report.FoldersScanSeconds = scan.Seconds;
            report.FoldersSkipped = scan.Skipped;
            report.Folders = scan.Folders.Select(folder => new FolderSize
            {
                Name = folder.Name,
                SizeGB = folder.SizeGB,
                Files = folder.Files,
                // A folder that was not there a week ago has grown by all it holds.
                WeekChangeGB = sizes == null ? null : folder.SizeGB - sizes.GetValueOrDefault(folder.Name),
            }).ToList();
        }

        // ───────────────────────── adding up ─────────────────────────

        private static long Floor(long value, long step) => value - ((value % step) + step) % step;
        private static long Ceiling(long value, long step) => Floor(value + step - 1, step);

        /// <summary>For these the worst moment is the lowest one.</summary>
        internal static bool LowestIsPeak(int metric) => metric is (int)HealthMetric.MemoryAvailableMB or (int)HealthMetric.CpuSpeedLimit;

        private static double Worse(int metric, double a, double b) =>
            double.IsNaN(a) ? b : double.IsNaN(b) ? a : LowestIsPeak(metric) ? Math.Min(a, b) : Math.Max(a, b);

        /// <summary>Averages by time, leaving out what was not known.</summary>
        private sealed class MetricSums
        {
            private readonly double[] sum = new double[HealthMetrics.Count], weight = new double[HealthMetrics.Count], peak = HealthMetrics.Blank();
            public double Seconds { get; private set; }

            public void Add(float[] values, double seconds) => Add(values, values, seconds);
            public void Add(MetricRow row, double seconds) => Add(row.Avg, row.Peak, seconds);

            private void Add(float[] avg, float[] peaks, double seconds)
            {
                Seconds += seconds;
                for (int i = 0; i < sum.Length; i++)
                {
                    peak[i] = Worse(i, peak[i], peaks[i]);
                    if (float.IsNaN(avg[i])) continue;
                    sum[i] += avg[i] * seconds;
                    weight[i] += seconds;
                }
            }

            public MetricRow ToRow(long ts)
            {
                var row = new MetricRow { Ts = ts, Seconds = Seconds, Avg = new float[sum.Length], Peak = new float[sum.Length] };
                for (int i = 0; i < sum.Length; i++)
                {
                    row.Avg[i] = weight[i] > 0 ? (float)(sum[i] / weight[i]) : float.NaN;
                    row.Peak[i] = (float)peak[i];
                }
                return row;
            }

            public void Clear()
            {
                Seconds = 0;
                Array.Clear(sum);
                Array.Clear(weight);
                Array.Fill(peak, double.NaN);
            }
        }

        /// <summary>Who used what over a stretch of time.</summary>
        private sealed class UsageSums
        {
            public const string Rest = "rest:";

            private sealed class Sum
            {
                public double Cpu, CpuPeak, Memory, MemoryPeak, Alloc, Io;
                public bool HasMemory, HasAlloc, HasIo;
                /// <summary>For a chart: the processor again, step by step.</summary>
                public double[]? CpuSteps;
            }

            private readonly Dictionary<UsageName, Sum> byName = new(ReferenceEqualityComparer.Instance);
            public double Seconds { get; private set; }

            private Sum Of(UsageName who)
            {
                if (!byName.TryGetValue(who, out var sum)) byName[who] = sum = new Sum();
                return sum;
            }

            public void Add(IReadOnlyList<Consumer> consumers, UsageNames names, double seconds)
            {
                Seconds += seconds;
                foreach (var consumer in consumers)
                {
                    // Listed for what it did before.
                    if (consumer.Gone) continue;
                    var sum = Of(names.Get(consumer.Key, consumer.Name, consumer.Kind));
                    Take(sum, consumer.CpuPct, consumer.CpuPct, consumer.MemoryMB ?? double.NaN, consumer.MemoryMB ?? double.NaN,
                        consumer.AllocMBPerSec ?? double.NaN, consumer.IoMBPerSec ?? double.NaN, seconds);
                }
            }

            public void Add(UsageBlock block, double seconds, int step = 0, int steps = 0)
            {
                Seconds += seconds;
                foreach (ref readonly var entry in block.Entries.AsSpan())
                {
                    var sum = Of(entry.Who);
                    Take(sum, entry.Cpu, entry.CpuPeak, entry.Memory, entry.MemoryPeak, entry.Alloc, entry.Io, seconds);
                    if (steps > 0 && float.IsFinite(entry.Cpu)) (sum.CpuSteps ??= new double[steps])[step] += entry.Cpu * seconds;
                }
            }

            public IEnumerable<(UsageName Who, double[] Steps)> CpuBySteps() =>
                byName.Where(entry => entry.Value.CpuSteps != null).Select(entry => (entry.Key, entry.Value.CpuSteps!));

            private static void Take(Sum sum, double cpu, double cpuPeak, double memory, double memoryPeak, double alloc, double io, double seconds)
            {
                if (double.IsFinite(cpu)) sum.Cpu += cpu * seconds;
                if (double.IsFinite(cpuPeak)) sum.CpuPeak = Math.Max(sum.CpuPeak, cpuPeak);
                if (double.IsFinite(memory)) { sum.Memory += memory * seconds; sum.HasMemory = true; }
                if (double.IsFinite(memoryPeak)) sum.MemoryPeak = Math.Max(sum.MemoryPeak, memoryPeak);
                if (double.IsFinite(alloc)) { sum.Alloc += alloc * seconds; sum.HasAlloc = true; }
                if (double.IsFinite(io)) { sum.Io += io * seconds; sum.HasIo = true; }
            }

            public UsageBlock ToBlock(long ts) => new() { Ts = ts, Seconds = Seconds, Entries = byName.Select(entry => Entry(entry.Key, entry.Value)).ToArray() };

            /// <summary>What is saved. See <see cref="NamedInBlock"/>.</summary>
            public UsageSums Largest(int ofEachSort, UsageNames names)
            {
                if (byName.Count <= ofEachSort) return this;
                var busiest = BusiestFirst().ToLookup(who => who.Kind is ConsumerKind.Service or ConsumerKind.Runtime);
                return Naming([.. busiest[true].Take(ofEachSort), .. busiest[false].Take(ofEachSort), .. HoldingMost()], names);
            }

            /// <summary>What fits in a table.</summary>
            public UsageSums Shortened(int lines, UsageNames names)
            {
                if (byName.Count <= lines) return this;
                // Each kind may need a line for its others.
                return Naming(HoldingMost().Concat(BusiestFirst()).Distinct().Take(lines - 4).ToHashSet(), names);
            }

            private IEnumerable<UsageName> BusiestFirst() =>
                byName.Where(entry => !IsRest(entry.Key)).OrderByDescending(entry => entry.Value.Cpu).Select(entry => entry.Key);

            private IEnumerable<UsageName> HoldingMost() =>
                byName.Where(entry => !IsRest(entry.Key) && entry.Value.HasMemory).OrderByDescending(entry => entry.Value.Memory).Take(NamedByMemory).Select(entry => entry.Key);

            /// <summary>These by name, everyone else added together per kind, so it still comes to the whole.</summary>
            private UsageSums Naming(HashSet<UsageName> named, UsageNames names)
            {
                var result = new UsageSums { Seconds = Seconds };
                foreach (var (who, sum) in byName)
                {
                    if (named.Contains(who)) { result.byName[who] = sum; continue; }
                    var rest = result.Of(names.Get(Rest + who.Kind, RestName(who.Kind), who.Kind));
                    rest.Cpu += sum.Cpu;
                    rest.Memory += sum.Memory;
                    rest.Alloc += sum.Alloc;
                    rest.Io += sum.Io;
                    rest.HasMemory |= sum.HasMemory;
                    rest.HasAlloc |= sum.HasAlloc;
                    rest.HasIo |= sum.HasIo;
                    // Their highest moments were not the same moment, so together they are only known to have reached
                    // their average, and what others added together earlier had reached.
                    if (!IsRest(who)) continue;
                    rest.CpuPeak = Math.Max(rest.CpuPeak, sum.CpuPeak);
                    rest.MemoryPeak = Math.Max(rest.MemoryPeak, sum.MemoryPeak);
                }
                if (Seconds <= 0) return result;
                foreach (var (who, sum) in result.byName)
                {
                    if (!IsRest(who)) continue;
                    sum.CpuPeak = Math.Max(sum.CpuPeak, sum.Cpu / Seconds);
                    sum.MemoryPeak = Math.Max(sum.MemoryPeak, sum.Memory / Seconds);
                }
                return result;
            }

            private UsageEntry Entry(UsageName who, Sum sum) => new()
            {
                Who = who,
                Cpu = Seconds > 0 ? (float)(sum.Cpu / Seconds) : float.NaN,
                CpuPeak = (float)sum.CpuPeak,
                Memory = sum.HasMemory && Seconds > 0 ? (float)(sum.Memory / Seconds) : float.NaN,
                MemoryPeak = sum.HasMemory ? (float)sum.MemoryPeak : float.NaN,
                Alloc = sum.HasAlloc && Seconds > 0 ? (float)(sum.Alloc / Seconds) : float.NaN,
                Io = sum.HasIo && Seconds > 0 ? (float)(sum.Io / Seconds) : float.NaN,
            };

            public static bool IsRest(UsageName who) => who.Key.StartsWith(Rest, StringComparison.Ordinal);

            private static string RestName(string kind) => kind switch
            {
                ConsumerKind.Service => "Other services",
                ConsumerKind.Runtime => "Other Omnipotent work",
                ConsumerKind.System => "Other parts of Windows",
                _ => "Other programs",
            };

            public IEnumerable<UsageTotal> Totals() => byName.Select(entry =>
            {
                var line = Entry(entry.Key, entry.Value);
                static double? Known(float value) => float.IsNaN(value) ? null : value;
                return new UsageTotal
                {
                    Key = entry.Key.Key, Name = entry.Key.Name, Kind = entry.Key.Kind,
                    CpuPct = line.Cpu, PeakCpuPct = line.CpuPeak,
                    MemoryMB = Known(line.Memory), PeakMemoryMB = Known(line.MemoryPeak),
                    AllocMBPerSec = Known(line.Alloc), IoMBPerSec = Known(line.Io),
                };
            });

            public void Clear() { byName.Clear(); Seconds = 0; }
        }

        // ───────────────────────── grids ─────────────────────────

        private sealed class Grid(long first, long stepMs, int count)
        {
            private static readonly int Metrics = HealthMetrics.Count;
            private readonly double[] sum = new double[count * Metrics], weight = new double[count * Metrics], seconds = new double[count];
            private readonly double[] peak = NotKnown(count * Metrics);

            private static double[] NotKnown(int length)
            {
                var values = new double[length];
                Array.Fill(values, double.NaN);
                return values;
            }

            public int IndexOf(long ms) => ms < first ? -1 : (int)Math.Min(int.MaxValue, (ms - first) / stepMs);

            public long[] Times()
            {
                var times = new long[count];
                for (int i = 0; i < count; i++) times[i] = first + i * stepMs;
                return times;
            }

            public void Add(int step, float[] avg, float[] peaks, double forSeconds)
            {
                if (step < 0 || step >= count || forSeconds <= 0) return;
                seconds[step] += forSeconds;
                int at = step * Metrics;
                for (int m = 0; m < Metrics; m++, at++)
                {
                    peak[at] = Worse(m, peak[at], peaks[m]);
                    if (float.IsNaN(avg[m])) continue;
                    sum[at] += avg[m] * forSeconds;
                    weight[at] += forSeconds;
                }
            }

            /// <summary>Fills the steps that are still empty and at least half covered by this stretch of time.</summary>
            public void Cover(long fromMs, long toMs, float[] avg, float[] peaks)
            {
                if (toMs <= first || toMs <= fromMs) return;
                int to = Math.Min(count - 1, IndexOf(toMs));
                for (int step = Math.Max(0, IndexOf(fromMs)); step <= to; step++)
                {
                    if (seconds[step] > 0) continue;
                    long start = first + step * stepMs;
                    long covered = Math.Min(toMs, start + stepMs) - Math.Max(fromMs, start);
                    if (covered * 2 >= stepMs) Add(step, avg, peaks, covered / 1000.0);
                }
            }

            public double?[] Averages(int metric)
            {
                var values = new double?[count];
                for (int i = 0, at = metric; i < count; i++, at += Metrics) if (weight[at] > 0) values[i] = Figure(sum[at] / weight[at]);
                return values;
            }

            public double?[] Peaks(int metric)
            {
                var values = new double?[count];
                for (int i = 0, at = metric; i < count; i++, at += Metrics) if (!double.IsNaN(peak[at])) values[i] = Figure(peak[at]);
                return values;
            }

            /// <summary>Average of one metric over a longer stretch, NaN when none of it is known.</summary>
            public double Over(int metric, long fromMs, long toMs)
            {
                double total = 0, over = 0;
                for (int i = Math.Max(0, IndexOf(fromMs)); i < count && first + i * stepMs < toMs; i++)
                {
                    int at = i * Metrics + metric;
                    if (weight[at] <= 0) continue;
                    // A reading longer than the step it is put in counts for that step only.
                    double part = Math.Min(weight[at], stepMs / 1000.0);
                    total += sum[at] / weight[at] * part;
                    over += part;
                }
                return over > 0 ? total / over : double.NaN;
            }

            public bool Watched(long fromMs, long toMs)
            {
                for (int i = Math.Max(0, IndexOf(fromMs)); i < count && first + i * stepMs < toMs; i++) if (seconds[i] > 0) return true;
                return false;
            }

            private static double Figure(double value) => Math.Round(value, Math.Abs(value) >= 1000 ? 0 : Math.Abs(value) >= 10 ? 2 : 4);
        }

        private sealed class UsageGrid(long first, long stepMs, int count)
        {
            private readonly double[] seconds = new double[Math.Max(0, count)];
            private readonly bool[] averaged = new bool[Math.Max(0, count)];
            private readonly UsageSums totals = new();

            /// <param name="average">The block is of a longer stretch than this step.</param>
            public void Add(long ts, UsageBlock block, double forSeconds, bool average = false)
            {
                if (ts < first || forSeconds <= 0) return;
                int step = (int)((ts - first) / stepMs);
                if (step >= seconds.Length) return;
                seconds[step] += forSeconds;
                averaged[step] |= average;
                totals.Add(block, forSeconds, step, seconds.Length);
            }

            /// <summary>What the whole processor averaged over the steps that got the same five-minute block as this one.</summary>
            private double WholeOfBlock(Grid machine, int step)
            {
                long block = Floor(first + step * stepMs, BlockMs);
                double sum = 0;
                int found = 0;
                for (int i = Math.Max(0, (int)Ceiling(block - first, stepMs) / (int)stepMs); i < seconds.Length && first + i * stepMs < block + BlockMs; i++)
                {
                    double whole = averaged[i] ? machine.Over((int)HealthMetric.Cpu, first + i * stepMs, first + (i + 1) * stepMs) : double.NaN;
                    if (double.IsNaN(whole)) continue;
                    sum += whole;
                    found++;
                }
                return found > 0 ? sum / found : 0;
            }

            public UsageHistory Report(Grid machine, UsageNames names)
            {
                var report = new UsageHistory
                {
                    StepSeconds = (int)(stepMs / SecondMs),
                    T = Enumerable.Range(0, seconds.Length).Select(i => first + i * stepMs).ToArray(),
                };
                var cpu = totals.CpuBySteps().ToList();
                if (cpu.Count == 0) return report;

                // Sums of many go last, whatever they come to: the table is about who.
                report.Totals = totals.Shortened(MaxTotals, names).Totals().Where(total => total.CpuPct >= 0.005 || total.MemoryMB > 0)
                    .OrderBy(total => total.Key.StartsWith(UsageSums.Rest, StringComparison.Ordinal))
                    .ThenByDescending(total => total.CpuPct).ThenByDescending(total => total.MemoryMB ?? 0).ToList();

                var named = cpu.Where(entry => !UsageSums.IsRest(entry.Who)).Select(entry => (entry.Who, entry.Steps, Sum: entry.Steps.Sum()))
                    .Where(entry => entry.Sum > 0).OrderByDescending(entry => entry.Sum).Take(NamedSeries).ToList();
                foreach (var (who, _, _) in named) report.Series.Add(new UsageSeries { Key = who.Key, Name = who.Name, Kind = who.Kind, CpuPct = new double?[seconds.Length] });
                var rest = new UsageSeries { Key = "rest", Name = "Everything else", CpuPct = new double?[seconds.Length] };
                report.Series.Add(rest);

                for (int i = 0; i < seconds.Length; i++)
                {
                    // A block of five minutes is spread over all of them, also where Omnipotent stopped halfway.
                    if (seconds[i] <= 0 || !machine.Watched(first + i * stepMs, first + (i + 1) * stepMs)) continue;
                    double whole = machine.Over((int)HealthMetric.Cpu, first + i * stepMs, first + (i + 1) * stepMs);
                    double everyone = cpu.Sum(entry => entry.Steps[i]) / seconds[i];
                    if (double.IsNaN(whole)) whole = everyone;
                    whole = Math.Round(whole, 2);
                    double sum = named.Sum(entry => entry.Steps[i]) / seconds[i];
                    // Where the parts are an average of more than this step, everyone is taken to have gone up and down
                    // with the whole.
                    double scale = averaged[i] && WholeOfBlock(machine, i) is > 0 and var over ? whole / over : 1;
                    // Two clocks measure the parts and the whole. Where they disagree the whole is right.
                    if (sum * scale > whole) scale = whole / sum;
                    double shown = 0;
                    for (int s = 0; s < named.Count; s++)
                    {
                        // Someone not listed at this step used too little to be named: it is in the rest.
                        double value = Math.Round(named[s].Steps[i] / seconds[i] * scale, 2);
                        report.Series[s].CpuPct[i] = value;
                        shown += value;
                    }
                    rest.CpuPct[i] = Math.Round(Math.Max(0, whole - shown), 2);
                }
                return report;
            }
        }
    }
}
