using System.Net;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM;

/// <summary>
/// Anthropic's own Messages API as a KliveLLM provider (29 Nov 2026). The "anthropic" router used to be a
/// CustomOpenAI router on Anthropic's OpenAI-compatibility endpoint, which cannot cache: every KliveAgent call
/// from 18 Nov was billed in full (0 cached tokens on 37-66 K prompts). These pin the translation from the
/// OpenAI-shaped requests the rest of KliveLLM builds: the system prompt's cache breakpoint, alternating turns
/// with every tool call answered, tools, thinking and effort per model, and failures that retry like any other
/// provider's.
/// </summary>
public sealed class AnthropicProviderTests
{
    private static LlmService.RemoteLLMProviderConfiguration Anthropic(string model = "claude-haiku-5-5") =>
        new(LlmService.LLMProvider.Anthropic, "Anthropic", "https://api.anthropic.com/v1/chat/completions", "k", model);

    private static HFWrapper.HFLLMInferenceRequest AgentTurn(string model = "claude-haiku-5-5")
    {
        var payload = new HFWrapper.HFLLMInferenceRequest
        {
            model = model,
            max_tokens = 4096,
            tools = new List<HFWrapper.HFTool>
            {
                new()
                {
                    function = new HFWrapper.HFFunctionDefinition
                    {
                        name = "execute_js",
                        description = "Run a script.",
                        parameters = new { type = "object", properties = new { code = new { type = "string", description = "The script" } }, required = new[] { "code" } },
                    },
                },
            },
        };
        payload.BuildMessagesFromList(new List<HFWrapper.HFMessage>
        {
            new() { role = "system", content = "You are KliveAgent." + LlmService.CacheBreakpointMarker + "[Memories] none" },
            new() { role = "user", content = "Join voice channel 1463678795113300000" },
            new()
            {
                role = "assistant", content = "Checking the bot.",
                tool_calls = new List<HFWrapper.HFToolCall>
                {
                    new() { id = "call_1", function = new HFWrapper.HFFunctionCall { name = "execute_js", arguments = "{\"code\":\"Log(1)\"}" } },
                },
            },
            new() { role = "tool", tool_call_id = "call_1", content = "[OK | 12ms] 1" },
            new() { role = "user", content = "Those steps succeeded. Continue with the NEXT step." },
        });
        return payload;
    }

    private static JsonElement Wire(HFWrapper.HFLLMInferenceRequest payload, string model)
    {
        // The SDK's params serialise their wire body under RawBodyData (the rest is its own bookkeeping).
        var parameters = LlmService.BuildAnthropicRequest(payload, model);
        string json = JsonSerializer.Serialize(parameters);
        return JsonDocument.Parse(json).RootElement.GetProperty("RawBodyData").Clone();
    }

    [Theory]
    [InlineData("https://api.anthropic.com/v1/chat/completions", "https://api.anthropic.com")]
    [InlineData("https://api.anthropic.com/v1", "https://api.anthropic.com")]
    [InlineData("https://api.anthropic.com/", "https://api.anthropic.com")]
    [InlineData(null, "https://api.anthropic.com")]
    public void SdkBaseUrl_DropsTheOpenAIPath(string? endpoint, string expected) =>
        Assert.Equal(expected, LlmService.AnthropicSdkBaseUrl(endpoint));

    [Fact]
    public void ARouterOnAnthropicsHost_IsAnthropic_NotTheOpenAICompatibilityLayer()
    {
        Assert.True(LlmService.IsAnthropicEndpoint("https://api.anthropic.com/v1/chat/completions"));
        Assert.False(LlmService.IsAnthropicEndpoint("https://openrouter.ai/api/v1/chat/completions"));
        Assert.Equal(LlmRouterIds.Custom, LlmRouterRegistry.FromProvider(LlmService.LLMProvider.Anthropic));
    }

