using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.ServerHealth;
using Xunit.Abstractions;

namespace Omnipotent.Tests.ServerHealth;

/// <summary>
/// The history behind the charts. What must hold: a chart is empty where nothing was watched and nowhere else, a
/// restart loses nothing but the time the server was down, and the parts of the processor always come to the whole.
/// </summary>
public sealed class HealthHistoryTests : IDisposable
{
    private const long Second = 1000, Minute = 60 * Second, Hour = 60 * Minute, Day = 24 * Hour;
    /// <summary>17:00:00 UTC, 23 December 2026.</summary>
    private const long Five = 1_798_045_200_000;

    private readonly ITestOutputHelper output;
    private readonly string folder = Path.Combine(Path.GetTempPath(), "serverhealth-tests-" + Guid.NewGuid().ToString("N"));
    private long now = Five;

    public HealthHistoryTests(ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(folder);
    }

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(folder);
        try { Directory.Delete(folder, recursive: true); } catch { }
    }

    private string DbPath => Path.Combine(folder, "serverhealth.db");
    private HealthHistory History(HealthStore? store, int step = 5) => new(store, step, () => now);

    private static FastReading Reading(long atMs, double cpu, double seconds = 5, params (HealthMetric Metric, double Value)[] more)
    {
        var reading = new FastReading { AtMs = atMs, Seconds = seconds };
        reading.Values[(int)HealthMetric.Cpu] = cpu;
        foreach (var (metric, value) in more) reading.Values[(int)metric] = value;
        return reading;
    }

    private static Consumer Service(string name, double cpu, double alloc = 1) => new() { Key = "service:" + name, Kind = ConsumerKind.Service, Name = name, CpuPct = cpu, AllocMBPerSec = alloc };
    private static Consumer Program(string name, double cpu, double memory = 100) => new() { Key = "program:" + name.ToLowerInvariant(), Kind = ConsumerKind.Program, Name = name, CpuPct = cpu, MemoryMB = memory, IoMBPerSec = 0.5 };

    /// <summary>Readings every step up to (and at) <paramref name="until"/>, saving each minute as the service does.</summary>
    private void Run(HealthHistory history, long until, Func<long, double> cpu, Func<long, IReadOnlyList<Consumer>>? users = null, long step = 5 * Second, params (HealthMetric, double)[] more)
    {
        long saved = now;
        while (now + step <= until)
        {
            now += step;
            history.Add(Reading(now, cpu(now), step / 1000.0, more), users?.Invoke(now) ?? []);
            if (now - saved < Minute) continue;
            saved = now;
            history.Flush();
            Assert.Null(history.LastError);
        }
    }

    private static int Nulls(double?[] values) => values.Count(value => value == null);

    // ───────────────────────── gaps ─────────────────────────

    [Fact]
    public void AnHourOfUnevenReadings_HasNoHoles()
    {
        var history = History(null);
        var random = new Random(4);
        long until = now + 70 * Minute;
        while (now < until)
        {
            // Always a little late, and now and then very late, like a sampler on a full machine.
            long step = 5000 + random.Next(0, 60) + (random.Next(100) == 0 ? 14_000 : 0);
            now += step;
            history.Add(Reading(now, 50, step / 1000.0), []);
        }
        var report = history.Read("1h");
        Assert.Equal(720, report.T.Length);
        Assert.Equal(5, report.StepSeconds);
        Assert.Equal(0, Nulls(report.Avg["cpu"]));
        Assert.All(report.Avg["cpu"], value => Assert.Equal(50, value!.Value, 3));
    }

    [Fact]
    public void WhenNothingWasWatched_TheChartIsEmptyThereAndNowhereElse()
    {
        var history = History(null);
        Run(history, Five + 20 * Minute, _ => 30);
        now += 10 * Minute;
        Run(history, Five + 60 * Minute, _ => 40);

        var report = history.Read("1h");
        for (int i = 0; i < report.T.Length; i++)
        {
            long middle = report.T[i] + 2500;
            bool down = middle > Five + 20 * Minute && middle < Five + 30 * Minute;
            Assert.True(down == (report.Avg["cpu"][i] == null), $"step {i} at {(report.T[i] - Five) / 1000.0} s: {report.Avg["cpu"][i]}");
            Assert.True(down == (report.Peak["cpu"][i] == null));
        }

        var day = history.Read("24h");
        Assert.Equal(288, day.T.Length);
        // Twelve blocks of five minutes, two of them silent. Before the start: nothing either.
        Assert.Equal(10, day.T.Length - Nulls(day.Avg["cpu"]));
    }

    [Fact]
    public void WhatIsNotKnown_IsNullAndNeverZero()
    {
        var history = History(null);
        Run(history, Five + 10 * Minute, _ => 10, more: [(HealthMetric.DiskBusyPct, 0)]);
        var report = history.Read("1h");
        Assert.All(report.Avg["temperatureC"], value => Assert.Null(value));
        Assert.All(report.Peak["temperatureC"], value => Assert.Null(value));
        Assert.Equal(0, report.Avg["diskBusyPct"][^1]);
        Assert.Equal(HealthMetrics.Count, report.Avg.Count);
        Assert.Contains("memoryUsedPct", report.Avg.Keys);
    }

    [Fact]
    public void AfterTheMachineSlept_OneReadingDoesNotFillTheNight()
    {
        var history = History(null);
        Run(history, Five + 5 * Minute, _ => 20);
        now += 30 * Minute;
        history.Add(Reading(now, 60, seconds: 1800), []);
        var report = history.Read("1h");
        Assert.Equal(60, report.Avg["cpu"][^1]);
        // A minute is as far back as it may speak for.
        Assert.InRange(report.Avg["cpu"].Count(value => value == 60), 11, 13);
    }

    // ───────────────────────── restarts ─────────────────────────

    [Fact]
    public void AfterARestart_TheChartsAreWholeExceptForTheTimeItWasDown()
    {
        long down, up;
        using (var store = new HealthStore(DbPath))
        {
            var first = History(store);
            first.NoteStart(now);
            Run(first, Five + 3 * Hour, _ => 40, _ => [Service("KliveAPI", 25), Program("Chrome", 10)]);
            down = now;
        }
        now += 8 * Minute;
        up = now;
        using (var store = new HealthStore(DbPath))
        {
            var second = History(store);
            second.NoteStart(now);
            Run(second, up + 20 * Minute, _ => 60, _ => [Service("KliveAPI", 50)]);
            foreach (string range in new[] { "1h", "6h", "24h" })
            {
                var report = second.Read(range);
                long step = report.StepSeconds * Second;
                for (int i = 0; i < report.T.Length; i++)
                {
                    long from = report.T[i], to = from + step;
                    bool mustBeEmpty = (from >= down && to <= up) || to <= Five;
                    bool mustBeThere = (from >= Five && to <= down) || (from >= up && to <= now);
                    var value = report.Avg["cpu"][i];
                    if (mustBeEmpty) Assert.True(value == null, $"{range}: {value} at minute {(from - Five) / (double)Minute}, when it was down");
                    if (mustBeThere) Assert.True(value != null, $"{range}: nothing at minute {(from - Five) / (double)Minute}");
                }
                Assert.Equal(range == "1h" ? new[] { up } : new[] { Five, up }, report.Starts);
            }

            var hour = second.Read("1h");
            var api = hour.Usage.Series.Single(series => series.Key == "service:KliveAPI");
            Assert.Equal(60, hour.Usage.T.Length);
            for (int i = 0; i < hour.Usage.T.Length; i++)
            {
                long from = hour.Usage.T[i], to = from + Minute;
                if (from >= up && to <= now) Assert.Equal(50, api.CpuPct[i]!.Value, 1);
                else if (to <= down) Assert.Equal(25, api.CpuPct[i]!.Value, 1);
                else if (from >= down && to <= up) Assert.Null(api.CpuPct[i]);
            }
        }
    }

    [Fact]
    public void AFewSecondsDown_StillShow()
    {
        using (var store = new HealthStore(DbPath))
        {
            var first = History(store);
            Run(first, Five + 10 * Minute + 5 * Second, _ => 30);
            // The service saves once more on its way out.
            first.Flush();
        }
        now += 25 * Second;
        long up = now;
        using (var store = new HealthStore(DbPath))
        {
            var history = History(store);
            Run(history, up + 5 * Minute, _ => 60);
            var report = history.Read("1h");
            for (int i = 0; i < report.T.Length; i++)
                if (report.T[i] >= up - 25 * Second && report.T[i] < up) Assert.Null(report.Avg["cpu"][i]);
            Assert.Equal(60, report.Avg["cpu"][Array.IndexOf(report.T, up)]);
            Assert.Equal(30, report.Avg["cpu"][Array.IndexOf(report.T, Five + 9 * Minute)]);
            Assert.Equal(30, report.Avg["cpu"][Array.IndexOf(report.T, Five + 10 * Minute)]);
        }
    }

    [Fact]
    public void WhoUsedIt_CountsOnlyWhatWasWatched()
    {
        now = Five + 4 * Minute;
        using (var store = new HealthStore(DbPath))
        {
            var first = History(store);
            // A minute of one block, then the whole of the next.
            Run(first, Five + 10 * Minute, at => at <= Five + 5 * Minute ? 10 : 90, at => [Service("KliveAPI", at <= Five + 5 * Minute ? 10 : 90)]);
            first.Flush();
        }
        now += 20 * Minute;
        using (var store = new HealthStore(DbPath))
            foreach (string range in new[] { "1h", "6h", "24h" })
                Assert.Equal((10 + 5 * 90) / 6.0, History(store).Read(range).Usage.Totals.Single().CpuPct, 0);
    }

    [Theory]
    [InlineData(48, 40)] // stopped in one minute, back in the next
    [InlineData(10, 25)] // stopped and back in the same one
    public void ARestartSeenByALaterRun_IsWhereItWas(int stoppedAt, int downFor)
    {
        long down, up;
        using (var store = new HealthStore(DbPath))
        {
            var first = History(store);
            first.NoteStart(now);
            Run(first, Five + 7 * Minute + stoppedAt * Second, _ => 30, step: Second);
            first.Flush();
            down = now;
        }
        now = up = down + downFor * Second;
        using (var store = new HealthStore(DbPath))
        {
            var second = History(store);
            second.NoteStart(now);
            Run(second, up + 6 * Minute, _ => 60, step: Second);
            second.Flush();
        }
        now += 5 * Minute;
        using (var store = new HealthStore(DbPath))
        {
            var report = History(store).Read("1h");
            for (int i = 0; i < report.T.Length; i++)
            {
                long from = report.T[i], to = from + 5 * Second;
                if (from >= down && to <= up) Assert.True(report.Avg["cpu"][i] == null, $"something {(from - down) / Second} s after it stopped");
                if (from >= Five && to <= down || from >= up && to <= up + 6 * Minute) Assert.True(report.Avg["cpu"][i] != null, $"nothing {(from - up) / Second} s after it came back");
            }
        }
    }

    [Fact]
    public void ARestartWithinFiveMinutes_KeepsBothHalvesOfTheUsage()
    {
        using (var store = new HealthStore(DbPath))
        {
            var first = History(store);
            Run(first, Five + 2 * Minute + 30 * Second, _ => 50, _ => [Service("OmniTrader", 40)]);
            first.Flush();
        }
        now += 10 * Second;
        using (var store = new HealthStore(DbPath))
        {
            var second = History(store);
            Run(second, Five + 12 * Minute, _ => 50, _ => [Service("OmniTumblr", 40)]);
            second.Flush();
            var usage = second.Read("24h").Usage;
            int block = Array.IndexOf(usage.T, Five);
            double before = usage.Series.Single(series => series.Name == "OmniTrader").CpuPct[block]!.Value;
            double after = usage.Series.Single(series => series.Name == "OmniTumblr").CpuPct[block]!.Value;
            // Two and a half minutes of one, then two and a third of the other.
            Assert.Equal(40 * 150 / 290.0, before, 0);
            Assert.Equal(40 * 140 / 290.0, after, 0);
        }
    }

    [Fact]
    public void ARestartWithinOneMinute_KeepsBothHalvesOfIt()
    {
        using (var store = new HealthStore(DbPath))
        {
            var first = History(store);
            Run(first, Five + 3 * Minute + 20 * Second, _ => 90);
            first.Flush();
        }
        now += 10 * Second;
        using (var store = new HealthStore(DbPath))
        {
            var second = History(store);
            Run(second, Five + 6 * Minute, _ => 30);
            second.Flush();
            var row = store.ReadMetrics(HealthStore.Minutes, Five + 3 * Minute, Five + 4 * Minute).Single();
            Assert.Equal(50, row.Seconds, 0);
            Assert.Equal((20 * 90 + 30 * 30) / 50.0, row.Avg[(int)HealthMetric.Cpu], 1);
            Assert.Equal(90, row.Peak[(int)HealthMetric.Cpu]);
        }
    }

    [Fact]
    public void BeforeThisRun_EveryoneKeepsTheirShareAsTheWholeGoesUpAndDown()
    {
        // One minute full, the next nearly idle. Of the run before only five-minute averages of who are left.
        double Load(long at) => (at - 1 - Five) / Minute % 2 == 0 ? 100 : 10;
        using (var store = new HealthStore(DbPath))
        {
            var first = History(store);
            Run(first, Five + 30 * Minute, Load, at => [Service("KliveAPI", Load(at) * 0.6), Program("Chrome", Load(at) * 0.3)]);
            first.Flush();
        }
        now += 2 * Minute;
        using (var store = new HealthStore(DbPath))
        {
            var second = History(store);
            Run(second, now + 2 * Minute, _ => 50, _ => [Service("KliveAPI", 30)]);
            var report = second.Read("1h");
            var api = report.Usage.Series.Single(series => series.Name == "KliveAPI");
            for (int minute = 1; minute < 29; minute++)
            {
                int step = Array.IndexOf(report.Usage.T, Five + minute * Minute);
                Assert.Equal(minute % 2 == 0 ? 60 : 6, api.CpuPct[step]!.Value, 0);
                Assert.Equal(minute % 2 == 0 ? 10 : 1, report.Usage.Series[^1].CpuPct[step]!.Value, 0);
            }
        }
    }

    [Fact]
    public void TheHourOfARestart_IsMadeOfBothRuns()
    {
        using (var store = new HealthStore(DbPath)) Run(History(store), Five + 30 * Minute, _ => 20);
        now += 5 * Minute;
        using (var store = new HealthStore(DbPath))
        {
            Run(History(store), Five + 2 * Hour, _ => 80);
            var hours = store.ReadMetrics(HealthStore.Hours, Five, Five + Hour).ToList();
            var hour = Assert.Single(hours);
            Assert.Equal((30 * 20 + 25 * 80) / 55.0, hour.Avg[(int)HealthMetric.Cpu], 1);
            Assert.Equal(80, hour.Peak[(int)HealthMetric.Cpu]);
            Assert.Equal(55 * 60, hour.Seconds, 0);
        }
    }

    [Fact]
    public void WhenOmnipotentWasDownAcrossTheHour_ItIsStillAddedUpLater()
    {
        using (var store = new HealthStore(DbPath)) Run(History(store), Five + 50 * Minute, _ => 30);
        now = Five + 9 * Day;
        using (var store = new HealthStore(DbPath))
        {
            Run(History(store), now + 3 * Minute, _ => 70);
            var month = History(store).Read("30d");
            Assert.Equal(30, month.Avg["cpu"].First(value => value != null)!.Value, 1);
            Assert.Equal(70, month.Avg["cpu"][^1]!.Value, 1);
            Assert.Equal(2, month.Avg["cpu"].Count(value => value != null));
        }
    }

    [Fact]
    public void SinceWhenItIsWatched_IsTheFirstStartThereIs()
    {
        now = Five + 40 * Minute;
        long first = now - 30 * Second;
        using (var store = new HealthStore(DbPath))
        {
            var history = History(store);
            history.NoteStart(first);
            Assert.Equal(first, history.SinceMs);
            Run(history, Five + 55 * Minute, _ => 30);
            history.Flush();
            Assert.Equal(first, history.SinceMs);
        }
        now += 20 * Day;
        using (var store = new HealthStore(DbPath))
        {
            var history = History(store);
            history.NoteStart(now);
            Run(history, now + 5 * Minute, _ => 30);
            // The minutes of that day are gone by then, its start and its hour are not.
            for (int i = 0; i < 20; i++) store.Prune(now);
            Assert.Equal(first, history.SinceMs);
            store.Write(writer => writer.Metrics(HealthStore.Hours, new MetricRow { Ts = Five - Day, Seconds = 3600, Avg = [1], Peak = [1] }));
            Assert.Equal(Five - Day + Hour, history.SinceMs);
            store.Dispose();
            Assert.Null(history.SinceMs);
        }
        var withoutFile = History(null);
        Assert.Equal(now, withoutFile.SinceMs);
    }

    // ───────────────────────── the parts and the whole ─────────────────────────

    [Fact]
    public void WhoUsedTheProcessor_AlwaysComesToTheWhole()
    {
        using var store = new HealthStore(DbPath);
        var random = new Random(11);
        // A hundred and twenty users of very different sizes that come and go, so who is large enough for a name keeps changing.
        IReadOnlyList<Consumer> Users(long at)
        {
            var users = new List<Consumer>();
            for (int i = 0; i < 60; i++) if (random.Next(4) > 0) users.Add(Service("Service" + i, random.NextDouble() * 40 / (i + 3)));
            for (int i = 0; i < 60; i++) if (random.Next(3) > 0) users.Add(Program("Program" + i, random.NextDouble() * 30 / (i + 3)));
            users.Add(new Consumer { Key = "runtime:gc", Kind = ConsumerKind.Runtime, Name = "Garbage collection", CpuPct = random.NextDouble() * 5 });
            return users;
        }

        var history = History(store);
        long saved = now, until = now + 26 * Hour;
        while (now < until)
        {
            now += 15 * Second;
            var users = Users(now);
            history.Add(Reading(now, Math.Min(100, users.Sum(user => user.CpuPct)), 15), users);
            if (now - saved >= Minute) { saved = now; history.Flush(); }
        }
        Assert.Null(history.LastError);

        foreach (string range in new[] { "1h", "6h", "24h", "7d", "30d" })
        {
            var report = history.Read(range);
            Assert.Equal("rest", report.Usage.Series[^1].Key);
            Assert.Equal("Everything else", report.Usage.Series[^1].Name);
            Assert.Equal(11, report.Usage.Series.Count);
            int checkedSteps = 0;
            for (int i = 0; i < report.Usage.T.Length; i++)
            {
                var parts = report.Usage.Series.Select(series => series.CpuPct[i]).ToList();
                if (parts[0] == null) { Assert.All(parts, part => Assert.Null(part)); continue; }
                Assert.All(parts, part => Assert.True(part >= 0));
                var inStep = Enumerable.Range(0, report.T.Length).Where(k => report.T[k] >= report.Usage.T[i] && report.T[k] < report.Usage.T[i] + report.Usage.StepSeconds * Second && report.Avg["cpu"][k] != null).ToList();
                Assert.Equal(inStep.Average(k => report.Avg["cpu"][k]!.Value), parts.Sum(part => part!.Value), 0.5);
                checkedSteps++;
            }
            Assert.True(checkedSteps >= (range == "30d" ? 13 : 50), $"{range}: {checkedSteps}");

            // The table comes to the whole as well: who is not named is in "Other ...".
            double machine = report.Avg["cpu"].Where(value => value != null).Average(value => value!.Value);
            Assert.InRange(report.Usage.Totals.Sum(total => total.CpuPct), machine * 0.95, machine * 1.05);
            Assert.True(report.Usage.Totals.Count <= 40);
        }
        var totals = history.Read("24h").Usage.Totals;
        Assert.Contains(totals, total => total.Name == "Other services");
        Assert.All(totals.Where(total => total.Kind == ConsumerKind.Service), total => { Assert.Null(total.MemoryMB); Assert.Null(total.IoMBPerSec); Assert.NotNull(total.AllocMBPerSec); });
        // Each was there two thirds of the time, with 100 MB.
        Assert.All(totals.Where(total => total.Key.StartsWith("program:")), total => Assert.Equal(67, total.MemoryMB!.Value, 3.0));
        Assert.All(totals.Where(total => total.Key.StartsWith("program:")), total => Assert.Equal(100, total.PeakMemoryMB!.Value, 1));
        Assert.Equal(60 * 100 * 2 / 3.0, totals.Sum(total => total.MemoryMB ?? 0), 50.0);
    }

    [Fact]
    public void TheSameTime_GivesTheSameTableInEveryRange()
    {
        using var store = new HealthStore(DbPath);
        now = Five + 20 * Minute;
        long from = now;
        // Thirty services, thirty-six programs that are always there, four that hold a lot and do next to nothing, and
        // thirty that run for five minutes in every half hour.
        IReadOnlyList<Consumer> Users(long at)
        {
            var users = new List<Consumer>();
            for (int i = 0; i < 30; i++) users.Add(Service("Service" + i, 20.0 / (i + 2)));
            for (int i = 0; i < 36; i++) users.Add(Program("Program" + i, 10.0 / (i + 2), 100 + 3 * i));
            for (int i = 0; i < 4; i++) users.Add(Program("Quiet" + i, 0, 2000 + i));
            for (int i = 0; i < 30; i++) if ((at / (5 * Minute) + i) % 6 == 0) users.Add(Program("Now and then" + i, 0.3, 60));
            return users;
        }
        double held = 0, beats = 0;
        var history = History(store);
        // Past the hour, so that part of it is read from whole hours, part from minutes and part from memory.
        Run(history, from + 52 * Minute, at => Users(at).Sum(user => user.CpuPct), at =>
        {
            var users = Users(at);
            held += users.Sum(user => user.MemoryMB ?? 0);
            beats++;
            return users;
        });

        var hour = history.Read("1h").Usage.Totals;
        // Thirty-six names, "Other services" and "Other programs".
        Assert.Equal(38, hour.Count);
        Assert.Equal(held / beats, hour.Sum(total => total.MemoryMB ?? 0), 1.0);
        Assert.Equal(4, hour.Count(total => total.Name.StartsWith("Quiet") && total.MemoryMB >= 2000));
        Assert.Equal(new[] { "Other programs", "Other services" }, hour.TakeLast(2).Select(total => total.Name).Order());
        foreach (string range in new[] { "6h", "24h", "7d", "30d", "1y" })
        {
            var totals = history.Read(range).Usage.Totals;
            Assert.Equal(hour.Select(total => total.Key).Order(), totals.Select(total => total.Key).Order());
            foreach (var total in totals)
            {
                var same = hour.Single(other => other.Key == total.Key);
                Assert.Equal(same.CpuPct, total.CpuPct, 0.01);
                Assert.Equal(same.MemoryMB ?? -1, total.MemoryMB ?? -1, 0.5);
                Assert.Equal(same.AllocMBPerSec ?? -1, total.AllocMBPerSec ?? -1, 0.01);
            }
        }
    }

    [Fact]
    public void SomeoneFirstSeenWhileNothingCouldBeSaved_IsInTheHoursAsWell()
    {
        using var store = new HealthStore(DbPath);
        var history = History(store);
        Run(history, Five + Hour, _ => 10, _ => [Service("KliveAPI", 10)]);
        for (int i = 0; i < 2 * 720; i++) { now += 5 * Second; history.Add(Reading(now, 70), [Service("KliveAPI", 10), Program("Backup", 60)]); }
        Run(history, now + Hour, _ => 10, _ => [Service("KliveAPI", 10)]);
        foreach (string range in new[] { "24h", "7d", "30d", "1y" })
        {
            var totals = history.Read(range).Usage.Totals;
            Assert.Equal(new[] { "Backup", "KliveAPI" }, totals.Select(total => total.Name));
            Assert.Equal(30, totals[0].CpuPct, 1);
            Assert.Equal(10, totals[1].CpuPct, 1);
        }
    }

    [Fact]
    public void WhenThePartsMeasureMoreThanTheWhole_TheWholeWins()
    {
        var history = History(null);
        Run(history, Five + 10 * Minute, _ => 50, _ => [Service("KliveAPI", 40), Program("Chrome", 20)]);
        var usage = history.Read("1h").Usage;
        Assert.Equal(50, usage.Series.Sum(series => series.CpuPct[^2]!.Value), 1);
        Assert.Equal(0, usage.Series[^1].CpuPct[^2]);
    }

    [Fact]
    public void WhenNobodyWasCounted_NobodyIsShownAsIdle()
    {
        var history = History(null);
        Run(history, Five + 10 * Minute, _ => 50, at => at < Five + 5 * Minute ? [Service("KliveAPI", 40)] : []);
        var usage = history.Read("1h").Usage;
        Assert.Equal(40, usage.Series[0].CpuPct[Array.IndexOf(usage.T, Five + 2 * Minute)]);
        Assert.Null(usage.Series[0].CpuPct[Array.IndexOf(usage.T, Five + 7 * Minute)]);
        // The average is over the time it was counted.
        Assert.Equal(40, usage.Totals.Single().CpuPct, 1);
    }

    // ───────────────────────── averages and peaks ─────────────────────────

    [Fact]
    public void Peaks_AreTheWorstReading_WhichForFreeMemoryIsTheLowest()
    {
        using var store = new HealthStore(DbPath);
        var history = History(store);
        long spike = Five + 100 * Minute;
        long saved = now;
        while (now < Five + 5 * Hour)
        {
            now += 5 * Second;
            bool bad = now == spike;
            history.Add(Reading(now, bad ? 100 : 10, 5, (HealthMetric.MemoryAvailableMB, bad ? 300 : 8000), (HealthMetric.CpuSpeedLimit, bad ? 40 : 100)), []);
            if (now - saved >= Minute) { saved = now; history.Flush(); }
        }
        foreach (string range in new[] { "6h", "24h", "7d", "30d", "1y" })
        {
            var report = history.Read(range);
            Assert.Equal(100, report.Peak["cpu"].Max());
            Assert.Equal(300, report.Peak["memoryAvailableMB"].Min());
            Assert.Equal(40, report.Peak["cpuSpeedLimit"].Min());
            Assert.True(report.Avg["cpu"].Max() < 20);
        }
    }

    [Theory]
    [InlineData("1h", 720, 5, 60)]
    [InlineData("6h", 360, 60, 300)]
    [InlineData("24h", 288, 300, 300)]
    [InlineData("7d", 336, 1800, 1800)]
    [InlineData("30d", 360, 7200, 7200)]
    [InlineData("1y", 365, 86400, 86400)]
    [InlineData("since forever", 288, 300, 300)]
    public void EachRange_HasItsGrid(string range, int points, int step, int usageStep)
    {
        var history = History(null);
        Run(history, Five + 3 * Minute, _ => 10, _ => [Service("KliveAPI", 5)]);
        var report = history.Read(range);
        Assert.Equal(points, report.T.Length);
        Assert.Equal(step, report.StepSeconds);
        Assert.Equal(usageStep, report.Usage.StepSeconds);
        Assert.All(report.Avg.Values.Concat(report.Peak.Values), values => Assert.Equal(points, values.Length));
        Assert.All(report.Usage.Series, series => Assert.Equal(report.Usage.T.Length, series.CpuPct.Length));
        Assert.Equal(range == "since forever" ? "24h" : range, report.Range);
        Assert.Equal(report.T[0], report.FromMs);
        Assert.Equal(10, report.Avg["cpu"][^1]!.Value, 3);
    }

    [Fact]
    public void WhatCouldNotBeSaved_StaysOnTheChartAndIsSavedLater()
    {
        var store = new HealthStore(DbPath);
        var history = History(store);
        Run(history, Five + 10 * Minute, _ => 10);
        store.Dispose();
        for (int i = 0; i < 12 * 20; i++) { now += 5 * Second; history.Add(Reading(now, 90), [Service("KliveAPI", 80)]); }
        history.Flush();
        Assert.NotNull(history.LastError);
        var report = history.Read("24h");
        Assert.Equal(4, report.Avg["cpu"].Count(value => value > 80));
        Assert.Equal(80, report.Usage.Series[0].CpuPct[^2]);
    }

    [Fact]
    public void AClockThatWasWrong_DoesNotStandInTheWayOnceItIsRight()
    {
        using var store = new HealthStore(DbPath);
        Run(History(store), Five + 3 * Hour, _ => 30);
        // The battery on the board is flat: Windows wakes up in 2031 and asks the network two minutes later.
        long right = now + 5 * Minute;
        now = Five + 5 * 365 * Day;
        var history = History(store);
        Run(history, now + 2 * Minute, _ => 55);
        now = right;
        Run(history, right + 3 * Hour, _ => 40);

        var day = history.Read("24h");
        Assert.Equal(40, day.Avg["cpu"][^1]);
        Assert.DoesNotContain(day.Avg["cpu"], value => value == 55);
        var month = history.Read("30d");
        Assert.Equal(40, month.Avg["cpu"][^1]);
        Assert.Contains(month.Avg["cpu"], value => value == 30);
        Assert.Equal(40, history.Window.Average(HealthMetric.Cpu, TimeSpan.FromMinutes(5)));
    }

    [Theory]
    [InlineData(-11, 2)]
    [InlineData(-11, 0)] // right again before the first reading
    [InlineData(5, 2)]
    public void WhenTheClockIsPutRight_WhatTheFileSaysAboutTheTimeBeforeIsKnown(int years, int minutesWrong)
    {
        double free = 500;
        void Watch(HealthHistory history, long until, double cpu)
        {
            while (now < until)
            {
                history.AddVolumes(Drive(free));
                history.FillForecast(Drive(free));
                Run(history, now + Minute, _ => cpu, _ => [Service("KliveAPI", cpu)]);
            }
        }
        using (var store = new HealthStore(DbPath))
        {
            // A drive that loses a GB an hour, for a week.
            var before = History(store);
            before.SaveFolders([new FolderSize { Name = "Omniscience", SizeGB = 100 }], now, 10, 0);
            for (int hour = 0; hour < 7 * 24; hour++) { now += Hour; free--; before.AddVolumes(Drive(free)); before.Flush(); }
            now += Minute;
            Watch(before, now + 65 * Minute, 30);
            before.Flush();
            store.Write(writer => writer.Metrics(HealthStore.Minutes, new MetricRow { Ts = now - 20 * Day, Seconds = 60, Avg = [1], Peak = [1] }));
        }
        // The power goes, a minute into five that began at a whole hour. The battery on the board is flat.
        Assert.Equal(6, now / Minute % 60);
        long down = now, right = now + 2 * Minute;
        now += years * 365 * Day;
        using (var store = new HealthStore(DbPath))
        {
            var history = History(store);
            Watch(history, now + minutesWrong * Minute, 90);
            now = right;
            Watch(history, right + 10 * Minute, 60);

            var volumes = Drive(free);
            history.FillForecast(volumes);
            Assert.Equal(24, volumes[0].GrowthGBPerDay!.Value, 1);
            Assert.Equal(free / 24, volumes[0].FullInDays!.Value, 1);
            history.AddVolumes(volumes);
            Assert.Equal(now, history.VolumeHistory(90).Single().T[^1]);
            var storage = new StorageReport();
            history.FillFolders(storage);
            Assert.Equal("Omniscience", Assert.Single(storage.Folders).Name);

            // Two minutes of the last hour are missing, those it was down, and nobody from the wrong time is in it.
            var hour = history.Read("1h");
            Assert.Equal(58, 60 - Nulls(hour.Usage.Series.Single(series => series.Name == "KliveAPI").CpuPct));
            Assert.Equal((48 * 30 + 10 * 60) / 58.0, hour.Usage.Totals.Single().CpuPct, 0);
            Assert.Empty(history.ReadErrors);

            // The five minutes of the power cut are of both runs.
            var cut = store.ReadUsage(HealthStore.Usage5, down - Minute, down).Single();
            Assert.Equal(60 + 2 * 60, cut.Seconds, 5.0);
            Assert.Equal((30 + 2 * 60) / 3.0, cut.Entries.Single().Cpu, 1.0);
            // What is too old goes by the right time, a slice at a time: first what the wrong clock wrote.
            Assert.True(store.FirstMinute() > now - (years < 0 ? 21 : 15) * Day);
        }
    }

    // ───────────────────────── what went wrong ─────────────────────────

    private static Incident Wrong(long id, long startedMs, long? lastedMs, string severity = HealthTone.Warn) =>
        new() { Id = id, Kind = "cpu", Severity = severity, StartedMs = startedMs, EndedMs = startedMs + lastedMs };

    [Fact]
    public void AYearWithMoreIncidentsThanAChartTakes_LooksFreeOfTroubleNowhere()
    {
        var random = new Random(7);
        var all = new List<Incident>();
        // Five in two days, and for seven weeks only short ones.
        for (double day = 364; day > 0.1; day -= 0.4)
            all.Add(Wrong(all.Count + 1, now - (long)(day * Day), day is > 250 and < 300 ? Minute : random.Next(5, 90) * Minute, all.Count % 20 == 3 ? HealthTone.Crit : HealthTone.Warn));
        // A bad week.
        for (int i = 0; i < 100; i++) all.Add(Wrong(2000 + i, now - 155 * Day + i * Hour, 3 * Hour));
        // One that lasted for days at the time of a longer one, and one that is still going on since it began.
        var longest = Wrong(1001, now - 200 * Day, 9 * Day);
        var beside = Wrong(1002, now - 199 * Day, 5 * Day);
        var open = Wrong(1003, now - 40 * Day, null);
        all = all.Concat([longest, beside, open]).OrderByDescending(incident => incident.StartedMs).ToList();

        var history = History(null);
        (long From, long To) asked = default;
        history.IncidentsBetween = (from, to) => { asked = (from, to); return (all, null); };
        var report = history.Read("1y");
        Assert.Equal((report.FromMs, report.ToMs), asked);
        Assert.Equal(300, report.Incidents.Count);
        Assert.Equal(all.Where(report.Incidents.Contains), report.Incidents);
        Assert.All(all.Where(incident => incident.Severity == HealthTone.Crit), incident => Assert.Contains(incident, report.Incidents));
        Assert.All([longest, beside, open], incident => Assert.Contains(incident, report.Incidents));

        Assert.All(all.Where(incident => incident.Severity == HealthTone.Warn).OrderByDescending(incident => (incident.EndedMs ?? now) - incident.StartedMs).Take(100), incident => Assert.Contains(incident, report.Incidents));

        // Whatever is left out, there is a mark within three days of it.
        var left = all.Except(report.Incidents).ToList();
        Assert.All(left, one => Assert.Contains(report.Incidents, incident => incident.StartedMs <= one.EndedMs + 3 * Day && (incident.EndedMs ?? now) >= one.StartedMs - 3 * Day));

        // From where they are said to be complete they are, and before that they are not.
        long complete = report.IncidentsFromMs!.Value;
        Assert.InRange(complete, report.FromMs, now - 1);
        Assert.Equal(left.Max(incident => incident.EndedMs), complete);
        output.WriteLine($"{all.Count} incidents, {left.Count} left out, the longest of those {left.Max(incident => incident.EndedMs - incident.StartedMs) / Minute} minutes, complete for the last {(now - complete) / (double)Day:0.0} days");
    }

    [Fact]
    public void WhenThereAreTooManyCriticalOnes_TheNewestAreShown()
    {
        var all = Enumerable.Range(1, 400).Select(i => Wrong(i, now - i * 20 * Hour, Hour, i % 8 == 0 ? HealthTone.Warn : HealthTone.Crit)).ToList();
        var history = History(null);
        history.IncidentsBetween = (_, _) => (all, null);
        var report = history.Read("1y");
        Assert.Equal(all.Where(incident => incident.Severity == HealthTone.Crit).Take(300), report.Incidents);
        Assert.Equal(all[7].EndedMs, report.IncidentsFromMs);
    }

    [Fact]
    public void WhatWentWrong_IsOnTheChartsWithoutAFileAndWithOneThatCannotBeRead()
    {
        var incident = Wrong(1, now, null);
        var store = new HealthStore(DbPath);
        foreach (var history in new[] { History(null), History(store) })
        {
            history.IncidentsBetween = (_, _) => ([incident], null);
            store.Dispose();
            foreach (string range in new[] { "1h", "24h", "1y" })
            {
                var report = history.Read(range);
                Assert.Same(incident, Assert.Single(report.Incidents));
                Assert.Null(report.IncidentsFromMs);
            }
        }
    }

    // ───────────────────────── the last few minutes ─────────────────────────

    [Fact]
    public void TheWindow_SaysNothingUntilMostOfTheTimeIsCovered()
    {
        var history = History(null);
        var five = TimeSpan.FromMinutes(5);
        Assert.Null(history.Window.Average(HealthMetric.Cpu, five));
        Run(history, Five + 3 * Minute, _ => 50);
        Assert.Null(history.Window.Average(HealthMetric.Cpu, five));
        Assert.Equal(50, history.Window.Average(HealthMetric.Cpu, TimeSpan.FromMinutes(3)));
        Run(history, Five + 4 * Minute + 5 * Second, _ => 50);
        Assert.Equal(50, history.Window.Average(HealthMetric.Cpu, five));
        Assert.Null(history.Window.Average(HealthMetric.TemperatureC, TimeSpan.FromMinutes(1)));

        Run(history, Five + 15 * Minute, at => at > Five + 14 * Minute ? 100 : 50);
        Assert.Equal(60, history.Window.Average(HealthMetric.Cpu, five)!.Value, 1);
        Assert.Equal(100, history.Window.Highest(HealthMetric.Cpu, five));
        Assert.Equal(50, history.Window.Lowest(HealthMetric.Cpu, five));

        // Nothing came in for ten minutes: the last five are not known, whatever was read before.
        now += 10 * Minute;
        Assert.Null(history.Window.Average(HealthMetric.Cpu, five));
    }

    [Fact]
    public void Hourly_IsWholeHoursOfThisRunWithoutTheFirst()
    {
        now = Five + 20 * Minute;
        var history = History(null);
        Run(history, Five + 5 * Hour + 30 * Minute, at => 10 + (at - 1 - Five) / Hour);
        // Began at 20 past the first hour and is halfway through the sixth: four whole ones in between.
        Assert.Equal(new double[] { 11, 12, 13, 14 }, history.Window.Hourly(HealthMetric.Cpu, 48).Select(value => Math.Round(value, 2)));
        Assert.Equal(new double[] { 13, 14 }, history.Window.Hourly(HealthMetric.Cpu, 2).Select(value => Math.Round(value, 2)));
    }

    // ───────────────────────── drives and folders ─────────────────────────

    private List<VolumeNow> Drive(double freeGB) => [new VolumeNow { Drive = "D:", TotalGB = 1000, FreeGB = freeGB, UsedPct = 100 - freeGB / 10 }];

    private VolumeNow Watch(HealthHistory history, double days, Func<double, double> freeAtDay)
    {
        long start = now;
        List<VolumeNow> volumes = [];
        for (double hour = 0; hour <= days * 24; hour++)
        {
            now = start + (long)(hour * Hour) + Minute;
            volumes = Drive(freeAtDay(hour / 24));
            history.AddVolumes(volumes);
            history.FillForecast(volumes);
            history.Flush();
        }
        return volumes[0];
    }

    [Fact]
    public void ADriveThatFillsSteadily_HasADateItIsFull()
    {
        using var store = new HealthStore(DbPath);
        // 4 GB a day, with 3 GB of logs that come and go within every day.
        var volume = Watch(History(store), 7, day => 300 - 4 * day - 3 * Math.Sin(day * 2 * Math.PI));
        Assert.Equal(4, volume.GrowthGBPerDay!.Value, 1);
        Assert.Equal(volume.FreeGB / 4, volume.FullInDays!.Value, 0);

        // The same after a restart, from the file.
        var again = Drive(volume.FreeGB);
        History(store).FillForecast(again);
        Assert.Equal(4, again[0].GrowthGBPerDay!.Value, 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)] // as long as it takes, hours
    public void OneBigCopy_IsAtNoTimeAReasonToSayTheDriveIsFilling(int hours)
    {
        using var store = new HealthStore(DbPath);
        var history = History(store);
        // Two hundred GB on the second day. Then the server is off for a week, and it happens again after that.
        void Week(double free)
        {
            long start = now;
            for (int hour = 0; hour <= 8 * 24; hour++)
            {
                now = start + hour * Hour + Minute;
                double copied = hour < 30 ? 0 : hours == 0 ? 1 : Math.Min(1, (hour - 29.0) / hours);
                var volumes = Drive(free - 200 * copied);
                history.AddVolumes(volumes);
                history.FillForecast(volumes);
                Assert.True(volumes[0].GrowthGBPerDay is null or (> -0.01 and < 0.01), $"{volumes[0].GrowthGBPerDay} GB a day after {hour} hours");
                Assert.Null(volumes[0].FullInDays);
                Assert.Equal(hour >= 95, volumes[0].GrowthGBPerDay != null);
            }
        }
        Week(500);
        now += 7 * Day;
        Week(300);
    }

    [Fact]
    public void BeforeFourDays_HowFastADriveFillsIsNotKnown()
    {
        var volume = Watch(History(null), 3.9, day => 300 - 40 * day);
        Assert.Null(volume.GrowthGBPerDay);
        Assert.Null(volume.FullInDays);
        volume = Watch(History(null), 4, day => 300 - 40 * day);
        Assert.Equal(40, volume.GrowthGBPerDay!.Value, 1);
        Assert.Equal(140 / 40.0, volume.FullInDays!.Value, 1);
    }

    [Fact]
    public void DriveHistory_ComesFromTheFileAndEndsNow()
    {
        using (var store = new HealthStore(DbPath)) Watch(History(store), 30, day => 500 - day);
        using (var store = new HealthStore(DbPath))
        {
            now += 5 * Minute;
            var history = History(store);
            var volumes = Drive(469);
            history.AddVolumes(volumes);
            var chart = Assert.Single(history.VolumeHistory(90));
            Assert.Equal("D:", chart.Now.Drive);
            Assert.Equal(chart.T.Length, chart.FreeGB.Length);
            Assert.InRange(chart.T.Length, 100, 420);
            Assert.Equal(now, chart.T[^1]);
            Assert.Equal(469, chart.FreeGB[^1]);
            Assert.True(chart.T.Zip(chart.T.Skip(1)).All(pair => pair.First < pair.Second));
        }
    }

    [Fact]
    public void Folders_AreComparedWithAboutAWeekAgo()
    {
        using var store = new HealthStore(DbPath);
        var history = History(store);
        void Scan(params (string Name, double GB)[] folders)
        {
            history.SaveFolders(folders.Select(folder => new FolderSize { Name = folder.Name, SizeGB = folder.GB, Files = 10 }).ToList(), now, 12.5, 1);
            history.Flush();
        }

        var report = new StorageReport();
        history.FillFolders(report);
        Assert.Null(report.FoldersAtMs);

        Scan(("Omniscience", 100), ("Stratum", 5));
        now += 3 * Day;
        Scan(("Omniscience", 110), ("Stratum", 5));
        history.FillFolders(report);
        // Three days ago is not "about a week".
        Assert.All(report.Folders, folder => Assert.Null(folder.WeekChangeGB));

        now += 4 * Day;
        Scan(("Omniscience", 130), ("Stratum", 4), ("OmniBlox", 2));
        foreach (var asked in new[] { history, History(store) })
        {
            report = new StorageReport();
            asked.FillFolders(report);
            Assert.Equal(now, report.FoldersAtMs);
            Assert.Equal(12.5, report.FoldersScanSeconds);
            Assert.Equal(1, report.FoldersSkipped);
            Assert.Equal(new[] { "Omniscience", "Stratum", "OmniBlox" }, report.Folders.Select(folder => folder.Name));
            Assert.Equal(new double?[] { 30, -1, 2 }, report.Folders.Select(folder => folder.WeekChangeGB));
        }
    }

    // ───────────────────────── the file ─────────────────────────

    [Theory]
    [InlineData("not a database")]
    [InlineData("cut short")]
    [InlineData("overwritten in the middle")]
    public void ADamagedFile_IsKeptAsideAndANewOneStarted(string damage)
    {
        using (var store = new HealthStore(DbPath)) Run(History(store), Five + 2 * Hour, _ => 30, _ => [Service("KliveAPI", 20)]);
        TestSqlitePools.ClearUnder(folder);
        byte[] bytes = File.ReadAllBytes(DbPath);
        if (damage == "not a database") bytes = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("this is a text file ", 500)));
        else if (damage == "cut short") bytes = bytes[..(bytes.Length / 2)];
        else Array.Fill(bytes, (byte)0xA5, bytes.Length / 3, bytes.Length / 3);
        File.WriteAllBytes(DbPath, bytes);

        using (var store = new HealthStore(DbPath))
        {
            Assert.NotNull(store.SetAside);
            Assert.Equal(bytes, File.ReadAllBytes(store.SetAside!));
            Assert.Contains("damaged-", Path.GetFileName(store.SetAside));
            var history = History(store);
            Run(history, now + 10 * Minute, _ => 70, _ => [Service("KliveAPI", 60)]);
            Assert.Equal(70, history.Read("24h").Avg["cpu"][^1]);
        }
        // And a sound one is left alone.
        using (var store = new HealthStore(DbPath)) Assert.Null(store.SetAside);
    }

    [Fact]
    public void AFileThatBreaksWhileInUse_IsReplacedWithoutLosingWhatWasNotSaved()
    {
        using var store = new HealthStore(DbPath);
        var history = History(store);
        Run(history, Five + 2 * Hour, _ => 30, _ => [Service("KliveAPI", 20)]);
        TestSqlitePools.ClearUnder(folder);
        using (var file = new FileStream(DbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var rubbish = new byte[file.Length];
            Array.Fill(rubbish, (byte)0x5A);
            file.Write(rubbish);
        }
        for (int i = 0; i < 24; i++) { now += 5 * Second; history.Add(Reading(now, 90), [Service("KliveAPI", 85)]); }
        history.Read("1y");
        Assert.NotEmpty(history.ReadErrors);
        history.Flush();
        Assert.Contains("damaged", history.LastError);
        Assert.True(File.Exists(store.SetAside));
        // What could not be read of the old file says nothing about the new one.
        Assert.Empty(history.ReadErrors);
        history.Flush();
        Assert.Null(history.LastError);
        Assert.NotEmpty(store.ReadMetrics(HealthStore.Minutes, 0, long.MaxValue));
        Assert.Equal(85, store.ReadUsage(HealthStore.Usage5, 0, long.MaxValue).Last().Entries.Single(entry => entry.Who.Name == "KliveAPI").Cpu, 0);
    }

    [Theory]
    [InlineData("the second file of SQLite cannot be made")]
    [InlineData("the log of the damaged file is held")]
    public void ANewFileThatCannotBeMadeAtOnce_IsMadeLater(string trouble)
    {
        using var store = new HealthStore(DbPath);
        var history = History(store);
        // The first name in the damaged file is not the first in the new one.
        Run(history, Five + 10 * Minute, _ => 30, _ => [Program("Chrome", 5), Service("KliveAPI", 20)]);
        TestSqlitePools.ClearUnder(folder);
        File.WriteAllBytes(DbPath, Enumerable.Repeat((byte)0x5A, 100_000).ToArray());
        void Minutes(int count) { for (int i = 0; i < count * 12; i++) { now += 5 * Second; history.Add(Reading(now, 90), [Service("KliveAPI", 85)]); } }

        FileStream? held = null;
        if (trouble.Contains("held"))
        {
            File.WriteAllText(DbPath + "-wal", "held");
            held = new FileStream(DbPath + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        else Directory.CreateDirectory(DbPath + "-shm");
        Minutes(2);
        history.Flush();
        output.WriteLine(history.LastError);
        Assert.Contains($"It was kept as {Path.GetFileName(store.SetAside)}, and a new one could not be started yet", history.LastError);

        if (held != null) held.Dispose(); else Directory.Delete(DbPath + "-shm");
        Minutes(6);
        history.Flush();
        Assert.Null(history.LastError);
        Assert.Single(Directory.GetFiles(folder, "*.damaged-*.db"));
        Assert.Equal(9, store.ReadMetrics(HealthStore.Minutes, 0, long.MaxValue).Count());
        store.Dispose();
        using var again = new HealthStore(DbPath);
        Assert.Null(again.SetAside);
        Assert.Equal("KliveAPI", again.ReadUsage(HealthStore.Usage5, 0, long.MaxValue).Last().Entries.Single().Who.Name);
    }

    [Theory]
    [InlineData(5, true, false)]
    [InlineData(8, true, false)]
    [InlineData(14, true, false)]
    [InlineData(10, false, true)] // what a completely full disk says to someone opening the file
    [InlineData(13, false, true)]
    [InlineData(11, false, false)]
    [InlineData(1, false, false)]
    public void AHeldFileAndAFullDisk_AreToldApart(int code, bool held, bool full)
    {
        var error = new Microsoft.Data.Sqlite.SqliteException("", code);
        Assert.Equal((held, full), (HealthStore.IsHeld(error), HealthStore.IsFull(error)));
    }

    /// <summary>Turns the page in the middle of a table into rubbish. Gives back how to undo that.</summary>
    private Action DamageTheMiddleOf(string table)
    {
        long root;
        TestSqlitePools.ClearUnder(folder);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT rootpage FROM sqlite_master WHERE name = '{table}';";
            root = (long)cmd.ExecuteScalar()!;
        }
        // The root lists the pages the rows are in: how many, where in the page each is listed, and there its number.
        const int size = 8192;
        byte[] bytes = File.ReadAllBytes(DbPath);
        var page = bytes.AsSpan((int)(root - 1) * size, size);
        Assert.Equal(5, page[0]);
        int count = page[3] << 8 | page[4], entry = 12 + count / 2 * 2, at = page[entry] << 8 | page[entry + 1];
        int middle = page[at] << 24 | page[at + 1] << 16 | page[at + 2] << 8 | page[at + 3];
        byte[] good = bytes[((middle - 1) * size)..(middle * size)];
        void Put(byte[] what)
        {
            TestSqlitePools.ClearUnder(folder);
            using var file = new FileStream(DbPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            file.Position = (middle - 1) * size;
            file.Write(what);
        }
        Put(Enumerable.Repeat((byte)0xA5, size).ToArray());
        return () => Put(good);
    }

    [Fact]
    public void IncidentsThatCannotBeRead_AreNotTakenForNone()
    {
        using var store = new HealthStore(DbPath);
        var tracker = new IncidentTracker(store, () => now);
        var history = History(store);
        history.IncidentsBetween = tracker.Between;
        using (var file = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            file.Open();
            using var command = file.CreateCommand();
            command.CommandText = "ALTER TABLE incidents RENAME TO gone";
            command.ExecuteNonQuery();
        }
        Assert.True(history.Read("1y").IncidentsUnread);
        string error = Assert.Single(history.ReadErrors);
        Assert.StartsWith("The list of what went wrong could not be read: SQLite Error", error);
        Assert.NotNull(tracker.LastDays(30, 500).Unread);
        // Saving goes well all the time, and a shorter range that can be read does not make it unsaid.
        history.Flush();
        history.NoteRead(HealthHistory.WhatWentWrong, "1h", null);
        Assert.Equal((null, error), (history.LastError, Assert.Single(history.ReadErrors)));
        history.NoteRead(HealthHistory.WhatWentWrong, "1y", null);
        Assert.Empty(history.ReadErrors);
        // For the log it is said once, however often it is met and although it can be read by now.
        Assert.Equal([error], history.TakeNewReadErrors());
        Assert.Empty(history.TakeNewReadErrors());
        // A list nobody asks for again does not keep the next one from being logged.
        foreach (string days in new[] { "730", "30", "30" }) history.NoteRead(HealthHistory.WhatWentWrong, days, "gone");
        Assert.Single(history.TakeNewReadErrors());
        history.NoteRead(HealthHistory.WhatWentWrong, "30", "gone");
        Assert.Empty(history.TakeNewReadErrors());
        history.NoteRead(HealthHistory.WhatWentWrong, "7", "gone");
        Assert.Single(history.TakeNewReadErrors());
    }

    [Theory]
    [InlineData(HealthStore.Hours, "The figures of each hour")]
    [InlineData(HealthStore.UsageHours, "Who used the server in each hour")]
    public void ADamagedSpotThatOnlyReadingMeets_IsReportedAndLeavesTheLastTwoWeeks(string table, string what)
    {
        using var store = new HealthStore(DbPath);
        FillAYear(store, now, 200);
        var history = History(store);
        int[] Known() => history.Read("1y") is var year && table == HealthStore.Hours
            ? Enumerable.Range(0, 365).Where(i => year.Avg["cpu"][i] != null).ToArray()
            : Enumerable.Range(0, 365).Where(i => year.Usage.Series[0].CpuPct[i] != null).ToArray();
        void MinuteLater() { Run(history, now + Minute, _ => 60, _ => [Service("Service1", 20)]); history.Flush(); }
        MinuteLater();
        Assert.Equal(201, Known().Length);
        Assert.Empty(history.ReadErrors);

        var repair = DamageTheMiddleOf(table);
        MinuteLater();
        var known = Known();
        output.WriteLine($"{known.Length} days, {string.Join(" ", history.ReadErrors)}");
        Assert.InRange(known.Length, 80, 140);
        Assert.Equal(Enumerable.Range(351, 14), known.TakeLast(14));
        // Neither a good save nor a shorter range that can be read makes it unsaid.
        MinuteLater();
        history.Read("30d");
        Assert.Null(history.LastError);
        Assert.Equal($"{what} could not be read: SQLite Error 11: 'database disk image is malformed'.", Assert.Single(history.ReadErrors));

        repair();
        MinuteLater();
        Assert.Equal(201, Known().Length);
        Assert.Empty(history.ReadErrors);
    }

    [Fact]
    public void WhenTheFileCannotBeOpenedAtFirst_ItIsTriedAgain()
    {
        // Something stands where SQLite puts its second file, and is gone a moment later.
        string inTheWay = Directory.CreateDirectory(DbPath + "-shm").FullName;
        _ = Task.Run(async () => { await Task.Delay(50); Directory.Delete(inTheWay); });
        using (var store = new HealthStore(DbPath)) Run(History(store), Five + 2 * Minute, _ => 30);

        // Nobody waits for it once the service stops.
        TestSqlitePools.ClearUnder(folder);
        Directory.CreateDirectory(inTheWay);
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        Assert.Throws<OperationCanceledException>(() => new HealthStore(DbPath, stopping.Token));
    }

    [Fact]
    public void AFileThatCouldOnlyBeReadAtFirst_IsWrittenOnceItCanBe()
    {
        using (var store = new HealthStore(DbPath)) Run(History(store), Five + 2 * Minute, _ => 30);
        TestSqlitePools.ClearUnder(folder);
        var backup = new FileStream(DbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using (var store = new HealthStore(DbPath))
        {
            var history = History(store);
            backup.Dispose();
            for (int i = 0; i < 24; i++) { now += 5 * Second; history.Add(Reading(now, 70), []); }
            history.Flush();
            Assert.Contains("readonly", history.LastError);
            history.Flush();
            Assert.Null(history.LastError);
            Assert.Equal(4, store.ReadMetrics(HealthStore.Minutes, 0, long.MaxValue).Count());
        }
    }

    [Fact]
    public void AFileWithOtherColumns_IsKeptAsideAndANewOneStarted()
    {
        using (var store = new HealthStore(DbPath)) Run(History(store), Five + 2 * Minute, _ => 30);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE incidents RENAME COLUMN told TO notified; ALTER TABLE incidents DROP COLUMN worst;";
            cmd.ExecuteNonQuery();
        }
        using (var store = new HealthStore(DbPath))
        {
            Assert.True(File.Exists(store.SetAside));
            store.SaveSoon(new IncidentRow { Incident = new Incident { Id = 1, Kind = "cpu", StartedMs = Five } });
            store.Write(_ => { });
            Assert.Equal(1, store.LastIncidentId());
        }
    }

    [Theory]
    [InlineData(6.5, 4.25)]
    [InlineData(double.NaN, double.NaN)]
    public void AnIncident_ComesBackFromTheFileAsItWentIn(double value, double told)
    {
        static List<IncidentCause> Causes(double pct) =>
        [
            new() { Key = "service:OmniscienceV3", Name = "OmniscienceV3", Kind = ConsumerKind.Service, Pct = pct, Activity = "enrich job: \"embeddings\"" },
            new() { Key = "program:brave", Name = "Brave", Kind = ConsumerKind.Program, Pct = 12 },
        ];
        var row = new IncidentRow
        {
            Incident = new Incident
            {
                Id = 7, Kind = "disk-space", Subject = "C:", Severity = HealthTone.Crit, Title = "C: is almost full", Detail = "There is 4.3 GB left – 0.9% of it.", Advice = "Delete something.",
                StartedMs = Five, EndedMs = Five + Hour, Peak = value, Unit = "GB free", Causes = Causes(value), Notified = true,
            },
            SeenMs = Five + 50 * Minute, Past = true, Times = 3, Told = 2, ToldMs = Five + Minute, ToldValue = told,
            Worst = new IncidentAccount("C: is full", HealthTone.Crit, "There is nothing left.", null, Causes(value)),
        };
        using (var store = new HealthStore(DbPath))
        {
            store.SaveSoon(row);
            store.SaveSoon(new IncidentRow { Incident = new Incident { Id = 8, Kind = "cpu", StartedMs = Five }, SeenMs = Five });
            store.Write(_ => { });
        }
        using (var store = new HealthStore(DbPath))
        {
            // The figures of the incident itself are null when not known, those of a cause stay what they were.
            if (double.IsNaN(value)) { row.Incident.Peak = null; row.ToldValue = null; }
            static string Text(IncidentRow of) => Newtonsoft.Json.JsonConvert.SerializeObject(of);
            Assert.Equal(Text(row), Text(store.ReadIncident(7)!));
            Assert.Equal(Text(row), Text(store.ReadIncidents(Five, Five + Day, 10).Single(found => found.Incident.Id == 7)));

            var bare = store.ReadIncident(8)!;
            Assert.Equal((0, null, null, null), (bare.Told, bare.ToldMs, bare.ToldValue, bare.Worst));
            Assert.Equal((false, null, null), (bare.Incident.Notified, bare.Incident.EndedMs, bare.Incident.Peak));
        }
    }

    [Fact]
    public void AMetricAddedLater_IsNotKnownInOlderRows()
    {
        using (var store = new HealthStore(DbPath))
        {
            float[] before = Enumerable.Range(1, HealthMetrics.Count - 1).Select(i => (float)i).ToArray();
            store.Write(writer =>
            {
                writer.Metrics(HealthStore.Minutes, new MetricRow { Ts = Five, Seconds = 60, Avg = before, Peak = before });
                writer.Metrics(HealthStore.Hours, new MetricRow { Ts = Five - Hour, Seconds = 3600, Avg = before, Peak = before });
            });
            var row = Assert.Single(store.ReadMetrics(HealthStore.Minutes, 0, long.MaxValue));
            Assert.Equal([.. before, float.NaN], row.Avg);
            Assert.Equal([.. before, float.NaN], row.Peak);
        }

        // In one hour with minutes that have it, only those count.
        using (var store = new HealthStore(DbPath))
        {
            now = Five + Minute;
            var history = History(store);
            Run(history, Five + 61 * Minute, _ => 1, more: [(HealthMetric.MachineTemperatureC, 50)]);
            history.Flush();
            var hour = store.ReadMetrics(HealthStore.Hours, Five, Five + Hour).Single();
            Assert.Equal(50, hour.Avg[(int)HealthMetric.MachineTemperatureC]);
            Assert.Equal((float)HealthMetric.TemperatureC + 1, hour.Avg[(int)HealthMetric.TemperatureC]);
            var month = history.Read("30d");
            Assert.Equal(50, month.Peak["machineTemperatureC"][^1]);
            Assert.Equal(1, month.Avg["cpu"][^1]);
        }
    }

    [Fact]
    public void WhatIsTooOld_GoesInSlices()
    {
        using var store = new HealthStore(DbPath);
        store.Write(writer =>
        {
            for (long ts = Five - 16 * Day; ts < Five; ts += 10 * Minute)
                writer.Metrics(HealthStore.Minutes, new MetricRow { Ts = ts, Seconds = 60, Avg = [1], Peak = [1] });
            writer.Metrics(HealthStore.Hours, new MetricRow { Ts = Five - 700 * Day, Seconds = 3600, Avg = [1], Peak = [1] });
        });
        store.Prune(Five);
        long oldest = store.ReadMetrics(HealthStore.Minutes, 0, Five).First().Ts;
        Assert.InRange(oldest, Five - 16 * Day + Hour, Five - 15 * Day);
        for (int i = 0; i < 10; i++) store.Prune(Five);
        Assert.Equal(Five - 14 * Day, store.ReadMetrics(HealthStore.Minutes, 0, Five).First().Ts);
        Assert.Single(store.ReadMetrics(HealthStore.Hours, 0, Five));
    }

    // ───────────────────────── speed ─────────────────────────

    [Fact]
    public async Task ReadingWhileReadingsComeInAndAreSaved_NeitherFailsNorShowsHalfAMinute()
    {
        using var store = new HealthStore(DbPath);
        var history = History(store);
        long at = Five;
        now = at;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var faults = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int reads = 0;
        var adding = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                for (int i = 0; i < 12; i++)
                {
                    at += 5 * Second;
                    Volatile.Write(ref now, at);
                    history.Add(Reading(at, 50), [Service("KliveAPI", 30), Program("Chrome", 10)]);
                }
                Thread.Sleep(1);
            }
        });
        var saving = Task.Run(() => { while (!stop.IsCancellationRequested) { history.Flush(); if (history.LastError is { } error) faults.Enqueue(error); } });
        var reading = Enumerable.Range(0, 4).Select(n => Task.Run(() =>
        {
            string[] ranges = ["1h", "6h", "24h", "7d"];
            while (!stop.IsCancellationRequested)
            {
                var report = history.Read(ranges[Interlocked.Increment(ref reads) % 4]);
                var cpu = report.Avg["cpu"];
                int first = Array.FindIndex(cpu, value => value != null);
                if (first < 0) continue;
                for (int i = first; i < cpu.Length - 1; i++) if (cpu[i] != 50) faults.Enqueue($"{report.Range} step {i} of {cpu.Length}: {cpu[i]?.ToString() ?? "nothing"}");
                foreach (var series in report.Usage.Series.Where(series => series.Name == "KliveAPI"))
                    foreach (var value in series.CpuPct) if (value is { } v && Math.Abs(v - 30) > 0.1) faults.Enqueue($"{report.Range} usage {v}");
            }
        })).ToArray();
        await Task.WhenAll([adding, saving, .. reading]);
        output.WriteLine($"{reads} reads while {(at - Five) / Minute} minutes went in");
        Assert.True(faults.IsEmpty, string.Join("\n", faults.Take(5)));
        Assert.True(reads > 20);
    }

    /// <summary>Two weeks of minutes and a year of hours, as large as the file gets in its first year.</summary>
    [Fact]
    public void AYearOfHistory_ReadsQuickly()
    {
        using var store = new HealthStore(DbPath);
        FillAYear(store, now, 365);
        var history = History(store);
        history.NoteStart(now - 40 * Day);
        for (int i = 0; i < 40; i++) { now += 5 * Second; history.Add(Reading(now, 55), [Service("Service1", 20)]); }
        var clock = Stopwatch.StartNew();
        history.Flush();
        output.WriteLine($"file {store.FileBytes / 1048576.0:0.0} MB, save {clock.Elapsed.TotalMilliseconds:0.0} ms");
        foreach (string range in new[] { "1h", "6h", "24h", "7d", "30d", "1y" })
        {
            clock.Restart();
            var report = history.Read(range);
            double first = clock.Elapsed.TotalMilliseconds;
            now += 2 * Minute;
            clock.Restart();
            history.Read(range);
            double second = clock.Elapsed.TotalMilliseconds;
            now -= 2 * Minute;
            output.WriteLine($"{range}: {first:0.0} ms, then {second:0.0} ms, {Nulls(report.Avg["cpu"])} empty of {report.T.Length}, {report.Usage.Totals.Count} users");
            Assert.True(second < 2000, $"{range} took {second:0} ms");
            Assert.True(report.Usage.Series.Count == 11, range);
        }
    }

    internal static void FillAYear(HealthStore store, long now, int days)
    {
        var random = new Random(3);
        var who = Enumerable.Range(0, 28).Select(i => store.Names.Get("service:Service" + i, "Service" + i, ConsumerKind.Service))
            .Concat(Enumerable.Range(0, 60).Select(i => store.Names.Get("program:program" + i, "Program" + i, ConsumerKind.Program))).ToArray();
        MetricRow Row(long ts, double seconds)
        {
            var row = new MetricRow { Ts = ts, Seconds = seconds, Avg = new float[HealthMetrics.Count], Peak = new float[HealthMetrics.Count] };
            for (int i = 0; i < row.Avg.Length; i++) { row.Avg[i] = (float)(random.NextDouble() * 60); row.Peak[i] = row.Avg[i] + 20; }
            row.Avg[0] = 60;
            return row;
        }
        UsageBlock Block(long ts, double seconds) => new()
        {
            Ts = ts, Seconds = seconds,
            // Every service, and all but ten of the programs.
            Entries = who.Where((_, i) => i < 28 || (i + ts / Hour) % 6 != 0).Select(one => new UsageEntry { Who = one, Cpu = (float)(random.NextDouble() * 3), CpuPeak = 5, Memory = 100, MemoryPeak = 120, Alloc = 1, Io = float.NaN }).ToArray(),
        };
        store.Write(writer =>
        {
            for (long ts = Floor(now - days * Day, Hour); ts < Floor(now, Hour); ts += Hour)
            {
                writer.Metrics(HealthStore.Hours, Row(ts, 3600));
                writer.Usage(HealthStore.UsageHours, Block(ts, 3600));
            }
            for (long ts = Floor(now - 14 * Day, Minute); ts < now; ts += Minute) writer.Metrics(HealthStore.Minutes, Row(ts, 60));
            for (long ts = Floor(now - 14 * Day, 5 * Minute); ts < Floor(now, 5 * Minute); ts += 5 * Minute) writer.Usage(HealthStore.Usage5, Block(ts, 300));
        });
    }

    private static long Floor(long value, long step) => value - value % step;
}
