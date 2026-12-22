using Omnipotent.Services.Omniscience.Replica;

namespace Omnipotent.Tests.AuditFixes.P085Omniscience;

/// <summary>A chat turn is always in the summary or in the history (I0714).</summary>
public sealed class ReplicaChatMemoryTests : OmniscienceDbTest
{
    private void Chat(int turns, long summarisedThrough)
    {
        Exec("INSERT INTO replica_chats(chat_id,person_id,created_at,updated_at,summary,summary_through_message_id) VALUES(1,'p',0,0,'earlier',$w)", ("$w", summarisedThrough));
        for (int i = 1; i <= turns; i++)
            Exec("INSERT INTO replica_chat_messages(message_id,chat_id,role,content,sent_at) VALUES($i,1,$r,$t,0)",
                ("$i", i), ("$r", i % 2 == 1 ? "user" : "assistant"), ("$t", "turn " + i));
    }

    [Theory]
    [InlineData(23, 0, 1)]   // below the first compaction
    [InlineData(35, 12, 13)] // between compactions: 13..23 used to be in neither
    [InlineData(20, 19, 9)]  // summary ahead of the window: still the last 12
    [InlineData(200, 0, 153)] // compaction failing for a long time: bounded
    public async Task History_StartsWhereTheSummaryEnds(int turns, long summarisedThrough, int firstTurn)
    {
        Chat(turns, summarisedThrough);
        var state = await new ReplicaChatMemory(Db).LoadAsync(1, CancellationToken.None);
        Assert.Equal("earlier", state.Summary);
        Assert.Equal(Enumerable.Range(firstTurn, turns - firstTurn + 1).Select(i => "turn " + i), state.History.Select(h => h.Content));
    }

    [Fact]
    public async Task AnUnknownChat_HasNoMemory()
    {
        var state = await new ReplicaChatMemory(Db).LoadAsync(99, CancellationToken.None);
        Assert.Equal("", state.Summary);
        Assert.Empty(state.History);
    }

    [Fact]
    public void ASummaryPrompt_SaysWhichTurnItReached()
    {
        var older = Enumerable.Range(1, 40).Select(i => ((long)i, "user", $"[{i}] " + new string('x', 490))).ToList();
        string prompt = ReplicaChatMemory.BuildSummaryPrompt("", older, out long through);
        Assert.InRange(through, 10, 20);
        Assert.Contains($"[{through}] ", prompt);
        Assert.DoesNotContain($"[{through + 1}] ", prompt);
    }
}