    [Fact]
    public void PromptCaching_MarksTheStableSystemPart_AndTurnsOnAutomaticCaching()
    {
        var payload = AgentTurn();
        LlmService.ApplyPromptCaching(ref payload, Anthropic());
        Assert.NotNull(payload.cache_control);
        var parts = Assert.IsType<List<object>>(payload.messages[0].content);
        Assert.Equal(2, parts.Count);
        Assert.NotNull(((HFWrapper.HFTextPart)parts[0]).cache_control);
        Assert.Null(((HFWrapper.HFTextPart)parts[1]).cache_control);
        Assert.DoesNotContain(LlmService.CacheBreakpointMarker, HFWrapper.ContentToText(payload.messages[0].content));

        var wire = Wire(payload, "claude-haiku-5-5");
        Assert.Equal("ephemeral", wire.GetProperty("cache_control").GetProperty("type").GetString());
        var system = wire.GetProperty("system");
        Assert.Equal(2, system.GetArrayLength());
        Assert.Equal("You are KliveAgent.", system[0].GetProperty("text").GetString());
        Assert.Equal("ephemeral", system[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.False(system[1].TryGetProperty("cache_control", out _));
    }

    [Fact]
    public void Turns_Alternate_AndToolResultsComeFirstInTheirTurn()
    {
        var wire = Wire(AgentTurn(), "claude-haiku-5-5");
        var messages = wire.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        Assert.Equal("user", messages[2].GetProperty("role").GetString());

        var assistant = messages[1].GetProperty("content");
        Assert.Equal("text", assistant[0].GetProperty("type").GetString());
        Assert.Equal("tool_use", assistant[1].GetProperty("type").GetString());
        Assert.Equal("call_1", assistant[1].GetProperty("id").GetString());
        Assert.Equal("Log(1)", assistant[1].GetProperty("input").GetProperty("code").GetString());

        var answer = messages[2].GetProperty("content");
        Assert.Equal("tool_result", answer[0].GetProperty("type").GetString());
        Assert.Equal("call_1", answer[0].GetProperty("tool_use_id").GetString());
        Assert.Equal("text", answer[1].GetProperty("type").GetString());
        Assert.Contains("NEXT step", answer[1].GetProperty("text").GetString());
    }

    [Fact]
    public void Tools_KeepTheirSchema()
    {
        var tool = Wire(AgentTurn(), "claude-haiku-5-5").GetProperty("tools")[0];
        Assert.Equal("execute_js", tool.GetProperty("name").GetString());
        var schema = tool.GetProperty("input_schema");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("string", schema.GetProperty("properties").GetProperty("code").GetProperty("type").GetString());
        Assert.Equal("code", schema.GetProperty("required")[0].GetString());
    }

    [Fact]
    public void Haiku_RunsWithoutThinking_AtTheEffortAsked_AndOpus55AlwaysThinks()
    {
        var payload = AgentTurn();
        payload.reasoning_effort = "medium";
        var haiku = Wire(payload, "claude-haiku-5-5");
        Assert.Equal("disabled", haiku.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("medium", haiku.GetProperty("output_config").GetProperty("effort").GetString());

        var opus = Wire(payload, "claude-opus-5-5");
        Assert.False(opus.TryGetProperty("thinking", out _));
        Assert.Equal("medium", opus.GetProperty("output_config").GetProperty("effort").GetString());

        payload.reasoning_effort = "off";
        Assert.Equal("low", Wire(payload, "claude-haiku-5-5").GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public void AToolCallWhoseResultWasLost_IsAnswered_AndAResultWithoutItsCall_BecomesText()
    {
        var payload = new HFWrapper.HFLLMInferenceRequest { model = "claude-haiku-5-5" };
        payload.BuildMessagesFromList(new List<HFWrapper.HFMessage>
        {
            new() { role = "user", content = "go" },
            new() { role = "tool", tool_call_id = "gone", content = "a result from before a compaction" },
            new()
            {
                role = "assistant", content = "",
                tool_calls = new List<HFWrapper.HFToolCall> { new() { id = "call_2", function = new HFWrapper.HFFunctionCall { name = "execute_js", arguments = "{}" } } },
            },
        });
        var messages = Wire(payload, "claude-haiku-5-5").GetProperty("messages");
        var first = messages[0].GetProperty("content");
        Assert.All(first.EnumerateArray(), b => Assert.NotEqual("tool_result", b.GetProperty("type").GetString()));
        Assert.Contains(first.EnumerateArray(), b => b.GetProperty("text").GetString()!.Contains("a result from before a compaction"));

        var last = messages[messages.GetArrayLength() - 1];
        Assert.Equal("user", last.GetProperty("role").GetString());
        Assert.Equal("call_2", last.GetProperty("content")[0].GetProperty("tool_use_id").GetString());
    }

    [Fact]
    public void AnAnthropicReply_IsReplayedAsItCame_ThinkingSignatureIncluded()
    {
        var blocks = new JArray
        {
            new JObject { ["type"] = "thinking", ["thinking"] = "the bot needs VoiceNext", ["signature"] = "sig-123" },
            new JObject { ["type"] = "tool_use", ["id"] = "toolu_1", ["name"] = "execute_js", ["input"] = new JObject { ["code"] = "1" } },
        };
        var payload = new HFWrapper.HFLLMInferenceRequest { model = "claude-opus-5-5" };
        payload.BuildMessagesFromList(new List<HFWrapper.HFMessage>
        {
            new() { role = "user", content = "join" },
            new()
            {
                role = "assistant", content = "",
                tool_calls = new List<HFWrapper.HFToolCall> { new() { id = "toolu_1", function = new HFWrapper.HFFunctionCall { name = "execute_js", arguments = "{\"code\":\"1\"}" } } },
                AnthropicBlocks = blocks.ToString(Newtonsoft.Json.Formatting.None),
            },
            new() { role = "tool", tool_call_id = "toolu_1", content = "1" },
        });
        var assistant = Wire(payload, "claude-opus-5-5").GetProperty("messages")[1].GetProperty("content");
        Assert.Equal("thinking", assistant[0].GetProperty("type").GetString());
        Assert.Equal("sig-123", assistant[0].GetProperty("signature").GetString());
        Assert.Equal("tool_use", assistant[1].GetProperty("type").GetString());
    }

    [Fact]
    public void Images_AreSentAsImageBlocks()
    {
        var payload = new HFWrapper.HFLLMInferenceRequest { model = "claude-haiku-5-5" };
        payload.BuildMessagesFromList(new List<HFWrapper.HFMessage>
        {
            new()
            {
                role = "user",
                content = new List<object>
                {
                    new HFWrapper.HFTextPart { text = "What is on screen?" },
                    new HFWrapper.HFImagePart { image_url = new HFWrapper.HFImageUrl { url = "data:image/png;base64,iVBORw0KGgo=" } },
                },
            },
        });
        var content = Wire(payload, "claude-haiku-5-5").GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal("base64", content[1].GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("image/png", content[1].GetProperty("source").GetProperty("media_type").GetString());
    }

    [Fact]
    public void Failures_RetryLikeAnyProviders()
    {
        var config = Anthropic();
        var network = LlmService.ToRemoteFailure(new HttpRequestException("reset"), config, "claude-haiku-5-5", 100);
        Assert.Equal(RemoteLLMFailureKind.Network, network.Kind);
        Assert.True(network.IsRetryable);

        var timeout = LlmService.ToRemoteFailure(new TaskCanceledException("slow"), config, "claude-haiku-5-5", 100);
        Assert.Equal(RemoteLLMFailureKind.Timeout, timeout.Kind);
        Assert.True(timeout.IsRetryable);
    }

    [Fact]
    public void TheRouterTest_AsksForLowEffort()
    {
        var payload = KliveLLMRoutes.RouterTestPayload(Anthropic(), "claude-haiku-5-5");
        Assert.Equal("low", payload.reasoning_effort);
    }
}
