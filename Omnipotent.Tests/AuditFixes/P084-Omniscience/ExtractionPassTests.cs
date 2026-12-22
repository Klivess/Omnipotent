using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.Omniscience.Deduction;
using Response = Omnipotent.Services.KliveLLM.KliveLLM.KliveLLMResponse;

namespace Omnipotent.Tests.AuditFixes.P084Omniscience;

public sealed class ExtractionPassTests : OmniscienceFixture
{
    // Old enough that short remainders are extracted too.
    private static readonly long Start = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds();
    private readonly ExtractionJob job;
    private readonly List<string> prompts = new();

    public ExtractionPassTests() { job = new ExtractionJob(null!, Db); }

    private void Dense(string conversation, int count, int from = 0)
    {
        for (int i = from; i < from + count; i++)
            Message($"{conversation}-{i}", conversation, i % 2 == 0 ? "ann" : "bob", Start + i * 1000L, $"line{i} my school is here?");
    }

    private void Seed(string conversation, int count)
    {
        if (Number("SELECT COUNT(*) FROM persons") == 0) { Person("ann", "tracked"); Person("bob"); }
        Conversation(conversation);
        Dense(conversation, count);
    }

    private static Response Ok(string text) => new() { Success = true, Response = text };

    private static Response Reply() => Ok(new JObject(
        new JProperty("qa_pairs", new JArray(new JObject(
            new JProperty("asker", "B"), new JProperty("answerer", "A"), new JProperty("question", "how old"),
            new JProperty("answer", 17), new JProperty("question_msg", 1), new JProperty("answer_msg", 2)))),
        new JProperty("name_usages", new JArray(new JObject(
            new JProperty("speaker", "A"), new JProperty("name", "Jim"), new JProperty("type", "vocative"),
            new JProperty("target", "B"), new JProperty("evidence", new JArray(1)))))).ToString());

    private Task<string> Run(Func<int, Response?> model, int budget = 100) => job.RunPassAsync(budget, prompt =>
    {
        prompts.Add(prompt);
        return Task.FromResult(model(prompts.Count));
    }, (_, _) => { }, CancellationToken.None);

    private long Cursor(string conversation = "c")
        => Number($"SELECT COALESCE((SELECT last_extracted_sent_at FROM extraction_cursors WHERE conversation_id='{conversation}'),0)");

    private static RemoteLLMException Remote(RemoteLLMFailureKind kind) => new(kind, kind.ToString(), "p", "m");

    [Fact]
    public async Task FinishedPass_ReadsEveryMessageOnce_AndTheNextPassAsksNothing()
    {
        Seed("c", 100);
        await Run(_ => Reply());

        // 0-39, 30-69, 60-99: no fourth window made only of messages already read.
        Assert.Equal(3, prompts.Count);
        Assert.Equal(Start + 99_000, Cursor());
        Assert.Equal(3, Number("SELECT COUNT(*) FROM qa_pairs WHERE answer='17'"));

        await Run(_ => Reply());
        Assert.Equal(3, prompts.Count);
    }

    [Theory]
    [InlineData(RemoteLLMFailureKind.RateLimited)]
    [InlineData(RemoteLLMFailureKind.InvalidRequest)] // a wrong model id answers every call like this
    [InlineData(RemoteLLMFailureKind.EmptyResponse)]
    public async Task Outage_StopsThePass_AndLosesNothing_HoweverManyNightsItLasts(RemoteLLMFailureKind kind)
    {
        for (int i = 0; i < 8; i++) Seed("c" + i, 40);
        string summary = "";
        for (int night = 0; night < 5; night++) summary = await Run(_ => throw Remote(kind));

        Assert.Equal(5 * ExtractionJob.SilentCallsBeforeStop, prompts.Count);
        Assert.Contains("stopped early", summary);
        Assert.Equal(0, Number("SELECT COUNT(*) FROM extraction_cursors"));

        await Run(_ => Reply());
        Assert.Equal(8, Number("SELECT COUNT(*) FROM extraction_results WHERE status='ok'"));
    }

    [Fact]
    public async Task NoModelRunning_MovesNoCursor()
    {
        Seed("c", 40);
        string summary = await Run(_ => null);
        Assert.Contains("no KliveLLM service", summary);
        Assert.Equal(0, Number("SELECT COUNT(*) FROM extraction_cursors"));
        Assert.Equal(0, Number("SELECT COUNT(*) FROM extraction_results"));
    }

    [Fact]
    public async Task FailedWindow_IsTriedAgainFromWhereItStarted()
    {
        Seed("c", 70);
        await Run(call => call == 1 ? Reply() : Ok("sorry, I can't do that"));
        Assert.Equal(Start + 39_000, Cursor()); // the first window is kept, the second is not skipped

        await Run(_ => Reply());
        Assert.Contains("line40 ", prompts[^1]);
        Assert.Equal(Start + 69_000, Cursor());
    }

