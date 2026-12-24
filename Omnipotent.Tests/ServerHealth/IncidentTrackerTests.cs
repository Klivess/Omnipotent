using Omnipotent.Services.ServerHealth;

namespace Omnipotent.Tests.ServerHealth;

/// <summary>One incident for one trouble: not one per look, not one per wobble around a limit, not one per restart.</summary>
public sealed class IncidentTrackerTests : IDisposable
{
    private const long Second = 1000, Minute = 60 * Second, Hour = 60 * Minute, Day = 24 * Hour;
    private const long Five = 1_798_045_200_000;

    private readonly string folder = Path.Combine(Path.GetTempPath(), "serverhealth-incidents-" + Guid.NewGuid().ToString("N"));
    private long now = Five;
    /// <summary>How far the clock is from the right time.</summary>
    private long clockIsOff;

    public IncidentTrackerTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(folder);
        try { Directory.Delete(folder, recursive: true); } catch { }
    }

    private HealthStore Store() => new(Path.Combine(folder, "serverhealth.db"));
    private IncidentTracker Tracker(HealthStore? store = null) => new(store, () => now, () => now - clockIsOff);

    private static Finding Cpu(string tone, double value = 95, string who = "KliveAPI") => new()
    {
        Kind = "cpu", Tone = tone, Value = value, Unit = "%",
        Title = $"The processor has been full for {(tone == HealthTone.Crit ? 15 : 5)} minutes, mostly {who}", Detail = $"{who} used {value}%.",
        Causes = [new IncidentCause { Key = "service:" + who, Name = who, Kind = ConsumerKind.Service, Pct = value }],
    };

    private static Finding Ok(string kind, string subject = "") => new() { Kind = kind, Subject = subject, Tone = HealthTone.Ok };
    private static Finding Space(double free, string tone = HealthTone.Crit) => new() { Kind = "disk-space", Subject = "C:", Tone = tone, Title = $"C: is almost full: {free} GB of 476 GB left", Detail = "Detail.", Value = free, Unit = "GB free", Urgent = true };
    private static Finding Crash(long at, string title = "The server lost power") => new() { Kind = "shutdown", Tone = HealthTone.Crit, Title = title, HappenedMs = at, Urgent = true };
    private static Finding Memory(string tone = HealthTone.Warn, double value = 95) => new() { Kind = "memory", Tone = tone, Title = "Memory has been almost full for 3 minutes, with Omnipotent holding the most", Detail = $"{value}% of it was taken.", Value = value, Unit = "%" };
    private static Finding Error(string title, long at, string tone = HealthTone.Crit, string kind = "hardware-error") => new() { Kind = kind, Tone = tone, Title = title, HappenedMs = at };
    /// <summary>What Windows writes when a disk has a bad spot. Without a name it is not known which.</summary>
    private static Finding BadSpot(long at, string part = "") =>
        new() { Kind = "hardware-error", Subject = part, Tone = HealthTone.Crit, Title = "A disk has a part that can no longer be read", Detail = part.Length > 0 ? $"It was {part}." : "", HappenedMs = at, Urgent = true };

    /// <summary>Rounds of the rules, fifteen seconds apart, that all find the same.</summary>
    private void Rounds(IncidentTracker tracker, long lasting, params Finding[] findings)
    {
        for (long until = now + lasting; now < until; now += 15 * Second) tracker.Update(findings);
    }

    private static Finding Freeze(long at, double seconds) => new() { Kind = "stall", Tone = HealthTone.Warn, Title = $"Everything on the server froze for {seconds:0} seconds", Value = seconds, Unit = "seconds", HappenedMs = at };

    [Fact]
    public void OneTrouble_IsOneIncidentHoweverOftenItIsFound()
    {
        var tracker = Tracker();
        now += 20 * Minute;
        long found = now;
        int opened = 0;
        for (int i = 0; i < 8 * 60; i++) { opened += tracker.Update([Cpu(HealthTone.Warn)]).Opened.Count; now += 15 * Second; }
        Assert.Equal(1, opened);
        var incident = Assert.Single(tracker.Open);
        // The rule looks back five minutes, so that is when it began.
        Assert.Equal(found - 5 * Minute, incident.StartedMs);
        Assert.Null(incident.EndedMs);
        Assert.Equal("The processor has been full for 2 hours, mostly KliveAPI", incident.Title);

        var closed = Assert.Single(tracker.Update([Ok("cpu")]).Closed);
        Assert.Equal(now, closed.EndedMs);
        Assert.Equal("The processor was full for 2 hours, mostly KliveAPI", closed.Title);
        Assert.Empty(tracker.Open);
        Assert.Single(tracker.Recent(1, 50));
    }

    [Fact]
    public void NothingBeganBeforeAnybodyWatched()
    {
        var tracker = Tracker();
        now += 4 * Minute;
        var incident = Assert.Single(tracker.Update([Cpu(HealthTone.Warn)]).Opened);
        Assert.Equal(Five, incident.StartedMs);
        Assert.Equal("The processor has been full for 4 minutes, mostly KliveAPI", incident.Title);
    }

    [Fact]
    public void HoveringAroundTheLimit_IsOneIncident()
    {
        // The real rule, on a processor that wanders between 78 and 93%.
        var rules = new HealthRules();
        var tracker = Tracker();
        int opened = 0, closed = 0;
        for (int i = 0; i < 4 * 60 * 4; i++)
        {
            double cpu = 85.5 + 7.5 * Math.Sin(i / 9.0);
            var input = new RuleInput { Now = HealthRulesTests.Machine(HealthRulesTests.Service("KliveAPI", 60)), Window = new HealthRulesTests.Window().Set(HealthMetric.Cpu, cpu).Set(HealthMetric.Cpu, 85, 15), Up = TimeSpan.FromHours(5) };
            var (o, c) = tracker.Update(rules.Evaluate(input));
            opened += o.Count; closed += c.Count;
            now += 15 * Second;
        }
        Assert.Equal((1, 0), (opened, closed));
    }

    [Fact]
    public void Severity_RisesAtOnceAndDoesNotFlickerDown()
    {
        var tracker = Tracker();
        tracker.Update([Cpu(HealthTone.Warn, 92)]);
        tracker.Update([Cpu(HealthTone.Crit, 99, "OmniBlox")]);
        now += Minute;
        tracker.Update([Cpu(HealthTone.Warn, 93, "Chrome")]);
        var incident = Assert.Single(tracker.Open);
        Assert.Equal(HealthTone.Crit, incident.Severity);
        Assert.Equal(99, incident.Peak);
        // Title, detail and causes are all of the worst moment, so they agree.
        Assert.Contains("OmniBlox", incident.Title);
        Assert.Contains("OmniBlox", incident.Detail);
        Assert.Equal("OmniBlox", incident.Causes.Single().Name);
    }

    [Fact]
    public void WhileItStaysAsBad_TheCulpritIsTheOneOfNow()
    {
        var tracker = Tracker();
        tracker.Update([Cpu(HealthTone.Warn, 100, "KliveAPI")]);
        now += 2 * Hour;
        tracker.Update([Cpu(HealthTone.Warn, 99, "Chrome")]);
        Assert.Contains("Chrome", tracker.Open.Single().Title);
        Assert.Equal(100, tracker.Open.Single().Peak);
    }

    [Fact]
    public void ADriveThatGotRoomBack_DoesNotReadAsNearlyFullForWeeks()
    {
        var tracker = Tracker();
        tracker.Update([Space(3)]);
        for (int i = 0; i < 80; i++) { now += Minute; tracker.Update([Space(30, HealthTone.Warn)]); }
        var open = tracker.Open.Single();
        Assert.Equal((HealthTone.Warn, "C: is almost full: 30 GB of 476 GB left", 3.0), (open.Severity, open.Title, open.Peak!.Value));
        // Afterwards it is remembered for its worst.
        var closed = tracker.Update([Ok("disk-space", "C:")]).Closed.Single();
        Assert.Equal((HealthTone.Crit, "C: was almost full: 3 GB of 476 GB left"), (closed.Severity, closed.Title));
    }

    [Fact]
    public void Silence_ClosesAfterTenMinutesAtTheLastTimeItWasSeen()
    {
        var tracker = Tracker();
        tracker.Update([Cpu(HealthTone.Warn)]);
        long seen = now;
        now += 9 * Minute;
        tracker.Update([]);
        Assert.Null(tracker.Recent(1, 10).Single().EndedMs);
        now += 2 * Minute;
        // It may still come back, so nobody hears yet that it is over. It is not shown as going on either.
        Assert.Empty(tracker.Update([]).Closed);
        Assert.Empty(tracker.Open);
        Assert.Equal(seen, tracker.Recent(1, 10).Single().EndedMs);
        int over = 0;
        for (; now < seen + 4 * Hour; now += 5 * Minute)
        {
            var closed = tracker.Update([]).Closed;
            if (now <= seen + 2 * Hour) Assert.Empty(closed);
            over += closed.Count;
        }
        Assert.Equal(1, over);
        Assert.Equal(seen, tracker.Recent(1, 10).Single().EndedMs);
    }

    [Theory]
    [InlineData(115, false, 1)]
    [InlineData(115, true, 1)]
    [InlineData(125, false, 2)]
    [InlineData(125, true, 2)]
    public void NeverSaidToBeOver_BackWithinTwoHours_WentOnAndOff(int minutes, bool restart, int incidents)
    {
        using var store = Store();
        var tracker = Tracker(store);
        Rounds(tracker, 3 * Hour, Cpu(HealthTone.Warn));
        Rounds(tracker, minutes * Minute - (restart ? 20 * Minute : 0));
        if (restart) { tracker = Tracker(store); Rounds(tracker, 20 * Minute); }
        Rounds(tracker, 2 * Hour, Cpu(HealthTone.Warn));
        Assert.Equal(incidents, tracker.Recent(2, 10).Count);
        // The words outlive another restart, and the end.
        tracker = Tracker(store);
        tracker.Update([Cpu(HealthTone.Warn)]);
        Assert.Equal($"The processor has been full {(incidents == 1 ? "on and off for 7 hours" : "for 2 hours")}, mostly KliveAPI", tracker.Open.Single().Title);
        Assert.Equal($"The processor was full {(incidents == 1 ? "on and off for 7 hours" : "for 2 hours")}, mostly KliveAPI", tracker.Update([Ok("cpu")]).Closed.Single().Title);
    }

    [Fact]
    public void OnceItsRuleSaysOk_ARestingIncidentIsOver()
    {
        var tracker = Tracker();
        tracker.Update([Cpu(HealthTone.Warn)]);
        long seen = now;
        now += 15 * Second;
        Rounds(tracker, 30 * Minute);
        Assert.InRange(tracker.Update([Ok("cpu")]).Closed.Single().EndedMs!.Value, seen, seen + Second);
        Assert.Empty(tracker.Update([Ok("cpu")]).Closed);
        now += 6 * Minute;
        Assert.Single(tracker.Update([Cpu(HealthTone.Warn)]).Opened);
    }

    [Fact]
    public void AnOkThatComesHoursAfterItWasOver_IsNotedButNoNews()
    {
        using var store = Store();
        var tracker = Tracker(store);
        tracker.MarkTold(tracker.Update([Space(3)]).Opened.Single().Id, HealthTone.Crit, 3, "GB free");
        long seen = now;
        now += 15 * Second;
        Rounds(tracker, 3 * Hour);
        Assert.Equal(seen, tracker.LastTold("disk-space", "C:")!.Incident.EndedMs);
        Assert.Empty(tracker.Update([Ok("disk-space", "C:")]).Closed);
        foreach (var asked in new[] { tracker, Tracker(store) })
            Assert.InRange(asked.LastTold("disk-space", "C:")!.Incident.EndedMs!.Value, seen + 1, seen + Second);
        // Nor is it opened again by what comes minutes later.
        now += Minute;
        Assert.Single(tracker.Update([Space(3)]).Opened);
    }

    [Fact]
    public void TwentyBusyMinutesAndTwoHalfBusyDays_AreTwentyMinutes()
    {
        var tracker = Tracker();
        now += Hour;
        Rounds(tracker, 20 * Minute, Cpu(HealthTone.Warn));
        Rounds(tracker, 2 * Day);
        Assert.Equal("The processor was full for 25 minutes, mostly KliveAPI", tracker.Recent(7, 10).Single().Title);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(6, 2)]
    public void BackWithinFiveMinutes_IsTheSameIncident(int minutes, int incidents)
    {
        var tracker = Tracker();
        tracker.Update([Cpu(HealthTone.Warn)]);
        now += Minute;
        tracker.Update([Ok("cpu")]);
        now += minutes * Minute;
        Assert.Equal(incidents - 1, tracker.Update([Cpu(HealthTone.Warn)]).Opened.Count);
        Assert.Equal(incidents, tracker.Recent(1, 50).Count);
        Assert.Null(Assert.Single(tracker.Open).EndedMs);
        Assert.StartsWith("The processor has been full", tracker.Open.Single().Title);
    }

    [Fact]
    public void TwoDrives_AreTwoIncidents()
    {
        var tracker = Tracker();
        var other = Space(4);
        other.Subject = "D:";
        Assert.Equal(2, tracker.Update([Space(3), other]).Opened.Count);
        Assert.Equal("D:", tracker.Update([Ok("disk-space", "D:")]).Closed.Single().Subject);
        Assert.Equal("C:", tracker.Open.Single().Subject);
    }

    // ───────────────────────── a clock that is wrong, a machine that slept ─────────────────────────

    [Theory]
    [InlineData(-400 * 24)]
    [InlineData(2)]
    public void WhenTheClockIsPutRight_WhatIsGoingOnMovesAlong(int hoursOff)
    {
        long right = now;
        now += clockIsOff = hoursOff * Hour;
        using var store = Store();
        var tracker = Tracker(store);
        tracker.Update([Space(3), Freeze(now, 14)]);
        now += Minute;
        tracker.Update([Space(3), Cpu(HealthTone.Warn), Memory()]);
        now += 15 * Second;
        tracker.Update([Space(3), Cpu(HealthTone.Warn), Ok("memory")]);

        now += 15 * Second - clockIsOff;
        clockIsOff = 0;
        tracker.Update([Space(3), Cpu(HealthTone.Warn)]);
        Assert.All(tracker.Open, incident => Assert.Equal(right, incident.StartedMs));
        Assert.Equal("The processor has been full for 2 minutes, mostly KliveAPI", tracker.Open.Single(incident => incident.Kind == "cpu").Title);
        Assert.Equal(right, tracker.Lately.Single().StartedMs);
        Assert.Equal(new[] { "cpu", "disk-space", "memory", "stall" }, tracker.Recent(1, 10).Select(incident => incident.Kind).Order());
        // The one just closed is still known as such, and nothing began before this run did.
        var pool = tracker.Update([Space(3), Cpu(HealthTone.Warn), Memory(), new Finding { Kind = "pool", Tone = HealthTone.Warn }]).Opened.Single();
        Assert.Equal(("pool", right), (pool.Kind, pool.StartedMs));
        Assert.Equal(5, Tracker(store).Recent(1, 10).Count);
    }

    [Fact]
    public void WhenTheClockIsPutRight_WhatAnotherRunWroteDownStays()
    {
        long began = now;
        using var store = Store();
        Rounds(Tracker(store), Hour, Space(3));
        now += 5 * Minute + (clockIsOff = 2 * Hour);
        var tracker = Tracker(store);
        tracker.Update([Space(3), Crash(began - Hour)]);
        now += 15 * Second - clockIsOff;
        clockIsOff = 0;
        tracker.Update([Space(3), Crash(began - Hour)]);
        Assert.Equal(began, tracker.Open.Single().StartedMs);
        Assert.Equal(began - Hour, tracker.Lately.Single().StartedMs);
        Assert.Equal(now, tracker.Of(Space(3))!.SeenMs);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(8 * 60)]
    public void WhatWasGoingOnBeforeTheMachineSlept_IsNotTakenToHaveGoneOnMeanwhile(int minutes)
    {
        var tracker = Tracker();
        now += Hour;
        Rounds(tracker, 15 * Minute, Memory(), Space(3));
        long seen = now - 15 * Second;
        now += minutes * Minute;
        // A full drive is still full. The memory rule has to look for a few minutes first.
        var closed = tracker.Update([Space(3)]).Closed.Single();
        Assert.Equal(("Memory was almost full for 18 minutes, with Omnipotent holding the most", seen), (closed.Title, closed.EndedMs!.Value));
        now += 3 * Minute;
        Assert.Equal("memory", tracker.Update([Memory(), Space(3)]).Opened.Single().Kind);
        Assert.Equal(3, tracker.Recent(2, 10).Count);
    }

    // ───────────────────────── restarts ─────────────────────────

    [Fact]
    public void AnIncidentCutShortByARestart_EndsWhenItWasLastSeen()
    {
        long seen;
        using (var store = Store())
        {
            var history = new HealthHistory(store, 5, () => now);
            var tracker = Tracker(store);
            for (int i = 0; i < 40; i++) { tracker.Update([Cpu(HealthTone.Warn)]); if (i % 4 == 0) history.Flush(); now += 15 * Second; }
            seen = now - 15 * Second;
        }
        now += 3 * Hour;
        using (var store = Store())
        {
            var tracker = Tracker(store);
            Assert.Empty(tracker.Open);
            var incident = Assert.Single(tracker.Recent(7, 50));
            Assert.InRange(incident.EndedMs!.Value, seen - 30 * Second, seen);
            Assert.StartsWith("The processor was full for 1", incident.Title);
            Assert.Equal("KliveAPI", incident.Causes.Single().Name);
            // Hours later it is another one, with a number of its own.
            Assert.NotEqual(incident.Id, tracker.Update([Cpu(HealthTone.Warn)]).Opened.Single().Id);
        }
    }

    [Fact]
    public void AFullDrive_IsNotReportedAgainAfterEveryRestart()
    {
        long id;
        using (var store = Store())
        {
            var tracker = Tracker(store);
            id = tracker.Update([Space(3)]).Opened.Single().Id;
            tracker.MarkTold(id, HealthTone.Crit, null);
        }
        for (int restart = 0; restart < 3; restart++)
        {
            now += 40 * Minute;
            // One that did not last long enough to look at the drives.
            using (var brief = Store()) Assert.Empty(Tracker(brief).Open);
            now += 20 * Minute;
            using var store = Store();
            var tracker = Tracker(store);
            Assert.Empty(tracker.Update([Space(2.5)]).Opened);
            var open = tracker.Open.Single();
            Assert.Equal((id, true, 2.5), (open.Id, open.Notified, open.Peak!.Value));
            Assert.Equal("C: is almost full: 2.5 GB of 476 GB left", open.Title);
            Assert.Single(tracker.Recent(7, 50));
        }
    }

    [Fact]
    public void ADriveThatWasFineAfterTheRestart_FillsUpAnew()
    {
        using var store = Store();
        Tracker(store).Update([Space(3)]);
        now += 10 * Minute;
        Tracker(store).Update([Ok("disk-space", "C:")]);
        now += 2 * Hour;
        var tracker = Tracker(store);
        Assert.Single(tracker.Update([Space(3)]).Opened);
        Assert.Equal(2, tracker.Recent(1, 10).Count);
    }

    [Fact]
    public void TheWorstMoment_IsNotForgottenByARestart()
    {
        using var store = Store();
        var tracker = Tracker(store);
        now += Hour;
        long began = now;
        Rounds(tracker, Hour, Space(2), Memory(HealthTone.Crit, 98));
        Rounds(tracker, 2 * Hour, Space(45, HealthTone.Warn), Memory(HealthTone.Warn, 93));
        Assert.Equal("C: is almost full: 45 GB of 476 GB left", tracker.Of(Space(45))!.Incident.Title);

        now += 30 * Second;
        tracker = Tracker(store);
        // Until it is found again it reads as over, and at its worst.
        Assert.Equal("C: was almost full: 2 GB of 476 GB left", tracker.Recent(1, 10).Single(incident => incident.Kind == "disk-space").Title);
        Rounds(tracker, 2 * Hour, Space(45, HealthTone.Warn), Memory(HealthTone.Warn, 93));
        Assert.Equal(HealthTone.Warn, tracker.Of(Space(45))!.Incident.Severity);
        var closed = tracker.Update([Ok("disk-space", "C:"), Ok("memory")]).Closed;
        Assert.Equal((HealthTone.Crit, "C: was almost full: 2 GB of 476 GB left"), (closed[0].Severity, closed[0].Title));
        Assert.Equal((HealthTone.Crit, "Memory was almost full for 5 hours, with Omnipotent holding the most", "98% of it was taken.", began - 3 * Minute),
            (closed[1].Severity, closed[1].Title, closed[1].Detail, closed[1].StartedMs));
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("gc")]
    [InlineData("disk-busy")]
    [InlineData("pool")]
    public void ARuleThatHasToWaitAfterARestart_FindsItsIncidentAgain(string kind)
    {
        using var store = Store();
        var found = new Finding { Kind = kind, Tone = HealthTone.Warn, Title = $"It has been wrong for {HealthRules.Span(HealthRules.Lookback(kind))}", Value = 95, Unit = "%" };
        now += Hour;
        for (int run = 0; run < 12; run++)
        {
            var tracker = Tracker(store);
            Rounds(tracker, (long)(HealthRules.SettlingIn + HealthRules.Lookback(kind)).TotalMilliseconds);
            Rounds(tracker, 25 * Minute, found);
            now += 30 * Second;
        }
        var only = Assert.Single(Tracker(store).Recent(2, 100));
        // Nobody saw it stop, so it did not go on and off.
        Assert.Matches("^It was wrong for [78] hours$", only.Title);
    }

    [Fact]
    public void WhatDiscordWasTold_IsKept()
    {
        using var store = Store();
        var tracker = Tracker(store);
        long id = tracker.Update([Space(19)]).Opened.Single().Id;
        tracker.MarkTold(id, HealthTone.Crit, 19);
        now += Hour;
        // Never less serious than before.
        tracker.MarkTold(id, HealthTone.Warn, 4);
        foreach (var asked in new[] { tracker, Tracker(store) })
        {
            var row = asked.LastTold("disk-space", "C:")!;
            Assert.Equal((id, true, 2, now, 4.0), (row.Incident.Id, row.Incident.Notified, row.Told, row.ToldMs!.Value, row.ToldValue!.Value));
        }
        tracker.Update([Ok("disk-space", "C:")]);
        now += 2 * Day;
        // The next one is another incident, but that he was told of this drive is still known.
        tracker.Update([Space(3)]);
        Assert.Equal(0, tracker.Of(Space(3))!.Told);
        Assert.Equal(id, tracker.LastTold("disk-space", "C:")!.Incident.Id);
        Assert.Null(tracker.LastTold("disk-space", "D:"));
    }

    [Fact]
    public void ACrash_IsRecordedOnce_AlsoAfterARestart()
    {
        long crash = Five - 2 * Hour, id;
        using (var store = Store())
        {
            var tracker = Tracker(store);
            var opened = tracker.Update([Crash(crash)]).Opened.Single();
            id = opened.Id;
            Assert.Equal((crash, crash), (opened.StartedMs, opened.EndedMs!.Value));
            for (int i = 0; i < 10; i++) { now += 15 * Second; Assert.Empty(tracker.Update([Crash(crash)]).Opened); }
            // Windows writes two lines about one crash, a minute apart.
            Assert.Empty(tracker.Update([Crash(crash + Minute, "Windows crashed")]).Opened);
            Assert.Empty(tracker.Open);
            tracker.MarkTold(id, HealthTone.Crit, null);
        }
        using (var store = Store())
        {
            var tracker = Tracker(store);
            Assert.Empty(tracker.Update([Crash(crash)]).Opened);
            var known = Assert.Single(tracker.Recent(7, 50));
            Assert.Equal((id, true), (known.Id, known.Notified));
            Assert.Single(tracker.Update([Crash(crash), Crash(crash + Hour)]).Opened);
        }
    }

    [Fact]
    public void AFreezeStaysInSightForAMinute_ButIsOneIncident()
    {
        var tracker = Tracker();
        int opened = 0;
        // Every 15 seconds the rule sees the same freeze and takes it for one of now.
        for (int i = 0; i < 4; i++) { opened += tracker.Update([Freeze(now, 14)]).Opened.Count; now += 15 * Second; }
        Assert.Equal(1, opened);
        Assert.Equal("Everything on the server froze for 14 seconds", tracker.Recent(1, 10).Single().Title);

        now += 3 * Minute;
        Assert.Empty(tracker.Update([Freeze(now, 31)]).Opened);
        now += 3 * Minute;
        Assert.Empty(tracker.Update([Freeze(now, 12)]).Opened);
        var all = tracker.Recent(1, 10).Single();
        Assert.Equal("Everything on the server froze 3 times, for up to 31 seconds", all.Title);
        Assert.Equal((31.0, now), (all.Peak!.Value, all.EndedMs!.Value));

        now += 20 * Minute;
        Assert.Single(tracker.Update([Freeze(now, 11)]).Opened);
    }

    [Fact]
    public void AnErrorWindowsKeepsWritingDown_IsOneIncidentADay()
    {
        var tracker = Tracker();
        int opened = 0;
        for (int i = 0; i < 20; i++)
        {
            // The report gives the last time it happened, so the same entry moves along.
            opened += tracker.Update([new Finding { Kind = "hardware-error", Subject = "disk", Tone = HealthTone.Warn, Title = "Windows could not read from a disk", HappenedMs = now }]).Opened.Count;
            now += 30 * Minute;
        }
        Assert.Equal(1, opened);
        Assert.Equal(now - 30 * Minute, tracker.Recent(2, 10).Single().EndedMs);
    }

    [Fact]
    public void TwoErrorsAtOnce_AreTwo_WhenTheySayOrWeighSomethingElse()
    {
        var tracker = Tracker();
        const string mild = "The hardware made an error and corrected it", serious = "The hardware made an error it could not correct";
        Assert.Single(tracker.Update([Error(mild, now, HealthTone.Warn)]).Opened);
        long at = now;
        now += Minute;
        for (int i = 0; i < 3; i++) tracker.Update([Error(mild, at, HealthTone.Warn), Error(serious, at + 20 * Second)]);
        Assert.Equal(new[] { serious, mild }, tracker.Recent(1, 10).Select(incident => incident.Title));
        Assert.Equal(serious, tracker.Of(Error(serious, at + 20 * Second))!.Incident.Title);
        for (int i = 0; i < 3; i++) tracker.Update([Error("It was slow", at, HealthTone.Warn), Error("It was disconnected", at, HealthTone.Warn), Error("It was slow", at + Minute)]);
        Assert.Equal(5, tracker.Recent(1, 10).Count);
    }

    private const string Samsung = "Samsung SSD 870 (D:)", Seagate = "ST1000DM003 (E:)";

    [Theory]
    [InlineData(6 * 60)]
    [InlineData(1)]
    [InlineData(0)]
    public void TheSameErrorOfAnotherDisk_IsAnotherIncident(int minutesLater)
    {
        using var store = Store();
        long first = now, second = now + minutesLater * Minute;
        var tracker = Tracker(store);
        Assert.Single(tracker.Update([BadSpot(first, Samsung)]).Opened);
        now = second + Minute;
        Assert.Equal("It was ST1000DM003 (E:).", Assert.Single(tracker.Update([BadSpot(first, Samsung), BadSpot(second, Seagate)]).Opened).Detail);
        for (int run = 0; run < 3; run++)
        {
            // In whatever order they come, and hours later again.
            Assert.Empty(tracker.Update([BadSpot(second + 3 * Hour, Seagate), BadSpot(first + 3 * Hour, Samsung)]).Opened);
            Assert.Equal((Samsung, Seagate), (tracker.Of(BadSpot(first + 3 * Hour, Samsung))!.Incident.Subject, tracker.Of(BadSpot(second + 3 * Hour, Seagate))!.Incident.Subject));
            now += Minute;
            tracker = Tracker(store);
        }
        Assert.Equal(new[] { "It was Samsung SSD 870 (D:).", "It was ST1000DM003 (E:)." }, tracker.Recent(2, 10).Select(incident => incident.Detail).Order());
        Assert.All(new[] { Samsung, Seagate }, part => Assert.Equal(2, tracker.Of(BadSpot(first + 3 * Hour, part))!.Times));
    }

    [Fact]
    public void AnErrorThatLostTheNameOfItsDisk_IsTheSameAndKeepsTheName()
    {
        using var store = Store();
        long first = now, second = now + Minute;
        Tracker(store).Update([BadSpot(first, Samsung), BadSpot(second, Seagate)]);
        // The machine starts again. Windows' numbers for the disks mean nothing any more, so both entries read as one.
        now += Hour;
        var tracker = Tracker(store);
        Assert.Empty(tracker.Update([BadSpot(second)]).Opened);
        // One of the two went on before the restart. Which one nobody knows.
        Assert.Empty(tracker.Update([BadSpot(second + 30 * Minute)]).Opened);
        Assert.Equal(new[] { "It was ST1000DM003 (E:).", "It was Samsung SSD 870 (D:)." }, tracker.Recent(1, 10).Select(incident => incident.Detail));
        // A third disk is still told apart from it.
        Assert.Single(tracker.Update([BadSpot(second + 30 * Minute), BadSpot(second + 31 * Minute, "WD Blue (F:)")]).Opened);
        Assert.Equal(3, tracker.Recent(1, 10).Count);
    }

    [Fact]
    public void AnErrorThatLearnsTheNameOfItsDisk_IsTheSame_AndAnotherDiskIsNot()
    {
        var tracker = Tracker();
        long at = now;
        Assert.Single(tracker.Update([BadSpot(at)]).Opened);
        Assert.Empty(tracker.Update([BadSpot(at, Samsung)]).Opened);
        Assert.Equal((Samsung, "It was Samsung SSD 870 (D:)."), (tracker.Recent(1, 10).Single().Subject, tracker.Recent(1, 10).Single().Detail));
        // The disk is about to go, and its drive letter went first.
        Assert.Empty(tracker.Update([BadSpot(at, "Samsung SSD 870")]).Opened);
        Assert.Equal(Samsung, tracker.Of(BadSpot(at, "Samsung SSD 870"))!.Incident.Subject);
        now += Hour;
        // The file system knows only the letter.
        Assert.Empty(tracker.Update([BadSpot(at, Samsung), BadSpot(now, "D:")]).Opened);
        Assert.Equal("It was Samsung SSD 870 (D:).", tracker.Recent(1, 10).Single().Detail);
        Assert.Single(tracker.Update([BadSpot(at, Samsung), BadSpot(now, "E:")]).Opened);
        Assert.Empty(tracker.Update([BadSpot(at, Samsung), BadSpot(now + Minute, Seagate)]).Opened);
        Assert.Equal(2, tracker.Recent(1, 10).Count);
    }

    [Fact]
    public void AServerThatWasOffForDays_IsRecordedOnceWithItsEnd()
    {
        long down = now;
        now += 60 * Hour;
        using var store = Store();
        var off = Crash(down);
        off.OverMs = now;
        long back = now;
        int opened = 0;
        for (int run = 0; run < 3; run++)
        {
            var tracker = Tracker(store);
            for (int i = 0; i < 90; i++) { now += 5 * Minute; opened += tracker.Update([off]).Opened.Count; }
            Assert.Equal((down, back), (tracker.Lately.Single().StartedMs, tracker.Lately.Single().EndedMs!.Value));
        }
        Assert.Equal(1, opened);
        // Down again a minute after it was back is another one.
        Assert.Single(Tracker(store).Update([off, Crash(back + Minute)]).Opened);
    }

    [Fact]
    public void RunningOutOfMemoryAllDay_IsOneIncident()
    {
        var tracker = Tracker();
        const string title = "Windows ran out of memory to give to programs";
        var found = new List<Finding>();
        for (int i = 0; i < 10; i++)
        {
            found.Add(Error(title, now, kind: "out-of-memory"));
            tracker.Update(found);
            tracker.Update(found);
            now += Hour;
        }
        Assert.Equal((now - 10 * Hour, now - Hour), (tracker.Lately.Single().StartedMs, tracker.Lately.Single().EndedMs!.Value));
        Assert.Equal(10, tracker.Of(found[0])!.Times);
    }

    [Fact]
    public void Lately_IsWhatStillCountsAfterItIsOver()
    {
        using var store = Store();
        var tracker = Tracker(store);
        tracker.Update([Crash(now - 23 * Hour), Crash(now - 25 * Hour), Freeze(now - 50 * Minute, 14), Error("Windows ran out of memory", now - 2 * Hour, kind: "out-of-memory"),
            Error("It could not correct it", now - 3 * Hour), Error("It corrected it", now - Hour, HealthTone.Warn), Error("Omnipotent crashed", now - Hour, HealthTone.Warn, "omnipotent-crash"), Space(3)]);
        foreach (var asked in new[] { tracker, Tracker(store) })
        {
            Assert.Equal(new[] { "stall", "omnipotent-crash", "out-of-memory", "hardware-error", "shutdown" }, asked.Lately.Select(incident => incident.Kind));
            asked.Lately[0].Title = "";
            Assert.NotEqual("", asked.Lately[0].Title);
        }
        now += 20 * Minute;
        Assert.DoesNotContain(tracker.Lately, incident => incident.Kind == "stall");
        now += Day;
        Assert.Empty(tracker.Lately);
    }

    // ───────────────────────── reading them ─────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Between_IsEverythingThatTouchesThatTime(bool withFile)
    {
        using var store = withFile ? Store() : null;
        var tracker = Tracker(store);
        long Closed(Finding finding)
        {
            long at = now;
            Rounds(tracker, Hour, finding);
            tracker.Update([Ok(finding.Kind, finding.Subject)]);
            now += Hour;
            return at;
        }
        long cpu = Closed(Cpu(HealthTone.Warn)), memory = Closed(Memory());
        if (store != null) new HealthHistory(store, 5, () => now).Flush();
        long drive = now;
        Rounds(tracker, Hour, Space(3));

        string[] Kinds(long from, long to) => tracker.Between(from, to).Found.Select(incident => incident.Kind).ToArray();
        Assert.Equal(new[] { "disk-space", "memory", "cpu" }, Kinds(cpu, now));
        // One that ends or begins in it is in it, and what is still going on touches every time since it began.
        Assert.Equal(new[] { "cpu" }, Kinds(cpu + 59 * Minute, memory - 10 * Minute));
        Assert.Equal(new[] { "memory", "cpu" }, Kinds(cpu + 59 * Minute, memory));
        Assert.Equal(new[] { "disk-space" }, Kinds(drive + 30 * Minute, drive + 31 * Minute));
        Assert.Empty(Kinds(cpu + 70 * Minute, memory - 10 * Minute));
        Assert.Empty(Kinds(cpu - 3 * Hour, cpu - 2 * Hour));
    }

    [Fact]
    public void Recent_IsNewestFirstWithinItsDays_AndIncludesWhatIsNotSavedYet()
    {
        using var store = Store();
        var history = new HealthHistory(store, 5, () => now);
        var tracker = Tracker(store);
        for (int day = 0; day < 10; day++)
        {
            tracker.Update([Cpu(HealthTone.Warn, 90 + day)]);
            now += 10 * Minute;
            tracker.Update([Ok("cpu")]);
            if (day < 9) history.Flush();
            now += Day - 10 * Minute;
        }
        now -= Day - 10 * Minute;
        foreach (var asked in new[] { tracker, Tracker(store) })
        {
            Assert.Equal(new double?[] { 99, 98, 97 }, asked.Recent(3, 50).Select(incident => incident.Peak).Take(3));
            Assert.Equal(4, asked.Recent(30, 4).Count);
            Assert.Equal(10, asked.Recent(30, 50).Count);
        }
        Assert.Equal(10, history.Read("30d").Incidents.Count);
        // What is given out is a copy: changing it changes nothing here.
        tracker.Recent(30, 1)[0].Title = "";
        Assert.NotEqual("", tracker.Recent(30, 1)[0].Title);
    }
}
