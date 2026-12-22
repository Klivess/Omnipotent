using System.Net;
using Updater = Omnipotent.Services.OmniUpdater.OmniUpdater;

namespace Omnipotent.Tests.AuditFixes.OmniUpdaterService;

public class OmniUpdaterTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Sha = new('a', 40);

    private static TimeSpan? Wait(HttpStatusCode status, string body = "", params (string Name, string Value)[] headers)
    {
        using var response = new HttpResponseMessage(status);
        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
        return Updater.RateLimitWait(status, response.Headers, body, Now);
    }

    [Theory]
    [InlineData(15, false, 90)] // the stored old default stays under 60 requests an hour
    [InlineData(300, false, 300)]
    [InlineData(15, true, 15)]
    [InlineData(1, true, 5)]
    [InlineData(99999, true, 3600)]
    public void PollInterval_StaysInsideGitHubsLimit(int configured, bool hasToken, int expected) =>
        Assert.Equal(expected, Updater.EffectivePollSeconds(configured, hasToken));

    [Fact]
    public void RateLimit_WaitsUntilTheResetGitHubNames()
    {
        string reset = new DateTimeOffset(Now.AddMinutes(40)).ToUnixTimeSeconds().ToString();
        TimeSpan? wait = Wait(HttpStatusCode.Forbidden, "", ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", reset));
        Assert.Equal(TimeSpan.FromMinutes(40) + TimeSpan.FromSeconds(5), wait);
    }

    [Fact]
    public void RateLimit_HonoursRetryAfterAndBoundsBadValues()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), Wait(HttpStatusCode.TooManyRequests, "", ("Retry-After", "120")));
        Assert.Equal(TimeSpan.FromMinutes(3), Wait(HttpStatusCode.Forbidden, "", ("Retry-After", Now.AddMinutes(3).ToString("R"))));
        Assert.Equal(TimeSpan.FromMinutes(1), Wait(HttpStatusCode.Forbidden, "You have exceeded a secondary rate limit"));
        Assert.Equal(TimeSpan.FromSeconds(3900), Wait(HttpStatusCode.Forbidden, "", ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "9223372036854775")));
        Assert.Equal(TimeSpan.FromSeconds(5), Wait(HttpStatusCode.Forbidden, "", ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "1")));
    }

    [Fact]
    public void OtherRefusals_AreNotRateLimits()
    {
        Assert.Null(Wait(HttpStatusCode.Forbidden, "Resource not accessible", ("X-RateLimit-Remaining", "42")));
        Assert.Null(Wait(HttpStatusCode.InternalServerError));
        Assert.Null(Wait(HttpStatusCode.OK, "", ("X-RateLimit-Remaining", "0")));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "ahead", true)]
    [InlineData(HttpStatusCode.OK, "behind", false)]
    [InlineData(HttpStatusCode.OK, "diverged", false)]
    [InlineData(HttpStatusCode.NotFound, "", false)]
    [InlineData(HttpStatusCode.Forbidden, "", null)] // unknown: neither deployed nor held
    [InlineData(HttpStatusCode.BadGateway, "", null)]
    public void OnlyACommitThatAddsToOursIsADescendant(HttpStatusCode code, string status, bool? expected) =>
        Assert.Equal(expected, Updater.ReadComparison(code, $"{{\"status\":\"{status}\"}}"));

    private static string Commit(string sha, bool verified, string committer) =>
        $"{{\"sha\":\"{sha}\",\"html_url\":\"https://github.com/x\",\"committer\":{committer},\"commit\":{{\"message\":\"m\","
        + $"\"author\":{{\"name\":\"n\"}},\"verification\":{{\"verified\":{(verified ? "true" : "false")}}}}}}}";

    [Fact]
    public void SignatureCountsOnlyWhenVerifiedForTheOwner()
    {
        Assert.True(Updater.IsSignedBy(Updater.ParseCommit(Commit(Sha, true, """{"login":"klivess"}""")), "Klivess"));
        Assert.False(Updater.IsSignedBy(Updater.ParseCommit(Commit(Sha, false, """{"login":"Klivess"}""")), "Klivess"));
        Assert.False(Updater.IsSignedBy(Updater.ParseCommit(Commit(Sha, true, """{"login":"web-flow"}""")), "Klivess"));
        Assert.False(Updater.IsSignedBy(Updater.ParseCommit(Commit(Sha, true, "null")), "Klivess"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc1234")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa&dir")]
    public void AnswerWithoutAProperSha_IsRefused(string sha) =>
        Assert.Throws<InvalidDataException>(() => Updater.ParseCommit(Commit(sha, true, "null")));
}
