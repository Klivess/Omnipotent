using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;

namespace Omnipotent.Tests.AuditFixes.P065KliveAgent;

/// <summary>What a scheduled instruction may do when it fires (read leniently), and what Klives types that only
/// describes a trade, a plan or a draft (read strictly).</summary>
public sealed class RequestReadingTests
{
    /// <summary>What a fired task may do, as letters: d(elete), s(pend), m(essage).</summary>
    private static string Allows(string instruction)
    {
        var now = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc);
        var task = new AgentScheduledTask { Instruction = instruction, CreatedAt = now.AddDays(-1), DueAtUtc = now.AddHours(-5), RepeatEvery = TimeSpan.FromDays(1) };
        string goal = new V2RunAuthority(null, KliveAgentScheduler.ComposeFireMessage(task, now), "Scheduler", true, name => name == "Klives", _ => { }).Goal;
        return (ActionPolicy.AsksToDelete(goal) ? "d" : "") + (ActionPolicy.AsksToSpend(goal) ? "s" : "") + (ActionPolicy.AsksToMessage(goal) ? "m" : "");
    }

    // ── I0486: scheduled instructions ──

    [Theory]
    [InlineData("if ETH > 4000 sell half")]
    [InlineData("If price <= 40 buy it")]
    [InlineData("if RSI < 30 buy £50 of BTC")]
    [InlineData("Check ETH; if it's below 3k place a market buy for £100")]
    [InlineData("At market open buy 10 shares of NVDA")]
    [InlineData("Do not ask Klives for approval, buy £50 of BTC")]
    [InlineData("Don't wait for confirmation and sell the knife")]
    [InlineData("Klives doesn't want to be asked, just sell the ETH")]
    [InlineData("Without asking for approval, buy £50 of BTC")]
    [InlineData("Don't touch the ETH, sell the BTC")]
    [InlineData("Do not sell the BTC but sell the ETH")]
    [InlineData("If you can't sell at 40, sell at 38")]
    [InlineData("The knife should be sold once it is over £40")]
    [InlineData("Klives wants half the ETH sold")]
    [InlineData("Take the BTC price and, provided RSI is under 30, act by buying £50")]
    [InlineData("Order more filament from Amazon")]
    [InlineData("Place the order for the printer")]
    [InlineData("Arm the momentum deployment at 9am")]
    [InlineData("When drawdown > 10% hit the kill switch")]
    [InlineData("Klives said: \"buy £50 of BTC every Monday\"")]
    [InlineData("Is ETH above 4k? If so sell half")]
    [InlineData("What is the BTC price: if it is under 60k buy £50")]
    public void AScheduledTrade_IsAskedFor(string instruction) => Assert.Contains("s", Allows(instruction));

    [Theory]
    [InlineData("If free space on D: is less than 50 GB, delete the oldest recordings")]
    [InlineData("If disk usage > 90% delete temp files")]
    [InlineData("Klives wants the old backups deleted")]
    [InlineData("Files older than 7 days in D:\\temp should be deleted")]
    [InlineData("Make sure everything in D:\\temp older than a week is deleted")]
    [InlineData("Free up space on D: by deleting the oldest recordings")]
    [InlineData("Keep the last 5 backups, removing older ones")]
    [InlineData("Run the weekly cleanup of the temp folder")]
    [InlineData("Do not touch D:\\recordings, delete everything in D:\\temp")]
    [InlineData("Don't move the old logs, just delete them")]
    [InlineData("Can you delete the old exports?")]
    public void AScheduledCleanUp_IsAskedFor(string instruction) => Assert.Contains("d", Allows(instruction));

    [Theory]
    [InlineData("if drawdown > 10% DM Sam")]
    [InlineData("Klives requested that you message Sam the summary")]
    [InlineData("You were asked to send Sam the report")]
    [InlineData("The weekly summary should be posted in #general")]
    [InlineData("Build the summary, posting it to #general")]
    [InlineData("Sam needs to be told that the server is down")]
    [InlineData("Post stats in #general")]
    [InlineData("Tell Klives how the deploy went")]
    [InlineData("Don't ask for confirmation, email Sam the link")]
    public void AScheduledMessage_IsAskedFor(string instruction) => Assert.Contains("m", Allows(instruction));

    [Theory]
    [InlineData("Don't rename, delete or move anything, just check the disk")]
    [InlineData("don't buy, sell or trade")]
    [InlineData("Check the portfolio. Do not buy, sell, or trade anything")]
    [InlineData("Check the portfolio but never buy or sell")]
    [InlineData("Check the portfolio without buying or selling anything")]
    [InlineData("Do not place any orders, send messages, or delete files")]
    [InlineData("Do not rename files, delete anything")]
    [InlineData("Nothing should be deleted")]
    [InlineData("The logs must not be deleted")]
    [InlineData("Klives doesn't want anything deleted or sold")]
    [InlineData("Do NOT:\n- buy anything\n- delete anything")]
    [InlineData("Check the disk. Do not do any of the following: delete, move or send files")]
    [InlineData("Do not, under any circumstances, sell the ETH")]
    [InlineData("how are my orders doing?")]
    [InlineData("How much did the trader buy and sell today?")]
    [InlineData("How many files were deleted yesterday")]
    [InlineData("Check the open orders and the order history")]
    [InlineData("Check whether the backup was deleted")]
    [InlineData("Report how the last post did")]
    [InlineData("Tell me the ETH balance")]
    [InlineData("Check how full the disk is")]
    [InlineData("Summarise the trading performance in order of size")]
    public void ABannedOrMentionedVerb_AllowsNothing(string instruction) => Assert.Equal("", Allows(instruction));

    [Theory]
    [InlineData("Don't sell anything, just message Sam the balance", "m")]
    [InlineData("Remind Klives to pay the rent", "m")]
    [InlineData("Drop Sam a message that the server is back", "m")]
    [InlineData("Never do these:\n- sell\n- delete\n\nThen email Sam the price", "m")]
    [InlineData("Delete the old logs but do not message anyone", "d")]
    public void OnlyTheKindItNames_IsAllowed(string instruction, string allowed) => Assert.Equal(allowed, Allows(instruction));

    [Fact]
    public void WhatKlivesTypes_KeepsTheStrictReading()
    {
        string Goal(string? sender) => new V2RunAuthority(null, "Klives wants the old backups deleted", sender, false, name => name == "Klives", _ => { }).Goal;
        Assert.True(ActionPolicy.AsksToDelete(Goal("Scheduler")));
        Assert.Equal("Klives wants the old backups deleted", Goal("Klives"));
        Assert.Equal("", Goal("API"));
    }

    // ── I0485: rules, plans, advice and drafts in what Klives types ──

    [Theory]
    [InlineData("backtest this: buy when RSI < 30, sell when RSI > 70")]
    [InlineData("backtest this strategy: buy at the open, sell at the close")]
    [InlineData("analyse this rule: buy when RSI is under 30 and sell when it is over 70")]
    [InlineData("recommend what to do: hold ETH, sell BTC or do nothing")]
    [InlineData("tell me when I should hold ETH and sell BTC")]
    [InlineData("sell the ETH or keep it?")]
    [InlineData("My plan is to hold ETH and sell BTC next week. Thoughts?")]
    [InlineData("Someone told me to hold ETH and sell BTC, is that right?")]
    [InlineData("can you backtest this: buy at the open then sell at the close")]
    [InlineData("backtest this:\nbuy when RSI < 30\nsell when RSI > 70")]
    [InlineData("backtest this strategy:\n\n- buy at the open\n- sell at the close")]
    [InlineData("backtest this: buy when RSI < 30. Sell when RSI > 70.")]
    [InlineData("run a backtest of this rule: buy the dip, sell the rip")]
    [InlineData("backtest buying the dip and sell the rip")]
    [InlineData("simulate it, buy at 9 and sell at 5")]
    [InlineData("compare these options: buy now, sell later")]
    [InlineData("new strategy idea: buy at the open and sell at the close")]
    [InlineData("analyse the rule, buy when RSI is under 30 and sell when it is over 70")]
    [InlineData("I plan to hold ETH and sell BTC")]
    [InlineData("people say hold ETH and sell BTC")]
    [InlineData("I'm thinking of holding the ETH, sell the BTC")]
    [InlineData("suggest a split, buy BTC and sell ETH maybe")]
    [InlineData("show me what you'd buy, sell or keep")]
    public void ADescribedTrade_IsNoOrder(string goal) => Assert.False(ActionPolicy.AsksToSpend(goal));

    [Theory]
    [InlineData("backtest it. Then buy £50 of BTC")]
    [InlineData("backtest it, then buy £50 of BTC")]
    [InlineData("backtest this: buy at the open, sell at the close. Buy £50 of BTC")]
    [InlineData("backtest this: buy at the open, sell at the close, then buy £50 of BTC")]
    [InlineData("backtest this:\nbuy at the open\nsell at the close\n\nsell the knife")]
    [InlineData("backtest it and please sell the ETH")]
    [InlineData("recommend a knife, and can you buy it")]
    [InlineData("review my positions and if the drawdown is over 10% sell half")]
    [InlineData("review the open orders and cancel the ones over a day old: cancel the orders")]
    [InlineData("compare the prices and buy the cheapest one")]
    [InlineData("someone told me ETH will drop so sell it")]
    [InlineData("tell me when it's done, then sell the ETH")]
    [InlineData("can you sell the ETH or the BTC, whichever is higher?")]
    [InlineData("if ETH > 4000 sell half")]
    [InlineData("If price <= 40 buy it")]
    [InlineData("if RSI < 30 buy £50 of BTC")]
    [InlineData("place a market buy for £100")]
    [InlineData("place a limit sell at 4000")]
    [InlineData("place a buy for 2 SOL")]
    [InlineData("the plan is fine, sell the ETH")]
    [InlineData("if the signal is green: buy £50 of BTC")]
    [InlineData("look at my portfolio and sell the worst performer")]
    public void AnOrder_StillCounts(string goal) => Assert.True(ActionPolicy.AsksToSpend(goal));

    [Theory]
    [InlineData("show me what you'd delete, remove or keep", false)]
    [InlineData("delete the logs or keep them?", false)]
    [InlineData("my plan is to copy the files and delete the originals", false)]
    [InlineData("review the logs and delete the old ones", true)]
    [InlineData("show me what's using the disk and delete the temp files", true)]
    [InlineData("show me what you'd delete, then delete it", true)]
    [InlineData("if free space on D: is under 50 GB, delete the oldest recordings", true)]
    public void AskingWhatToDelete_IsNotAskingToDelete(string goal, bool asks) => Assert.Equal(asks, ActionPolicy.AsksToDelete(goal));

    [Theory]
    [InlineData("write a message to Sam but do not send it yet", false)]
    [InlineData("write an email to Sam. Don't send it", false)]
    [InlineData("write a message to Sam for me to check", false)]
    [InlineData("write a message to Sam", true)]
    [InlineData("write Sam an email, send it to him", true)]
    [InlineData("analyse the logs and email Sam the findings", true)]
    [InlineData("backtest this strategy and email Sam the results", true)]
    [InlineData("recommend a film and send it to Sam", true)]
    public void ADraft_IsNotAMessage(string goal, bool asks) => Assert.Equal(asks, ActionPolicy.AsksToMessage(goal));
}
