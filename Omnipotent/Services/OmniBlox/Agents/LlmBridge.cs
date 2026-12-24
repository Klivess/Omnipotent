using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using KliveLlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Services.OmniBlox.Agents
{
    public sealed class ToolDefinition
    {
        public required string Name { get; init; }
        public required string Description { get; init; }
        /// <summary>JSON schema of the arguments object.</summary>
        public required JObject Parameters { get; init; }
    }

    public sealed class LlmToolCall
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string ArgumentsJson { get; init; } = "{}";
    }

    public sealed class LlmTurn
    {
        public bool Success { get; init; }
        public string? Error { get; init; }
        public string Text { get; init; } = "";
        public List<LlmToolCall> ToolCalls { get; init; } = new();
        public long PromptTokens { get; init; }
        public long CachedTokens { get; init; }
        public long CompletionTokens { get; init; }
        /// <summary>Size of the request body that was sent, in bytes; 0 when unknown.</summary>
        public long RequestBytes { get; init; }
        public string? Model { get; init; }
        /// <summary>The provider's finish_reason; "length" means the reply hit the output cap.</summary>
        public string? FinishReason { get; init; }

        /// <summary>The reply was cut off at the output limit: its last tool call may be incomplete.</summary>
        public bool Truncated => string.Equals(FinishReason, "length", StringComparison.OrdinalIgnoreCase);

        /// <summary>The provider refused the request as too large (HTTP 413): the same request can only be refused again.</summary>
        public bool TooLarge { get; init; }
    }

    public sealed class LlmCallOptions
    {
        /// <summary>
        /// The output cap for one reply, reasoning included. It must leave room for a whole source file after the
        /// model has thought: the first studio ran agents at 3-6K, and long files and tool calls were cut off mid-way.
        /// </summary>
        public int MaxTokens { get; init; } = 16_384;
        public string? Thinking { get; init; } = "medium";
        public AIRouterWorkClass WorkClass { get; init; } = AIRouterWorkClass.Agent;
    }

    /// <summary>
    /// The only door OmniBlox uses to reach a language model. The live implementation is KliveLLM's tool
    /// sessions; tests substitute a scripted fake.
    /// </summary>
    public interface IOmniBloxLlm
    {
        /// <summary>False (with the reason) unless KliveLLM is up AND the active provider is flat-fee AIRouter.</summary>
        /// <param name="lane">Whose route to ask about; the studio's agents when left out.</param>
        Task<(bool Ok, string? Reason)> CheckAvailableAsync(CancellationToken ct, LlmCaller? lane = null);

        /// <summary>True when the shared AIRouter queue is idle enough for background work (the asset labeller).</summary>
        bool HasSpareCapacity();

        /// <summary>How long AIRouter can be expected to keep an idle prompt prefix cached (measured when there is evidence).</summary>
        TimeSpan PrefixLifetime { get; }

        void StartSession(string sessionId, string systemPrompt);
        /// <summary>A user turn that arrived now: KliveLLM stamps its receipt time at the head. Pictures are PNG or JPEG.</summary>
        void AppendUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null);
        /// <summary>
        /// A user turn that must be byte-identical every time it is sent, so no receipt stamp at its head:
        /// a briefing that ends with its own "Now:" line, or a fixed reference example many calls share.
        /// </summary>
        void AppendStableUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null);
        /// <summary>An answer the caller wrote itself (the label half of a reference example).</summary>
        void AppendAssistant(string sessionId, string text);
        void AppendToolResult(string sessionId, string toolCallId, string toolName, string content);
        /// <summary>A failed call comes back as a turn with Success false (never an exception), so the caller can tell the provider's failure from its own.</summary>
        Task<LlmTurn> QueryAsync(string sessionId, IReadOnlyList<ToolDefinition> tools, LlmCallOptions options, CancellationToken ct);
        /// <summary>
        /// Replaces the pictures of every picture message but the newest <paramref name="keepNewest"/> with a short note,
        /// keeping the messages' text, so a request stays under the provider's size limit. Returns how many messages
        /// changed. It rewrites history already sent, so the provider re-prefills from the first message it changed.
        /// </summary>
        int DropPictures(string sessionId, int keepNewest);
        void EndSession(string sessionId);
    }

    /// <summary>KliveLLM-backed bridge. History is append-only (preservePromptPrefix) so AIRouter's prefix cache keeps matching.</summary>
    public sealed class KliveLlmBridge : IOmniBloxLlm
    {
        private readonly Func<KliveLlmService?> resolve;

        public KliveLlmBridge(Func<KliveLlmService?> resolve) => this.resolve = resolve;

        public async Task<(bool Ok, string? Reason)> CheckAvailableAsync(CancellationToken ct, LlmCaller? lane = null)
        {
            var llm = resolve();
            if (llm == null || !llm.IsServiceActive()) return (false, "KliveLLM is not running.");
            // The lane decides now: by default it may never spend per token, so a per-token
            // route (or a paused or over-budget lane) stops work before it starts, with the reason.
            try
            {
                var (ok, reason) = await llm.CheckRouteAsync(lane ?? LlmConsumerCatalog.Callers.OmniBloxAgents, toolSession: lane != null);
                if (!ok)
                    return (false, reason ?? "OmniBlox only runs on a free or flat-fee router (AIRouter), and its route bills per token.");
            }
            catch (Exception ex) { return (false, "Could not read OmniBlox's model route: " + ex.Message); }
            return (true, null);
        }

        public bool HasSpareCapacity()
        {
            var llm = resolve();
            if (llm == null) return false;
            var s = llm.FairUse.Describe();
            return s.Waiting == 0 && s.InFlight <= 1 && s.PenaltyRemaining <= TimeSpan.Zero;
        }

        public TimeSpan PrefixLifetime => KliveLlmService.EstimatedPrefixLifetime();

        private KliveLlmService Llm => resolve() ?? throw new InvalidOperationException("KliveLLM is not running.");

        public void StartSession(string sessionId, string systemPrompt) => Llm.StartToolSession(sessionId, systemPrompt, CallerFor(sessionId));

        /// <summary>The asset labeller's sessions are its own lane on the KliveLLM page; everything else is the studio's agents.</summary>
        private static LlmCaller CallerFor(string sessionId)
            => sessionId.StartsWith("omniblox-label-", StringComparison.Ordinal) || sessionId.StartsWith("omniblox-calibrate-", StringComparison.Ordinal)
                ? LlmConsumerCatalog.Callers.OmniBloxLabeller
                : LlmConsumerCatalog.Callers.OmniBloxAgents;

        public void AppendUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null)
        {
            if (images is { Count: > 0 })
                Llm.AppendUserContentToToolSession(sessionId, text, images.Select(b => (b, ModelPictures.MimeType(b))).ToList(),
                    keepRecentImages: Math.Max(1, images.Count), preservePromptPrefix: true);
            else
                Llm.AppendUserMessageToToolSession(sessionId, text);
        }

        public void AppendStableUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null)
        {
            if (images is { Count: > 0 })
                Llm.AppendUserContentToToolSession(sessionId, text, images.Select(b => (b, ModelPictures.MimeType(b))).ToList(),
                    keepRecentImages: Math.Max(1, images.Count), preservePromptPrefix: true, stampReceipt: false);
            else
                Llm.AppendCacheStableWakeSeedToToolSession(sessionId, text);
        }

        public void AppendAssistant(string sessionId, string text) => Llm.AppendAssistantMessageToToolSession(sessionId, text);

        public void AppendToolResult(string sessionId, string toolCallId, string toolName, string content) =>
            Llm.AppendToolResult(sessionId, toolCallId, toolName, content, preservePromptPrefix: true);

        public async Task<LlmTurn> QueryAsync(string sessionId, IReadOnlyList<ToolDefinition> tools, LlmCallOptions options, CancellationToken ct)
        {
            var hfTools = tools.Count == 0 ? null! : tools.Select(t => new HFWrapper.HFTool
            {
                function = new HFWrapper.HFFunctionDefinition { name = t.Name, description = t.Description, parameters = t.Parameters },
            }).ToList();
            KliveLlmService.KliveLLMResponse response;
            try
            {
                response = await Llm.QueryToolSessionAsync(sessionId, hfTools,
                    maxTokensOverride: options.MaxTokens,
                    cancellationToken: ct,
                    thinkingOverride: options.Thinking,
                    // Cycles are short and history is append-only; the runner enforces its own budget, so the
                    // generic compactor (which rewrites already-sent history) stays off.
                    compactAboveTokensOverride: 0,
                    workClass: options.WorkClass,
                    // The studio picks its reasoning effort per role (deeper for design and debugging), so the
                    // level is sent to AIRouter rather than left at the provider's default.
                    honourThinkingOnAIRouter: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // KliveLLM throws once its own retries are spent. Thrown through the runner, that read as the
                // agent's failure and counted against the game; it is the provider's.
                return new LlmTurn
                {
                    Success = false,
                    Error = ex.Message,
                    TooLarge = ex is HttpRequestException { StatusCode: HttpStatusCode.RequestEntityTooLarge },
                };
            }
            return new LlmTurn
            {
                Success = response.Success,
                Error = response.Success ? null : response.ErrorMessage,
                Text = response.Response ?? "",
                ToolCalls = (response.ToolCalls ?? new List<HFWrapper.HFToolCall>())
                    .Select(c => new LlmToolCall { Id = c.id ?? "", Name = c.function?.name ?? "", ArgumentsJson = c.function?.arguments ?? "{}" })
                    .ToList(),
                PromptTokens = response.PromptTokens,
                CachedTokens = response.CachedPromptTokens,
                CompletionTokens = response.CompletionTokens,
                RequestBytes = response.RequestBytes,
                Model = response.Model,
                FinishReason = response.FinishReason,
            };
        }

        public int DropPictures(string sessionId, int keepNewest) =>
            Llm.StripToolSessionImages(sessionId, "[Picture removed to keep the request within the model provider's size limit. Look again if you need it.]", keepNewest);

        public void EndSession(string sessionId)
        {
            try { resolve()?.ResetSession(sessionId); } catch { }
        }
    }
}
