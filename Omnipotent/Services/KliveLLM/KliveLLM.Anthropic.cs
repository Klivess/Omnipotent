using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StjSerializer = System.Text.Json.JsonSerializer;

namespace Omnipotent.Services.KliveLLM;

/// <summary>
/// Anthropic's own Messages API, through the official SDK.
///
/// Until 29 Nov 2026 a router on api.anthropic.com was a CustomOpenAI router pointed at Anthropic's
/// OpenAI-compatibility endpoint. That endpoint has no prompt caching, ignores reasoning effort and returns
/// no thinking, so every KliveAgent call from 18 Nov (37-66 K prompt tokens on claude-haiku-5-5) was billed
/// and prefilled in full: 0 cached tokens on every call. Such a router is now <see cref="LLMProvider.Anthropic"/>:
/// the OpenAI-shaped request the rest of KliveLLM builds is translated here into a Messages request, with
/// the system prompt's stable part and the conversation tail cached, and the reply translated back.
///
/// Thinking follows the OmniSettings level the call resolved to (ThinkingType, or the caller's own setting):
/// Off switches it off where the model allows that and otherwise asks for the lowest effort; Low, Medium and
/// High switch it on at that effort. Assistant blocks are replayed verbatim from
/// <see cref="HFWrapper.HFMessage.AnthropicBlocks"/>. Today's sessions edit their own history (old tool results
/// are trimmed, long sessions compacted), which newer models refuse beside a replayed thinking block, so they
/// are asked to drop the blocks that no longer match instead of rejecting the request.
/// </summary>
public partial class KliveLLM
{
    private static readonly ConcurrentDictionary<string, AnthropicClient> AnthropicClients = new(StringComparer.Ordinal);

