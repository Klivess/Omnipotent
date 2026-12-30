using System.Net;
using System.Reflection;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveLLM;
using Llm = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM;

/// <summary>
/// One tool call with arguments that were not JSON went into the conversation as it was, every later request
/// carried it, the provider answered each with a 400, and the Steward rested for a quarter of an hour.
/// </summary>
public class ToolCallArgumentsTests
{
    [Theory]
    [InlineData("""{"path":"a.txt","content":"x"}""")]
    [InlineData("""  {"n": 1.50, "list": [1, 2]}  """)]
    public void AWholeObject_IsKeptByteForByte(string raw)
    {
        var read = ToolCallArguments.Read(raw);
        Assert.Equal(ToolArgumentState.Valid, read.State);
        Assert.Same(raw, read.Json);
    }

    [Theory]
    // A slip of form with one possible meaning.
    [InlineData("""{"a":1,"b":[1,2,],}""", """{"a":1,"b":[1,2]}""")]
    [InlineData("{\"script\":\"line one\nline two\tend\"}", """{"script":"line one\nline two\tend"}""")]
    [InlineData("""{'path':'a.txt','deep':True,'none':None}""", """{"path":"a.txt","deep":true,"none":null}""")]
    [InlineData("""{'text':'True story, None left'}""", """{"text":"True story, None left"}""")]
    // Text around the object.
    [InlineData("```json\n{\"a\":1}\n```", """{"a":1}""")]
    [InlineData("""{"a":1}</tool_call>""", """{"a":1}""")]
    [InlineData("""{"a":{"b":1}}}""", """{"a":{"b":1}}""")]
    [InlineData("""Here are the arguments: {"a":1}""", """{"a":1}""")]
    // The object as a string of JSON, and the object sent twice.
    [InlineData("\"{\\\"a\\\":\\\"b\\\"}\"", """{"a":"b"}""")]
    [InlineData("""{"a":1}{"a":1}""", """{"a":1}""")]
    [InlineData("null", "{}")]
    public void ASlipWithOneMeaning_IsRewritten(string raw, string expected)
    {
        var read = ToolCallArguments.Read(raw);
        Assert.Equal(ToolArgumentState.Repaired, read.State);
        Assert.True(JToken.DeepEquals(JToken.Parse(expected), JToken.Parse(read.Json)), read.Json);
        Assert.Null(read.Problem);
    }

    [Theory]
    [InlineData("""{"path":"a.py","content":"import os\nos.remove(""")]
    [InlineData("""{"path":"a.py","content":"x" """)]
    [InlineData("""{"steps":[{"op":"click"},{"op":"ty""")]
    [InlineData("\"{\\\"a\\\":\\\"b")]
    public void ACutOffObject_IsNeverCompleted(string raw)
    {
        var read = ToolCallArguments.Read(raw, "length");
        Assert.False(read.CanRun);
        Assert.False(string.IsNullOrWhiteSpace(read.Problem));
        AssertStrictObject(read.Json);
    }

    [Theory]
    // Each of these has more than one reading, or text that could be a further argument.
    [InlineData("""{"a":1}{"a":2}""")]
    [InlineData("""{"to":"a@x.com"}, "body":"hello"}""")]
    [InlineData("""{"path":"C:\Users\new"}""")]
    [InlineData("""{"say":"he said "hi" to me"}""")]
    [InlineData("""{"pin":0123}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""run it""")]
    [InlineData("""{"a":1} and "b" is 2""")]
    public void AnythingWithMoreThanOneMeaning_IsNotRun(string raw)
    {
        var read = ToolCallArguments.Read(raw);
        Assert.False(read.CanRun);
        Assert.False(string.IsNullOrWhiteSpace(read.Problem));
        AssertStrictObject(read.Json);
    }

    [Fact]
    public void TheOutputLimit_IsNamedAsTheCause()
    {
        Assert.Contains("output limit", ToolCallArguments.Read("""{"a":"b""", "length").Problem);
        Assert.DoesNotContain("output limit", ToolCallArguments.Read("""{"a":"b""", "tool_calls").Problem);
    }

    /// <summary>Every cut of a real call is either refused or whole: no cut ever runs as something else.</summary>
    [Fact]
    public void NoPrefixOfACall_CanRun()
    {
        const string whole = """{"op":"run","script":"Remove-Item 'C:\\temp\\a' -Recurse; echo \"done {1}\"","timeout":30,"tags":["a","b"]}""";
        for (int length = 1; length < whole.Length; length++)
            Assert.False(ToolCallArguments.Read(whole[..length]).CanRun, whole[..length]);
        Assert.True(ToolCallArguments.Read(whole).CanRun);
    }