    [Fact]
    public async Task WindowThatNeverWorks_IsGivenUpAfterThreeTries()
    {
        Seed("c", 40);
        for (int night = 0; night < ExtractionJob.MaxWindowAttempts; night++)
        {
            await Run(_ => Ok("not json"));
            Assert.Equal(0, Cursor());
        }
        string summary = await Run(_ => Reply());
        Assert.Contains("1 windows given up", summary);
        Assert.Equal(ExtractionJob.MaxWindowAttempts, prompts.Count);
        Assert.Equal(Start + 39_000, Cursor());

        Dense("c", 40, from: 40);
        await Run(_ => Reply());
        Assert.Equal(1, Number("SELECT COUNT(*) FROM extraction_results WHERE status='ok'"));
    }

    [Fact]
    public async Task WindowThatAlwaysTimesOut_IsGivenUp_WhenTheModelAnswersOthers()
    {
        Seed("c", 40);
        Seed("d", 40);
        // "d" has the same latest time as "c"; whichever comes first, the model answers only for "d".
        Exec("UPDATE messages SET content = content || ' dee' WHERE conversation_id='d'");
        for (int night = 0; night < 4; night++)
            await Run(_ => prompts[^1].Contains("dee") ? Reply() : throw Remote(RemoteLLMFailureKind.Timeout));
        Assert.Equal(Start + 39_000, Cursor());
        Assert.Equal(ExtractionJob.MaxWindowAttempts, Number("SELECT COUNT(*) FROM extraction_results WHERE conversation_id='c' AND status LIKE 'failed:%'"));
    }

    [Fact]
    public async Task InterruptedPass_KeepsItsFinishedWindows_AndRepeatsNone()
    {
        Seed("c", 130);
        using var stop = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.RunPassAsync(100, _ =>
        {
            if (++calls == 3) stop.Cancel(); // the third reply arrives as the service is stopping
            return Task.FromResult<Response?>(Reply());
        }, (_, _) => { }, stop.Token));

        Assert.Equal(2, Number("SELECT COUNT(*) FROM extraction_results WHERE status='ok'"));
        Assert.Equal(2, Number("SELECT COUNT(*) FROM name_usages"));
        Assert.Equal(Start + 69_000, Cursor());

        await Run(_ => Reply());
        Assert.Contains("line70 ", prompts[0]);
        Assert.Equal(Start + 129_000, Cursor());
        Assert.Equal(Number("SELECT COUNT(*) FROM extraction_results WHERE status='ok'"), Number("SELECT COUNT(*) FROM name_usages"));
    }

    [Fact]
    public async Task OddlyShapedReply_StoresWhatItCan_AndDoesNotAbortThePass()
    {
        Seed("c", 40);
        await Run(_ => Ok(@"{""qa_pairs"":[{""question"":[""a"",""b""],""answer"":""x""}],""name_usages"":[{""name"":""jim"",""type"":{},""speaker"":[""A""],""target"":""B""}]}"));
        Assert.Equal(0, Number("SELECT COUNT(*) FROM qa_pairs"));
        Assert.Equal(1, Number("SELECT COUNT(*) FROM name_usages WHERE name_used='jim' AND speaker_identity_id IS NULL"));
        Assert.Equal(Start + 39_000, Cursor());
    }

    [Fact]
    public async Task MessagesSentAtTheSameTime_AreNeverSplitByTheWatermark()
    {
        Person("ann", "tracked");
        Conversation("c");
        for (int i = 0; i < 60; i++) // minute-accurate import, 6 messages a minute
            Message($"m{i:00}", "c", "ann", Start + i / 6 * 60_000L, $"line{i} my school is here?");
        await Run(call => call == 1 ? Reply() : throw Remote(RemoteLLMFailureKind.RateLimited));
        await Run(_ => Reply());
        for (int i = 0; i < 60; i++) Assert.Contains(prompts.Where((_, n) => n != 1), p => p.Contains($"line{i} "));
    }

    [Fact]
    public async Task Priority_IsKeptUntilTheConversationIsCaughtUp()
    {
        Seed("c", 100);
        await job.MarkConversationPriorityAsync("discord", "c");
        await Run(_ => Reply(), budget: 1);
        Assert.Equal(1, Number("SELECT priority FROM extraction_cursors WHERE conversation_id='c'"));
        await Run(_ => Reply());
        Assert.Equal(0, Number("SELECT priority FROM extraction_cursors WHERE conversation_id='c'"));
    }
}
