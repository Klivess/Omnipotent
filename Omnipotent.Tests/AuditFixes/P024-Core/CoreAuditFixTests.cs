using Omnipotent.Data_Handling;
using Omnipotent.Profiles.Credentials;
using Omnipotent.Services.KliveAPI.Caching;
using System.Reflection;

namespace Omnipotent.Tests.AuditFixes.P024_Core;

public sealed class CoreAuditFixTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "p024-core-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    private static readonly DateTime Now = new(2026, 12, 12, 18, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Jan 5 09:00")]
    [InlineData("01/05 09:00")]
    [InlineData("1/5 9:00")]
    [InlineData("5 January 09:00")]
    [InlineData("Jan 5, 9:00 AM")]
    [InlineData("Jan 5 at 9am")]
    public void DatedInstantWithNoYear_PastThisYear_MovesToNextYear(string text)
    {
        Assert.True(TemporalParse.TryParseFutureInstant(text, Now, out var due));
        Assert.Equal(new DateTime(2027, 1, 5, 9, 0, 0, DateTimeKind.Utc), due);
    }

    [Fact]
    public void DatedInstantWithNoYear_LaterThisYear_StaysThisYear()
    {
        Assert.True(TemporalParse.TryParseFutureInstant("Dec 20 09:00", Now, out var due));
        Assert.Equal(new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc), due);
    }

    [Fact]
    public void DatedInstantWithNoYear_DateOnly_IsMidnightOfNextOccurrence()
    {
        Assert.True(TemporalParse.TryParseFutureInstant("Jan 5", Now, out var due));
        Assert.Equal(new DateTime(2027, 1, 5, 0, 0, 0, DateTimeKind.Utc), due);
    }

    [Fact]
    public void LeapDayWithNoYear_GoesToTheNextLeapYear()
    {
        Assert.True(TemporalParse.TryParseFutureInstant("Feb 29 12:00", Now, out var due));
        Assert.Equal(new DateTime(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc), due);
    }

    [Theory]
    [InlineData("Jan 45 09:00")]
    [InlineData("13/40")]
    public void ImpossibleMonthDay_IsRejectedNotGuessed(string text)
    {
        Assert.False(TemporalParse.TryParseFutureInstant(text, Now, out _));
    }

    [Fact]
    public void BareTimeOfDay_StillRollsOneDay()
    {
        Assert.True(TemporalParse.TryParseFutureInstant("09:00", Now, out var due));
        Assert.Equal(new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc), due);
    }

    // Now is 12 December 2026, 18:00 UTC (see above).
    [Theory]
    [InlineData("09:00-05:00", "2026-12-13T14:00:00")]
    [InlineData("09:00 -05:00", "2026-12-13T14:00:00")]
    [InlineData("09:00 -0500", "2026-12-13T14:00:00")]
    [InlineData("09:00-05", "2026-12-13T14:00:00")]
    [InlineData("9pm -05:00", "2026-12-13T02:00:00")]
    [InlineData("09:00+01:00", "2026-12-13T08:00:00")]
    [InlineData("09:00Z", "2026-12-13T09:00:00")]
    public void BareTimeWithUtcOffset_IsNotReadAsADate(string text, string expectedUtc)
        => AssertFuture(text, Now, expectedUtc);

    [Theory]
    [InlineData("Jan 5 9:30pm", "2027-01-05T21:30:00")]
    [InlineData("Jan 5 9:30 pm", "2027-01-05T21:30:00")]
    [InlineData("01/05 9:30pm", "2027-01-05T21:30:00")]
    [InlineData("09:00 Jan 5", "2027-01-05T09:00:00")]
    [InlineData("09:00, Jan 5", "2027-01-05T09:00:00")]
    [InlineData("09:00 5 January", "2027-01-05T09:00:00")]
    [InlineData("09:00 01/05", "2027-01-05T09:00:00")]
    [InlineData("9pm Jan 5", "2027-01-05T21:00:00")]
    [InlineData("9:30pm Jan 5", "2027-01-05T21:30:00")]
    [InlineData("Jan 5 09:00-05:00", "2027-01-05T14:00:00")]
    [InlineData("Jan 5 09:00 -0500", "2027-01-05T14:00:00")]
    [InlineData("Jan 5 9pm -05:00", "2027-01-06T02:00:00")]
    [InlineData("09:00+01:00 Jan 5", "2027-01-05T08:00:00")]
    [InlineData("Jan 5 09:00Z", "2027-01-05T09:00:00")]
    [InlineData("Jan 5 09:00 UTC", "2027-01-05T09:00:00")]
    public void MonthDayWithNoYear_ReadsEveryOrdinaryTimeForm(string text, string expectedUtc)
        => AssertFuture(text, Now, expectedUtc);

    [Fact]
    public void MonthDayWithUtcOffset_AcrossNewYear_IsNotAYearLate()
        => AssertFuture("Dec 31 23:00-05:00", new DateTime(2027, 1, 1, 2, 0, 0, DateTimeKind.Utc), "2027-01-01T04:00:00");

    [Theory]
    [InlineData("Jan 5 09:00-15:00")]
    [InlineData("Jan 5 09:00-05:75")]
    public void MonthDayWithImpossibleUtcOffset_IsRejected(string text)
        => Assert.False(TemporalParse.TryParseFutureInstant(text, Now, out _));

    [Theory]
    [InlineData("2027-01-05 09:00-05:00", "2027-01-05T14:00:00")]
    [InlineData("2026-01-05T09:00:00-05:00", "2026-01-05T14:00:00")]
    public void ExplicitlyDatedInstantWithUtcOffset_IsUnchanged(string text, string expectedUtc)
        => AssertFuture(text, Now, expectedUtc);

    private static void AssertFuture(string text, DateTime now, string expectedUtc)
    {
        Assert.True(TemporalParse.TryParseFutureInstant(text, now, out var due), text);
        Assert.Equal(expectedUtc, due.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(DateTimeKind.Utc, due.Kind);
    }

    [Theory]
    [InlineData("99999999999d")]
    [InlineData("in 9000000d")]
    [InlineData("99999999999999999999999h")]
    public void HugeDurations_AreRejectedNotThrown(string text)
    {
        Assert.False(TemporalParse.TryParseFutureInstant(text, Now, out _));
        Assert.False(TemporalParse.TryParsePastInstant(text, Now, out _));
    }

    [Fact]
    public void Durations_StillParseExactly()
    {
        Assert.True(TemporalParse.TryParseDuration("1d 6h 5m 3s", out var span));
        Assert.Equal(new TimeSpan(1, 6, 5, 3), span);
    }

    [Fact]
    public void RandomDigits_IncludeNine()
    {
        string digits = RandomGeneration.GenerateRandomLengthOfNumbers(2000);
        Assert.Equal(2000, digits.Length);
        Assert.Contains('9', digits);
        Assert.All(digits, c => Assert.InRange(c, '0', '9'));
    }

    [Fact]
    public void StaleLookups_SurviveARestart()
    {
        Directory.CreateDirectory(dir);
        string key = Path.Combine(dir, "lookup.key"), check = Path.Combine(dir, "lookup.check");
        new ProfileCredentials(key, () => true, _ => { }).VerifyKeyCheck(check);

        File.Delete(key);
        var regenerated = new ProfileCredentials(key, () => true, _ => { });
        regenerated.VerifyKeyCheck(check);
        Assert.True(regenerated.LookupsStale);

        // Restart before every profile signed in again: the check now matches the new key, but
        // old-key lookups are still on disk, so the PBKDF2 fallback must stay on.
        var restarted = new ProfileCredentials(key, () => true, _ => { });
        restarted.VerifyKeyCheck(check);
        Assert.True(restarted.LookupsStale);

        // With no lookups left at all, nothing stale remains.
        var empty = new ProfileCredentials(key, () => false, _ => { });
        empty.VerifyKeyCheck(check);
        Assert.False(empty.LookupsStale);
        var after = new ProfileCredentials(key, () => true, _ => { });
        after.VerifyKeyCheck(check);
        Assert.False(after.LookupsStale);
    }

    [Fact]
    public void PermanentIOErrors_AreNotRetried()
    {
        Assert.True(DataUtil.IsPermanentIOFailure(new FileNotFoundException()));
        Assert.True(DataUtil.IsPermanentIOFailure(new DirectoryNotFoundException()));
        Assert.True(DataUtil.IsPermanentIOFailure(new IOException("disk full", unchecked((int)0x80070070))));
        Assert.False(DataUtil.IsPermanentIOFailure(new IOException("sharing violation", unchecked((int)0x80070020))));
    }

    [Fact]
    public async Task ShellOutput_IsBoundedButKeepsHeadAndTail()
    {
        if (!OperatingSystem.IsWindows()) return;
        // ~1.1M characters of output; only a bounded head and tail may be held.
        var result = await HostShell.RunPowerShellAsync(
            "Write-Output 'FIRST-LINE'; 1..50000 | ForEach-Object { 'x' * 20 }; Write-Output 'LAST-LINE'",
            TimeSpan.FromSeconds(120));
        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("FIRST-LINE", result.Stdout);
        Assert.Contains("LAST-LINE", result.Stdout);
        Assert.Contains("characters of output dropped", result.Stdout);
        Assert.True(result.Stdout.Length < 200_000, $"stdout held {result.Stdout.Length} chars");
    }

    [Theory]
    [InlineData("write")]
    [InlineData("writeBytes")]
    [InlineData("append")]
    [InlineData("serialise")]
    [InlineData("deleteFile")]
    [InlineData("deleteDirectory")]
    public async Task DataUtilWrite_MarksTheCallersResponseFillAsWritten(string operation)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "state.json");
        var files = new DataUtil();
        // Started before the scope opens and off the test's context, as the live service is:
        // its queue loop never sees the caller's fill scope.
        await Task.Run(() => typeof(DataUtil)
            .GetMethod("ServiceMain", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(files, null));
        var stop = (CancellationTokenSource)typeof(DataUtil)
            .GetField("cancellationToken", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(files)!;
        var scope = CacheDeps.OpenScope();
        try
        {
            await files.CreateDirectory(dir);
            Assert.False(scope.WroteDuringFill);

            await (operation switch
            {
                "write" => files.WriteToFile(path, "a"),
                "writeBytes" => files.WriteBytesToFile(path, new byte[] { 1 }),
                "append" => files.AppendContentToFile(path, "a"),
                "serialise" => files.SerialiseObjectToFile(path, new { A = 1 }),
                "deleteFile" => files.DeleteFile(path),
                _ => files.DeleteDirectory(Path.Combine(dir, "sub")),
            });

            Assert.True(scope.WroteDuringFill);
        }
        finally
        {
            CacheDeps.Seal(scope);
            stop.Cancel();
        }
    }
}