    [Fact]
    public async Task AMalformedCall_IsTold_AndTheNextRequestIsAccepted()
    {
        const string broken = """{"path":"notes.md","content":"half a fi""";
        var provider = StrictProvider(call: (n, _) => n == 1 ? broken : null);
        var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter());
        const string session = "malformed-call";
        service.StartToolSession(session, "SYSTEM", LlmConsumerCatalog.Callers.DemiurgeCommander);
        service.AppendCacheStableWakeSeedToToolSession(session, "go");

        var first = await service.QueryToolSessionAsync(session, Tools(), maxTokensOverride: 50);
        var call = Assert.Single(first.ToolCalls!);
        Assert.Equal(broken, call.function.arguments); // a caller that reads cut-off answers still can
        Assert.Contains("did not run", StewardToolContract.UnreadableArguments(call));
        service.AppendToolResult(session, call.id, call.function.name, StewardToolContract.UnreadableArguments(call)!, preservePromptPrefix: true);

        Assert.True((await service.QueryToolSessionAsync(session, Tools(), maxTokensOverride: 50)).Success);
        var sent = (JArray)JObject.Parse(provider.Bodies[^1])["messages"]!;
        string stored = (string)sent.Single(m => m["tool_calls"] != null)["tool_calls"]![0]!["function"]!["arguments"]!;
        AssertStrictObject(stored);
        Assert.Contains("notes.md", stored);
        Assert.Equal(2, provider.Bodies.Count);
    }

    [Fact]
    public async Task ARepairedCall_RunsWithTheMeaningItHad()
    {
        var provider = StrictProvider(call: (n, _) => n == 1 ? "{\"path\":\"a.txt\",\"content\":\"one\ntwo\",}" : null);
        var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter());
        service.StartToolSession("repaired", "SYSTEM", LlmConsumerCatalog.Callers.DemiurgeCommander);
        service.AppendCacheStableWakeSeedToToolSession("repaired", "go");
        var call = Assert.Single((await service.QueryToolSessionAsync("repaired", Tools(), maxTokensOverride: 50)).ToolCalls!);
        Assert.Null(call.ArgumentsProblem);
        Assert.Equal("one\ntwo", (string)JObject.Parse(call.function.arguments)["content"]!);
        AssertStrictObject(call.function.arguments);
    }

    /// <summary>A conversation that already holds such a call: refused once, put right, and answered in the same call.</summary>
    [Fact]
    public async Task AConversationAlreadyHoldingOne_IsPutRight_AndAskedAgainOnce()
    {
        var provider = StrictProvider(call: (_, _) => null);
        var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter());
        service.StartToolSession("poisoned", "SYSTEM", LlmConsumerCatalog.Callers.DemiurgeCommander);
        service.AppendCacheStableWakeSeedToToolSession("poisoned", "go");
        var log = Messages(service, "poisoned");
        log.Add(new HFWrapper.HFMessage { role = "assistant", content = "", tool_calls = new() { Call("c1", "{\"a\":\"b"), Call("c2", "{}") } });
        log.Add(new HFWrapper.HFMessage { role = "tool", tool_call_id = "c1", name = "write", content = "bad arguments" });

        var answer = await service.QueryToolSessionAsync("poisoned", Tools(), maxTokensOverride: 50);
        Assert.True(answer.Success);
        Assert.Equal(2, provider.Bodies.Count);
        Assert.True(Llm.HasCompleteToolExchanges(Messages(service, "poisoned")));

        Assert.True((await service.QueryToolSessionAsync("poisoned", Tools(), maxTokensOverride: 50)).Success);
        Assert.Equal(3, provider.Bodies.Count); // it stays right
    }

    [Fact]
    public async Task ARefusalTheHistoryDidNotCause_IsNotSentAgain()
    {
        var provider = new FakeProvider((_, _) => LlmSendingKit.Json("{\"error\":{\"message\":\"unknown parameter\",\"code\":400}}", HttpStatusCode.BadRequest));
        var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter());
        service.StartToolSession("config", "SYSTEM", LlmConsumerCatalog.Callers.DemiurgeCommander);
        service.AppendCacheStableWakeSeedToToolSession("config", "go");
        await Assert.ThrowsAsync<RemoteLLMException>(() => service.QueryToolSessionAsync("config", Tools(), maxTokensOverride: 50));
        Assert.Single(provider.Bodies);
    }

    [Fact]
    public void Healing_AnswersOpenCalls_FreesOrphans_AndLeavesAGoodHistoryAlone()
    {
        var log = new List<HFWrapper.HFMessage>
        {
            new() { role = "system", content = "S" },
            new() { role = "tool", tool_call_id = "gone", name = "look", content = "an old result" },
            new() { role = "assistant", content = "", tool_calls = new() { Call("a", "{}"), Call("", "{}") } },
            new() { role = "user", content = "next" },
        };
        Assert.NotNull(ToolCallArguments.HealHistory(log));
        Assert.True(Llm.HasCompleteToolExchanges(log));
        Assert.Contains("an old result", HFWrapper.ContentToText(log[1].content));
        Assert.Equal("next", HFWrapper.ContentToText(log[^1].content));

        var before = log.ToList();
        Assert.Null(ToolCallArguments.HealHistory(log));
        Assert.Equal(before, log);
    }

    [Fact]
    public void NothingAtAll_IsAnEmptyCall_UnlessTheAnswerWasCutOff()
    {
        Assert.True(ToolCallArguments.Read("", "tool_calls").CanRun);
        var cut = ToolCallArguments.Read("", "length");
        Assert.False(cut.CanRun);
        Assert.False(string.IsNullOrWhiteSpace(cut.Problem));
    }

    [Fact] // the output limit cuts off what was written last
    public void ACompleteCallWithoutArguments_RunsThoughTheOneAfterItWasCutOff()
    {
        var (_, caller, _) = ToolCallArguments.Settle(new() { Call("a", ""), Call("b", "{\"path\":\"a.t") }, "length");
        Assert.Null(caller![0].ArgumentsProblem);
        Assert.NotNull(caller[1].ArgumentsProblem);
        (_, caller, _) = ToolCallArguments.Settle(new() { Call("a", "{}"), Call("b", "") }, "length");
        Assert.NotNull(caller![1].ArgumentsProblem);
    }

    [Fact]
    public void WordsBeforeTheObject_AreNoArgument() =>
        Assert.True(ToolCallArguments.Read("Note: I will write the file. {\"path\":\"a.txt\"}").CanRun);

    [Theory] // an argument that stands outside the object is not thrown away
    [InlineData("timeout=5 {\"path\":\"a.txt\"}")]
    [InlineData("path: /tmp/x {\"content\":\"y\"}")]
    public void AnArgumentOutsideTheObject_IsNotDropped(string raw) => Assert.False(ToolCallArguments.Read(raw).CanRun);

    /// <summary>The estimate counts a third too much. A conversation within its limit was shortened because of it.</summary>
    [Fact]
    public async Task OnceMeasured_AConversationIsShortenedByItsRealSize()
    {
        int real = 30_000;
        var provider = new FakeProvider((_, _) => LlmSendingKit.Json(new JObject
        {
            ["id"] = "g", ["model"] = "m",
            ["choices"] = new JArray(new JObject { ["index"] = 0, ["finish_reason"] = "stop", ["message"] = new JObject { ["role"] = "assistant", ["content"] = "ok" } }),
            ["usage"] = new JObject { ["prompt_tokens"] = real, ["completion_tokens"] = 5, ["total_tokens"] = real + 5 },
        }.ToString()));
        var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter());
        service.StartToolSession("measured", "SYSTEM", LlmConsumerCatalog.Callers.DemiurgeCommander);
        void Say(int messages) { for (int i = 0; i < messages; i++) service.AppendUserMessageToToolSession("measured", new string('w', 6_000)); }
        Say(20); // some 40,000 by the estimate, 30,000 in truth
        Assert.False((await service.QueryToolSessionAsync("measured", Tools(), maxTokensOverride: 50, compactAboveTokensOverride: 50_000, contextWindowTokensOverride: 62_000)).ContextWasCompacted);
        Say(8); // some 56,000 by the estimate, 42,000 in truth
        real = 42_000;
        Assert.False((await service.QueryToolSessionAsync("measured", Tools(), maxTokensOverride: 50, compactAboveTokensOverride: 50_000, contextWindowTokensOverride: 62_000)).ContextWasCompacted);
        Say(8); // some 72,000 and 54,000: now it is too long
        Assert.True((await service.QueryToolSessionAsync("measured", Tools(), maxTokensOverride: 50, compactAboveTokensOverride: 50_000, contextWindowTokensOverride: 62_000)).ContextWasCompacted);
    }

    [Fact] // a window of 128,000 with many tools: cut down at 99,000 before, and renewed only at 102,400
    public void AConversationIsRenewedBeforeItIsCutDown_ThoughTheToolsAreLarge()
    {
        const int window = 128_000, output = 8_192, renewedAt = 102_400;
        const double measured = 0.75;
        var tools = Tools();
        tools[0].function.description = new string('t', 90_000);
        int toolTokens = Llm.EstimateToolDefinitionTokens(tools);
        Assert.InRange(toolTokens, 29_000, 31_000);
        double cutDownAt = (Llm.MessageBudgetInEstimatedTokens(window, output, tools, measured) + toolTokens) * measured;
        Assert.InRange(cutDownAt, renewedAt + 1, window * 0.9 - output);
        Assert.Equal(Llm.CalculateToolSessionMessageBudget(window, output, tools), Llm.MessageBudgetInEstimatedTokens(window, output, tools, 0));
    }

    [Fact]
    public void ARefusedConversation_StartsAfreshOncePerHalfHour()
    {
        var refused = new StewardWakeRecovery.RefusedConversations();
        var bad = new RemoteLLMException(RemoteLLMFailureKind.InvalidRequest, "no", "p", "m");
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(refused.StartsAfresh(new RemoteLLMException(RemoteLLMFailureKind.RateLimited, "no", "p", "m"), "s", now));
        Assert.True(refused.StartsAfresh(bad, "s", now));
        Assert.False(refused.StartsAfresh(bad, "s", now.AddMinutes(5)));
        Assert.True(refused.StartsAfresh(bad, "other", now.AddMinutes(5)));
        Assert.True(refused.StartsAfresh(bad, "s", now.AddMinutes(31)));
    }

    private static HFWrapper.HFToolCall Call(string id, string arguments) =>
        new() { id = id, function = new HFWrapper.HFFunctionCall { name = "write", arguments = arguments } };

    private static List<HFWrapper.HFTool> Tools() => new()
    {
        new() { function = new HFWrapper.HFFunctionDefinition { name = "write", description = "Writes.", parameters = JObject.Parse("{\"type\":\"object\",\"properties\":{}}") } },
    };

    /// <summary>Refuses, as real providers do, a history with arguments that are not an object or a call without its result.</summary>
    private static FakeProvider StrictProvider(Func<int, string, string?> call) => new((body, n) =>
    {
        var open = new HashSet<string>();
        foreach (var message in (JArray)JObject.Parse(body)["messages"]!)
        {
            foreach (var tc in message["tool_calls"] as JArray ?? new JArray())
            {
                open.Add((string)tc["id"]!);
                if (!IsStrictObject((string)tc["function"]!["arguments"]!))
                    return LlmSendingKit.Json("{\"error\":{\"message\":\"function.arguments must be valid JSON\",\"code\":400}}", HttpStatusCode.BadRequest);
            }
            if ((string?)message["role"] == "tool") open.Remove((string)message["tool_call_id"]!);
        }
        if (open.Count > 0) return LlmSendingKit.Json("{\"error\":{\"message\":\"tool call without a result\",\"code\":400}}", HttpStatusCode.BadRequest);
        if (call(n, body) is not { } arguments) return LlmSendingKit.Ok();
        return LlmSendingKit.Json(JsonSerializer.Serialize(new
        {
            id = "g", model = "m",
            choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new { role = "assistant", content = "", tool_calls = new[] { new { id = "call1", type = "function", function = new { name = "write", arguments } } } } } },
            usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 },
        }));
    });

    private static List<HFWrapper.HFMessage> Messages(Llm llm, string id) =>
        ((Dictionary<string, Llm.KliveLLMSession>)typeof(Llm).GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(llm)!)[id].structuredMessages;

    private static bool IsStrictObject(string json)
    {
        try { using var d = JsonDocument.Parse(json); return d.RootElement.ValueKind == JsonValueKind.Object; }
        catch (JsonException) { return false; }
    }

    private static void AssertStrictObject(string json) => Assert.True(IsStrictObject(json), json);
}
