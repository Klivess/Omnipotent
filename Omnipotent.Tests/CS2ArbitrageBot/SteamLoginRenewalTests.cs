using Omnipotent.Services.CS2ArbitrageBot.Steam;
using SteamKit2;
using System.Text;

namespace Omnipotent.Tests.CS2ArbitrageBot;

/// <summary>One approval has to last: the login is renewed before it runs out, and Klives is asked only when Steam has really said no.</summary>
public class SteamLoginRenewalTests
{
    private static readonly DateTime T0 = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    private static string Token(DateTime issued, DateTime ends)
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        long At(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();
        return $"{Part("{\"typ\":\"JWT\"}")}.{Part($"{{\"iss\":\"steam\",\"sub\":\"76561190000000000\",\"iat\":{At(issued)},\"exp\":{At(ends)}}}")}.c2ln";
    }

    /// <summary>A day's session issued at T0, from a login approved for 200 days.</summary>
    private static readonly string Access = Token(T0, T0.AddHours(24));
    private static readonly string Refresh = Token(T0, T0.AddDays(200));

    private static SteamAuthStep Step(DateTime now, string? access = null, string? refresh = null, bool notAccepted = false, bool refused = false, DateTime unreachable = default) =>
        SteamLoginRenewal.NextStep(access ?? Access, refresh ?? Refresh, notAccepted, refused, unreachable, now);

    [Fact]
    public void ATokensDatesAreRead()
    {
        Assert.Equal((T0, T0.AddHours(24)), SteamLoginRenewal.TokenTimes(Access));
        Assert.Equal((null, null), SteamLoginRenewal.TokenTimes("not-a-token"));
        Assert.Equal((null, null), SteamLoginRenewal.TokenTimes(null));
    }

    [Fact]
    public void TheSessionIsRenewedInTheLastThirdOfItsLifeNotAfterItEnds()
    {
        Assert.Equal(SteamAuthStep.UseCurrent, Step(T0.AddHours(15)));
        Assert.Equal(SteamAuthStep.Renew, Step(T0.AddHours(17)));
        Assert.Equal(SteamAuthStep.Renew, Step(T0.AddDays(3))); // the server was off for days: the approval still stands
    }

    [Fact]
    public void ARefusalOrAnOutageWhileTheSessionStillWorksAsksForNothing()
    {
        DateTime late = T0.AddHours(17);
        Assert.Equal(SteamAuthStep.UseCurrent, Step(late, refused: true));
        Assert.Equal(SteamAuthStep.UseCurrent, Step(late, unreachable: late.AddMinutes(-1)));
    }

    [Fact]
    public void KlivesIsAskedOnlyWhenTheLoginItselfIsNoGood()
    {
        DateTime over = T0.AddHours(25);
        Assert.Equal(SteamAuthStep.NeedsApproval, Step(over, refused: true));
        Assert.Equal(SteamAuthStep.NeedsApproval, Step(T0.AddDays(201)));
        Assert.Equal(SteamAuthStep.NeedsApproval, Step(T0, refresh: ""));
        // Steam down is not a refusal: it is tried again every few minutes, never put to Klives.
        Assert.Equal(SteamAuthStep.WaitForSteam, Step(over, unreachable: over.AddMinutes(-1)));
        Assert.Equal(SteamAuthStep.Renew, Step(over, unreachable: over.AddMinutes(-6)));
    }

    [Fact]
    public void ASessionSteamSignedOutEarlyIsRenewedAtOnce() =>
        Assert.Equal(SteamAuthStep.Renew, Step(T0.AddHours(1), notAccepted: true));

    [Theory]
    [InlineData(EResult.AccessDenied, true)]
    [InlineData(EResult.Expired, true)]
    [InlineData(EResult.Revoked, true)]
    [InlineData(EResult.InvalidPassword, true)]
    [InlineData(EResult.ServiceUnavailable, false)]
    [InlineData(EResult.TryAnotherCM, false)]
    [InlineData(EResult.RateLimitExceeded, false)]
    [InlineData(EResult.Timeout, false)]
    [InlineData(EResult.NoConnection, false)]
    public void OnlyARealNoCountsAsARefusal(EResult answer, bool refusal) => Assert.Equal(refusal, SteamLoginRenewal.IsRefusal(answer));

    /// <summary>
    /// Against the real Steam: the renewal gets as far as signing in, and a made-up login comes back as refused at that
    /// step. Before the fix the bot asked without signing in and was refused whatever it sent.
    /// </summary>
    [CS2LiveFact]
    public async Task ARenewalSignsInToSteamFirst()
    {
        var result = await SteamLoginRenewal.RenewAsync("omnitest" + Guid.NewGuid().ToString("N")[..16], 76561190000000000, Token(DateTime.UtcNow, DateTime.UtcNow.AddDays(200)));
        Assert.True(result.Outcome == SteamRenewalOutcome.Refused, $"{result.Outcome}: {result.Detail}");
        Assert.StartsWith("sign-in:", result.Detail);
    }
}
