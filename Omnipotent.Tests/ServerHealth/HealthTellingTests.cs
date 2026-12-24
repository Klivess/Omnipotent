using Omnipotent.Services.ServerHealth;

namespace Omnipotent.Tests.ServerHealth;

/// <summary>Klives hears about what needs him: once, in time, in words he can act on, and never at the cost of the rules.</summary>
public sealed class HealthTellingTests : IDisposable
{
    private const long Second = 1000, Minute = 60 * Second, Hour = 60 * Minute, Day = 24 * Hour;

    private readonly string folder = Path.Combine(Path.GetTempPath(), "serverhealth-telling-" + Guid.NewGuid().ToString("N"));
    private readonly HealthStore store;
    private readonly HealthHistory history;
    // Noon where the server is, so that "today" and "yesterday" mean the same everywhere.
    private long now = new DateTimeOffset(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Local)).ToUnixTimeMilliseconds();
    private IncidentTracker tracker = null!;
    private HealthTelling telling = null!;
    private readonly List<(string Title, string Text, bool Critical)> sent = new();
    /// <summary>What Discord does with a message. By default it goes out.</summary>
    private Func<CancellationToken, Task<bool>> discord = _ => Task.FromResult(true);
    private int tries;

    public HealthTellingTests()
    {
        Directory.CreateDirectory(folder);
        store = new HealthStore(Path.Combine(folder, "serverhealth.db"));
        history = new HealthHistory(store, 5, () => now);
        Start();
    }

    public void Dispose()
    {
        store.Dispose();
        TestSqlitePools.ClearUnder(folder);
        try { Directory.Delete(folder, recursive: true); } catch { }
    }

    /// <summary>Omnipotent starts, again: nothing is known but what was stored.</summary>
    private void Start()
    {
        tracker = new IncidentTracker(store, () => now, () => now);
        telling = new HealthTelling(tracker, async (title, text, critical, cancel) =>
        {
            Interlocked.Increment(ref tries);
            if (!await discord(cancel)) return false;
            sent.Add((title, text, critical));
            return true;
        }, () => now);
    }

    /// <summary>One round of the rules, and what comes of it.</summary>
    private async Task Round(params Finding[] findings)
    {
        tracker.Update(findings);
        telling.Consider(findings);
        await Underway();
        if (telling.TakeSent()) history.Flush();
    }

    private Task Underway() => telling.Sending.WaitAsync(TimeSpan.FromSeconds(10));

    private async Task Rounds(long lasting, params Finding[] findings)
    {
        for (long until = now + lasting; now < until; now += Minute) await Round(findings);
    }

    private static Finding Wrong(string kind, string tone, double? value, string? unit, string title, string subject = "") =>
        new() { Kind = kind, Subject = subject, Tone = tone, Title = title, Detail = "Detail.", Advice = "Advice.", Value = value, Unit = unit, Urgent = true };
    private static Finding Drive(double free, string tone = HealthTone.Crit, string drive = "C:") => Wrong("disk-space", tone, free, "GB free", $"{drive} is almost full: {free} GB of 476 GB left", drive);
    private static Finding Disk(string tone, double? value = null, string? unit = null) =>
        Wrong("disk-health", tone, value, unit, tone == HealthTone.Crit ? "The disk with D: is failing" : "The disk with D: is showing signs of trouble", "D:");
    private static Finding HotDisk(double? degrees) => Wrong("disk-heat", HealthTone.Warn, degrees, degrees == null ? null : "°C", $"The disk with D: is too hot at {degrees} °C", "D:");
    private static Finding Memory(double used = 97) => Wrong("memory", HealthTone.Crit, used, "%", "Memory has been almost full for 3 minutes, mostly Omnipotent");
    private static Finding PageFile(double taken = 97) => Wrong("commit", HealthTone.Crit, taken, "%", $"Memory and page file together have been {taken}% taken for 3 minutes, mostly by Omnipotent");
    private static Finding Crash(long at, string detail = "It was back after 4 minutes.") =>
        new() { Kind = "shutdown", Tone = HealthTone.Crit, Title = "Windows crashed with a blue screen", Detail = detail, Advice = "Test the memory.", HappenedMs = at, Urgent = true };
    private static Finding Ok(string kind, string subject = "") => new() { Kind = kind, Subject = subject, Tone = HealthTone.Ok };

    // ───────────────────────── sending ─────────────────────────

    [Fact]
    public async Task WhatIsUrgent_IsToldOnce_AlsoAfterACrash()
    {
        var busy = Wrong("cpu", HealthTone.Crit, 100, "%", "The processor has been full for 15 minutes");
        busy.Urgent = false;
        await Rounds(Hour, Drive(3), busy);
        Assert.Equal(("C: is almost full: 3 GB of 476 GB left", "Detail.\nAdvice.", true), Assert.Single(sent));
        Assert.True(tracker.Of(Drive(3))!.Incident.Notified);
        Assert.False(tracker.Of(busy)!.Incident.Notified);

        for (int crash = 0; crash < 5; crash++) { now += Minute; Start(); await Rounds(2 * Minute, Drive(3), busy); }
        Assert.Single(sent);
    }

    [Fact]
    public async Task TakeSent_SaysOnceThatAMessageWentOut()
    {
        Assert.False(telling.TakeSent());
        tracker.Update([Drive(3)]);
        telling.Consider([Drive(3)]);
        await Underway();
        Assert.True(telling.TakeSent());
        Assert.False(telling.TakeSent());
    }

    [Fact]
    public async Task AMessageOnItsWay_HoldsNothingUpAndIsNotSentTwice()
    {
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        discord = _ => connected.Task;
        for (int i = 0; i < 10; i++)
        {
            tracker.Update([Drive(3), Disk(HealthTone.Crit)]);
            telling.Consider([Drive(3), Disk(HealthTone.Crit)]);
            now += 15 * Second;
        }
        Assert.False(tracker.Of(Drive(3))!.Incident.Notified);
        connected.SetResult(true);
        await Underway();
        Assert.Equal((1, 1), (tries, sent.Count));
        Assert.True(tracker.Of(Drive(3))!.Incident.Notified);
        await Rounds(5 * Minute, Drive(3), Disk(HealthTone.Crit));
        Assert.Equal(1, tries);
    }

    [Fact]
    public async Task AMessageThatHangs_IsGivenUpAfterThreeMinutes_ButNotReplacedWhileItMayStillGoOut()
    {
        var hangs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        discord = cancel => { started.SetResult(cancel); return hangs.Task; };
        tracker.Update([Drive(3)]);
        telling.Consider([Drive(3)]);
        var token = await started.Task;
        now += 3 * Minute;
        telling.Consider([Drive(3)]);
        Assert.False(token.IsCancellationRequested);
        now += 15 * Second;
        telling.Consider([Drive(3)]);
        Assert.True(token.IsCancellationRequested);
        now += Hour;
        telling.Consider([Drive(3)]);
        Assert.Equal(1, tries);
        // It went out after all.
        hangs.SetResult(true);
        await Underway();
        await Rounds(2 * Hour, Drive(3));
        Assert.Equal((1, 1), (tries, sent.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenDiscordRefuses_ItIsTriedLessAndLess(bool hangs)
    {
        discord = cancel => hangs ? Task.Delay(Timeout.Infinite, cancel).ContinueWith(_ => false) : throw new InvalidOperationException("Discord is down.");
        var waits = new List<long>();
        long last = now;
        while (waits.Count < 6)
        {
            // Something worse on the way does not make it hurry.
            var found = waits.Count > 2 ? new[] { Drive(3), Disk(HealthTone.Crit) } : [Drive(3)];
            int before = tries;
            tracker.Update(found);
            telling.Consider(found);
            if (telling.Sending.IsCompleted && tries == before) { now += 15 * Second; continue; }
            waits.Add((now - last) / Minute);
            if (hangs) { now += 3 * Minute + 15 * Second; telling.Consider(found); }
            await Underway();
            last = now;
        }
        Assert.Equal(new long[] { 0, 1, 5, 15, 60, 60 }, waits);
        Assert.Empty(sent);

        // Once it works again, the next failure starts from the beginning.
        discord = _ => Task.FromResult(true);
        now += Hour;
        await Round(Drive(3));
        Assert.Single(sent);
        discord = _ => Task.FromException<bool>(new InvalidOperationException());
        await Round(Disk(HealthTone.Crit));
        discord = _ => Task.FromResult(true);
        now += Minute;
        await Round(Disk(HealthTone.Crit));
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task WhileKliveBotIsNotUpYet_ItIsAskedAgainSoon()
    {
        discord = _ => Task.FromResult(false);
        await Rounds(20 * Minute, Drive(3));
        Assert.Equal(20, tries);
        discord = _ => Task.FromResult(true);
        await Round(Drive(3));
        Assert.Single(sent);
    }

    [Fact]
    public async Task AWaitTakenFromAWrongClock_DoesNotLastForYears()
    {
        long right = now;
        now += 400 * Day;
        discord = _ => throw new InvalidOperationException();
        await Round(Drive(3));
        now = right;
        discord = _ => Task.FromResult(true);
        await Round(Drive(3));
        Assert.Single(sent);
    }

    [Fact]
    public async Task Stop_DropsWhatIsUnderWayAndSendsNothingMore()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        discord = async cancel => { started.SetResult(); await Task.Delay(Timeout.Infinite, cancel); return true; };
        tracker.Update([Drive(3)]);
        telling.Consider([Drive(3)]);
        await started.Task;
        telling.Stop();
        await Underway();
        now += Hour;
        await Round(Drive(3));
        Assert.Equal((1, 0), (tries, sent.Count));
        Assert.False(tracker.Of(Drive(3))!.Incident.Notified);
    }

    [Fact]
    public async Task WhatDiscordHadAlreadyWhenItStopped_IsNotToldAgainAfterTheStart()
    {
        var handedOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Discord cannot be asked to forget a message.
        discord = _ => { handedOver.SetResult(); return answer.Task; };
        tracker.Update([Drive(3)]);
        telling.Consider([Drive(3)]);
        await handedOver.Task;
        telling.Stop();
        var underway = Underway();
        Assert.False(underway.IsCompleted);
        answer.SetResult(true);
        await underway;
        history.Flush();

        discord = _ => Task.FromResult(true);
        Start();
        await Rounds(Hour, Drive(3));
        Assert.Equal((1, 1), (tries, sent.Count));
    }

    [Fact]
    public void Consider_NeverThrows() => telling.Consider([null!]);

    // ───────────────────────── what is news ─────────────────────────

    [Fact]
    public async Task ADiskThatBeginsToFail_IsToldAlthoughItsFirstSignsWere()
    {
        await Rounds(3 * Day / 10, Disk(HealthTone.Warn));
        Assert.Equal(("The disk with D: is showing signs of trouble", false), (sent.Single().Title, sent.Single().Critical));
        await Rounds(Hour, Disk(HealthTone.Crit));
        Assert.Equal(("The disk with D: is failing", true), (sent.Last().Title, sent.Last().Critical));
        // Between the two levels, and through restarts, he knows the worst already.
        for (int i = 0; i < 20; i++) { await Rounds(20 * Minute, Disk(i % 2 == 0 ? HealthTone.Warn : HealthTone.Crit)); if (i % 5 == 0) Start(); }
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task ADiskInTrouble_IsStillToldWhenItGetsTooHot()
    {
        await Rounds(Hour, Disk(HealthTone.Warn, 1, "errors"));
        await Rounds(Hour, Disk(HealthTone.Warn, 1, "errors"), HotDisk(71));
        Start();
        await Rounds(Hour, Disk(HealthTone.Warn, 1, "errors"), HotDisk(74));
        // Its own alarm, once its temperature could not be read.
        await Rounds(Hour, Disk(HealthTone.Warn, 1, "errors"), HotDisk(null));
        Assert.Equal(new[] { "The disk with D: is showing signs of trouble", "The disk with D: is too hot at 71 °C" }, sent.Select(message => message.Title));
        await Rounds(Hour, Disk(HealthTone.Warn, 1, "errors"), HotDisk(76));
        Assert.Equal("The disk with D: is too hot at 76 °C", sent.Last().Title);
        Assert.Equal(3, sent.Count);
    }

    [Fact]
    public async Task ADiskThatLosesMoreAndMore_IsToldAtTenTimesAsMany()
    {
        var told = new List<double>();
        foreach (double errors in new double[] { 1, 2, 10, 11, 60, 109, 110, 111, 5000 })
        {
            int before = sent.Count;
            await Rounds(Hour, Disk(HealthTone.Warn, errors, "errors"));
            // Windows does not always answer, and that is no news. Nor is it afterwards.
            await Rounds(Hour, Disk(HealthTone.Warn));
            Start();
            await Rounds(Hour, Disk(HealthTone.Warn, errors, "errors"));
            Assert.InRange(sent.Count - before, 0, 1);
            if (sent.Count > before) told.Add(errors);
        }
        Assert.Equal(new double[] { 1, 11, 110, 5000 }, told);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(91.0, "%")]
    public async Task ADiskThatWasOnlyWorn_AndNowHasErrors_IsNews(double? before, string? unit)
    {
        await Rounds(Hour, Disk(HealthTone.Warn, before, unit));
        await Rounds(Hour, Disk(HealthTone.Warn, before == null ? null : 95, unit));
        Assert.Single(sent);
        await Rounds(Hour, Disk(HealthTone.Warn, 3, "errors"));
        await Rounds(Hour, Disk(HealthTone.Warn, before, unit));
        await Rounds(Hour, Disk(HealthTone.Warn, 4, "errors"));
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task ADiskThatHasNearlyWornOut_IsNews()
    {
        await Rounds(Hour, Disk(HealthTone.Warn, 90, "%"));
        await Rounds(Hour, Disk(HealthTone.Warn, 97, "%"));
        Assert.Single(sent);
        await Rounds(Hour, Disk(HealthTone.Warn, 98, "%"));
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task WhatComesAndGoes_IsNewsAgainAfterThreeDays()
    {
        for (int i = 0; i < 7 * 4; i++)
        {
            await Rounds(2 * Hour, HotDisk(71));
            await Rounds(4 * Hour, Ok("disk-heat", "D:"));
            if (i % 3 == 0) Start();
        }
        Assert.Equal(3, sent.Count);
        // Five degrees more is something else.
        await Rounds(Hour, HotDisk(76));
        Assert.Equal("The disk with D: is too hot at 76 °C", sent.Last().Title);
        Assert.Equal(4, sent.Count);
    }

    [Fact]
    public async Task FullMemoryAndAFullPageFile_AreOneMessageAndOneQuietTime()
    {
        now += Hour;
        await Round(Memory(), PageFile());
        Assert.Equal(("Memory has been almost full for 3 minutes, mostly Omnipotent",
            "Detail.\nMemory and page file together have been 97% taken for 3 minutes, mostly by Omnipotent.\nAdvice.", true), Assert.Single(sent));
        Assert.All(tracker.Open, incident => Assert.True(incident.Notified));
        for (int i = 0; i < 11; i++)
        {
            await Rounds(4 * Hour, Ok("memory"), Ok("commit"));
            await Rounds(2 * Hour, i % 2 == 0 ? Memory() : PageFile());
        }
        Assert.Single(sent);
        // Less than 1% left where it was 3% is another matter, told in the words of what got worse.
        await Rounds(Hour, Ok("memory"), Ok("commit"));
        now += 3 * Minute;
        await Rounds(Hour, Memory(96), PageFile(99.3));
        Assert.Equal(("Memory and page file together have been 99.3% taken for 3 minutes, mostly by Omnipotent", 2), (sent.Last().Title, sent.Count));
        // While it lasts he knows.
        await Rounds(Hour, Memory(99.9), PageFile(99.9));
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task ADriveThatFillsUpAgain_IsNewsAfterADay()
    {
        await Rounds(Hour, Drive(3));
        await Rounds(2 * Hour, Ok("disk-space", "C:"));
        // Hours later it is still about the same.
        await Rounds(20 * Hour, Drive(3));
        Assert.Single(sent);
        await Rounds(3 * Hour, Drive(3));
        Assert.Equal(2, sent.Count);
        await Rounds(26 * Hour, Ok("disk-space", "C:"));
        await Rounds(Hour, Drive(3));
        Assert.Equal(3, sent.Count);
        // Another drive has nothing to do with it.
        await Rounds(Hour, Drive(3), Drive(4, drive: "D:"));
        Assert.Equal(4, sent.Count);
    }

    /// <summary>For hours neither full nor fine, or full enough for a mere warning, and only then fine.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(12, false)]
    [InlineData(3, true)]
    public async Task ADriveThatWasFineAtLast_IsNewsAfterADay(int hoursInBetween, bool warned)
    {
        await Rounds(Hour, Drive(4));
        await Rounds(hoursInBetween * Hour);
        if (warned) await Rounds(Hour, Drive(45, HealthTone.Warn));
        await Rounds(4 * Hour, Ok("disk-space", "C:"));
        Start();
        now = Math.Max(now, tracker.LastTold("disk-space", "C:")!.ToldMs!.Value + 23 * Hour);
        await Rounds(30 * Minute, Drive(4));
        Assert.Single(sent);
        await Rounds(Hour, Drive(4));
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task ADriveThatWasNeverFineInBetween_IsNotNewsAfterADay()
    {
        await Rounds(Hour, Drive(3));
        // Off for longer than an incident lives.
        now += 30 * Hour;
        Start();
        await Rounds(Hour, Drive(3));
        Assert.Equal(2, tracker.Recent(7, 10).Count);
        Assert.Single(sent);
    }

    [Fact]
    public async Task ADriveToldWithRoomLeft_IsToldAgainWhenNearlyNothingIs()
    {
        await Rounds(Day, Drive(19));
        await Rounds(Day, Drive(45, HealthTone.Warn));
        await Rounds(Hour, Drive(18));
        Assert.Single(sent);
        await Rounds(Hour, Drive(0.1));
        await Rounds(Hour, Drive(19));
        await Rounds(Hour, Drive(0.1));
        Assert.Equal(new[] { "C: is almost full: 19 GB of 476 GB left", "C: is almost full: 0.1 GB of 476 GB left" }, sent.Select(message => message.Title));
    }

    [Fact]
    public async Task EveryCrash_IsToldAtOnceWithItsTime()
    {
        long first = now + 3 * Minute;
        now = first + 5 * Minute;
        await Rounds(2 * Hour, Crash(first));
        long second = now + 3 * Minute;
        now = second + 5 * Minute;
        Start();
        await Rounds(5 * Hour, Crash(first), Crash(second));
        Assert.Equal(new[] { "It happened at 12:03. It was back after 4 minutes.\nTest the memory.", "It happened at 14:11. It was back after 4 minutes.\nTest the memory." }, sent.Select(message => message.Text));
    }

    [Theory]
    [InlineData(23, 0, "It happened yesterday at 13:00. It was back.\nTest the memory.")]
    [InlineData(25, 0, null)]
    [InlineData(60, 57, "It happened on Monday 21 December at 00:00. It was back.\nTest the memory.")]
    [InlineData(60, 30, null)]
    public async Task ACrashIsNewsForADay_CountedFromWhenItWasOver(int hoursAgo, int hoursOff, string? text)
    {
        var crash = Crash(now - hoursAgo * Hour, "It was back.");
        crash.OverMs = now - (hoursAgo - hoursOff) * Hour;
        await Rounds(4 * Hour, crash);
        Assert.Equal(text, sent.SingleOrDefault().Text);
    }

    [Fact]
    public async Task ASeriousErrorRightAfterAMildOne_IsToldInItsOwnWords()
    {
        Finding Error(string title, long at, string tone) => new() { Kind = "hardware-error", Tone = tone, Title = title, HappenedMs = at, Urgent = true };
        var mild = Error("The hardware made an error and corrected it", now, HealthTone.Warn);
        await Round(mild);
        now += Minute;
        await Rounds(Hour, mild, Error("The hardware made an error it could not correct", now - 40 * Second, HealthTone.Crit));
        Assert.Equal(new[] { "The hardware made an error and corrected it", "The hardware made an error it could not correct" }, sent.Select(message => message.Title));
        Assert.All(tracker.Recent(1, 10), incident => Assert.True(incident.Notified));
    }

    private static Finding BadSpot(long at, string disk) => new()
    {
        Kind = "hardware-error", Subject = disk, Tone = HealthTone.Crit, Title = "A disk has a part that can no longer be read", Detail = disk.Length > 0 ? $"It was {disk}." : "",
        Advice = "Check the health of the disks, and that there is a copy of what matters.", HappenedMs = at, Urgent = true,
    };

    [Fact]
    public async Task TheSameErrorOfASecondDisk_IsToldAsWell()
    {
        const string first = "Samsung SSD 870 (D:)", second = "ST1000DM003 (E:)";
        long at = now;
        await Rounds(6 * Hour, BadSpot(at, first));
        long later = now;
        await Rounds(3 * Hour, BadSpot(at, first), BadSpot(later, second));
        // The machine starts again, and the names are gone.
        Start();
        await Rounds(10 * Hour, BadSpot(later, ""));
        Assert.Equal(new[] { "It happened at 12:00. It was Samsung SSD 870 (D:).", "It happened at 18:00. It was ST1000DM003 (E:)." }, sent.Select(message => message.Text.Split('\n')[0]));
    }

    [Fact]
    public async Task TheSameErrorOfTwoDisksAtOnce_IsOneMessageWithBoth()
    {
        now += Hour;
        var both = new[] { BadSpot(now - 30 * Minute, "Samsung SSD 870 (D:)"), BadSpot(now - 29 * Minute, "ST1000DM003 (E:)") };
        await Rounds(5 * Hour, both);
        Assert.Equal(("2 things need attention on the server",
            "**A disk has a part that can no longer be read**\nIt happened at 12:30. It was Samsung SSD 870 (D:).\nCheck the health of the disks, and that there is a copy of what matters.\n\n"
            + "**A disk has a part that can no longer be read**\nIt happened at 12:31. It was ST1000DM003 (E:).\nCheck the health of the disks, and that there is a copy of what matters.", true), Assert.Single(sent));
    }

    [Fact]
    public async Task AnErrorThatKeptComingBack_IsOneMessage()
    {
        await Round(Enumerable.Range(1, 4).Select(i => new Finding
        {
            Kind = "out-of-memory", Tone = HealthTone.Crit, Title = "Windows ran out of memory to give to programs", Detail = $"Number {i}.", HappenedMs = now - (5 - i) * Hour, Urgent = true,
        }).ToArray());
        Assert.Equal(("Windows ran out of memory to give to programs", "It happened 4 times, the last time at 11:00. Number 4.", true), Assert.Single(sent));
    }

    // ───────────────────────── how it is said ─────────────────────────

    [Fact]
    public async Task ItSaysHowLongItHasReallyLasted()
    {
        now += 10 * Minute;
        var milder = Memory(94);
        (milder.Tone, milder.Urgent) = (HealthTone.Warn, false);
        await Rounds(2 * Hour, milder);
        await Round(Memory());
        Assert.Equal("Memory has been almost full for 2 hours, mostly Omnipotent", sent.Single().Title);
    }

    [Fact]
    public async Task SeveralAtOnce_AreOneMessage_NamedAfterTheOneThatStandsOut()
    {
        await Round(HotDisk(71), Drive(3));
        Assert.Equal(("C: is almost full: 3 GB of 476 GB left, and one other thing needs attention",
            "**C: is almost full: 3 GB of 476 GB left**\nDetail.\nAdvice.\n\n**The disk with D: is too hot at 71 °C**\nDetail.\nAdvice.", true), Assert.Single(sent));
        await Round(Drive(4, drive: "E:"), Drive(2, drive: "F:"));
        Assert.Equal("2 things need attention on the server", sent.Last().Title);
    }

    [Theory]
    [InlineData(10, 8)]
    [InlineData(900, 3)]
    public async Task ALongList_IsCutBetweenThings(int words, int named)
    {
        var found = Enumerable.Range(0, 11).Select(i => { var drive = Drive(3, drive: (char)('C' + i) + ":"); drive.Detail = string.Concat(Enumerable.Repeat("A word. ", words / 8)).Trim() + " The end."; return drive; }).ToArray();
        await Round(found);
        string text = sent.Single().Text;
        Assert.InRange(text.Length, 1, 3500);
        Assert.Equal(named, text.Split("is almost full").Length - 1);
        Assert.Equal(named, text.Split("The end.\nAdvice.").Length - 1);
        Assert.EndsWith($"\n\nAnd {11 - named} more.", text);
        now += Hour;
        await Round(found);
        Assert.Single(sent);
    }

    [Fact]
    public async Task ATextThatIsTooLong_EndsWithASentence()
    {
        var drive = Drive(3);
        drive.Title = string.Join(' ', Enumerable.Repeat("word", 100));
        drive.Detail = string.Join(' ', Enumerable.Repeat("It fills up quickly, by 1.5 GB a day.", 200));
        await Round(drive);
        var (title, text, _) = sent.Single();
        Assert.InRange(text.Length, 3400, 3500);
        Assert.EndsWith("by 1.5 GB a day.", text);
        // Discord refuses titles over 256 characters, and KliveBot may put something in front.
        Assert.InRange(title.Length, 200, 230);
        Assert.EndsWith("word…", title);
    }

    // ───────────────────────── a week ─────────────────────────

    /// <summary>Everything swings around its limit, two restarts a day, one crash, and a disk that gets worse.</summary>
    [Fact]
    public async Task AWeekAtEveryLimit_IsAHandfulOfMessages()
    {
        var rules = new HealthRules();
        long crash = now + 3 * Day, started = now;
        for (int minute = 0; minute < 7 * 24 * 60; minute++)
        {
            double hour = minute / 60.0, quick = Math.Sin(minute / 37.0);
            double free = 5 + 2 * Math.Sin(hour * 1.7) + quick, commit = 93 - 3 * Math.Sin(hour * 1.7) - quick;
            var look = HealthRulesTests.Machine(HealthRulesTests.Service("KliveAPI", 60, 50));
            look.AtMs = now;
            var disk = new PhysicalDisk { Name = "WD Blue", Type = "SSD", Drives = ["D:"], TemperatureC = 40, Health = hour < 48 ? HealthTone.Ok : hour < 110 ? HealthTone.Warn : HealthTone.Crit };
            var hardware = new HardwareReport { Disks = { disk } };
            if (now > crash) hardware.Events.Add(new MachineEvent { AtMs = crash, BackMs = crash + 4 * Minute, Kind = "bluescreen", Severity = HealthTone.Crit, Title = "Windows crashed with a blue screen" });
            var window = new HealthRulesTests.Window().Set(HealthMetric.Cpu, 87 + 6 * Math.Sin(hour * 5) + 2 * quick).Set(HealthMetric.MemoryAvailableMB, look.Memory.TotalMB * free / 100).Set(HealthMetric.CommitPct, commit)
                .Set(HealthMetric.GcPausePct, 6).Set(HealthMetric.FullGcPerMin, 40 + 9 * Math.Sin(hour * 5) + 3 * quick);
            await Round(rules.Evaluate(new RuleInput { Now = look, Window = window, Hardware = hardware, Up = TimeSpan.FromMilliseconds(now - started) }).ToArray());
            now += Minute;
            if (minute % 720 == 700) { now += Minute / 2; Start(); started = now; }
        }
        var all = tracker.Recent(8, 5000);
        // Three days of quiet after a message about memory, two about the disk, one about the crash.
        Assert.InRange(sent.Count, 5, 8);
        Assert.InRange(all.Count, 5, 20);
    }
}
