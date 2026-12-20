using Omnipotent.Data_Handling;
using Omnipotent.Profiles.Credentials;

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
}
