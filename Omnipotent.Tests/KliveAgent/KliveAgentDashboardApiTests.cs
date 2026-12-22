using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Tests.KliveAgent;

public class KliveAgentDashboardApiTests
{
    [Fact]
    public void BuildFlatSummary_IncludesTodaysMessageTokenIterationAndCostTotals()
    {
        // The stats read the clock themselves, so take the reading again if midnight UTC fell inside it.
        AgentStatsSummary summary;
        DateTime day;
        do
        {
            day = DateTime.UtcNow.Date;
            var stats = new KliveAgentStats(TestRunData.NewPath("stats.json"));
            stats.Record(promptTokens: 1_000, completionTokens: 2_000, iterations: 3, scripts: 1, scriptFailures: 0);
            stats.Record(promptTokens: 3_000, completionTokens: 4_000, iterations: 4, scripts: 2, scriptFailures: 1);
            summary = stats.BuildFlatSummary();
        } while (DateTime.UtcNow.Date != day);

        Assert.Equal(day.ToString("yyyy-MM-dd"), summary.TodayUtcDate);
        Assert.Equal(2, summary.TodayMessages);
        Assert.Equal(4_000, summary.TodayPromptTokens);
        Assert.Equal(6_000, summary.TodayCompletionTokens);
        Assert.Equal(10_000, summary.TodayTotalTokens);
        Assert.Equal(7, summary.TodayIterations);
        Assert.Equal(0.102, summary.TodayEstimatedCostUsd, 4);
    }

    [Fact]
    public void PerformanceSummary_RecordsStageCallsAndContentFreeRecentRuns()
    {
        var stats = new KliveAgentStats(TestRunData.NewPath("stats.json"));
        var run = new KliveAgentPerformance { Outcome = "completed" };
        run.Add("model", 800);
        run.Add("model", 1200);
        run.Add("script", 250);
        stats.RecordPerformance(run.Snapshot(2, 100, 50));

        var json = JObject.Parse(JsonConvert.SerializeObject(stats.GetSummary(),
            new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() }));
        var performance = json["performance"]!;
        Assert.Equal(1, (int)performance["measuredRuns"]!);
        Assert.Equal(1, (int)performance["completedRuns"]!);
        Assert.True((long)performance["recentP95DurationMs"]! >= (long)performance["recentP50DurationMs"]!);
        var model = performance["stages"]!.Single(s => (string?)s["name"] == "model");
        Assert.Equal(2, (int)model["calls"]!);
        Assert.Equal(2000, (int)model["totalMs"]!);
        Assert.Equal(1200, (int)model["maxMs"]!);
        Assert.Equal(2, (int)performance["recent"]![0]!["iterations"]!);
        Assert.Equal(150, (int)performance["recent"]![0]!["promptTokens"]! + (int)performance["recent"]![0]!["completionTokens"]!);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("not-a-number", null)]
    [InlineData("-8", 1)]
    [InlineData("0", 1)]
    [InlineData("5", 5)]
    [InlineData("51", 50)]
    public void ParseOptionalLimit_PreservesOmissionAndClampsSuppliedNumbers(string? raw, int? expected)
    {
        Assert.Equal(expected, KliveAgentRoutes.ParseOptionalLimit(raw));
    }

    [Fact]
    public void ApplyLongTermJobQuery_ActiveOnlyExcludesOnlyCompletedAndArchived()
    {
        DateTime now = DateTime.UtcNow;
        var jobs = new[]
        {
            Job("completed", "Completed", now.AddMinutes(-1)),
            Job("archived", "Archived", now.AddMinutes(-2)),
            Job("active", "Active", now.AddMinutes(-3)),
            Job("blocked", "Blocked", now.AddMinutes(-4)),
            Job("failed", "Failed", now.AddMinutes(-5)),
            Job("revoked", "Revoked", now.AddMinutes(-6)),
        };

        var result = global::Omnipotent.Services.KliveAgent.KliveAgent
            .ApplyLongTermJobQuery(jobs, activeOnly: true, limit: null);

        Assert.Equal(new[] { "active", "blocked", "failed", "revoked" },
            result.Select(job => job.JobId));
    }

    [Fact]
    public void ListQueries_ApplyLimitAfterFilteringAndOrdering()
    {
        DateTime now = DateTime.UtcNow;
        var notifications = new[]
        {
            Notification("old-unread", now.AddMinutes(-3)),
            Notification("new-read", now.AddMinutes(-1), now),
            Notification("new-unread", now.AddMinutes(-2)),
        };

        var result = global::Omnipotent.Services.KliveAgent.KliveAgent
            .ApplyNotificationQuery(notifications, unreadOnly: true, limit: 1);

        Assert.Collection(result,
            notification => Assert.Equal("new-unread", notification.NotificationId));
    }

    [Fact]
    public void ListQueries_OmittedOptionsPreserveFullExistingResults()
    {
        DateTime now = DateTime.UtcNow;
        var jobs = new[]
        {
            Job("older", "Completed", now.AddMinutes(-2)),
            Job("newer", "Archived", now.AddMinutes(-1)),
        };
        var notifications = new[]
        {
            Notification("older-read", now.AddMinutes(-2), now),
            Notification("newer-unread", now.AddMinutes(-1)),
        };

        var jobResult = global::Omnipotent.Services.KliveAgent.KliveAgent
            .ApplyLongTermJobQuery(jobs, activeOnly: false, limit: null);
        var notificationResult = global::Omnipotent.Services.KliveAgent.KliveAgent
            .ApplyNotificationQuery(notifications, unreadOnly: false, limit: null);

        Assert.Equal(new[] { "newer", "older" }, jobResult.Select(job => job.JobId));
        Assert.Equal(new[] { "newer-unread", "older-read" },
            notificationResult.Select(notification => notification.NotificationId));
    }

    private static AgentLongTermJobView Job(string id, string status, DateTime createdAt) => new()
    {
        JobId = id,
        Status = status,
        CreatedAt = createdAt,
    };

    private static AgentNotification Notification(string id, DateTime createdAt, DateTime? readAt = null) => new()
    {
        NotificationId = id,
        CreatedAt = createdAt,
        ReadAt = readAt,
    };
}