    /// <summary>The SDK's base URL for a router endpoint ("https://api.anthropic.com/v1/chat/completions",
    /// "https://api.anthropic.com/v1" or "https://api.anthropic.com" all give "https://api.anthropic.com").</summary>
    internal static string AnthropicSdkBaseUrl(string? endpoint)
    {
        string url = (endpoint ?? string.Empty).Trim().TrimEnd('/');
        foreach (string suffix in new[] { "/chat/completions", "/v1" })
            if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) url = url[..^suffix.Length];
        return url.Length == 0 ? "https://api.anthropic.com" : url;
    }

    private static AnthropicClient AnthropicClientFor(RemoteLLMProviderConfiguration config) =>
        AnthropicClients.GetOrAdd(config.ApiKey + "\n" + config.ChatCompletionsEndpoint, _ => new AnthropicClient
        {
            ApiKey = config.ApiKey,
            BaseUrl = AnthropicSdkBaseUrl(config.ChatCompletionsEndpoint),
            // KliveLLM retries itself (below, and its callers), with the backoff and telemetry the other
            // providers get; the SDK's own retries would hide attempts from the ledger.
            MaxRetries = 0,
            Timeout = TimeSpan.FromMinutes(10),
        });

    // What each model accepts. The older behaviours are listed by the models that have them, so a model
    // released after this was written gets a request the newest ones take, not a 400.
    private static bool ModelMatches(string? model, string pattern) =>
        System.Text.RegularExpressions.Regex.IsMatch((model ?? string.Empty).ToLowerInvariant(), pattern);

    /// <summary>Whether <paramref name="model"/> accepts thinking "disabled". Opus and Sonnet from 5.5 on, and
    /// the Fable and Mythos models, refuse it.</summary>
    internal static bool AnthropicCanDisableThinking(string? model) =>
        ModelMatches(model, @"claude-(3|(opus|sonnet)-4|haiku-4-5|haiku-5-5|(opus|sonnet)-5(?!-\d))");

    private static bool AnthropicSupportsAdaptiveThinking(string? model) =>
        ModelMatches(model, @"claude-((opus|sonnet)-4-[6-9](?!\d)|(opus|sonnet|haiku|fable|mythos)-[5-9](?!\d)|mythos-preview)");

    /// <summary>Models from before adaptive thinking, which think against a token budget instead.</summary>
    private static bool AnthropicTakesThinkingBudget(string? model) =>
        !AnthropicSupportsAdaptiveThinking(model) && ModelMatches(model, @"claude-(3-7|haiku-4-5|(opus|sonnet)-4)");

    /// <summary>Whether the model checks that nothing before a replayed thinking block has changed.</summary>
    private static bool AnthropicChecksThinkingPrefix(string? model) =>
        AnthropicSupportsAdaptiveThinking(model)
        && !ModelMatches(model, @"claude-((opus|sonnet)-4-|(opus|sonnet|fable|mythos)-5(?!-\d)|mythos-preview)");

    /// <summary>Whether the model can be made to call a tool (tool_choice "any" or a named tool).</summary>
    private static bool AnthropicCanForceTools(string? model) =>
        ModelMatches(model, @"claude-(3|(opus|sonnet)-4|haiku-4-5|haiku-5-5|(opus|sonnet|fable|mythos)-5(?!-\d))");

    /// <summary>Unstated leaves the model's own default in place.</summary>
    private enum AnthropicThinking { Unstated, Off, BetweenTools, Adaptive, Budget }

    private static AnthropicThinking ThinkingFor(string model, string level, bool forcesTool)
    {
        bool off = level is "off" or "none" or "minimal";
        if (off && AnthropicCanDisableThinking(model)) return AnthropicThinking.Off;
        // Sonnet 5.5 has its own way of being switched off.
        if (off && ModelMatches(model, @"claude-sonnet-5-5")) return AnthropicThinking.BetweenTools;
        if (AnthropicSupportsAdaptiveThinking(model))
            return level.Length == 0 && !AnthropicChecksThinkingPrefix(model) ? AnthropicThinking.Unstated : AnthropicThinking.Adaptive;
        // Budgeted thinking refuses a forced tool call, and the call matters more than the thought.
        return AnthropicTakesThinkingBudget(model) && level.Length > 0 && !off && !forcesTool
            ? AnthropicThinking.Budget
            : AnthropicThinking.Unstated;
    }

    /// <summary>Output tokens left for thinking on top of the answer the caller asked for: max_tokens covers
    /// both, so a short answer's budget would otherwise be spent before the answer began.</summary>
    private static int ThinkingRoom(string level) => level switch
    {
        "off" or "none" or "minimal" or "low" => 2_048,
        "high" => 16_384,
        _ => 8_192,
    };

    /// <summary>Whether <paramref name="model"/> takes the effort setting (Claude 5 family, Opus/Sonnet 4.6+).</summary>
    internal static bool AnthropicSupportsEffort(string? model)
    {
        string id = (model ?? string.Empty).ToLowerInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(id, @"claude-(opus|sonnet|haiku|fable|mythos)-5")
            || System.Text.RegularExpressions.Regex.IsMatch(id, @"claude-(opus|sonnet)-4-[6-9]");
    }

    /// <summary>
    /// The Messages request for an OpenAI-shaped payload. Pure, so the translation is tested without a key:
    /// leading system messages become system blocks (a part marked cache_control keeps its breakpoint);
    /// user, assistant and tool turns become alternating user/assistant turns, tool results first in their
    /// user turn and every tool_use answered; tools keep their JSON schema.
    /// </summary>
    internal static MessageCreateParams BuildAnthropicRequest(HFWrapper.HFLLMInferenceRequest payload, string model)
    {
        var system = new List<TextBlockParam>();
        var turns = new List<AnthropicTurn>();
        bool conversationStarted = false;

        string level = (payload.reasoning_effort ?? string.Empty).Trim().ToLowerInvariant();
        var (choice, forcedTool) = MapToolChoice(payload.tool_choice);
        var thinking = ThinkingFor(model, level, forcesTool: forcedTool != null);
        // With thinking off there is no way to ask for stale blocks to be dropped, so none are sent.
        bool replayThinking = thinking is not (AnthropicThinking.Off or AnthropicThinking.BetweenTools);

        foreach (var message in payload.messages ?? Array.Empty<HFWrapper.HFMessage>())
        {
            if (message == null) continue;
            switch (message.role)
            {
                case "system" when !conversationStarted:
                    foreach (var block in TextBlocks(message.content))
                        system.Add(block);
                    break;
                case "system":
                    // A note added mid-conversation: an operator instruction, so it is marked as one.
                    Turn(turns, "user").Blocks.Add(new TextBlockParam { Text = "[System note] " + HFWrapper.ContentToText(message.content) });
                    break;
                case "assistant":
                    conversationStarted = true;
                    AddAssistant(Turn(turns, "assistant"), message, replayThinking);
                    break;
                case "tool":
                    conversationStarted = true;
                    Turn(turns, "user").ToolResults.Add(new ToolResultBlockParam
                    {
                        ToolUseID = message.tool_call_id ?? string.Empty,
                        Content = NonEmpty(HFWrapper.ContentToText(message.content), "(no output)"),
                    });
                    break;
                default:
                    conversationStarted = true;
                    AddUserContent(Turn(turns, "user"), message.content);
                    break;
            }
        }

        PairToolCalls(turns);
        if (turns.Count == 0 || turns[0].Role != "user")
            turns.Insert(0, new AnthropicTurn("user") { Blocks = { new TextBlockParam { Text = "(conversation continues)" } } });
        if (turns[^1].Role != "user")
            turns.Add(new AnthropicTurn("user") { Blocks = { new TextBlockParam { Text = "Continue." } } });

        // A model that refuses a forced tool call is told which tool to use instead.
        if (forcedTool != null && !AnthropicCanForceTools(model))
        {
            choice = new ToolChoiceAuto();
            system.Add(new TextBlockParam { Text = forcedTool.Length == 0 ? "Answer by calling one of the tools." : $"Answer by calling the `{forcedTool}` tool." });
        }

        int answerTokens = payload.max_tokens is > 0 ? payload.max_tokens.Value : 16_000;
        // A one-token request only warms the cache.
        bool thinks = thinking is AnthropicThinking.Adaptive or AnthropicThinking.Budget && answerTokens > 1;
        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = thinks ? Math.Min(answerTokens + ThinkingRoom(level), Math.Max(answerTokens, 64_000)) : answerTokens,
            Messages = turns.Select(t => t.ToParam()).ToList(),
        };
        if (system.Count > 0) parameters = parameters with { System = system };
        if (payload.tools is { Count: > 0 } tools)
            parameters = parameters with { Tools = tools.Select(ToAnthropicTool).Select(t => (ToolUnion)t).ToList() };
        if (choice != null)
            parameters = parameters with { ToolChoice = choice };
        if (payload.stop is { Count: > 0 } stops)
            parameters = parameters with { StopSequences = stops };
        if (payload.cache_control != null)
            parameters = parameters with { CacheControl = new CacheControlEphemeral() };
        if (AnthropicSupportsEffort(model) && MapEffort(level) is { } effort)
            parameters = parameters with { OutputConfig = new OutputConfig { Effort = effort } };

        switch (thinking)
        {
            case AnthropicThinking.Off:
                return parameters with { Thinking = new ThinkingConfigDisabled() };
            case AnthropicThinking.Budget:
                return parameters with { Thinking = new ThinkingConfigEnabled(ThinkingRoom(level)) };
            case AnthropicThinking.BetweenTools:
                return WithRawThinking(parameters, new { type = "between_tools" });
            case AnthropicThinking.Adaptive when AnthropicChecksThinkingPrefix(model):
                return WithRawThinking(parameters,
                    new { type = "adaptive", block_binding = new { prefix_mismatch_behavior = "drop_block" } },
                    beta: "thinking-binding-controls-2026-08-01");
            case AnthropicThinking.Adaptive:
                return parameters with { Thinking = new ThinkingConfigAdaptive() };
            default:
                return parameters;
        }
    }

    /// <summary>A thinking setting the SDK has no type for yet, written into the request body as it is.</summary>
    private static MessageCreateParams WithRawThinking(MessageCreateParams parameters, object thinking, string? beta = null)
    {
        var body = parameters.RawBodyData.ToDictionary(p => p.Key, p => p.Value);
        body["thinking"] = StjSerializer.SerializeToElement(thinking);
        var headers = parameters.RawHeaderData.ToDictionary(p => p.Key, p => p.Value);
        if (beta != null) headers["anthropic-beta"] = StjSerializer.SerializeToElement(beta);
        return MessageCreateParams.FromRawUnchecked(headers, parameters.RawQueryData, body);
    }

    private sealed class AnthropicTurn
    {
        public AnthropicTurn(string role) => Role = role;
        public string Role { get; }
        public List<ToolResultBlockParam> ToolResults { get; } = new();
        public List<ContentBlockParam> Blocks { get; } = new();

        public MessageParam ToParam()
        {
            var content = new List<ContentBlockParam>();
            foreach (var result in ToolResults) content.Add(result);
            content.AddRange(Blocks);
            if (content.Count == 0) content.Add(new TextBlockParam { Text = "…" });
            return new MessageParam
            {
                Role = Role == "assistant" ? Anthropic.Models.Messages.Role.Assistant : Anthropic.Models.Messages.Role.User,
                Content = content,
            };
        }
    }

    private static AnthropicTurn Turn(List<AnthropicTurn> turns, string role)
    {
        if (turns.Count > 0 && turns[^1].Role == role) return turns[^1];
        var turn = new AnthropicTurn(role);
        turns.Add(turn);
        return turn;
    }

    private static string NonEmpty(string? text, string fallback) => string.IsNullOrWhiteSpace(text) ? fallback : text;

    private static IEnumerable<TextBlockParam> TextBlocks(object? content)
    {
        if (content is string s)
        {
            if (!string.IsNullOrWhiteSpace(s)) yield return new TextBlockParam { Text = s };
            yield break;
        }
        if (content is System.Collections.IEnumerable parts)
        {
            foreach (var part in parts)
            {
                string? text = part switch
                {
                    HFWrapper.HFTextPart t => t.text,
                    JObject jo when (string?)jo["type"] == "text" => (string?)jo["text"],
                    string str => str,
                    _ => null,
                };
                if (string.IsNullOrWhiteSpace(text)) continue;
                bool cached = part is HFWrapper.HFTextPart { cache_control: not null }
                              || part is JObject marked && marked["cache_control"] != null;
                yield return cached
                    ? new TextBlockParam { Text = text, CacheControl = new CacheControlEphemeral() }
                    : new TextBlockParam { Text = text };
            }
            yield break;
        }
        string other = HFWrapper.ContentToText(content);
        if (!string.IsNullOrWhiteSpace(other)) yield return new TextBlockParam { Text = other };
    }

    private static void AddUserContent(AnthropicTurn turn, object? content)
    {
        if (content is string || content is not System.Collections.IEnumerable parts)
        {
            foreach (var block in TextBlocks(content)) turn.Blocks.Add(block);
            return;
        }
        foreach (var part in parts)
        {
            switch (part)
            {
                case HFWrapper.HFImagePart image when ToImageBlock(image.image_url?.url) is { } imageBlock:
                    turn.Blocks.Add(imageBlock);
                    break;
                case JObject jo when (string?)jo["type"] == "image_url" && ToImageBlock((string?)jo["image_url"]?["url"]) is { } jsonImage:
                    turn.Blocks.Add(jsonImage);
                    break;
                case HFWrapper.HFFilePart file when ToPdfBlock(file.file?.file_data) is { } pdf:
                    turn.Blocks.Add(pdf);
                    break;
                case HFWrapper.HFInputAudioPart:
                    turn.Blocks.Add(new TextBlockParam { Text = "[audio not sent: this model takes no audio]" });
                    break;
                default:
                    foreach (var block in TextBlocks(new List<object> { part })) turn.Blocks.Add(block);
                    break;
            }
        }
    }

    private static ContentBlockParam? ToImageBlock(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var data = System.Text.RegularExpressions.Regex.Match(url, @"^data:(?<type>image/[a-z0-9.+-]+);base64,(?<data>.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        if (data.Success)
        {
            var mediaType = data.Groups["type"].Value.ToLowerInvariant() switch
            {
                "image/png" => MediaType.ImagePng,
                "image/gif" => MediaType.ImageGif,
                "image/webp" => MediaType.ImageWebP,
                _ => MediaType.ImageJpeg,
            };
            return new ImageBlockParam { Source = new Base64ImageSource { Data = data.Groups["data"].Value, MediaType = mediaType } };
        }
        return url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? new ImageBlockParam { Source = new UrlImageSource { Url = url } }
            : null;
    }

    private static ContentBlockParam? ToPdfBlock(string? dataUri)
    {
        if (string.IsNullOrWhiteSpace(dataUri)) return null;
        const string prefix = "data:application/pdf;base64,";
        return dataUri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? new DocumentBlockParam { Source = new Base64PdfSource { Data = dataUri[prefix.Length..] } }
            : null;
    }

    private static void AddAssistant(AnthropicTurn turn, HFWrapper.HFMessage message, bool replayThinking)
    {
        // A reply this provider gave is replayed exactly as it came, thinking signatures included.
        if (!string.IsNullOrWhiteSpace(message.AnthropicBlocks) && ReplayBlocks(message.AnthropicBlocks, replayThinking) is { Count: > 0 } replayed)
        {
            turn.Blocks.AddRange(replayed);
            return;
        }
        string text = HFWrapper.ContentToText(message.content);
        if (!string.IsNullOrWhiteSpace(text)) turn.Blocks.Add(new TextBlockParam { Text = text });
        foreach (var call in message.tool_calls ?? new List<HFWrapper.HFToolCall>())
        {
            if (call?.function == null) continue;
            turn.Blocks.Add(new ToolUseBlockParam
            {
                ID = string.IsNullOrWhiteSpace(call.id) ? "call_" + Guid.NewGuid().ToString("N")[..12] : call.id,
                Name = call.function.name ?? "unknown",
                Input = ParseToolArguments(call.function.arguments),
            });
        }
    }

    private static List<ContentBlockParam>? ReplayBlocks(string json, bool replayThinking)
    {
        try
        {
            var blocks = new List<ContentBlockParam>();
            foreach (var block in JArray.Parse(json).OfType<JObject>())
            {
                switch ((string?)block["type"])
                {
                    case "text" when !string.IsNullOrEmpty((string?)block["text"]):
                        blocks.Add(new TextBlockParam { Text = (string)block["text"]! });
                        break;
                    case "thinking" when replayThinking:
                        blocks.Add(new ThinkingBlockParam { Thinking = (string?)block["thinking"] ?? "", Signature = (string?)block["signature"] ?? "" });
                        break;
                    case "redacted_thinking" when replayThinking:
                        blocks.Add(new RedactedThinkingBlockParam { Data = (string?)block["data"] ?? "" });
                        break;
                    case "tool_use":
                        blocks.Add(new ToolUseBlockParam
                        {
                            ID = (string?)block["id"] ?? "",
                            Name = (string?)block["name"] ?? "",
                            Input = ParseToolArguments(block["input"]?.ToString(Formatting.None)),
                        });
                        break;
                }
            }
            return blocks;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    internal static Dictionary<string, JsonElement> ParseToolArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, JsonElement>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        }
        catch (System.Text.Json.JsonException) { }
        return new Dictionary<string, JsonElement> { ["_raw"] = StjSerializer.SerializeToElement(json) };
    }

    /// <summary>
    /// Every tool_use must be answered in the next user turn, and a tool_result must answer a tool_use in the
    /// turn before it, or the API refuses the request. Compaction and trimming can break either: a missing
    /// answer is filled in, and a result whose call is gone becomes plain text.
    /// </summary>
    private static void PairToolCalls(List<AnthropicTurn> turns)
    {
        for (int i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (turn.Role == "user")
            {
                var asked = i > 0 && turns[i - 1].Role == "assistant"
                    ? turns[i - 1].Blocks.Select(b => b.Value).OfType<ToolUseBlockParam>().Select(t => t.ID).ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                var orphans = turn.ToolResults.Where(r => !asked.Contains(r.ToolUseID)).ToList();
                foreach (var orphan in orphans)
                {
                    turn.ToolResults.Remove(orphan);
                    turn.Blocks.Insert(0, new TextBlockParam { Text = "[Result of an earlier call] " + DescribeToolResult(orphan) });
                }
                continue;
            }

            var ids = turn.Blocks.Select(b => b.Value).OfType<ToolUseBlockParam>().Select(t => t.ID).ToList();
            if (ids.Count == 0) continue;
            if (i + 1 >= turns.Count || turns[i + 1].Role != "user")
                turns.Insert(i + 1, new AnthropicTurn("user"));
            var next = turns[i + 1];
            foreach (string id in ids)
                if (!next.ToolResults.Any(r => r.ToolUseID == id))
                    next.ToolResults.Add(new ToolResultBlockParam { ToolUseID = id, Content = "(no result was kept for this call)" });
        }
    }

    private static string DescribeToolResult(ToolResultBlockParam result) =>
        result.Content?.ToString() ?? "(no output)";

    private static Tool ToAnthropicTool(HFWrapper.HFTool tool)
    {
        var function = tool.function ?? new HFWrapper.HFFunctionDefinition { name = "unknown" };
        string schemaJson = JsonConvert.SerializeObject(function.parameters ?? new { type = "object", properties = new { } });
        var properties = new Dictionary<string, JsonElement>();
        var required = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(schemaJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                foreach (var property in props.EnumerateObject()) properties[property.Name] = property.Value.Clone();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
                foreach (var item in req.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name) required.Add(name);
        }
        catch (System.Text.Json.JsonException) { }
        return new Tool
        {
            Name = function.name ?? "unknown",
            Description = function.description,
            InputSchema = new InputSchema { Properties = properties, Required = required },
        };
    }

    /// <summary>The tool choice to send. <c>Forced</c> is null unless a call is demanded: then the demanded
    /// tool's name, or empty for any of them.</summary>
    private static (ToolChoice? Choice, string? Forced) MapToolChoice(object? choice)
    {
        switch (choice)
        {
            case null:
                return (null, null);
            case string s when s.Equals("none", StringComparison.OrdinalIgnoreCase):
                return (new ToolChoiceNone(), null);
            case string s when s.Equals("required", StringComparison.OrdinalIgnoreCase) || s.Equals("any", StringComparison.OrdinalIgnoreCase):
                return (new ToolChoiceAny(), string.Empty);
            case string:
                return (new ToolChoiceAuto(), null);
        }
        var json = choice as JToken ?? JToken.FromObject(choice);
        string? name = (string?)json["function"]?["name"] ?? (string?)json["name"];
        return string.IsNullOrWhiteSpace(name) ? (new ToolChoiceAuto(), null) : (new ToolChoiceTool { Name = name }, name);
    }

    private static Effort? MapEffort(string? level) => (level ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "low" or "off" or "none" or "minimal" => Effort.Low,
        "medium" => Effort.Medium,
        "high" => Effort.High,
        _ => null,
    };

    /// <summary>The Messages reply as the OpenAI-shaped response the rest of KliveLLM reads. Cache reads and
    /// writes count into prompt_tokens (OpenAI's convention) and are reported in prompt_tokens_details.</summary>
    internal static HFWrapper.HFLLMInferenceResponse ToInferenceResponse(Message message)
    {
        var text = new StringBuilder();
        var calls = new List<HFWrapper.HFToolCall>();
        var blocks = new JArray();
        foreach (var block in message.Content)
        {
            if (block.TryPickText(out TextBlock? textBlock))
            {
                text.Append(textBlock.Text);
                blocks.Add(new JObject { ["type"] = "text", ["text"] = textBlock.Text });
            }
            else if (block.TryPickThinking(out ThinkingBlock? thinking))
            {
                blocks.Add(new JObject { ["type"] = "thinking", ["thinking"] = thinking.Thinking, ["signature"] = thinking.Signature });
            }
            else if (block.TryPickRedactedThinking(out RedactedThinkingBlock? redacted))
            {
                blocks.Add(new JObject { ["type"] = "redacted_thinking", ["data"] = redacted.Data });
            }
            else if (block.TryPickToolUse(out ToolUseBlock? toolUse))
            {
                string arguments = StjSerializer.Serialize(toolUse.Input);
                calls.Add(new HFWrapper.HFToolCall
                {
                    id = toolUse.ID,
                    function = new HFWrapper.HFFunctionCall { name = toolUse.Name, arguments = arguments },
                });
                blocks.Add(new JObject { ["type"] = "tool_use", ["id"] = toolUse.ID, ["name"] = toolUse.Name, ["input"] = JToken.Parse(arguments) });
            }
        }

        long input = message.Usage.InputTokens;
        long cacheRead = message.Usage.CacheReadInputTokens ?? 0;
        long cacheWrite = message.Usage.CacheCreationInputTokens ?? 0;
        long output = message.Usage.OutputTokens;
        string stop = AnthropicStopReason(message);
        return new HFWrapper.HFLLMInferenceResponse
        {
            id = message.ID,
            model = message.Model,
            @object = "chat.completion",
            choices = new List<HFWrapper.HFLLMInferenceResponse.Choice>
            {
                new()
                {
                    index = 0,
                    finish_reason = stop switch
                    {
                        "tool_use" => "tool_calls",
                        "max_tokens" => "length",
                        "refusal" => "content_filter",
                        _ => "stop",
                    },
                    message = new HFWrapper.HFMessage
                    {
                        role = "assistant",
                        content = text.ToString(),
                        tool_calls = calls.Count > 0 ? calls : null,
                        AnthropicBlocks = blocks.ToString(Formatting.None),
                    },
                },
            },
            usage = new HFWrapper.HFLLMInferenceResponse.UsageDetails
            {
                prompt_tokens = (int)(input + cacheRead + cacheWrite),
                completion_tokens = (int)output,
                total_tokens = (int)(input + cacheRead + cacheWrite + output),
                prompt_tokens_details = new HFWrapper.HFLLMInferenceResponse.PromptTokensDetails
                {
                    cached_tokens = (int)cacheRead,
                    cache_write_tokens = (int)cacheWrite,
                },
            },
        };
    }

    private static string AnthropicStopReason(Message message)
    {
        try { return message.StopReason?.Raw() ?? "end_turn"; }
        catch { return "end_turn"; }
    }

    /// <summary>
    /// Sends an OpenAI-shaped payload to a <see cref="LLMProvider.Anthropic"/> router: translated, sent once per
    /// attempt (retried on rate limits, overloads and network faults, as the other providers are), and the reply
    /// translated back. A streaming caller gets the reply's text in one piece when it arrives.
    /// </summary>
    internal async Task<HFWrapper.HFLLMInferenceResponse> SendAnthropicPayloadAsync(
        RemoteLLMProviderConfiguration remoteProvider,
        HFWrapper.HFLLMInferenceRequest payload,
        CancellationToken cancellationToken,
        Action<string>? onToken = null,
        Action<HFWrapper.HFToolCall>? onToolCallComplete = null)
    {
        string model = string.IsNullOrWhiteSpace(payload.model) ? remoteProvider.Model : payload.model.Trim();
        if (model.StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase)) model = model["anthropic/".Length..];
        var parameters = BuildAnthropicRequest(payload, model);
        string payloadJson = JsonConvert.SerializeObject(payload);
        var trace = CurrentTrace;
        if (trace is { CaptureContent: true }) trace.CapturedRequest = payloadJson;
        var client = AnthropicClientFor(remoteProvider);

        long totalProviderMs = 0;
        int maxAttempts = RemoteInferenceMaxAttempts;
        for (int attempt = 1; ; attempt++)
        {
            IDisposable? routerGate = null;
            var providerTimer = new System.Diagnostics.Stopwatch();
            try
            {
                routerGate = await EnterRouterGateAsync(remoteProvider, trace, cancellationToken);
                trace?.SetState(Telemetry.LlmCallState.AwaitingProvider);
                providerTimer.Start();
                Message message;
                int shownAttempt = attempt;
                using (StartActivityPulse(KliveLLMActivityKind.AwaitingProvider,
                    () => $"waiting for {remoteProvider.DisplayName}'s reply (attempt {shownAttempt})"))
                {
                    message = await client.Messages.Create(parameters, cancellationToken);
                }
                providerTimer.Stop();
                totalProviderMs += providerTimer.ElapsedMilliseconds;

                var response = ToInferenceResponse(message);
                response.request_provider = remoteProvider.Provider.ToString();
                response.provider_duration_ms = totalProviderMs;
                response.latency_breakdown_available = true;
                response.request_bytes = Encoding.UTF8.GetByteCount(payloadJson);
                trace?.NoteAttempt(Telemetry.LlmOutcome.Ok, 200, 0, providerTimer.ElapsedMilliseconds);
                if (trace is { CaptureContent: true }) trace.CapturedResponse = JsonConvert.SerializeObject(response);

                string replyText = HFWrapper.ContentToText(response.choices[0].message.content);
                if (onToken != null && replyText.Length > 0)
                    try { onToken(replyText); } catch { }
                if (onToolCallComplete != null)
                    foreach (var call in response.choices[0].message.tool_calls ?? new List<HFWrapper.HFToolCall>())
                        try { onToolCallComplete(call); } catch { }
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is AnthropicException or HttpRequestException or TaskCanceledException or IOException)
            {
                providerTimer.Stop();
                totalProviderMs += providerTimer.ElapsedMilliseconds;
                var failure = ToRemoteFailure(ex, remoteProvider, model, payload.max_tokens);
                trace?.NoteAttempt(Telemetry.LlmOutcome.Of(failure.Kind), (int?)failure.StatusCode, 0, providerTimer.ElapsedMilliseconds, failure.RetryAfter);
                bool rateLimited = failure.Kind == RemoteLLMFailureKind.RateLimited;
                if (rateLimited) maxAttempts = Math.Max(maxAttempts, RateLimitMaxAttempts);
                if (!failure.IsRetryable || attempt >= maxAttempts) throw failure;
                try { await ServiceLog($"{remoteProvider.DisplayName}: {failure.Kind} (attempt {attempt}/{maxAttempts}): {ex.Message}. Retrying."); } catch { }
                await DelayBeforeRetryAsync(attempt, null, cancellationToken, rateLimited);
            }
            finally
            {
                routerGate?.Dispose();
            }
        }
    }

    /// <summary>An SDK failure as KliveLLM's own exception, so retries, fallbacks and the ledger treat it like
    /// any provider's: 429 rate limited, 5xx/529 provider unavailable, network and timeouts retryable,
    /// 400 invalid request, 401/403 authentication, 404 model unavailable.</summary>
    internal static RemoteLLMException ToRemoteFailure(Exception ex, RemoteLLMProviderConfiguration provider, string model, int? maxTokens)
    {
        HttpStatusCode? status = ex switch
        {
            AnthropicApiException api => api.StatusCode,
            HttpRequestException http => http.StatusCode,
            _ => null,
        };
        var kind = ex switch
        {
            AnthropicRateLimitException => RemoteLLMFailureKind.RateLimited,
            Anthropic5xxException => RemoteLLMFailureKind.ProviderUnavailable,
            AnthropicUnauthorizedException or AnthropicForbiddenException => RemoteLLMFailureKind.Authentication,
            AnthropicNotFoundException => RemoteLLMFailureKind.ModelUnavailable,
            AnthropicBadRequestException or AnthropicUnprocessableEntityException => RemoteLLMFailureKind.InvalidRequest,
            AnthropicIOException or HttpRequestException or IOException => RemoteLLMFailureKind.Network,
            TaskCanceledException => RemoteLLMFailureKind.Timeout,
            AnthropicApiException when status is HttpStatusCode code && (int)code >= 500 => RemoteLLMFailureKind.ProviderUnavailable,
            _ => RemoteLLMFailureKind.Unknown,
        };
        return new RemoteLLMException(kind,
            $"{provider.DisplayName} request failed{(status is { } s ? $" with status {(int)s}" : "")}: {ex.Message}",
            provider.DisplayName, model, status, maxTokens, innerException: ex);
    }
}
