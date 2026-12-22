using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveMail;
using Omnipotent.Services.KliveMail.Models;
using Omnipotent.Services.KliveMail.Persistence;

namespace Omnipotent.Tests.AuditFixes.F6Rest;

/// <summary>The outbound limits stop a runaway sender. Ordinary mail stays under them, and a refusal says when to go on.</summary>
[Collection("DemiurgeSerial")]
public sealed class MailLimitTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "f6-mail-" + Guid.NewGuid().ToString("N"));
    private readonly KliveMailDb db;
    private readonly KliveMailRepository repo;

    public MailLimitTests()
    {
        Directory.CreateDirectory(root);
        db = new KliveMailDb(Path.Combine(root, "mail.db"));
        db.InitialiseAsync().GetAwaiter().GetResult();
        repo = new KliveMailRepository(db);
    }

    public void Dispose()
    {
        try { db.Dispose(); } catch { }
        TestSqlitePools.ClearUnder(root);
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static readonly DateTime T = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ARefusal_SaysWhenTheSendFitsAgain()
    {
        var budget = new KliveMailSender.OutboundBudget();
        Assert.Null(budget.TryReserve("steward:a", 4, T, 10, 12, 0));
        Assert.Null(budget.TryReserve("steward:a", 6, T.AddMinutes(20), 10, 12, 0));

        // Four leave the hour at 13:00, but five need the second send gone too.
        Assert.Contains("2026-12-01T13:00Z", budget.TryReserve("steward:a", 2, T.AddMinutes(30), 10, 12, 0));
        Assert.Contains("2026-12-02T12:20Z", budget.TryReserve("steward:a", 7, T.AddMinutes(30), 10, 12, 0));
        Assert.Null(budget.TryReserve("steward:a", 2, T.AddHours(1), 10, 12, 0));
    }

    [Fact]
    public void ASendLargerThanTheLimit_IsToldToSplit()
    {
        string? refused = new KliveMailSender.OutboundBudget().TryReserve("steward:a", 25, T, 20, 15, 0);
        Assert.Contains("sends of at most 15", refused);
        Assert.DoesNotContain("works again at", refused);
    }

    [Fact]
    public void Replies_DoNotCountTowardsTheDay_ButALoopOfThemStops()
    {
        var budget = new KliveMailSender.OutboundBudget();
        Assert.Null(budget.TryReserve("steward:a", 10, T, 10, 10, 10));
        for (int i = 0; i < 10; i++) Assert.Null(budget.TryReserve("steward:a", 0, T.AddMinutes(1), 10, 10, 10, out _, replies: 1));
        Assert.Contains("replies", budget.TryReserve("steward:a", 0, T.AddMinutes(2), 10, 10, 10, out _, replies: 1));
        Assert.Null(budget.TryReserve("steward:a", 0, T.AddHours(3), 10, 10, 10, out _, replies: 5));
        Assert.NotNull(budget.TryReserve("steward:b", 1, T.AddHours(3), 10, 10, 10));
    }

    private Task ReceivedAsync(string id, string to, string from) => repo.InsertMessageAsync(new StoredMessage
    {
        Id = id, ToAddress = to, FromAddress = from, FromName = "x", Subject = "s", DateUtc = DateTime.UtcNow, ReceivedUtc = DateTime.UtcNow,
        ThreadId = id, BodyText = "b",
    });

    [Fact]
    public async Task OnlyPeopleWhoWroteToTheSendingMailbox_AreReplies()
    {
        await ReceivedAsync("1", "sales@klive.dev", "Ana@Example.com");
        await ReceivedAsync("2", "other@klive.dev", "ben@example.com");
        await ReceivedAsync("3", "sales@klive.dev", "forged@example.com");
        await repo.SetSenderCheckAsync(new[] { "3" }, KliveMailSenderTrust.Fail, "SPF failed");
        await ReceivedAsync("4", "sales@klive.dev", "sales@klive.dev");

        var wrote = await repo.WroteToMailboxAsync("Sales@klive.dev",
            new[] { "ana@example.com", "ben@example.com", "forged@example.com", "sales@klive.dev", "new@example.com" });
        Assert.Equal(new[] { "ana@example.com" }, wrote);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendTheLimitHoldsBack_DoesNotMarkMailAsBroken(bool limit)
    {
        var log = new StewardEventLogStore(_ => { });
        var runtime = new StewardRuntimeStateStore(_ => { }, Path.Combine(root, "runtime"));
        var store = new StewardStore(_ => { });
        var steward = store.CreateSteward("mail", "goal", 100, 100, 10, 5);
        var tools = new StewardCommanderTools(steward, log, new StewardDigestStore(_ => { }), new StewardSubAgentManager(store, log),
            new StewardGateManager(log, _ => { }), new StewardBudgetLedger(store, log, new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { }),
            new StewardVault(_ => { }), store, "commander", "wake1")
        {
            RuntimeState = runtime,
            MailRepository = repo,
            SendMailOverride = (_, _, _) => Task.FromException<string>(limit
                ? new KliveMailSender.OutboundLimitException("Outbound mail limit. Sending works again at 2026-12-01T13:00Z")
                : new IOException("the relay refused the connection")),
        };
        var result = await tools.DispatchAsync("klivemail_send", JsonConvert.SerializeObject(new { to = "a@example.com", subject = "s", body = "b" }), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(limit, result.ResultText.Contains("held back") && result.ResultText.Contains("2026-12-01T13:00Z"));
        bool markedBroken = runtime.Get(steward.StewardID).Health.Dependencies.TryGetValue("klivemail", out var health) && !health.Healthy;
        Assert.Equal(!limit, markedBroken);
    }
}
