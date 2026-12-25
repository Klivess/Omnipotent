using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Klives_Management.General_Analytics;
using System.Net;

namespace Omnipotent.Tests.ServiceManager;

/// <summary>How far the running build is from master, as the admin page shows it.</summary>
public class MasterComparisonTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private const string Commit = "9bab214b00000000000000000000000000000000";

    /// <summary>GitHub, giving one answer after the other and counting what it was asked.</summary>
    private sealed class FakeGitHub(params Func<HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        public readonly List<string> Asked = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(answers[Math.Min(Asked.Count, answers.Length) - 1]());
        }
    }

    private static Func<HttpResponseMessage> Counts(int aheadBy, int behindBy) => () => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""{"status":"ahead","ahead_by":{{aheadBy}},"behind_by":{{behindBy}},"total_commits":{{aheadBy}},"commits":[]}"""),
    };

    private static Func<HttpResponseMessage> Refusal(HttpStatusCode code, string body = "", params (string Name, string Value)[] headers) => () =>
    {
        var response = new HttpResponseMessage(code) { Content = new StringContent(body) };
        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    };

    [Theory]
    [InlineData(11, 0)] // pushed since this build
    [InlineData(0, 0)]
    [InlineData(0, 2)]  // built from commits not pushed yet
    [InlineData(3, 1)]
    public async Task What_master_is_ahead_by_is_what_the_build_is_behind_by(int aheadBy, int behindBy)
    {
        var gitHub = new FakeGitHub(Counts(aheadBy, behindBy));
        var comparison = new MasterComparison(Commit, gitHub);
        Assert.Null(comparison.Latest);

        await comparison.RefreshIfOld(Now);

        var latest = comparison.Latest!;
        Assert.Equal((aheadBy, behindBy), (latest.Behind, latest.Ahead));
        Assert.True(latest.CommitOnGitHub);
        Assert.Equal(Now, latest.CheckedUtc);
        Assert.Null(latest.Error);
        Assert.Equal($"https://github.com/Klivess/Omnipotent/compare/{Commit}...master", latest.Url);
        Assert.Equal($"https://api.github.com/repos/Klivess/Omnipotent/compare/{Commit}...master?per_page=1&page=2", Assert.Single(gitHub.Asked));
    }

    [Fact]
    public async Task GitHub_is_asked_again_only_once_the_answer_is_old()
    {
        var gitHub = new FakeGitHub(Counts(1, 0), Counts(4, 0));
        var comparison = new MasterComparison(Commit, gitHub);

        // The page reads the statistics every five seconds, and several pages may be open.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => comparison.RefreshIfOld(Now))));
        await comparison.RefreshIfOld(Now + MasterComparison.MaxAge - TimeSpan.FromSeconds(1));
        Assert.Single(gitHub.Asked);
        Assert.Equal(1, comparison.Latest!.Behind);

        await comparison.RefreshIfOld(Now + MasterComparison.MaxAge);
        Assert.Equal(2, gitHub.Asked.Count);
        Assert.Equal(4, comparison.Latest!.Behind);
    }

    [Fact]
    public async Task A_commit_GitHub_does_not_have_is_said_and_not_counted()
    {
        var comparison = new MasterComparison(Commit, new FakeGitHub(Refusal(HttpStatusCode.NotFound, """{"message":"Not Found"}""")));

        await comparison.RefreshIfOld(Now);

        Assert.False(comparison.Latest!.CommitOnGitHub);
        Assert.Null(comparison.Latest.Behind);
        Assert.Null(comparison.Latest.Error);
    }

    [Fact]
    public async Task A_failed_check_keeps_the_last_counts_and_says_why()
    {
        var gitHub = new FakeGitHub(Counts(5, 0), Refusal(HttpStatusCode.BadGateway), () => throw new HttpRequestException("No such host is known."), Counts(6, 0));
        var comparison = new MasterComparison(Commit, gitHub);

        await comparison.RefreshIfOld(Now);
        await comparison.RefreshIfOld(Now.AddMinutes(2));
        Assert.Equal((5, Now, "GitHub answered 502 Bad Gateway"), (comparison.Latest!.Behind, comparison.Latest.CheckedUtc, comparison.Latest.Error));

        await comparison.RefreshIfOld(Now.AddMinutes(4));
        Assert.Equal((5, "No such host is known."), (comparison.Latest!.Behind, comparison.Latest.Error));

        await comparison.RefreshIfOld(Now.AddMinutes(6));
        Assert.Equal((6, null), (comparison.Latest!.Behind, comparison.Latest.Error));
    }

    [Fact]
    public async Task A_used_up_request_limit_is_waited_out()
    {
        string reset = new DateTimeOffset(Now.AddMinutes(40)).ToUnixTimeSeconds().ToString();
        var gitHub = new FakeGitHub(Refusal(HttpStatusCode.Forbidden, "", ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", reset)), Counts(2, 0));
        var comparison = new MasterComparison(Commit, gitHub);

        await comparison.RefreshIfOld(Now);
        Assert.Equal("GitHub's request limit is used up; next check at 12:40 UTC", comparison.Latest!.Error);
        Assert.Null(comparison.Latest.CheckedUtc);

        await comparison.RefreshIfOld(Now.AddMinutes(30));
        Assert.Single(gitHub.Asked);
        await comparison.RefreshIfOld(Now.AddMinutes(41));
        Assert.Equal(2, comparison.Latest!.Behind);
    }

    [Fact]
    public async Task A_build_without_a_commit_asks_nothing()
    {
        var gitHub = new FakeGitHub(Counts(1, 0));
        var comparison = new MasterComparison(string.Empty, gitHub);

        await comparison.RefreshIfOld(Now);

        Assert.Empty(gitHub.Asked);
        Assert.Null(comparison.Latest);
    }

    [Fact]
    public async Task The_statistics_carry_it_under_the_names_the_page_reads()
    {
        var comparison = new MasterComparison(Commit, new FakeGitHub(Counts(3, 0)));
        await comparison.RefreshIfOld(Now);

        var json = JObject.Parse(JsonConvert.SerializeObject(new GeneralBotStatisticsService.FrontPageStatistics { Master = comparison.Latest }));

        Assert.Equal(["Branch", "Behind", "Ahead", "CommitOnGitHub", "Url", "CheckedUtc", "Error"], ((JObject)json["Master"]!).Properties().Select(p => p.Name));
        Assert.Equal("master", (string?)json["Master"]!["Branch"]);
    }
}
