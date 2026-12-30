using System.Collections.Generic;
using LLama.Common;
using SteamKit2.GC.Dota.Internal;
using Newtonsoft.Json;

namespace Omnipotent.Services.KliveLLM
{
    public class HFWrapper
    {
        // Was a struct with only role/content. Now a class so it can also carry the OpenAI/OpenRouter
        // tool-calling fields (tool_calls on assistant turns; tool_call_id + name on tool-result turns)
        // and a "tool" role. Reused for both request messages and the response message.
        public class HFMessage
        {
            [JsonProperty("role")]
            public string role;

            // OpenAI permits null content when tool_calls is present, but some providers (Alibaba/Qwen
            // via OpenRouter) 400 on "content": null. Callers should coalesce to "" — never emit null.
            //
            // Either a plain string OR a content-parts array (List<object> of HFTextPart / HFImagePart /
            // HFInputAudioPart / HFFilePart) for multimodal models. Use ContentToText() to read it as text —
            // never cast directly. Non-text parts (image/audio/file) attach only to USER turns, never a
            // system message, so the prompt-cache split (KliveLLM.ApplyPromptCaching) is unaffected.
            [JsonProperty("content")]
            public object content;

            // Present on an assistant turn that requested tool invocations.
            [JsonProperty("tool_calls", NullValueHandling = NullValueHandling.Ignore)]
            public List<HFToolCall> tool_calls;

            // Present on a tool-result turn (role == "tool"): which call this answers.
            [JsonProperty("tool_call_id", NullValueHandling = NullValueHandling.Ignore)]
            public string tool_call_id;

            // Optional function name echoed back on a tool-result turn.
            [JsonProperty("name", NullValueHandling = NullValueHandling.Ignore)]
            public string name;

            // In-process compatibility marker only. A provider which returns Gemma's native textual
            // tool protocol has demonstrated that it is not translating that protocol into the
            // OpenAI message shape reliably. Before the next request, KliveLLM uses this marker to
            // fold the assistant call plus its role:"tool" results back into one native Gemma
            // assistant turn. JsonIgnore guarantees the marker itself never leaks onto the wire.
            [JsonIgnore]
            internal bool GemmaTextualToolTurn { get; set; }

            // An assistant turn Anthropic's Messages API returned, as its own content blocks (text, thinking
            // with its signature, tool_use) in JSON. Sent back verbatim on the next request, which a model
            // with preserved thinking requires and which keeps the cached prefix byte-identical. In-process
            // only: JsonIgnore keeps it off the wire and out of saved sessions.
            [JsonIgnore]
            internal string? AnthropicBlocks { get; set; }
        }

        /// <summary>Text element of a content-parts array (OpenAI/OpenRouter vision format).</summary>
        public class HFTextPart
        {
            [JsonProperty("type")]
            public string type = "text";

            [JsonProperty("text")]
            public string text = "";

            // Anthropic/OpenRouter prompt-caching breakpoint, e.g. { "type": "ephemeral" }. When set on
            // a text part, the provider caches everything up to and including it so the prefix prefill is
            // reused on later requests. Omitted from the payload when null (no effect on the vision path).
            [JsonProperty("cache_control", NullValueHandling = NullValueHandling.Ignore)]
            public object cache_control;
        }

        /// <summary>Image element of a content-parts array. Url is typically a base64 data URI.</summary>
        public class HFImagePart
        {
            [JsonProperty("type")]
            public string type = "image_url";

            [JsonProperty("image_url")]
            public HFImageUrl image_url = new();
        }

        public class HFImageUrl
        {
            [JsonProperty("url")]
            public string url = "";
        }

        /// <summary>Audio element of a content-parts array (OpenAI/OpenRouter "input_audio" format). Carries
        /// base64-encoded audio plus its container format. Only send this to a model whose capabilities
        /// report AudioInput — see KliveLLM.GetModelCapabilitiesAsync — otherwise the provider 400s.</summary>
        public class HFInputAudioPart
        {
            [JsonProperty("type")]
            public string type = "input_audio";

            [JsonProperty("input_audio")]
            public HFInputAudio input_audio = new();
        }

        public class HFInputAudio
        {
            // Base64-encoded audio bytes — the RAW base64 payload, not a data: URI.
            [JsonProperty("data")]
            public string data = "";

