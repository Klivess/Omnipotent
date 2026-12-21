using System.Collections.Concurrent;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveAgent.Models;
using Agent = Omnipotent.Services.KliveAgent.KliveAgent;

namespace Omnipotent.Tests.KliveAgent.AuditFixes;

/// <summary>Package P033: notification retention, resume eligibility, response copies, the conversation list.</summary>
public sealed class KliveAgentAuditFixTests
{
    [Fact]
    public void ExpiredNotifications_ReadOnesPastRetentionAndAnyBeyondTheCap()
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var oldRead = new AgentNotification { NotificationId = "a", CreatedAt = now.AddDays(-40), ReadAt = now.AddDays(-39) };
        var oldUnread = new AgentNotification { NotificationId = "b", CreatedAt = now.AddDays(-40) };
        var newRead = new AgentNotification { NotificationId = "c", CreatedAt = now.AddDays(-2), ReadAt = now.AddDays(-1) };

        var expired = Agent.SelectExpiredNotifications(new[] { oldRead, oldUnread, newRead }, now);
        Assert.Equal(new[] { "a" }, expired.Select(x => x.NotificationId));

        var many = Enumerable.Range(0, Agent.NotificationCap + 5)
            .Select(i => new AgentNotification { NotificationId = "n" + i, CreatedAt = now.AddMinutes(-i) })
            .ToList();
        var beyond = Agent.SelectExpiredNotifications(many, now);
        Assert.Equal(5, beyond.Count);
        Assert.All(beyond, n => Assert.True(int.Parse(n.NotificationId[1..]) >= Agent.NotificationCap));
    }

    [Fact]
    public void AutoResume_RunAcceptedWithoutIt_IsNotContinued()
    {
        var now = DateTime.UtcNow;
        AgentPendingChatResponse Run(bool? allowed) => new()
        {
            Status = AgentTaskStatus.Interrupted, UserMessage = "summarise the paper", CreatedAt = now.AddMinutes(-5),
            AutoResumeAllowed = allowed,
        };
        Assert.False(Agent.ShouldAutoResume(Run(false), now, 6));
        Assert.True(Agent.ShouldAutoResume(Run(true), now, 6));
        Assert.True(Agent.ShouldAutoResume(Run(null), now, 6));
    }

    [Fact]
    public void AutoResumeAllowed_IsSavedWithTheRun()
    {
        // Through the copy PersistRunAsync writes: a foreground run, where the fallback would continue it.
        var run = new AgentPendingChatResponse { AutoResumeAllowed = false, Background = false };
        var saved = JsonConvert.SerializeObject(Agent.SnapshotRun(run, includeFrame: false));
        var loaded = JsonConvert.DeserializeObject<AgentPendingChatResponse>(saved)!;
        Assert.False(loaded.Background);
        Assert.Equal(false, loaded.AutoResumeAllowed);

        var legacy = JsonConvert.DeserializeObject<AgentPendingChatResponse>("{\"requestId\":\"r1\"}")!;
        Assert.Null(legacy.AutoResumeAllowed);
    }

    [Theory]
    [InlineData(true, StewardStatus.Active, true)]
    [InlineData(true, StewardStatus.Blocked, true)]
    [InlineData(true, StewardStatus.BudgetPaused, true)]
    [InlineData(true, StewardStatus.Paused, true)]
    [InlineData(true, StewardStatus.Planning, true)]
    [InlineData(true, StewardStatus.Completed, false)]
    [InlineData(true, StewardStatus.Archived, false)]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    public void ReportedJob_IsWatchedWhileItsStewardIsNotFinished(bool demiurgeUp, StewardStatus? status, bool watched) =>
        Assert.Equal(watched, Agent.ReportedJobNeedsWatching(demiurgeUp, status));

    [Fact]
    public void DiscordReply_AlwaysFitsOneMessageAndLinksTheRest()
    {
        const string conversationId = "discord-1234567890123456789";
        string exact = new('a', Agent.DiscordReplyMaxChars);
        Assert.Equal(exact, Agent.FitDiscordReply(exact, conversationId));
        Assert.Null(Agent.FitDiscordReply(null!, conversationId));

        string cut = Agent.FitDiscordReply(new string('a', 9000), conversationId);
        Assert.True(cut.Length <= Agent.DiscordReplyMaxChars);
        Assert.StartsWith(new string('a', 1500), cut);
        Assert.EndsWith(Agent.ConversationLink(conversationId), cut);

        // Cut inside a code block: the block is closed before the link.
        string code = Agent.FitDiscordReply("```\n" + new string('b', 9000), conversationId);
        Assert.True(code.Length <= Agent.DiscordReplyMaxChars);
        Assert.Equal(3, code.Split("```").Length);

        // Never half an emoji.
        foreach (string lead in new[] { "", "x" })
        {
            string emoji = Agent.FitDiscordReply(lead + string.Concat(Enumerable.Repeat("😀", 3000)), conversationId);
            int end = emoji.IndexOf('…');
            Assert.False(char.IsHighSurrogate(emoji[end - 1]));
        }
    }

    [Fact]
    public void ChatResponseCopy_KeepsEveryField()
    {
        var source = new AgentChatResponse
        {
            Response = "done", Outcome = "needs_you", Success = false, ConversationId = "c", PendingRequestId = "r",
            PromptTokens = 3, CompletionTokens = 4, Iterations = 2, AcceptedMessageId = "m",
        };
        var copy = source.ShallowCopy();
        Assert.NotSame(source, copy);
        foreach (var property in typeof(AgentChatResponse).GetProperties())
            Assert.Equal(property.GetValue(source), property.GetValue(copy));
    }

    [Fact]
    public void ConversationEngine_IsWrittenToTheConversationFile()
    {
        var conversation = new AgentConversation { ConversationId = "c1", Engine = "v2" };
        var loaded = JsonConvert.DeserializeObject<AgentConversation>(JsonConvert.SerializeObject(conversation))!;
        Assert.Equal("v2", loaded.Engine);
    }

    [Fact]
    public void ConversationList_CarriesNoRunScreenshotsOrScripts()
    {
        var agent = new Agent();
        var conversations = Field<ConcurrentDictionary<string, AgentConversation>>(agent, "conversations");
        var runs = Field<ConcurrentDictionary<string, AgentPendingChatResponse>>(agent, "pendingApiResponses");

        conversations["c1"] = new AgentConversation
        {
            ConversationId = "c1", LastUpdated = DateTime.UtcNow.AddMinutes(-1),
            Messages = new List<AgentMessage> { new() { Content = "hello" }, new() { Content = "world" } },
        };
        conversations["c2"] = new AgentConversation { ConversationId = "c2", LastUpdated = DateTime.UtcNow.AddHours(-1) };
        runs["old"] = new AgentPendingChatResponse
        {
            RequestId = "old", ConversationId = "c1", CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            CompletedAt = DateTime.UtcNow.AddMinutes(-9), Status = AgentTaskStatus.Completed,
        };
        runs["live"] = new AgentPendingChatResponse
        {
            RequestId = "live", ConversationId = "C1", CreatedAt = DateTime.UtcNow.AddMinutes(-2), Phase = "running",
            LatestFrame = new string('A', 1000),
            ScriptsExecuted = new List<AgentScriptResult> { new() { Code = "secret()" } },
        };

        var list = JArray.FromObject(agent.GetConversationSummaries());
        Assert.Equal(new[] { "c1", "c2" }, list.Select(x => (string)x["conversationId"]!));
        var first = list[0];
        Assert.Equal(2, (int)first["messageCount"]!);
        Assert.Equal("world", (string)first["lastMessage"]!);
        Assert.Equal("Running", (string)first["latestRunStatus"]!);
        Assert.Equal("live", (string)first["activeRun"]!["requestId"]!);
        Assert.Null(first["activeRun"]!["latestFrame"]);
        Assert.Null(first["activeRun"]!["scriptsExecuted"]);
        Assert.Equal(JTokenType.Null, list[1]["activeRun"]!.Type);

        // A finished run's screenshot is not sent with the run list; a working run's still is.
        runs["old"].LatestFrame = "stale";
        var listed = agent.GetPendingApiResponses("c1");
        Assert.Null(listed.Single(r => r.RequestId == "old").LatestFrame);
        Assert.NotNull(listed.Single(r => r.RequestId == "live").LatestFrame);
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
}