            // Container/codec hint the provider needs to decode: "wav" | "mp3" | "ogg" | "flac" | "m4a" | "pcm16" …
            [JsonProperty("format")]
            public string format = "wav";
        }

        /// <summary>Document element of a content-parts array (OpenAI/OpenRouter "file" format). SCAFFOLD:
        /// declared now so the gateway content-model is complete; wired into a read_document / chat-upload
        /// path in a later phase. file_data is a base64 data URI, e.g. "data:application/pdf;base64,…".</summary>
        public class HFFilePart
        {
            [JsonProperty("type")]
            public string type = "file";

            [JsonProperty("file")]
            public HFFileData file = new();
        }

        public class HFFileData
        {
            [JsonProperty("filename", NullValueHandling = NullValueHandling.Ignore)]
            public string filename;

            [JsonProperty("file_data")]
            public string file_data = "";
        }

        /// <summary>
        /// Reads HFMessage.content as text regardless of shape: plain string, content-parts list,
        /// or a JArray deserialized from a provider response. Image parts contribute nothing; audio/file
        /// parts contribute a short placeholder (never their base64 payload) so digests/logs stay small.
        /// </summary>
        public static string ContentToText(object content)
        {
            switch (content)
            {
                case null:
                    return string.Empty;
                case string s:
                    return s;
                case HFTextPart tp:
                    return tp.text ?? string.Empty;
                case Newtonsoft.Json.Linq.JValue jv:
                    return jv.ToString();
                case System.Collections.IEnumerable parts and not string:
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var part in parts)
                    {
                        switch (part)
                        {
                            case HFTextPart t:
                                sb.Append(t.text);
                                break;
                            case Newtonsoft.Json.Linq.JObject jo when (string?)jo["type"] == "text":
                                sb.Append((string?)jo["text"]);
                                break;
                            // Non-text parts render a compact placeholder — never their base64 data — so the
                            // in-task compaction digest, token estimate and any logging stay tiny.
                            case HFInputAudioPart:
                                sb.Append("[audio]");
                                break;
                            case HFFilePart fp:
                                sb.Append(string.IsNullOrEmpty(fp.file?.filename) ? "[file]" : $"[file: {fp.file.filename}]");
                                break;
                            case Newtonsoft.Json.Linq.JObject jai when (string?)jai["type"] == "input_audio":
                                sb.Append("[audio]");
                                break;
                            case Newtonsoft.Json.Linq.JObject jf when (string?)jf["type"] == "file":
                                sb.Append("[file]");
                                break;
                            case string str:
                                sb.Append(str);
                                break;
                        }
                    }
                    return sb.ToString();
                }
                default:
                    return content.ToString() ?? string.Empty;
            }
        }

        public class HFToolCall
        {
            [JsonProperty("id")]
            public string id { get; set; }

            [JsonProperty("type")]
            public string type { get; set; } = "function";

            [JsonProperty("function")]
            public HFFunctionCall function { get; set; }

            // Gemma may encode an operation in the authored function name (for example
            // steward_directive:op:acknowledge) before the inbound adapter resolves it to the
            // canonical offered tool. Keep that original name solely for the native response
            // envelope used on the continuation request.
            [JsonIgnore]
            internal string GemmaAuthoredName { get; set; }

            // Set on a call whose arguments were not a JSON object and could not be read as one: what was
            // wrong, for the tool result. Such a call must not run. The history holds a placeholder instead.
            [JsonIgnore]
            public string? ArgumentsProblem { get; set; }
        }

        public class HFFunctionCall
        {
            [JsonProperty("name")]
            public string name { get; set; }

            // OpenAI delivers arguments as a JSON string (not an object).
            [JsonProperty("arguments")]
            public string arguments { get; set; }
        }

        public class HFTool
        {
            [JsonProperty("type")]
            public string type { get; set; } = "function";

            [JsonProperty("function")]
            public HFFunctionDefinition function { get; set; }
        }

        /// <summary>OpenRouter request plugin descriptor. Currently used by Demiurge for the
        /// server-side context-compression safety net.</summary>
        public class HFPlugin
        {
            [JsonProperty("id")]
            public string id { get; set; }

            [JsonProperty("enabled", NullValueHandling = NullValueHandling.Ignore)]
            public bool? enabled { get; set; }
        }

        public class HFFunctionDefinition
        {
            [JsonProperty("name")]
            public string name { get; set; }

            [JsonProperty("description")]
            public string description { get; set; }

            // A JSON-schema object describing the function's parameters.
            [JsonProperty("parameters")]
            public object parameters { get; set; }
        }

        public struct HFLLMInferenceRequest
        {
            public HFMessage[] messages;
            public string model;

            // OpenRouter sticky-routing key. Demiurge supplies the same value for every turn of a
            // Commander/worker session so the router keeps the conversation on the provider that
            // owns its prompt cache. Omitted for every other OpenAI-compatible provider.
            [JsonProperty("session_id", NullValueHandling = NullValueHandling.Ignore)]
            public string session_id;

            // OpenRouter's top-level automatic prompt-caching switch. This complements the explicit
            // per-block breakpoints below: providers with automatic caching advance the reusable
            // boundary to the latest cacheable block, while explicit-caching providers continue to
            // honour the content-part markers.
            [JsonProperty("cache_control", NullValueHandling = NullValueHandling.Ignore)]
            public object cache_control;

            // OpenRouter model routing / fallback: ordered backups after `model`. OpenRouter attempts them
            // in turn if the primary fails, so provider-side fallback replaces app-side route loops.
            // Only sent for OpenRouter and only when a distinct backup route is configured; ignored otherwise.
            [JsonProperty("models", NullValueHandling = NullValueHandling.Ignore)]
            public List<string> models;

            public bool stream;

            [JsonProperty("max_tokens", NullValueHandling = NullValueHandling.Ignore)]
            public int? max_tokens;

            // OpenAI's name for the same cap; its current models refuse max_tokens. Only ever set for
            // the OpenAI provider (KliveLLM.ApplyOpenAIWireRules moves the value across just before
            // sending), so every other request serializes exactly as before.
            [JsonProperty("max_completion_tokens", NullValueHandling = NullValueHandling.Ignore)]
            public int? max_completion_tokens;

            [JsonProperty("service_tier", NullValueHandling = NullValueHandling.Ignore)]
            public string service_tier;

            [JsonProperty("provider", NullValueHandling = NullValueHandling.Ignore)]
            public HFProviderRouting provider;

            // ── Sampling / decoding parameters ──
            // Every one is nullable + Ignore, so a request that pins none serializes byte-identically to
            // the pre-parameter payload and the provider's own defaults apply. temperature/top_p/the two
            // penalties/seed are vanilla OpenAI fields; top_k, repetition_penalty, min_p and top_a are
            // OpenRouter extensions and are only ever attached for OpenRouter (see ApplySamplingParameters).
            [JsonProperty("temperature", NullValueHandling = NullValueHandling.Ignore)]
            public double? temperature;

            [JsonProperty("top_p", NullValueHandling = NullValueHandling.Ignore)]
            public double? top_p;

            [JsonProperty("top_k", NullValueHandling = NullValueHandling.Ignore)]
            public int? top_k;

            [JsonProperty("frequency_penalty", NullValueHandling = NullValueHandling.Ignore)]
            public double? frequency_penalty;

            [JsonProperty("presence_penalty", NullValueHandling = NullValueHandling.Ignore)]
            public double? presence_penalty;

            [JsonProperty("repetition_penalty", NullValueHandling = NullValueHandling.Ignore)]
            public double? repetition_penalty;

            [JsonProperty("min_p", NullValueHandling = NullValueHandling.Ignore)]
            public double? min_p;

            [JsonProperty("top_a", NullValueHandling = NullValueHandling.Ignore)]
            public double? top_a;

            [JsonProperty("seed", NullValueHandling = NullValueHandling.Ignore)]
            public int? seed;

            // Native structured tool calling. NullValueHandling.Ignore means a request with no tools
            // serializes byte-identically to the pre-tool-calling payload.
            [JsonProperty("tools", NullValueHandling = NullValueHandling.Ignore)]
            public List<HFTool> tools;

            [JsonProperty("tool_choice", NullValueHandling = NullValueHandling.Ignore)]
            public object tool_choice;

            // OpenAI-compatible structured output, e.g. { "type": "json_schema", "json_schema": {...} }.
            // Only set by callers that ask for it (Omniscience v3's gateway); null keeps every existing
            // request byte-identical.
            [JsonProperty("response_format", NullValueHandling = NullValueHandling.Ignore)]
            public object response_format;

            // Provider-side stop sequences. Only ever set for a model that speaks Gemma's TEXTUAL
            // tool-call protocol (see KliveLLM.ApplyTextualToolProtocolStops): those control tokens are
            // the model's real end-of-turn, and without them the provider has nothing to halt on and
            // generates a whole fabricated transcript — its own tool results and follow-up turns —
            // until max_tokens. Ignored when null, so a native tool-calling request is unchanged.
            [JsonProperty("stop", NullValueHandling = NullValueHandling.Ignore)]
            public List<string> stop;

            // When streaming, ask the provider to include a final usage chunk (OpenAI/OpenRouter/HF).
            [JsonProperty("stream_options", NullValueHandling = NullValueHandling.Ignore)]
            public object stream_options;

            // OpenRouter usage accounting: { "include": true } asks the response's usage object to
            // carry the actual `cost` charged for this request (in credits == USD). This is the
            // authoritative spend figure the Demiurge budget ledger meters against — far more accurate
            // than a flat per-model estimate. Ignored by providers that don't support it.
            [JsonProperty("usage", NullValueHandling = NullValueHandling.Ignore)]
            public object usage;

            // OpenRouter reasoning control: e.g. { "enabled": true/false }. Lets us turn the model's
            // thinking on/off for reasoning-capable models. Ignored by providers that don't support it.
            [JsonProperty("reasoning", NullValueHandling = NullValueHandling.Ignore)]
            public object reasoning;

            // AIRouter's reasoning control, in its own vocabulary: Qwen3.8 takes none/low/medium/xhigh and
            // DeepSeek-V4-Flash only high/xhigh. Only callers that opted in send it (see
            // KliveLLM.ApplyThinkingPreference); every other request serializes exactly as before.
            [JsonProperty("reasoning_effort", NullValueHandling = NullValueHandling.Ignore)]
            public string reasoning_effort;

            // OpenRouter request plugins. Demiurge opts into context-compression after doing its own
            // deterministic compaction so OpenRouter's exact tokenizer is the final overflow guard.
            [JsonProperty("plugins", NullValueHandling = NullValueHandling.Ignore)]
            public List<HFPlugin> plugins;

            public void BuildMessagesFromChatHistory(ChatHistory history)
            {
                List<HFMessage> hFMessages = new();
                foreach(var msg in history.Messages)
                {
                    // Some providers (e.g. Alibaba/Qwen via OpenRouter) reject any message whose
                    // "content" serializes to null with a 400 "content field is a required field".
                    // Models occasionally return assistant turns with null content, so coalesce to
                    // an empty string here to guarantee we never emit "content": null.
                    string content = msg.Content ?? string.Empty;
                    if(msg.AuthorRole == AuthorRole.User)
                    {
                        hFMessages.Add(new HFMessage { role = "user", content = content });
                    }
                    else if(msg.AuthorRole == AuthorRole.Assistant)
                    {
                        hFMessages.Add(new HFMessage { role = "assistant", content = content });
                    }
                    else if(msg.AuthorRole == AuthorRole.System)
                    {
                        hFMessages.Add(new HFMessage { role = "system", content = content });
                    }
                }
                messages = hFMessages.ToArray();
            }

            /// <summary>
            /// Tool-calling path: build the request straight from a structured message list (which can
            /// include assistant-with-tool_calls and role:"tool" result turns that LLama's ChatHistory
            /// cannot represent). Coalesces any null content to "" to satisfy strict providers.
            /// </summary>
            public void BuildMessagesFromList(IEnumerable<HFMessage> structuredMessages)
            {
                var list = new List<HFMessage>();
                foreach (var m in structuredMessages)
                {
                    list.Add(new HFMessage
                    {
                        role = m.role,
                        content = m.content ?? string.Empty,
                        tool_calls = m.tool_calls,
                        tool_call_id = m.tool_call_id,
                        name = m.name,
                        AnthropicBlocks = m.AnthropicBlocks,
                    });
                }
                messages = list.ToArray();
            }
        }

        /// <summary>OpenRouter provider-routing preferences. Demiurge fills <c>only</c> from the
        /// selected endpoints advertised for the configured model route.</summary>
        public sealed class HFProviderRouting
        {
            [JsonProperty("only")]
            public List<string> only;
        }

        public class HFLLMInferenceResponse
        {
            [JsonProperty("id")]
            public string id { get; set; }

            [JsonProperty("choices")]
            public List<Choice> choices { get; set; }

            [JsonProperty("created")]
            public long created { get; set; }

            [JsonProperty("model")]
            public string model { get; set; }

            [JsonProperty("system_fingerprint")]
            public string system_fingerprint { get; set; }

            [JsonProperty("object")]
            public string @object { get; set; }

            [JsonProperty("usage")]
            public UsageDetails usage { get; set; }

            [JsonProperty("time_info")]
            public TimeInfo time_info { get; set; }

            [JsonProperty("openrouter_metadata")]
            public OpenRouterMetadata openrouter_metadata { get; set; }

            // Transport-only telemetry attached after deserialisation. JsonIgnore keeps retries and
            // provider payloads byte-for-byte clean while allowing callers to journal what happened.
            [JsonIgnore]
            public string request_provider { get; set; }

            [JsonIgnore]
            public long request_duration_ms { get; set; }

            [JsonIgnore]
            public long queue_duration_ms { get; set; }

            [JsonIgnore]
            public long provider_duration_ms { get; set; }

            [JsonIgnore]
            public bool latency_breakdown_available { get; set; }

            [JsonIgnore]
            public string response_cache_status { get; set; }

            /// <summary>UTF-8 size of the request body that got this response (providers refuse bodies past a limit).</summary>
            [JsonIgnore]
            public long request_bytes { get; set; }

            public class Choice
            {
                [JsonProperty("finish_reason")]
                public string finish_reason { get; set; }

                [JsonProperty("index")]
                public int index { get; set; }

                // HFMessage carries tool_calls, so a finish_reason == "tool_calls" response
                // deserializes its requested calls straight into message.tool_calls.
                [JsonProperty("message")]
                public HFMessage message { get; set; }
            }

            public class UsageDetails
            {
                // OpenRouter usage accounting: the actual amount charged for this request, in credits
                // (1 credit == 1 USD). Null when the provider doesn't report a cost (HuggingFace, local,
                // or OpenRouter with accounting disabled). Present in the final streamed usage chunk too,
                // so the streaming path surfaces it with no extra work.
                [JsonProperty("cost")]
                public double? cost { get; set; }

                [JsonProperty("cost_details")]
                public CostDetails cost_details { get; set; }

                [JsonProperty("total_tokens")]
                public int total_tokens { get; set; }

                [JsonProperty("completion_tokens")]
                public int completion_tokens { get; set; }

                [JsonProperty("completion_tokens_details")]
                public CompletionTokensDetails completion_tokens_details { get; set; }

                [JsonProperty("prompt_tokens")]
                public int prompt_tokens { get; set; }

                [JsonProperty("prompt_tokens_details")]
                public PromptTokensDetails prompt_tokens_details { get; set; }
            }

            public class CompletionTokensDetails
            {
                [JsonProperty("accepted_prediction_tokens")]
                public int accepted_prediction_tokens { get; set; }

                [JsonProperty("rejected_prediction_tokens")]
                public int rejected_prediction_tokens { get; set; }

                [JsonProperty("reasoning_tokens")]
                public int reasoning_tokens { get; set; }
            }

            public class PromptTokensDetails
            {
                private int cachedTokens;
                [JsonProperty("cached_tokens", NullValueHandling = NullValueHandling.Ignore)]
                public int cached_tokens
                {
                    get => cachedTokens;
                    set { cachedTokens = value; HasCacheReadMetrics = true; }
                }

                // An object containing only audio/image token details is not cache telemetry.
                [JsonIgnore]
                public bool HasCacheReadMetrics { get; private set; }

                // Reported for providers/models with priced explicit cache writes. Null is distinct
                // from zero: automatic caches commonly omit this field even when cached_tokens proves
                // that later reads are working.
                [JsonProperty("cache_write_tokens")]
                public int? cache_write_tokens { get; set; }
            }

            public class CostDetails
            {
                [JsonProperty("upstream_inference_cost")]
                public double? upstream_inference_cost { get; set; }
            }

            public class TimeInfo
            {
                [JsonProperty("queue_time")]
                public double queue_time { get; set; }

                [JsonProperty("prompt_time")]
                public double prompt_time { get; set; }

                [JsonProperty("completion_time")]
                public double completion_time { get; set; }

                [JsonProperty("total_time")]
                public double total_time { get; set; }

                [JsonProperty("created")]
                public double created { get; set; }
            }
        }

        public class OpenRouterMetadata
        {
            [JsonProperty("strategy")]
            public string strategy { get; set; }

            [JsonProperty("attempt")]
            public int? attempt { get; set; }

            [JsonProperty("endpoints")]
            public OpenRouterEndpoints endpoints { get; set; }

            [JsonProperty("attempts")]
            public List<OpenRouterAttempt> attempts { get; set; }
        }

        public class OpenRouterEndpoints
        {
            [JsonProperty("available")]
            public List<OpenRouterEndpoint> available { get; set; }
        }

        public class OpenRouterEndpoint
        {
            [JsonProperty("provider")]
            public string provider { get; set; }

            [JsonProperty("model")]
            public string model { get; set; }

            [JsonProperty("selected")]
            public bool selected { get; set; }
        }

        public class OpenRouterAttempt
        {
            [JsonProperty("provider")]
            public string provider { get; set; }

            [JsonProperty("model")]
            public string model { get; set; }

            [JsonProperty("status")]
            public object status { get; set; }
        }

        // ── Streaming (stream=true) chunk shapes ──
        // OpenAI-compatible SSE: each `data: {json}` line is one chunk carrying incremental "delta"
        // fields. Content deltas append to the answer; tool_call deltas are merged by index (id/name
        // arrive once, arguments stream across many chunks). A final chunk may carry usage totals.
        public class HFLLMStreamChunk
        {
            // Every SSE chunk repeats the generation id and the model that actually served the
            // request — the buffered path reads both off the response body, so the streaming path
            // must carry them through too (cost attribution and route pinning depend on them).
            [JsonProperty("id")]
            public string id { get; set; }

            [JsonProperty("model")]
            public string model { get; set; }

            [JsonProperty("choices")]
            public List<StreamChoice> choices { get; set; }

            [JsonProperty("usage")]
            public HFLLMInferenceResponse.UsageDetails usage { get; set; }

            [JsonProperty("openrouter_metadata")]
            public OpenRouterMetadata openrouter_metadata { get; set; }

            // OpenRouter reports an upstream that died mid-reply here, inside the HTTP 200 stream.
            [JsonProperty("error")]
            public Newtonsoft.Json.Linq.JToken error { get; set; }

            public class StreamChoice
            {
                [JsonProperty("index")]
                public int index { get; set; }

                [JsonProperty("finish_reason")]
                public string finish_reason { get; set; }

                [JsonProperty("delta")]
                public Delta delta { get; set; }
            }

            public class Delta
            {
                [JsonProperty("role")]
                public string role { get; set; }

                [JsonProperty("content")]
                public string content { get; set; }

                // Reasoning ("thinking") deltas. OpenRouter streams them as `reasoning`; DeepSeek,
                // Qwen and vLLM-style servers use `reasoning_content`. Neither is part of the answer,
                // but both are proof the provider is working rather than wedged. Typed as object: a
                // provider that sends a structured value here must not make the whole chunk — and
                // the content riding in it — fail to deserialize.
                [JsonProperty("reasoning")]
                public object reasoning { get; set; }

                [JsonProperty("reasoning_content")]
                public object reasoning_content { get; set; }

                [JsonIgnore]
                public string ReasoningText => reasoning as string ?? reasoning_content as string;

                [JsonProperty("tool_calls")]
                public List<StreamToolCallDelta> tool_calls { get; set; }
            }

            public class StreamToolCallDelta
            {
                [JsonProperty("index")]
                public int index { get; set; }

                [JsonProperty("id")]
                public string id { get; set; }

                [JsonProperty("type")]
                public string type { get; set; }

                [JsonProperty("function")]
                public StreamFunctionDelta function { get; set; }
            }

            public class StreamFunctionDelta
            {
                [JsonProperty("name")]
                public string name { get; set; }

                [JsonProperty("arguments")]
                public string arguments { get; set; }
            }
        }
    }
}
