using DSharpPlus;
using DSharpPlus.Entities;
using Microsoft.Extensions.AI;
using LLama;
using LLama.Abstractions;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using Markdig.Extensions.TaskLists;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using System.Net;
using System.Reflection;
using System.Security.Permissions;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Security.Policy;
using System.IO.Compression;
using System.Net.Http.Headers;
using Omnipotent.Services.KliveLLM;
using System.ServiceModel;

namespace Omnipotent.Services.KliveLLM
{
    /// <summary>Stable, machine-readable classification for a remote inference failure.</summary>
    public enum RemoteLLMFailureKind
    {
        Unknown,
        Network,
        Timeout,
        RateLimited,
        InsufficientProviderCredit,
        Authentication,
        InvalidRequest,
        ModelUnavailable,
        ProviderUnavailable,
        EmptyResponse,
        /// <summary>Klives paused this service's model calls from the KliveLLM page.</summary>
        Paused,
        /// <summary>The service has spent its KliveLLM budget and its policy is to stop.</summary>
        BudgetExceeded,
        /// <summary>The service may not spend per token and its router bills per token.</summary>
        SpendingNotAllowed,
        /// <summary>The router the service is assigned to does not exist, is switched off or cannot serve it.</summary>
        RouterUnavailable,
        /// <summary>A background call not sent, because the provider refuses everything at the moment.</summary>
        ProviderHeld,
    }

    /// <summary>
    /// A remote inference failure with enough structure for callers to choose retry, fallback,
    /// defer, or human-attention behaviour without parsing the human-readable exception text.
    /// </summary>
    public sealed class RemoteLLMException : HttpRequestException
    {
        public RemoteLLMException(
            RemoteLLMFailureKind kind,
            string message,
            string provider,
            string model,
            HttpStatusCode? statusCode = null,
            int? requestedMaxTokens = null,
            int? affordableMaxTokens = null,
            TimeSpan? retryAfter = null,
            Exception? innerException = null)
            : base(message, innerException, statusCode)
        {
            Kind = kind;
            Provider = provider;
            Model = model;
            RequestedMaxTokens = requestedMaxTokens;
            AffordableMaxTokens = affordableMaxTokens;
            RetryAfter = retryAfter;
        }

        public RemoteLLMFailureKind Kind { get; }
        public string Provider { get; }
        public string Model { get; }
        public int? RequestedMaxTokens { get; }
        public int? AffordableMaxTokens { get; }
        public TimeSpan? RetryAfter { get; }
        /// <summary>How long background calls to this model are held, when this refusal opened the hold or met it.</summary>
        public TimeSpan? HeldFor { get; internal set; }
        /// <summary>The KliveLLM router that refused the call, when the call got as far as one.</summary>
        public string? RouterId { get; internal set; }

        public bool IsRetryable => Kind is RemoteLLMFailureKind.Network
            or RemoteLLMFailureKind.Timeout
            or RemoteLLMFailureKind.RateLimited
            or RemoteLLMFailureKind.ProviderUnavailable
            or RemoteLLMFailureKind.EmptyResponse;

        /// <summary>
        /// KliveLLM's own routing refused the call before it was sent (paused, over budget, not allowed to spend, no router),
        /// so asking again a moment later gets the same answer. Looks through wrapping exceptions; never at message text.
        /// </summary>
        public static bool IsRefusal(Exception? ex)
        {
            for (; ex != null; ex = ex.InnerException)
                if (ex is RemoteLLMException { Kind: RemoteLLMFailureKind.Paused or RemoteLLMFailureKind.BudgetExceeded
                    or RemoteLLMFailureKind.SpendingNotAllowed or RemoteLLMFailureKind.RouterUnavailable }) return true;
            return false;
        }
    }

    /// <summary>
    /// What a given model+provider can accept/do, negotiated once so a caller never blind-sends a
    /// modality the endpoint would 400 on. <see cref="NativeToolCalling"/> preserves the historical
    /// "any remote provider supports tools" behaviour; the modality flags gate the newer
    /// image/audio/document content-parts. Sourced from the OpenRouter model catalog when reachable,
    /// otherwise a conservative static family table (see <c>KliveLLM.StaticModelCapabilities</c>).
    /// </summary>
    public sealed record ModelCapabilities(
        bool NativeToolCalling,
        bool ImageInput,
        bool AudioInput,
        bool DocumentInput,
        bool PromptCaching,
        bool Reasoning);

    /// <summary>
    /// Per-call sampling overrides. Every member is optional: a null is simply not sent, so the
    /// provider's own default applies and a caller that pins nothing produces the identical request it
    /// did before this type existed. Callers are responsible for range validation.
    ///
    /// <see cref="TopK"/>, <see cref="RepetitionPenalty"/>, <see cref="MinP"/>, <see cref="TopA"/>,
    /// <see cref="ServiceTier"/> and <see cref="ProviderOnly"/> are OpenRouter extensions rather
    /// than vanilla OpenAI fields, and are dropped for any other provider so a strict
    /// OpenAI-compatible endpoint can never 400 on a parameter it doesn't know.
    /// </summary>
    public sealed record ModelSamplingParameters(
        double? Temperature = null,
        double? TopP = null,
        int? TopK = null,
        double? FrequencyPenalty = null,
        double? PresencePenalty = null,
        double? RepetitionPenalty = null,
        double? MinP = null,
        double? TopA = null,
        int? Seed = null,
        string? ServiceTier = null,
        IReadOnlyList<string>? ProviderOnly = null)
    {
        public bool IsEmpty => Temperature is null && TopP is null && TopK is null
            && FrequencyPenalty is null && PresencePenalty is null && RepetitionPenalty is null
            && MinP is null && TopA is null && Seed is null && ServiceTier is null
            && (ProviderOnly == null || ProviderOnly.Count == 0);
    }

    public partial class KliveLLM : OmniService
    {
        private const string DefaultHuggingFaceModel = "meta-llama/Llama-3.1-8B-Instruct:cerebras";
        private const string DefaultOpenRouterModel = "openai/gpt-4.1-mini";
        private const string DefaultFreeOpenRouterModel = "openrouter/free";

        // Any OpenAI-compatible endpoint Klives points at (agentrouter.org, LiteLLM, vLLM, a self-hosted
        // gateway…), driven entirely by two settings: CustomOpenAIEndpointURL + CustomOpenAILLMToken.
        // It is treated as a VANILLA OpenAI chat-completions endpoint — every OpenRouter-proprietary
        // extra (the `models` fallback array, service_tier, usage.include cost reporting, cache_control
        // prompt caching, the attribution headers, the 402 affordable-token retry) stays gated on
        // LLMProvider.OpenRouter so a strict endpoint can never 400 on a parameter it doesn't know.
        private const string CustomOpenAIProviderOption = "Custom OpenAI Compatible Endpoint";
        private const string DefaultCustomOpenAIEndpoint = "https://agentrouter.org/v1/";
        private const string DefaultCustomOpenAIModel = "openai/gpt-4.1-mini";

        // AIRouter (api.airouter.ch) — a Swiss OpenAI-compatible router sold as a FLAT FEE: unlimited
        // access, no per-token price. It gets its own provider rather than riding the generic custom
        // endpoint because two of its behaviours are not generic:
        //   • no pricing — every cost meter (the Demiurge budget ledger above all) must book ZERO for
        //     it, or a Steward would budget-pause against money that is never actually charged;
        //   • a hard fair-use envelope (3 parallel / 240 req-min / 10M token-min) that we stay under
        //     by client-side admission control (AIRouterFairUseLimiter) instead of by handling 429s.
        // The wire format itself is vanilla OpenAI chat-completions, so every OpenRouter-proprietary
        // extra stays gated on LLMProvider.OpenRouter exactly as it is for CustomOpenAI.
        private const string AIRouterProviderOption = "AIRouter";
        private const string AIRouterEndpoint = "https://api.airouter.ch/v1";
        private const string DefaultAIRouterModel = "Qwen3.8";

        // OpenAI's own API. Its own provider rather than the generic custom endpoint because OpenAI's
        // current models are strict where the generic endpoint is not: they take max_completion_tokens
        // (max_tokens is deprecated), and over Chat Completions they only call functions with
        // reasoning_effort "none" — see ApplyOpenAIWireRules and ApplyThinkingPreference. The same key
        // (OpenAILLMToken) opens GPT-Live, KliveAgent's voice (OpenAILiveClient). The base URL is a
        // setting so a proxy or a regional endpoint can stand in for api.openai.com.
        internal const string OpenAIProviderOption = "OpenAI";
        internal const string DefaultOpenAIBaseUrl = "https://api.openai.com/v1";
        private const string DefaultOpenAIModel = "gpt-6-luna";

        private static readonly string[] ProviderOptions = new[] { "Local", "HuggingFace", "OpenRouter", CustomOpenAIProviderOption, AIRouterProviderOption, OpenAIProviderOption };
        private static readonly string[] OpenRouterServiceTierOptions = new[] { "default", "flex", "priority" };
        private static readonly string[] ThinkingTypeOptions = new[] { "Off", "Low", "Medium", "High" };

        private string huggingFaceToken = "";
        private HttpClient client;
        private string ModelDownloadUrl = "";
        internal const string DefaultLlamaBinariesUrl = "https://github.com/Klivess/Omnipotent/raw/refs/heads/master/OldCPULLamaBinaries.zip";
        /// <summary>SHA-256 of OldCPULLamaBinaries.zip in this repository, the archive the default URL serves.</summary>
        internal const string DefaultLlamaBinariesSha256 = "f301c6318651d90de73bd4be6f9d47e4abe5c54e3a9a28d163abad929ea088a8";
        private static string LLamaBinariesDownloadPath;
        private static string LLamaBinariesFolder = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveLLamaBinariesDirectory);
        public static string LLamaDLLFile = Path.Combine(LLamaBinariesFolder, "llama.dll");
        public static string LLamaMTMDFile = Path.Combine(LLamaBinariesFolder, "mtmd.dll");
        private string modelPath;
        private ModelParams modelParams;
        private LLamaWeights modelWeights;
        private bool localModelReady = false;
        // How hard the model is asked to "think" (reasoning). "Off" appends /no_think to the system
        // prompt (Qwen-family + local) and disables OpenRouter reasoning; Low/Medium/High map to the
        // OpenRouter reasoning effort. Refreshed live on settings change. Read by sessions at creation,
        // so it also seeds the local model's directive.
        internal string thinkingType = "Medium";
        private Dictionary<string, KliveLLMSession> sessions = new Dictionary<string, KliveLLMSession>();

        // ── Model capability negotiation ──
        // Cached OpenRouter /models catalog (model id → capabilities), refreshed on a TTL. The catalog is the
        // authoritative source for which input modalities a model accepts; a static family table backs it up
        // for HuggingFace and catalog misses. See GetModelCapabilitiesAsync / GetOpenRouterCapabilityCatalogAsync.
        private static readonly HttpClient capabilitiesHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
        private readonly object capabilitiesLock = new();
        private Dictionary<string, ModelCapabilities>? openRouterCapabilities;
        private DateTime openRouterCapabilitiesFetchedUtc = DateTime.MinValue;
        private DateTime openRouterCapabilitiesFailedUtc = DateTime.MinValue;
        private static readonly TimeSpan CapabilitiesCacheTtl = TimeSpan.FromHours(6);
        /// <summary>How long a failed /models fetch is not repeated. Without it every call that named a
        /// model fetched the catalogue again (up to 10 s) for as long as /models was down.</summary>
        internal static TimeSpan CatalogRetryAfterFailure { get; set; } = TimeSpan.FromMinutes(5);

        internal enum LLMProvider
        {
            Local,
            HuggingFace,
            OpenRouter,
            CustomOpenAI,
            AIRouter,
            OpenAI,
            /// <summary>Anthropic's own Messages API (a router on api.anthropic.com); see KliveLLM.Anthropic.cs.</summary>
            Anthropic,
        }

        /// <summary>
        /// True for providers billed as a flat subscription rather than per token. Callers that meter
        /// spend (the Demiurge budget ledger, KliveAgent's stats estimate) must book zero for these:
        /// their token counts are still real telemetry, but no money moves with them, so a budget
        /// must never pause work on account of them.
        /// </summary>
        internal static bool IsFlatFee(LLMProvider provider) => provider == LLMProvider.AIRouter;

        // One process-wide limiter: the fair-use envelope is per KEY, and every subsystem
        // (KliveAgent, Demiurge Commander + sub-agents + councils + utility routes, Omniscience,
        // Stratum) shares the one configured AIRouter key, so they must share one queue.
        private static readonly AIRouterFairUseLimiter sharedAIRouterFairUse = new();

        /// <summary>The fair-use queue this instance admits AIRouter requests through. Defaults to the
        /// process-wide one — the live service must share a queue with every other caller of the same
        /// key. A test-constructed instance gets its own so a deliberate 429 in one test cannot stall
        /// the shared queue for the rest of the run.</summary>
        internal AIRouterFairUseLimiter FairUse { get; set; } = sharedAIRouterFairUse;

        /// <summary>Whether the shared AIRouter queue is currently holding work for this session
        /// family. Static because the stall detectors that need it must not depend on resolving a
        /// service instance, and the envelope is process-wide anyway.</summary>
        internal static bool AIRouterHasQueuedWork(string sessionIdPrefix)
            => sharedAIRouterFairUse.HasQueuedWork(sessionIdPrefix);

        /// <summary>
        /// How many conversations the shared AIRouter envelope can currently keep cache-warm, or 0
        /// while the survival curve is still guessing. Static for the same reason as the queue probe:
        /// the wake-boundary admission that consumes it is in another service, and the envelope is
        /// process-wide regardless of which KliveLLM instance assembled the prompt.
        /// </summary>
        internal static int AIRouterConversationBudget()
            => sharedAIRouterFairUse.ConversationBudget();

        /// <summary>Hold one shared AIRouter slot back from background work while Klives is mid-conversation
        /// with something that is not a KliveAgent chat (a Steward's Commander). Renewed by calling again.</summary>
        internal static void AIRouterEngageInteractiveReserve(string ownerId, TimeSpan ttl)
            => sharedAIRouterFairUse.EngageInteractiveReserve(ownerId, ttl);

        internal static void AIRouterReleaseInteractiveReserve(string ownerId)
            => sharedAIRouterFairUse.ReleaseInteractiveReserve(ownerId);

        /// <summary>Klives wrote to a session that is working: the call it waits for goes first, not only the next one.
        /// See <see cref="AIRouterFairUseLimiter.RaiseSession"/>.</summary>
        internal static void AIRouterRaiseSession(string sessionId) => sharedAIRouterFairUse.RaiseSession(sessionId);

        internal static void AIRouterLowerSession(string sessionId) => sharedAIRouterFairUse.LowerSession(sessionId);

        /// <summary>The shared envelope's live state — slots in use, queue depth, mode — for surfaces that
        /// explain to Klives why an agent is waiting.</summary>
        internal static AIRouterFairUseLimiter.Snapshot AIRouterSnapshot()
            => sharedAIRouterFairUse.Describe();

        /// <summary>
        /// The measured prefix lifetime prompt assembly goes by, or null while the curve is still
        /// guessing. It needs this to tell a continuation whose prefix is still alive from one whose
        /// prefix the provider dropped minutes ago. Not the figure the queue schedules on
        /// (<see cref="PrefixSurvivalMeter.BandLifetime"/>): following that one would change what the
        /// model is sent.
        /// </summary>
        internal static TimeSpan? AIRouterMeasuredPrefixLifetime()
            => PrefixSurvivalMeter.Shared.HasEnoughEvidence
                ? PrefixSurvivalMeter.Shared.EffectiveLifetime()
                : null;

        internal sealed class RemoteLLMProviderConfiguration
        {
            public RemoteLLMProviderConfiguration(LLMProvider provider, string displayName, string chatCompletionsEndpoint, string apiKey, string model, string? serviceTier = null)
            {
                Provider = provider;
                DisplayName = displayName;
                ChatCompletionsEndpoint = chatCompletionsEndpoint;
                ApiKey = apiKey;
                Model = model;
                ServiceTier = serviceTier;
            }

            public LLMProvider Provider { get; }
            public string DisplayName { get; }
            public string ChatCompletionsEndpoint { get; }
            public string ApiKey { get; }
            public string Model { get; }
            public string? ServiceTier { get; }

            private string? routerId;
            /// <summary>The KliveLLM router this configuration sends to (defaults to the provider's built-in router).</summary>
            public string RouterId
            {
                get => routerId ?? Omnipotent.Services.KliveLLM.LlmRouterRegistry.FromProvider(Provider);
                set => routerId = value;
            }

            private LlmBilling? billing;
            /// <summary>What the router charges. AIRouter is flat-fee; everything else per token unless configured otherwise.</summary>
            public LlmBilling Billing
            {
                get => billing ?? (Provider == LLMProvider.AIRouter ? LlmBilling.Flat : LlmBilling.PerToken);
                set => billing = value;
            }

            /// <summary>A reasoning ceiling set for this call's lane, in place of the global ThinkingType.</summary>
            public string? ThinkingCeiling { get; set; }

            /// <summary>Client-side limits of an added router (never set for AIRouter, which has its own envelope).</summary>
            public int? MaxParallel { get; set; }
            public int? RequestsPerMinute { get; set; }
        }

        public KliveLLM()
        {
            name = "KliveLLM";
            threadAnteriority = ThreadAnteriority.High;
            // Routes and other services can call in before ServiceMain has finished its settings reads.
            client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        }

        /// <summary>Test seam for deterministic provider-response policy tests.</summary>
        internal KliveLLM(HttpClient httpClient) : this()
        {
            client.Dispose();
            client = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            // Never share the live fair-use queue with a test instance: a test that deliberately
            // provokes a 429 would otherwise penalise every other caller in the process.
            FairUse = new AIRouterFairUseLimiter();
        }

        protected override async void ServiceMain()
        {
            // The ledger, the saved routing and the /klivellm routes come up beside the rest of start-up:
            // none of them may wait on (or be lost to) a slow llama binary download.
            _ = Task.Run(StartKliveLlmConsoleAsync);
            // Subscribed before any optional step, so provider, thinking and scheduler changes apply
            // even when the local model's set-up below waits or fails.
            OnOmniSettingsChanged += KliveLLM_OnOmniSettingsChanged;
            huggingFaceToken = await GetOmniSetting("HuggingFaceLLMToken", OmniSettingType.String, true, false);
            await EnsureProviderSettingsExistAsync();
            thinkingType = await GetDropdownOmniSetting("ThinkingType", "Medium", ThinkingTypeOptions, false, false);

            // The llama binaries, the GGUF URL and the model itself are only needed by the Local provider.
            if (await GetActiveProviderAsync() == LLMProvider.Local)
            {
                await SetupLocalLLM();
            }
        }

        private async void KliveLLM_OnOmniSettingsChanged(object? sender, OmniSettingsChangedEventArgs e)
        {
            bool valueChanged = e.ValueChanged;

            if (e.Setting.Name == "ThinkingType" && valueChanged)
            {
                thinkingType = e.Setting.Value;
                ServiceLog($"Thinking type updated to '{thinkingType}'.");
            }

            if (e.Setting.Name == "AIRouterSchedulerMode" && valueChanged)
            {
                // A field read by the admission path, never a swap of the gate object: in-flight
                // leases are untouched and the queue simply drains under the new policy from the next
                // decision onwards. That is what makes this a safe thing to flip under load.
                ApplySchedulerMode(e.Setting.Value);
                ServiceLog($"AIRouter scheduler mode set to '{e.Setting.Value}'.");
            }

            if (e.Setting.Name == "AIRouterResidencyAlphaPercent" && valueChanged)
            {
                ApplySchedulerAlpha(e.Setting.Value);
                ServiceLog($"AIRouter warm-cohort margin set to {e.Setting.Value}%.");
            }

            if (valueChanged) ApplyAIRouterQueueSwitch(e.Setting.Name, e.Setting.Value);

            if (e.Setting.Name == "RemoteLLMProvider" && valueChanged)
            {
                cachedActiveProvider = (int)ParseProvider(e.Setting.Value);
                if (ParseProvider(e.Setting.Value) == LLMProvider.Local)
                {
                    await SetupLocalLLM();
                    ServiceLog("Switched to local LLama provider. Model resources have been initialized.");
                }
                else if (LocalModelWanted())
                {
                    ServiceLog("Switched to remote LLM provider. The local model stays loaded because the routing still sends calls to it.");
                }
                else
                {
                    await ReleaseLocalModelAsync();
                    ServiceLog("Switched to remote LLM provider. Local model resources have been released.");
                }
            }
            if(e.Setting.Name == "LocalLLMGGUFDownloadURL" && valueChanged && (await GetActiveProviderAsync() == LLMProvider.Local || LocalModelWanted()))
            {
                ServiceLog("Local LLM model URL updated. Setting up local model...");
                bool loaded = await SetupLocalLLM(e.Setting.Value);
                ServiceLog(loaded
                    ? $"Local LLM model URL updated. Model resources have been re-initialized with {Path.GetFileName(modelPath)}."
                    : "Local LLM model URL updated, but the new model could not be loaded; see the error above.");
            }
        }

        /// <summary>Maps the RemoteLLMProvider dropdown value onto the provider it selects. This is the
        /// single place the setting is interpreted — every remote call site resolves its endpoint, key and
        /// model through <see cref="GetRemoteProviderConfigurationAsync"/>, so the dropdown governs ALL
        /// traffic (KliveAgent, Omniscience, and the Demiurge Commander/sub-agent/utility/council routes)
        /// rather than any one subsystem. An unrecognised value falls back to HuggingFace.</summary>
        internal static LLMProvider ParseProvider(string? configuredProvider)
        {
            if (string.Equals(configuredProvider, "Local", StringComparison.OrdinalIgnoreCase))
            {
                return LLMProvider.Local;
            }

            if (string.Equals(configuredProvider, "OpenRouter", StringComparison.OrdinalIgnoreCase))
            {
                return LLMProvider.OpenRouter;
            }

            if (string.Equals(configuredProvider, CustomOpenAIProviderOption, StringComparison.OrdinalIgnoreCase))
            {
                return LLMProvider.CustomOpenAI;
            }

            // Accept the spaced spelling too — it is how the service brands itself, and a setting
            // typed by hand should not silently fall through to HuggingFace.
            if (string.Equals(configuredProvider, AIRouterProviderOption, StringComparison.OrdinalIgnoreCase)
                || string.Equals(configuredProvider, "AI Router", StringComparison.OrdinalIgnoreCase))
            {
                return LLMProvider.AIRouter;
            }

            if (string.Equals(configuredProvider, OpenAIProviderOption, StringComparison.OrdinalIgnoreCase))
            {
                return LLMProvider.OpenAI;
            }

            return LLMProvider.HuggingFace;
        }

        /// <summary>
        /// Turns whatever Klives typed into CustomOpenAIEndpointURL into the chat-completions URL to POST.
        /// A base URL ("https://agentrouter.org/v1/") gets "chat/completions" appended; a URL that already
        /// names the endpoint is used verbatim. Trailing slashes either way are irrelevant, so the setting
        /// can be pasted from any provider's docs without a format gotcha.
        /// </summary>
        internal static string ResolveChatCompletionsEndpoint(string? configuredUrl)
        {
            string url = (configuredUrl ?? string.Empty).Trim();
            if (url.Length == 0) return string.Empty;
            string trimmed = url.TrimEnd('/');
            return trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : trimmed + "/chat/completions";
        }

        // Last provider the dropdown resolved to. GetActiveProviderAsync is async (it reads an
        // OmniSetting) but the cost meters that must know "is this router flat-fee?" run on
        // synchronous hot paths — a budget check per model turn. This cache is refreshed on every
        // resolution and on the settings-changed event, so it is never more than one turn stale.
        private volatile int cachedActiveProvider = (int)LLMProvider.HuggingFace;

        /// <summary>Test seam: answers RemoteLLMProvider without the settings service.</summary>
        internal LLMProvider? ActiveProviderOverride { get; set; }

        private async Task<LLMProvider> GetActiveProviderAsync()
        {
            if (ActiveProviderOverride is { } forced)
            {
                cachedActiveProvider = (int)forced;
                return forced;
            }
            string configuredProvider = await GetDropdownOmniSetting("RemoteLLMProvider", "HuggingFace", ProviderOptions, false, false);
            var provider = ParseProvider(configuredProvider);
            cachedActiveProvider = (int)provider;
            return provider;
        }

        /// <summary>
        /// Whether the active router charges a flat fee rather than per token — the question every
        /// cost meter in Omnipotent has to answer before it books spend. Synchronous by design: it
        /// serves the per-turn budget check in Demiurge, which cannot await a settings read.
        /// </summary>
        public bool IsFlatFeeProviderNow(LlmCaller? caller = null)
        {
            if (caller == null)
                return !(RouterById(Routing.Peek.Default.Router ?? DefaultRouterIdNow())?.BillsPerToken ?? !IsFlatFee((LLMProvider)cachedActiveProvider));
            var decision = ResolveRouteNow(caller);
            return decision.Primary != null && !decision.Primary.BillsPerToken;
        }

        /// <summary>Authoritative (settings-reading) form of <see cref="IsFlatFeeProviderNow"/>, for
        /// callers that are already on an async path and want to prime the cache. Answers for the
        /// router the calling service is routed to.</summary>
        public async Task<bool> IsFlatFeeProviderAsync(LlmCaller? caller = null, [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
        {
            var decision = await ResolveRouteAsync(LlmConsumerCatalog.Resolve(caller, callerFile));
            return decision.Primary != null && !decision.Primary.BillsPerToken;
        }

        /// <summary>A model setting someone has deliberately emptied or switched off ("nothing", "none", "off"…), not a model ID.</summary>
        internal static bool IsSwitchedOffModelID(string? modelID) =>
            string.IsNullOrWhiteSpace(modelID)
            || modelID.Trim().ToLowerInvariant() is "nothing" or "none" or "off" or "disabled" or "null" or "-";

        private async Task EnsureProviderSettingsExistAsync()
        {
            var settingsManager = await GetOmniGlobalSettingsManager();
            var legacyProviderSetting = settingsManager.FindExistingSetting("UseHuggingFaceProvider", serviceID);
            var activeProviderSetting = settingsManager.FindExistingSetting("RemoteLLMProvider", serviceID);

            string? migratedProviderValue = null;
            if (legacyProviderSetting != null
                && bool.TryParse(legacyProviderSetting.Value, out bool useHuggingFaceProvider)
                && (activeProviderSetting == null || string.Equals(activeProviderSetting.Value, "HuggingFace", StringComparison.OrdinalIgnoreCase)))
            {
                migratedProviderValue = useHuggingFaceProvider ? "HuggingFace" : "Local";
            }

            await GetDropdownOmniSetting("RemoteLLMProvider", migratedProviderValue ?? "HuggingFace", ProviderOptions, false, false);

            if (!string.IsNullOrWhiteSpace(migratedProviderValue))
            {
                await settingsManager.SetDropdownOmniSetting("RemoteLLMProvider", migratedProviderValue, ProviderOptions, serviceID, name);
            }

            if (legacyProviderSetting != null)
            {
                await settingsManager.DeleteOmniSetting("UseHuggingFaceProvider", serviceID);
            }

            await GetStringOmniSetting("HuggingFaceModelID", DefaultHuggingFaceModel, false, false);
            await GetStringOmniSetting("OpenRouterLLMToken", defaultValue: null, sensitive: true, askKlivesForFulfillment: false);
            await GetStringOmniSetting("OpenRouterModelID", DefaultOpenRouterModel, false, false);
            await GetStringOmniSetting("CustomOpenAIEndpointURL", DefaultCustomOpenAIEndpoint, false, false);
            await GetStringOmniSetting("CustomOpenAILLMToken", defaultValue: null, sensitive: true, askKlivesForFulfillment: false);
            await GetStringOmniSetting("CustomOpenAIModelID", DefaultCustomOpenAIModel, false, false);
            // AIRouter needs no endpoint setting: it is one fixed service, not a generic gateway.
            await GetStringOmniSetting("AIRouterLLMToken", defaultValue: null, sensitive: true, askKlivesForFulfillment: false);
            await GetStringOmniSetting("AIRouterModelID", DefaultAIRouterModel, false, false);
            await GetStringOmniSetting("FreeOpenRouterModelID", DefaultFreeOpenRouterModel, false, false);
            await GetStringOmniSetting("OpenAILLMToken", defaultValue: null, sensitive: true, askKlivesForFulfillment: false);
            await GetStringOmniSetting("OpenAIBaseURL", DefaultOpenAIBaseUrl, false, false);
            await GetStringOmniSetting("OpenAIModelID", DefaultOpenAIModel, false, false);
            await GetDropdownOmniSetting("OpenRouterServiceTier", "default", OpenRouterServiceTierOptions, false, false);
            await GetDropdownOmniSetting("ThinkingType", "Medium", ThinkingTypeOptions, false, false);

            // How much of the cache-aware scheduler is allowed to affect dispatch.
            //
            // Ships as Enforce, because the point of it is the prefix efficiency it protects and a
            // scheduler that is off protects nothing. That is safe to default to for two reasons that
            // matter more than the mode itself: it refuses to act at all until the survival curve rests
            // on real evidence (falling back to arrival order until then), and it is one field write
            // away from being switched off under load. Observe sits between the two for anyone who
            // wants to read its decisions against production traffic before trusting them.
            //
            // Note what is NOT here — the 3/240/10M limits stay compile-time constants, because they
            // are AIRouter's policy rather than our tuning knobs.
            string configuredMode = await GetDropdownOmniSetting(
                "AIRouterSchedulerMode", AIRouterSchedulerMode.Enforce.ToString(), SchedulerModeOptions, false, false);
            ApplySchedulerMode(configuredMode);
            string configuredAlpha = await GetStringOmniSetting(
                "AIRouterResidencyAlphaPercent",
                ((int)(AIRouterResidencyScheduler.DefaultAlpha * 100)).ToString(), false, false);
            ApplySchedulerAlpha(configuredAlpha);
            await ReadAIRouterQueueSwitchesAsync();

            // Whether speech calls (transcription / synthesis) are admitted through the 3-slot queue.
            // AIRouter does not say whether its parallel limit counts them, so the safe answer ships.
            await GetBoolOmniSetting("AIRouterAudioCountsTowardParallel", true);
        }

        internal static readonly string[] SchedulerModeOptions =
            Enum.GetNames(typeof(AIRouterSchedulerMode));

        private void ApplySchedulerMode(string? value)
        {
            if (Enum.TryParse(value, ignoreCase: true, out AIRouterSchedulerMode parsed))
                FairUse.SetMode(parsed);
        }

        private void ApplySchedulerAlpha(string? value)
        {
            if (int.TryParse(value, out int percent) && percent > 0)
                FairUse.SetAlpha(percent / 100d);
        }

        // One set-up or release of the local model at a time: two quick settings changes must not load
        // two models, or free the weights while the other is still building contexts on them.
        private readonly SemaphoreSlim localModelGate = new(1, 1);
        private static bool nativeLibraryConfigured;

        /// <summary>Loads the local model (binaries, GGUF, weights), replacing any model already loaded.
        /// <paramref name="modelUrl"/> is a just-changed LocalLLMGGUFDownloadURL; null reads the setting.
        /// Returns whether the model is ready.</summary>
        private async Task<bool> SetupLocalLLM(string? modelUrl = null)
        {
            string url;
            try
            {
                // Only the Local provider needs a GGUF, so only it may wait on Klives for one. The wait
                // is outside the gate so a switch back to a remote provider is never held behind it.
                url = string.IsNullOrWhiteSpace(modelUrl)
                    ? await GetOmniSetting("LocalLLMGGUFDownloadURL", OmniSettingType.String, false, true)
                    : modelUrl.Trim();
                LLamaBinariesDownloadPath = await GetStringOmniSetting("CustomLLamaBinariesDownloadLink", DefaultLlamaBinariesUrl, false, false);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"INIT FAILED: {ex.Message}");
                return false;
            }

            await localModelGate.WaitAsync();
            try
            {
                // The provider or the routing may have moved away from Local while the URL was awaited.
                if (!LocalModelWanted())
                {
                    await ServiceLog("Local model set-up skipped: neither RemoteLLMProvider nor the routing uses the local model any more.");
                    return false;
                }
                ModelDownloadUrl = url;
                await EnsureLlamaBinariesAvailableAsync();
                if (!nativeLibraryConfigured)
                {
                    NativeLibraryConfig.All.WithLibrary(LLamaDLLFile, LLamaMTMDFile);
                    nativeLibraryConfigured = true;
                }
                await EnsureModelDownloadedAsync();
                // The new model is on disk: free the old one (its sessions first) before loading it.
                await ReleaseLocalModelCoreAsync();
                await InitializeLocalModelAsync();
                return localModelReady;
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"INIT FAILED: {ex.Message} | Inner: {ex.InnerException?.Message} | Stack: {ex.StackTrace}");
                return false;
            }
            finally
            {
                localModelGate.Release();
            }
        }

        /// <summary>Frees the local model: every local session's context first (each after its turn in
        /// flight has finished), then the weights they were built on.</summary>
        private async Task ReleaseLocalModelAsync()
        {
            await localModelGate.WaitAsync();
            try { await ReleaseLocalModelCoreAsync(); }
            finally { localModelGate.Release(); }
        }

        private async Task ReleaseLocalModelCoreAsync()
        {
            localModelReady = false;
            var weights = modelWeights;
            modelWeights = null;
            List<KliveLLMSession> local;
            lock (sessions)
            {
                local = sessions.Values.Where(s => s.isLocalLLM).ToList();
                foreach (var s in local) sessions.Remove(s.sessionId);
            }
            foreach (var s in local) await DisposeSessionAsync(s);
            weights?.Dispose();
        }

        /// <summary>Releases a session that has left <see cref="sessions"/>: a local one's native context
        /// is disposed once the turn holding its lock (if any) has finished.</summary>
        private static async Task DisposeSessionAsync(KliveLLMSession session)
        {
            if (!session.isLocalLLM) return;
            await session.sessionLock.WaitAsync();
            try { session.ReleaseNative(); }
            finally { session.sessionLock.Release(); }
        }

        /// <summary>The SHA-256 the archive at <paramref name="url"/> must have: the configured one, else
        /// the built-in one for the default archive, else null (nothing may be downloaded).</summary>
        internal static string? ExpectedLlamaBinariesSha256(string? url, string? configured)
        {
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
            return string.Equals(url?.Trim(), DefaultLlamaBinariesUrl, StringComparison.OrdinalIgnoreCase) ? DefaultLlamaBinariesSha256 : null;
        }

        private async Task EnsureLlamaBinariesAvailableAsync()
        {
            Directory.CreateDirectory(LLamaBinariesFolder);
            if (File.Exists(LLamaDLLFile) && File.Exists(LLamaMTMDFile))
            {
                return;
            }

            // These DLLs are loaded into the server process, so an archive is only used when it matches
            // its pinned SHA-256. A custom link has no known hash, so it needs LLamaBinariesSHA256.
            string? expectedSha256 = ExpectedLlamaBinariesSha256(LLamaBinariesDownloadPath,
                await GetStringOmniSetting("LLamaBinariesSHA256", "", false, false));
            if (expectedSha256 == null)
                throw new InvalidOperationException(
                    $"The llama binaries are missing from {LLamaBinariesFolder} and CustomLLamaBinariesDownloadLink points at an archive with no known hash. Set LLamaBinariesSHA256 to the SHA-256 of "
                    + $"{LLamaBinariesDownloadPath}, or put llama.dll and mtmd.dll in that folder yourself.");

            string tempZipPath = Path.Combine(Path.GetTempPath(), $"llama-binaries-{Guid.NewGuid():N}.zip");
            try
            {
                await ServiceLog($"LLama binaries missing. Downloading from {LLamaBinariesDownloadPath}");

                using var response = await client.GetAsync(LLamaBinariesDownloadPath, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();

                await using var remoteStream = await response.Content.ReadAsStreamAsync();
                await using (var fs = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await remoteStream.CopyToAsync(fs);
                }

                string actualSha256;
                await using (var zipRead = File.OpenRead(tempZipPath))
                    actualSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(zipRead));
                if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"The llama binaries archive from {LLamaBinariesDownloadPath} has SHA-256 {actualSha256}, not the pinned {expectedSha256}; it was not extracted.");

                ZipFile.ExtractToDirectory(tempZipPath, LLamaBinariesFolder, overwriteFiles: true);

                // Some archives place binaries in a nested folder (e.g. Release). If so, flatten all DLLs
                // into the expected LLamaBinariesFolder so native dependencies resolve correctly.
                string? extractedLlamaDllPath = Directory
                    .GetFiles(LLamaBinariesFolder, "llama.dll", SearchOption.AllDirectories)
                    .OrderBy(p => p.Length)
                    .FirstOrDefault();

                if (!string.IsNullOrWhiteSpace(extractedLlamaDllPath))
                {
                    string? sourceDirectory = Path.GetDirectoryName(extractedLlamaDllPath);
                    if (!string.IsNullOrWhiteSpace(sourceDirectory)
                        && !Path.GetFullPath(sourceDirectory).Equals(Path.GetFullPath(LLamaBinariesFolder), StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (string dllPath in Directory.GetFiles(sourceDirectory, "*.dll", SearchOption.TopDirectoryOnly))
                        {
                            string destination = Path.Combine(LLamaBinariesFolder, Path.GetFileName(dllPath));
                            if (!Path.GetFullPath(dllPath).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                            {
                                File.Copy(dllPath, destination, overwrite: true);
                            }
                        }
                    }
                }

                if (!File.Exists(LLamaDLLFile) || !File.Exists(LLamaMTMDFile))
                {
                    string? extractedLlamaDll = Directory
                        .GetFiles(LLamaBinariesFolder, "llama.dll", SearchOption.AllDirectories)
                        .FirstOrDefault();
                    string? extractedMtmdDll = Directory
                        .GetFiles(LLamaBinariesFolder, "mtmd.dll", SearchOption.AllDirectories)
                        .FirstOrDefault();

                    if (!string.IsNullOrWhiteSpace(extractedLlamaDll) && !string.IsNullOrWhiteSpace(extractedMtmdDll))
                    {
                        if (!Path.GetFullPath(extractedLlamaDll).Equals(Path.GetFullPath(LLamaDLLFile), StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(extractedLlamaDll, LLamaDLLFile, overwrite: true);
                        }

                        if (!Path.GetFullPath(extractedMtmdDll).Equals(Path.GetFullPath(LLamaMTMDFile), StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(extractedMtmdDll, LLamaMTMDFile, overwrite: true);
                        }
                    }
                }

                if (!File.Exists(LLamaDLLFile) || !File.Exists(LLamaMTMDFile))
                {
                    throw new FileNotFoundException($"Downloaded binaries zip did not contain required files at expected paths: {LLamaDLLFile} and {LLamaMTMDFile}");
                }

                await ServiceLog($"LLama binaries downloaded and extracted to {LLamaBinariesFolder}");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to download/extract LLama binaries");
                throw;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempZipPath))
                    {
                        File.Delete(tempZipPath);
                    }
                }
                catch { }
            }
        }


        /// <param name="caller">Who is asking. Left null it is named from the calling file
        /// (<paramref name="callerFile"/>), which is right for every call site that serves one lane.</param>
        public async Task<KliveLLMResponse> QueryLLM(
            string prompt,
            string? sessionId = null,
            int? maxTokensOverride = null,
            string? systemPrompt = null,
            bool useFreeModel = false,
            CancellationToken cancellationToken = default,
            Action<string>? onToken = null,
            string? thinkingOverride = null,
            bool honourThinkingOnAIRouter = false,
            LlmCaller? caller = null,
            [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
            string? fixedThinking = null)
        {
            var who = LlmConsumerCatalog.Resolve(caller, callerFile);
            using var call = BeginCall(who, "chat", sessionId, AIRouterWorkClass.OneShot, onToken != null);
            try
            {
                // A free-model call goes to OpenRouter's free model unless its service is routed elsewhere;
                // everything else follows its service's route, which with nothing set is RemoteLLMProvider.
                var plan = await PlanCallAsync(who, useFreeModel, toolSession: false);
                if (fixedThinking != null)
                {
                    thinkingOverride = fixedThinking;
                    plan.UseThinkingCeiling(fixedThinking);
                }
                using var laneGate = await EnterLaneGateAsync(who, plan.Decision.MaxParallel, call.Trace, cancellationToken);
                if (plan.IsLocal)
                {
                    call.Trace.SetRoute(LlmRouterIds.Local, plan.Primary.Router.Name, "local", "free");
                    var local = await QueryLocalLLMAsync(
                        prompt,
                        sessionId,
                        maxTokensOverride,
                        systemPrompt: systemPrompt,
                        cancellationToken: cancellationToken,
                        onToken: onToken);
                    var localRecord = local.Success
                        ? call.Succeed(LocalUsage(prompt, local.Response), Telemetry.LlmOutcome.Ok)
                        : call.Succeed(null, Telemetry.LlmOutcome.Model, local.ErrorMessage);
                    if (localRecord != null) localRecord.Flags |= Telemetry.LlmCallFlags.Estimated;
                    Decorate(local, call.Trace, localRecord);
                    return local;
                }

                var response = await QueryRemoteLLMAsync(
                    prompt,
                    sessionId,
                    maxTokensOverride,
                    systemPrompt,
                    forceFreeModel: useFreeModel,
                    cancellationToken: cancellationToken,
                    onToken: onToken,
                    thinkingOverride: thinkingOverride,
                    honourThinkingOnAIRouter: honourThinkingOnAIRouter,
                    plan: plan);
                var record = call.Succeed(null);
                Decorate(response, call.Trace, record);
                return response;
            }
            catch (Exception ex)
            {
                call.Fail(ex, cancellationToken.IsCancellationRequested);
                throw;
            }
        }

        /// <summary>The local model reports no usage, so its turns are counted by a characters-per-token estimate.</summary>
        private static HFWrapper.HFLLMInferenceResponse LocalUsage(string? prompt, string? reply) => new()
        {
            model = "local",
            usage = new HFWrapper.HFLLMInferenceResponse.UsageDetails
            {
                prompt_tokens = ((prompt?.Length ?? 0) + 3) / 4,
                completion_tokens = ((reply?.Length ?? 0) + 3) / 4,
            },
        };

        /// <summary>Waits for one of a lane's parallel slots when its routing caps them; the wait is queue time.</summary>
        private async Task<IDisposable?> EnterLaneGateAsync(LlmCaller caller, int? maxParallel, Telemetry.LlmCallTrace trace, CancellationToken cancellationToken)
        {
            if (maxParallel is not > 0) return null;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            trace.SetState(Telemetry.LlmCallState.Queued);
            var gate = await Gates.EnterAsync("lane:" + caller.Key, maxParallel, cancellationToken);
            trace.AddQueue(waited.ElapsedMilliseconds);
            return gate;
        }

        // ── Native structured tool calling ──
        // The caller (KliveAgentBrain) drives a tool loop:
        //   StartToolSession(id, systemPrompt) → AppendUserMessageToToolSession(id, msg)
        //   → QueryToolSessionAsync(id, tools)  ⟲  (if ToolCalls: AppendToolResult ×N, query again)
        // until QueryToolSessionAsync returns a response with no ToolCalls (final answer).

        /// <summary>True when the active provider can use native structured tool calling (any remote
        /// provider). The local LLama path has no tool channel and must use the {{{ }}} text protocol.</summary>
        public async Task<bool> SupportsNativeToolCallingAsync(LlmCaller? caller = null, [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
        {
            var decision = await ResolveRouteAsync(LlmConsumerCatalog.Resolve(caller, callerFile));
            return !decision.IsLocal;
        }

        /// <summary>The model a router sends when nothing else picks one. With <paramref name="ask"/>, an emptied
        /// setting asks Klives for a value and waits; without it the shipped default answers.</summary>
        internal async Task<string> RouterDefaultModelAsync(LlmRouterDefinition router, bool ask = true)
        {
            return router.Id.ToLowerInvariant() switch
            {
                LlmRouterIds.OpenRouter => await GetStringOmniSetting("OpenRouterModelID", DefaultOpenRouterModel, false, ask),
                LlmRouterIds.OpenRouterFree => await GetStringOmniSetting("FreeOpenRouterModelID", DefaultFreeOpenRouterModel, false, ask),
                LlmRouterIds.Custom => await GetStringOmniSetting("CustomOpenAIModelID", DefaultCustomOpenAIModel, false, ask),
                LlmRouterIds.AIRouter => await GetStringOmniSetting("AIRouterModelID", DefaultAIRouterModel, false, ask),
                LlmRouterIds.OpenAI => await GetStringOmniSetting("OpenAIModelID", DefaultOpenAIModel, false, ask),
                LlmRouterIds.HuggingFace => await GetStringOmniSetting("HuggingFaceModelID", DefaultHuggingFaceModel, false, ask),
                LlmRouterIds.Local => "local",
                _ => router.DefaultModel ?? "",
            };
        }

        /// <summary>Saves one of KliveLLM's own settings for someone on the KliveLLM page. Throws when it was not saved.</summary>
        internal async Task SaveOwnSettingAsync(string setting, string value, OmniSettingType type, string changedBy, bool sensitive = false)
        {
            var settings = await GetOmniGlobalSettingsManager();
            if (!await settings.SetServiceSetting(setting, value, serviceID, name, type, sensitive, changedBy))
                throw new InvalidOperationException($"{setting} could not be saved.");
        }

        /// <summary>Replaces a router's key, or removes it when <paramref name="key"/> is empty. Removing takes every
        /// saved copy, whichever service holds it: a key left with one (Demiurge reads the OpenRouter key too) would
        /// be copied back on the next read.</summary>
        internal async Task SaveRouterKeyAsync(LlmRouterDefinition router, string key, string changedBy)
        {
            if (key.Length > 0) await SaveOwnSettingAsync(router.KeySetting, key, OmniSettingType.String, changedBy, sensitive: true);
            else await (await GetOmniGlobalSettingsManager()).DeleteOmniSettingInEveryScope(router.KeySetting);
        }

        /// <summary>
        /// Changes a built-in router's default model, in the OmniSetting every call reads it from, so the next
        /// call uses it. Returns the model it replaced, or null when nothing changed. Refuses a model that
        /// <see cref="LlmRouterRegistry.ValidateDefaultModel"/> refuses.
        /// </summary>
        internal async Task<string?> SaveRouterDefaultModelAsync(LlmRouterDefinition router, string model, string changedBy)
        {
            model = model.Trim();
            string previous;
            try { previous = await RouterDefaultModelAsync(router, ask: false); }
            catch (InvalidDataException) { previous = "unreadable"; } // copies that disagree: the save below repairs them
            if (string.Equals(previous, model, StringComparison.Ordinal)) return null;
            string? error = LlmRouterRegistry.ValidateDefaultModel(router, model);
            if (error != null) throw new ArgumentException(error);
            await SaveOwnSettingAsync(router.ModelSetting!, model, OmniSettingType.String, changedBy);
            return previous;
        }

        /// <summary>
        /// Negotiate what the active provider + a given model can accept, so a caller never attaches a
        /// modality the endpoint would reject. Pass a specific <paramref name="model"/> (e.g. a per-tier
        /// route) or null to probe the active provider's configured model. Local is always text-only; remote
        /// keeps NativeToolCalling=true (identical to <see cref="SupportsNativeToolCallingAsync"/>), while the
        /// image/audio/document flags come from the OpenRouter model catalog when reachable, else a
        /// conservative static family table. The result is safe to call on hot paths: the catalog is cached.
        /// </summary>
        public async Task<ModelCapabilities> GetModelCapabilitiesAsync(string? model = null, CancellationToken cancellationToken = default,
            LlmCaller? caller = null, [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
        {
            var decision = await ResolveRouteAsync(LlmConsumerCatalog.Resolve(caller, callerFile));
            var router = decision.Primary;
            if (router == null || router.IsLocal)
                return new ModelCapabilities(NativeToolCalling: router != null && !router.IsLocal, ImageInput: false, AudioInput: false, DocumentInput: false, PromptCaching: false, Reasoning: false);

            string modelId = model?.Trim() ?? string.Empty;
            // A pinned model is what will be sent, whatever the caller names.
            if (decision.Pin && !string.IsNullOrWhiteSpace(decision.Model)) modelId = decision.Model!;
            if (string.IsNullOrWhiteSpace(modelId)) modelId = decision.Model ?? await RouterDefaultModelAsync(router);

            if (router.Kind == "openrouter")
            {
                var catalog = await GetOpenRouterCapabilityCatalogAsync(cancellationToken);
                if (catalog != null && catalog.TryGetValue(modelId, out var caps))
                    return caps;
            }

            if (router.Kind == "airouter")
                return AIRouterModelCapabilities(modelId);

            return StaticModelCapabilities(modelId);
        }

        /// <summary>AIRouter's /models lists ids only (no modality data), so its capabilities come from
        /// its published model table. Both chat models accept images: Qwen3.8 natively, DeepSeek-V4-Flash
        /// through AIRouter's vision augmentation (the router hands the image to Qwen3.8 and answers as
        /// DeepSeek). Any other chat id is redirected to the configured model before it is sent (see
        /// ResolveAIRouterModelAsync), so it lands on one of those two. The family table knows neither
        /// name and called them text-only, which refused every KliveAgent image attachment and silently
        /// switched off Demiurge screenshots and OmniTumblr vision captions.</summary>
        internal static ModelCapabilities AIRouterModelCapabilities(string? modelId)
        {
            string id = (modelId ?? string.Empty).ToLowerInvariant();
            bool chatModel = !(id.Contains("embedding") || id.Contains("whisper") || id.Contains("kokoro"));
            return StaticModelCapabilities(modelId) with { ImageInput = chatModel };
        }

        /// <summary>Conservative capability guess from the model id's family, used for HuggingFace and when the
        /// OpenRouter catalog can't be reached. Asserts a modality only on positive family evidence (unknown →
        /// false) so audio/documents are never blind-sent; NativeToolCalling stays true for remote to preserve
        /// the pre-existing "all remote providers support tools" behaviour.</summary>
        internal static ModelCapabilities StaticModelCapabilities(string? modelId)
        {
            string id = (modelId ?? string.Empty).ToLowerInvariant();
            bool gemini = id.Contains("gemini");
            bool gptVision = id.Contains("gpt-4o") || id.Contains("gpt-4.1") || id.Contains("gpt-5")
                             || id.Contains("o1") || id.Contains("o3") || id.Contains("o4");
            bool claude = id.Contains("claude");
            bool ossVision = id.Contains("vision") || id.Contains("llava") || id.Contains("pixtral")
                             || id.Contains("-vl") || id.Contains("internvl");

            bool audio = gemini || id.Contains("audio") || id.Contains("-omni") || id.Contains("qwen2.5-omni");
            bool image = gemini || gptVision || claude || ossVision;
            bool document = gemini || claude; // native PDF/file input
            bool caching = claude;             // Anthropic prompt caching
            bool reasoning = gemini || id.Contains("o1") || id.Contains("o3") || id.Contains("o4")
                             || id.Contains("reason") || id.Contains("thinking") || id.Contains("-r1");

            return new ModelCapabilities(
                NativeToolCalling: true,
                ImageInput: image,
                AudioInput: audio,
                DocumentInput: document,
                PromptCaching: caching,
                Reasoning: reasoning);
        }

        /// <summary>Fetch + cache OpenRouter's /models catalog as id → capabilities (TTL-refreshed). Reads each
        /// model's architecture.input_modalities for image/audio/file support and supported_parameters for
        /// reasoning; NativeToolCalling is forced true (remote behaviour is unchanged and not every tool-capable
        /// model advertises it). Returns null on any failure so the caller falls back to the static family
        /// table — a capability probe must never break a request.</summary>
        private async Task<Dictionary<string, ModelCapabilities>?> GetOpenRouterCapabilityCatalogAsync(CancellationToken cancellationToken)
        {
            lock (capabilitiesLock)
            {
                if (openRouterCapabilities != null && DateTime.UtcNow - openRouterCapabilitiesFetchedUtc < CapabilitiesCacheTtl)
                    return openRouterCapabilities;
                // Recently failed: the last good catalogue (even past its TTL) beats another wait.
                if (DateTime.UtcNow - openRouterCapabilitiesFailedUtc < CatalogRetryAfterFailure)
                    return openRouterCapabilities;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/models");
                string token = await GetOmniSetting("OpenRouterLLMToken", OmniSettingType.String, true, false);
                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var response = await capabilitiesHttp.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode) return OpenRouterCatalogFailed();

                string body = await response.Content.ReadAsStringAsync(cancellationToken);
                var json = JObject.Parse(body);
                var map = new Dictionary<string, ModelCapabilities>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in (json["data"] as JArray) ?? new JArray())
                {
                    string entryId = (string?)entry["id"] ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(entryId)) continue;

                    var inputs = (entry["architecture"]?["input_modalities"] as JArray)?
                        .Select(x => (string?)x).Where(s => !string.IsNullOrEmpty(s))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var supported = (entry["supported_parameters"] as JArray)?
                        .Select(x => (string?)x).Where(s => !string.IsNullOrEmpty(s))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    map[entryId] = new ModelCapabilities(
                        NativeToolCalling: true,
                        ImageInput: inputs.Contains("image"),
                        AudioInput: inputs.Contains("audio"),
                        DocumentInput: inputs.Contains("file"),
                        PromptCaching: entryId.StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase),
                        Reasoning: supported.Contains("reasoning") || supported.Contains("include_reasoning"));
                }

                lock (capabilitiesLock)
                {
                    openRouterCapabilities = map;
                    openRouterCapabilitiesFetchedUtc = DateTime.UtcNow;
                }
                return map;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ServiceLog($"GetModelCapabilities: OpenRouter catalog fetch failed ({ex.Message}); using the last catalogue or the static family fallback.");
                return OpenRouterCatalogFailed();
            }
        }

        private Dictionary<string, ModelCapabilities>? OpenRouterCatalogFailed()
        {
            lock (capabilitiesLock)
            {
                openRouterCapabilitiesFailedUtc = DateTime.UtcNow;
                return openRouterCapabilities;
            }
        }

        /// <summary>Demiurge uses this to run OpenRouter-specific credit preflight only when its
        /// ordinary wake requests will actually use OpenRouter.</summary>
        public async Task<bool> IsOpenRouterActiveAsync(LlmCaller? caller = null, [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
        {
            var decision = await ResolveRouteAsync(LlmConsumerCatalog.Resolve(caller, callerFile));
            return decision.Primary?.Kind == "openrouter";
        }

        /// <summary>Begin (or reset) a tool-calling session, seeding its structured message log with the
        /// system prompt. Subsequent turns are appended via AppendUserMessageToToolSession / AppendToolResult.
        /// The session remembers <paramref name="caller"/> (or the calling file's service), so every turn
        /// of it is routed and attributed to the same lane.</summary>
        public void StartToolSession(string sessionId, string? systemPrompt, LlmCaller? caller = null,
            [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
        {
            if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("sessionId required", nameof(sessionId));
            lock (sessions)
            {
                var s = new KliveLLMSession(this, false) { sessionId = sessionId };
                s.caller = LlmConsumerCatalog.Resolve(caller, callerFile);
                s.structuredMessages.Clear();
                if (!string.IsNullOrWhiteSpace(systemPrompt))
                    s.structuredMessages.Add(new HFWrapper.HFMessage { role = "system", content = systemPrompt + ThinkingDirective });
                sessions[sessionId] = s;
            }
        }

        /// <summary>The lane a tool session belongs to, or null when there is no such session.</summary>
        public LlmCaller? GetToolSessionCaller(string sessionId)
        {
            lock (sessions) return sessions.TryGetValue(sessionId ?? "", out var s) ? s.caller : null;
        }

        /// <summary>
        /// Returns true when an existing structured tool session ends at a clean assistant turn and
        /// can therefore accept another user message without resetting its history. A session whose
        /// last assistant turn still has unanswered tool calls is deliberately rejected: continuing
        /// it would violate the provider's tool-call protocol.
        /// </summary>
        public bool CanContinueToolSession(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return false;
            lock (sessions)
            {
                if (!sessions.TryGetValue(sessionId, out var session) || session.structuredMessages.Count == 0)
                    return false;
                var last = session.structuredMessages[^1];
                return last.role == "assistant" && (last.tool_calls == null || last.tool_calls.Count == 0);
            }
        }

        /// <summary>The provider-reported size of the most recent request plus its completion.
        /// Returns zero before the session has completed its first model turn.</summary>
        public long GetToolSessionContextTokens(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return 0;
            lock (sessions)
            {
                return sessions.TryGetValue(sessionId, out var session)
                    ? (long)session.lastPromptTokens + session.lastCompletionTokens
                    : 0;
            }
        }

        // ── temporal grounding ──
        // Every inbound message (user turn / steering / tool result) is stamped with the wall-clock
        // at the moment it is appended, so the model can always read WHEN each thing it sees
        // happened — across long waits, queued deliveries and multi-hour agentic sessions the
        // stamps are what let it reason about elapsed time. Stamps are fixed at append time, so
        // provider prefix-caching of earlier turns is unaffected.
        internal static string StampIncoming(string? content) =>
            $"[{Data_Handling.TemporalFormat.NowStamp()}] {content ?? string.Empty}";

        /// <summary>Append a user turn to a tool-calling session, stamped with the receipt time.</summary>
        public void AppendUserMessageToToolSession(string sessionId, string content)
        {
            lock (sessions)
            {
                if (sessions.TryGetValue(sessionId, out var s))
                    s.structuredMessages.Add(new HFWrapper.HFMessage { role = "user", content = StampIncoming(content) });
            }
        }

        /// <summary>
        /// Append a Demiurge wake seed without prepending another receipt-time stamp. Wake seeds are
        /// already temporally grounded by their trailing <c>Now:</c> line; putting a fresh timestamp
        /// in byte zero made every otherwise-stable wake prefix unique and defeated provider caching.
        /// OmniBlox's cycle briefings follow the same contract (stable sections first, a closing
        /// <c>Now:</c> line) and use this too. Ordinary user/steering messages must continue to use
        /// <see cref="AppendUserMessageToToolSession"/>.
        /// </summary>
        public void AppendCacheStableWakeSeedToToolSession(string sessionId, string content)
        {
            lock (sessions)
            {
                if (sessions.TryGetValue(sessionId, out var s))
                    s.structuredMessages.Add(new HFWrapper.HFMessage
                    {
                        role = "user",
                        content = content ?? string.Empty,
                    });
            }
        }

        /// <summary>
        /// Append a user turn carrying text plus inline images (content-parts array). Used by the
        /// vision feedback loop: requires a vision-capable model on a remote provider. Images are
        /// sent as base64 data URIs.
        ///
        /// CONTEXT COMPACTION: a long computer-use task adds one screenshot per step; left unbounded the
        /// image history overflows the model's context window and it starts hallucinating stale on-screen
        /// state. So after adding the new screenshot, all but the most recent <paramref name="keepRecentImages"/>
        /// image messages are flattened to a one-line text placeholder — the model always keeps the latest
        /// view(s) for current state, at a fraction of the tokens.
        ///
        /// <paramref name="stampReceipt"/> false is for content that must be byte-identical every time it
        /// is sent, such as a fixed reference example shared by many one-shot calls: a receipt stamp at
        /// its head would make each copy unique and none of it could be served from the prefix cache.
        /// </summary>
        public void AppendUserContentToToolSession(
            string sessionId,
            string text,
            List<(byte[] data, string mimeType)> images,
            int keepRecentImages = 3,
            bool preservePromptPrefix = false,
            bool stampReceipt = true,
            bool imagesFirst = false)
        {
            var parts = new List<object>();
            // Stamp even image-only turns: the text part carries the capture-receipt time.
            if (stampReceipt)
                parts.Add(new HFWrapper.HFTextPart { text = string.IsNullOrWhiteSpace(text) ? StampIncoming(null).TrimEnd() : StampIncoming(text) });
            else if (!string.IsNullOrEmpty(text))
                parts.Add(new HFWrapper.HFTextPart { text = text });
            foreach (var (data, mimeType) in images ?? new List<(byte[], string)>())
            {
                if (data == null || data.Length == 0) continue;
                parts.Add(new HFWrapper.HFImagePart
                {
                    image_url = new HFWrapper.HFImageUrl
                    {
                        url = $"data:{(string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType)};base64,{Convert.ToBase64String(data)}"
                    }
                });
            }
            // For a prompt that is sent again with different words: everything up to where the words change is served from cache.
            if (imagesFirst && parts.Count > 1 && parts[0] is HFWrapper.HFTextPart words)
            {
                parts.RemoveAt(0);
                parts.Add(words);
            }
            lock (sessions)
            {
                if (sessions.TryGetValue(sessionId, out var s))
                {
                    s.structuredMessages.Add(new HFWrapper.HFMessage { role = "user", content = parts });
                    if (!preservePromptPrefix) PruneOldToolImages(s, keepRecentImages);
                }
            }
        }

        /// <summary>
        /// Append an assistant turn the caller wrote itself — the answer half of a fixed few-shot example.
        /// Never stamped: it is not something that arrived, and it must stay byte-identical between the
        /// calls that share it for their prefix to be served from cache.
        /// </summary>
        public void AppendAssistantMessageToToolSession(string sessionId, string content)
        {
            lock (sessions)
            {
                if (sessions.TryGetValue(sessionId, out var s))
                    s.structuredMessages.Add(new HFWrapper.HFMessage { role = "assistant", content = content ?? string.Empty });
            }
        }

        /// <summary>Flatten all but the most recent <paramref name="keepRecent"/> image-bearing user messages
        /// to a tiny text placeholder, to keep the vision/computer-use context window from overflowing. Only
        /// touches standalone screenshot messages — assistant tool_calls and their tool results are untouched,
        /// so the tool-call protocol stays intact.</summary>
        internal static void PruneOldToolImages(KliveLLMSession s, int keepRecent)
        {
            if (keepRecent < 1) keepRecent = 1;
            var imageIdx = new List<int>();
            for (int i = 0; i < s.structuredMessages.Count; i++)
            {
                var m = s.structuredMessages[i];
                if (m.role == "user" && MessageHasImage(m)) imageIdx.Add(i);
            }
            // Batched for prefix-cache stability (see PromptPrefixStability): a flattened message is
            // one an earlier request already sent, so doing it one frame per turn re-prefills the
            // whole tail behind it every turn. An already-flattened message no longer carries an
            // image, so imageIdx counts exactly the frames still outstanding.
            int toPrune = imageIdx.Count - keepRecent;
            if (toPrune < PromptPrefixStability.MediaPruneBatch(keepRecent)) return;
            for (int k = 0; k < toPrune; k++)
            {
                s.structuredMessages[imageIdx[k]] = new HFWrapper.HFMessage
                {
                    role = "user",
                    content = "[Earlier screenshot omitted to conserve context — rely on the most recent screenshot for the current on-screen state.]"
                };
            }
        }

        /// <summary>
        /// Removes every image from a tool session, keeping each message's text, for a caller whose model
        /// turned out to reject image input. A caller keeping its requests under the provider's size limit
        /// passes the <paramref name="note"/> that says so, and may keep the newest
        /// <paramref name="keepRecent"/> image-bearing messages. Returns how many messages were rewritten.
        /// Only standalone user messages carry images, so the tool-call protocol is untouched.
        /// </summary>
        public int StripToolSessionImages(string sessionId, string? note = null, int keepRecent = 0)
        {
            lock (sessions)
            {
                if (!sessions.TryGetValue(sessionId, out var s)) return 0;
                int rewritten = 0;
                int toStrip = s.structuredMessages.Count(m => m.role == "user" && MessageHasImage(m)) - Math.Max(0, keepRecent);
                for (int i = 0; i < s.structuredMessages.Count && rewritten < toStrip; i++)
                {
                    var m = s.structuredMessages[i];
                    if (m.role != "user" || !MessageHasImage(m)) continue;
                    var texts = new List<string>();
                    foreach (var part in (System.Collections.IEnumerable)m.content)
                    {
                        string? text = part switch
                        {
                            HFWrapper.HFTextPart t => t.text,
                            Newtonsoft.Json.Linq.JObject jo when (string?)jo["type"] == "text" => (string?)jo["text"],
                            _ => null,
                        };
                        if (!string.IsNullOrWhiteSpace(text)) texts.Add(text);
                    }
                    texts.Add(note ?? "[Screenshot removed: the active model does not accept images.]");
                    s.structuredMessages[i] = new HFWrapper.HFMessage { role = "user", content = string.Join("\n", texts) };
                    rewritten++;
                }
                return rewritten;
            }
        }

        private static bool MessageHasImage(HFWrapper.HFMessage m)
        {
            if (m.content is string) return false;
            if (m.content is System.Collections.IEnumerable parts)
                foreach (var p in parts)
                {
                    if (p is HFWrapper.HFImagePart) return true;
                    if (p is Newtonsoft.Json.Linq.JObject jo && (string?)jo["type"] == "image_url") return true;
                }
            return false;
        }

        /// <summary>
        /// Append a user turn carrying text plus inline audio clips (content-parts array). Sibling of
        /// <see cref="AppendUserContentToToolSession"/> for the audio modality: requires an audio-capable model
        /// on a remote provider — gate on <see cref="GetModelCapabilitiesAsync"/>(...).AudioInput BEFORE calling,
        /// or the provider will 400. Audio is sent as the RAW base64 payload with a container hint (wav/mp3/ogg…).
        ///
        /// CONTEXT COMPACTION: audio is even heavier than screenshots, so after adding the new clip all but the
        /// most recent <paramref name="keepRecentAudio"/> audio messages are flattened to a one-line text
        /// placeholder — the model keeps only the latest clip(s) for current state, at a fraction of the tokens.
        /// </summary>
        public void AppendAudioContentToToolSession(string sessionId, string text, List<(byte[] data, string format)> clips, int keepRecentAudio = 2)
        {
            var parts = new List<object>();
            // Stamp even audio-only turns: the text part carries the capture-receipt time (see StampIncoming).
            parts.Add(new HFWrapper.HFTextPart { text = string.IsNullOrWhiteSpace(text) ? StampIncoming(null).TrimEnd() : StampIncoming(text) });
            foreach (var (data, format) in clips ?? new List<(byte[], string)>())
            {
                if (data == null || data.Length == 0) continue;
                parts.Add(new HFWrapper.HFInputAudioPart
                {
                    input_audio = new HFWrapper.HFInputAudio
                    {
                        data = Convert.ToBase64String(data),
                        format = string.IsNullOrWhiteSpace(format) ? "wav" : format
                    }
                });
            }
            lock (sessions)
            {
                if (sessions.TryGetValue(sessionId, out var s))
                {
                    s.structuredMessages.Add(new HFWrapper.HFMessage { role = "user", content = parts });
                    PruneOldToolAudio(s, keepRecentAudio);
                }
            }
        }

        /// <summary>Flatten all but the most recent <paramref name="keepRecent"/> audio-bearing user messages to
        /// a tiny text placeholder, to keep the audio context window from overflowing. Only touches standalone
        /// audio messages — assistant tool_calls and their results are untouched, so the tool-call protocol
        /// stays intact. Audio analog of <see cref="PruneOldToolImages"/>.</summary>
        private static void PruneOldToolAudio(KliveLLMSession s, int keepRecent)
        {
            if (keepRecent < 1) keepRecent = 1;
            var audioIdx = new List<int>();
            for (int i = 0; i < s.structuredMessages.Count; i++)
            {
                var m = s.structuredMessages[i];
                if (m.role == "user" && MessageHasAudio(m)) audioIdx.Add(i);
            }
            // Batched for the same reason as PruneOldToolImages: rewriting one already-sent message
            // per turn pins the prefix-cache match rate low for the whole session.
            int toPrune = audioIdx.Count - keepRecent;
            if (toPrune < PromptPrefixStability.MediaPruneBatch(keepRecent)) return;
            for (int k = 0; k < toPrune; k++)
            {
                s.structuredMessages[audioIdx[k]] = new HFWrapper.HFMessage
                {
                    role = "user",
                    content = "[Earlier audio clip omitted to conserve context — rely on the most recent audio for the current state.]"
                };
            }
        }

        private static bool MessageHasAudio(HFWrapper.HFMessage m)
        {
            if (m.content is string) return false;
            if (m.content is System.Collections.IEnumerable parts)
                foreach (var p in parts)
                {
                    if (p is HFWrapper.HFInputAudioPart) return true;
                    if (p is Newtonsoft.Json.Linq.JObject jo && (string?)jo["type"] == "input_audio") return true;
                }
            return false;
        }

        /// <summary>Append a tool-result turn (role:"tool") answering a specific tool_call_id. After appending,
        /// OLD tool results are compacted (see <see cref="PruneOldToolResults"/>) so a long task's accumulated
        /// script/observation output doesn't bloat the window — the model keeps the most recent results in full.</summary>
        public void AppendToolResult(
            string sessionId,
            string toolCallId,
            string name,
            string content,
            int keepRecentFull = 16,
            bool preservePromptPrefix = false)
        {
            lock (sessions)
            {
                if (sessions.TryGetValue(sessionId, out var s))
                {
                    s.structuredMessages.Add(new HFWrapper.HFMessage
                    {
                        role = "tool",
                        tool_call_id = toolCallId,
                        name = name,
                        // Completion-time stamp: after a long-running tool (wait_for, a slow script)
                        // this is how the model knows how much wall-clock the step consumed.
                        content = StampIncoming(content)
                    });
                    // Demiurge already runs the deterministic context-window compactor immediately
                    // before every request. Let it opt out of this older-history rewrite so normal
                    // turns only append bytes and remain fully eligible for prefix reuse.
                    if (!preservePromptPrefix) PruneOldToolResults(s, keepRecentFull);
                }
            }
        }

        /// <summary>Shorten the CONTENT of tool-result messages older than the most recent <paramref name="keepRecent"/>,
        /// replacing a long output with a tiny stub. The message and its tool_call_id/name pairing are KEPT (so the
        /// tool-call protocol stays valid) — only the bulky, now-stale text is dropped. The model can always re-run a
        /// tool to fetch fresh data. This is the text analog of <see cref="PruneOldToolImages"/>.</summary>
        /// <remarks>
        /// BATCHED ON PURPOSE — see <see cref="PromptPrefixStability"/>. Stubbing one newly-old tool
        /// result per turn rewrites a message the previous request already sent, every turn, which
        /// moves the first differing byte permanently into the middle of the transcript and forces
        /// the provider to re-prefill everything behind it on every single turn. So we wait until a
        /// whole batch of results is due, then stub them together: most turns leave history
        /// byte-identical and extend a cached prefix, and the cost of the rewrite is amortised.
        /// </remarks>
        internal static void PruneOldToolResults(KliveLLMSession s, int keepRecent, int stubOverChars = 240)
        {
            if (keepRecent < 1) keepRecent = 1;
            var toolIdx = new List<int>();
            for (int i = 0; i < s.structuredMessages.Count; i++)
                if (s.structuredMessages[i].role == "tool") toolIdx.Add(i);

            // Only results that still hold their full text are actually rewritable; the ones stubbed
            // by an earlier batch are already at their final bytes and cost nothing to leave alone.
            // Counting those separately is what makes the hysteresis work: it measures OUTSTANDING
            // work, which resets after each batch, rather than transcript length, which never does.
            //
            // "Already stubbed" is decided by the notice, NOT by length: a stub is ~265 chars, which
            // is longer than stubOverChars, so a length test re-stubs its own output. That silently
            // re-trimmed every old result a second time (reporting a wrong trimmed-chars count) and,
            // worse here, meant the batch could never drain and history churned on every turn.
            int overLimit = toolIdx.Count - keepRecent;
            var due = new List<int>();
            for (int k = 0; k < overLimit; k++)
            {
                var candidate = s.structuredMessages[toolIdx[k]];
                if (candidate.content is string text
                    && text.Length > stubOverChars
                    && !text.Contains(ToolResultTrimNotice, StringComparison.Ordinal))
                {
                    due.Add(toolIdx[k]);
                }
            }
            if (due.Count < PromptPrefixStability.ToolResultPruneBatch(keepRecent)) return;

            foreach (int idx in due)
            {
                var m = s.structuredMessages[idx];
                if (m.content is not string str) continue;
                s.structuredMessages[idx] = new HFWrapper.HFMessage
                {
                    role = "tool",
                    tool_call_id = m.tool_call_id,
                    name = m.name,
                    content = str.Substring(0, 160).TrimEnd() +
                        $"\n[…{str.Length - 160} {ToolResultTrimNotice} — re-run the tool if you still need it.]"
                };
            }
        }

        /// <summary>Marks a tool result as already stubbed, so a later pass leaves it alone.</summary>
        private const string ToolResultTrimNotice = "chars of this earlier tool output trimmed to save context";

        // ── In-task context compaction ──
        // A long agentic task adds one assistant+tool exchange per step; left unbounded the request grows into
        // the hundreds-of-thousands of tokens, where the model loses the thread and MIS-PERCEIVES its own
        // earlier context (re-running discovery, repeating mistakes it already corrected). When the session
        // exceeds the budget we collapse the OLDER middle of the conversation into a compact deterministic
        // digest (the task + the tool actions taken and their key outcomes) and keep the system prompt + the
        // most recent exchanges verbatim — so the window stays sharp while the thread of work is preserved.
        private const int InTaskCompactAboveTokens = 70000;
        private const int InTaskKeepRecentMessages = 28;
        // A wake seed and its carried turns are at most 4 messages; anything past this is a caller's mistake.
        private const int MaxProtectedPrefixMessages = 8;

        private static int EstimateMessageTokens(HFWrapper.HFMessage m)
        {
            int chars = HFWrapper.ContentToText(m.content)?.Length ?? 0;
            if (m.tool_calls != null)
                foreach (var tc in m.tool_calls)
                    chars += (tc.function?.name?.Length ?? 0) + (tc.function?.arguments?.Length ?? 0) + 8;
            // Three chars/token is intentionally more conservative than the common English prose
            // heuristic. Demiurge prompts contain source code, JSON and non-English text, all of
            // which tokenize more densely; OpenRouter's exact-token compression is the final guard.
            int tokens = (int)Math.Ceiling(chars / 3.0) + 8; // role/content envelope
            if (MessageHasImage(m)) tokens += 1100; // a downscaled screenshot the text estimate misses
            tokens += EstimateAudioTokens(m);       // audio parts the "[audio]" placeholder under-counts
            return tokens;
        }

        internal static int EstimateToolDefinitionTokens(IReadOnlyList<HFWrapper.HFTool>? tools)
        {
            if (tools == null || tools.Count == 0) return 0;
            string json = JsonConvert.SerializeObject(tools);
            return (int)Math.Ceiling(json.Length / 3.0) + tools.Count * 12;
        }

        /// <summary>
        /// Calculates how much of a model window can be occupied by messages after reserving the
        /// configured completion, serialized tool schemas, request envelope and 10% tokenizer margin.
        /// </summary>
        internal static int CalculateToolSessionMessageBudget(
            int contextWindowTokens,
            int maxOutputTokens,
            IReadOnlyList<HFWrapper.HFTool>? tools)
        {
            int context = Math.Max(1, contextWindowTokens);
            int safeTotal = Math.Max(1, (int)Math.Floor(context * 0.90));
            int output = Math.Clamp(maxOutputTokens, 0, safeTotal);
            int toolsAndEnvelope = EstimateToolDefinitionTokens(tools) + 256;
            return Math.Max(1, safeTotal - output - toolsAndEnvelope);
        }

        /// <summary>Estimates are a third too high for most text, which over a window of a million tokens is some 250,000:
        /// the conversation was cut down long before it was full. Once a large request has been counted by the provider,
        /// a limit in real tokens is turned into what the estimate says at that size.</summary>
        internal static int InEstimatedTokens(int realTokens, double measuredPerEstimated) =>
            measuredPerEstimated <= 0 ? realTokens : (int)Math.Min(int.MaxValue, realTokens / Math.Clamp(measuredPerEstimated, 0.6, 1.3));

        /// <summary>What <see cref="CalculateToolSessionMessageBudget"/> leaves for messages, with the tools in the same measure as the window.</summary>
        internal static int MessageBudgetInEstimatedTokens(int contextWindowTokens, int maxOutputTokens, IReadOnlyList<HFWrapper.HFTool>? tools, double measuredPerEstimated)
        {
            if (measuredPerEstimated <= 0) return CalculateToolSessionMessageBudget(contextWindowTokens, maxOutputTokens, tools);
            int prompt = CalculateToolSessionMessageBudget(contextWindowTokens, maxOutputTokens, null);
            return Math.Max(1, InEstimatedTokens(prompt, measuredPerEstimated) - EstimateToolDefinitionTokens(tools));
        }

        internal static double MeasuredPerEstimated(int promptTokens, IEnumerable<HFWrapper.HFMessage> sent, IReadOnlyList<HFWrapper.HFTool>? tools, double before)
        {
            if (promptTokens < 20_000) return before; // too small to say much
            long estimated = (long)EstimateToolSessionTokens(sent) + EstimateToolDefinitionTokens(tools);
            return estimated <= 0 ? before : (double)promptTokens / estimated;
        }

        internal static int EstimateToolSessionTokens(IEnumerable<HFWrapper.HFMessage> messages)
        {
            int total = 0;
            foreach (var message in messages)
                total += EstimateMessageTokens(message);
            return total;
        }

        /// <summary>Deliberately-high token estimate for any audio content-parts in a message. The "[audio]"
        /// text placeholder contributes almost nothing to the char count, but providers bill audio by DURATION
        /// (tens of tokens/sec), so without this the compactor could under-count and overflow the window. Biased
        /// high, and the audio history is capped to a couple of clips by <see cref="PruneOldToolAudio"/>, so this
        /// only ever triggers compaction slightly early — never too late.</summary>
        private static int EstimateAudioTokens(HFWrapper.HFMessage m)
        {
            if (m.content is string || m.content is not System.Collections.IEnumerable parts) return 0;
            int tokens = 0;
            foreach (var p in parts)
            {
                if (p is HFWrapper.HFInputAudioPart ap)
                    tokens += 800 + (ap.input_audio?.data?.Length ?? 0) / 400;
                else if (p is Newtonsoft.Json.Linq.JObject jo && (string?)jo["type"] == "input_audio")
                    tokens += 800 + (((string?)jo["input_audio"]?["data"])?.Length ?? 0) / 400;
            }
            return tokens;
        }

        /// <param name="protectPrefixMessages">
        /// How many messages immediately AFTER the leading system block are protected from summarisation.
        ///
        /// A caller whose first user turn is a large rehydrated brief must pass a non-zero value. The
        /// Demiurge wake seed is one such message, carrying the agent's directives, grand plan, typed
        /// execution state, verified facts, dead ends, retrieval hits and recent-event window. Without
        /// this it is summarised like any other user turn — clipped to 240 characters by BuildCompacted —
        /// and the agent silently loses its entire rehydrated context mid-wake, which reliably produces
        /// repeated work and tool-call loops.
        /// </param>
        /// <summary>The part of a session no compaction may remove: the system block plus, for a
        /// briefed session, the authoritative brief. The floor under any re-seed budget.</summary>
        internal static int IrreducibleSessionTokens(KliveLLMSession s)
        {
            int total = s.structuredMessages.TakeWhile(message => message.role == "system").Sum(EstimateMessageTokens);
            if (s.briefState != null)
                total += s.structuredMessages.Where(message => s.briefState.BriefMessages.Contains(message))
                    .Sum(EstimateMessageTokens);
            return total;
        }

        internal static bool CompactToolSessionIfNeeded(KliveLLMSession s, int aboveTokens, int keepRecent, int protectPrefixMessages = 0)
        {
            var msgs = s.structuredMessages;
            if (aboveTokens <= 0 || EstimateToolSessionTokens(msgs) <= aboveTokens) return false;

            MaterializeBriefForCompaction(s);
            if (s.briefState != null) protectPrefixMessages = Math.Max(1, protectPrefixMessages);

            int headStart = 0; // keep leading system message(s) verbatim
            while (headStart < msgs.Count && msgs[headStart].role == "system") headStart++;

            // Protected brief sits directly after the system block and is never summarised. Bounded so a
            // caller can never protect the whole conversation and defeat compaction entirely.
            protectPrefixMessages = Math.Min(protectPrefixMessages, MaxProtectedPrefixMessages);
            int protectedEnd = Math.Clamp(headStart + Math.Max(0, protectPrefixMessages), headStart, Math.Max(headStart, msgs.Count - 1));

            // Compaction rewrites the middle of a transcript every request behind it has already
            // sent, so it is the most expensive thing we can do to a provider's prefix cache. Aim
            // BELOW the trigger rather than at it: landing just under the line means the next tool
            // result puts the session straight back over it and a long wake re-compacts — and so
            // re-prefills itself — on essentially every turn. See PromptPrefixStability.
            int target = PromptPrefixStability.CompactionTarget(aboveTokens);

            List<HFWrapper.HFMessage>? rebuilt = null;
            List<HFWrapper.HFMessage>? underTrigger = null;
            List<HFWrapper.HFMessage>? bestCompaction = null;
            int bestCompactionTokens = int.MaxValue;
            int availableTail = Math.Max(1, msgs.Count - protectedEnd);
            int tailToKeep = Math.Clamp(keepRecent, 1, availableTail);
            while (tailToKeep >= 1)
            {
                // Tail is advanced so it never begins on an orphan tool result whose assistant
                // tool_call would have been summarized away.
                int cut = Math.Max(protectedEnd, msgs.Count - tailToKeep);
                while (cut < msgs.Count && msgs[cut].role == "tool") cut++;
                if (cut > protectedEnd && cut < msgs.Count)
                {
                    var candidate = BuildCompacted(msgs, protectedEnd, cut);
                    int candidateTokens = EstimateToolSessionTokens(candidate);
                    if (candidateTokens < bestCompactionTokens)
                    {
                        bestCompaction = candidate;
                        bestCompactionTokens = candidateTokens;
                    }
                    // The loop walks tails largest-first, so the first candidate to fit each bar is
                    // the most history that bar allows. Remember the one that merely clears the
                    // trigger in case nothing reaches the headroom target.
                    if (underTrigger == null && candidateTokens <= aboveTokens) underTrigger = candidate;
                    if (candidateTokens <= target)
                    {
                        rebuilt = candidate;
                        break;
                    }
                }

                if (tailToKeep == 1) break;
                // Step down in quarters rather than halves. Halving overshoots the target and throws
                // away verbatim history the budget would have paid for; a finer walk keeps the
                // largest tail that still leaves the session room to grow before the next rewrite.
                int next = Math.Max(1, tailToKeep - Math.Max(1, tailToKeep / 4));
                if (next == tailToKeep) break;
                tailToKeep = next;
            }

            // Falling back to `underTrigger` preserves the old contract — get under the trigger by
            // whatever means — for the sessions whose protected prefix alone leaves no headroom.
            rebuilt ??= underTrigger ?? bestCompaction ?? new List<HFWrapper.HFMessage>(msgs);
            // Briefed sessions have a freshly materialised authoritative snapshot. If even that
            // cannot fit, preflight must reject the request rather than clip a current directive.
            TrimStringMessagesToBudget(rebuilt, s.briefState == null ? headStart : headStart + 1, aboveTokens);
            s.structuredMessages = rebuilt;
            return true;

            // keepVerbatimBefore = the system block PLUS any protected brief; everything from there
            // up to `cut` is what gets summarised into the digest.
            static List<HFWrapper.HFMessage> BuildCompacted(
                List<HFWrapper.HFMessage> source,
                int keepVerbatimBefore,
                int cut)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("[Context compacted to keep the window sharp. Digest of EARLIER steps this task — the verbatim messages were summarised. Trust this plus the recent messages below; DON'T redo discovery already shown here, and re-run a tool only if you need fresh detail:]");
                for (int i = keepVerbatimBefore; i < cut; i++)
                {
                    var m = source[i];
                    var text = HFWrapper.ContentToText(m.content)?.Trim();
                    if (m.role == "user")
                    {
                        if (!string.IsNullOrEmpty(text)) sb.AppendLine("USER: " + Clip(text, 240));
                    }
                    else if (m.role == "assistant")
                    {
                        if (!string.IsNullOrEmpty(text)) sb.AppendLine("you: " + Clip(text, 200));
                        if (m.tool_calls != null)
                            foreach (var tc in m.tool_calls)
                                sb.AppendLine("  ⇒ called " + (tc.function?.name ?? "tool") + "(" + Clip(tc.function?.arguments ?? "", 120) + ")");
                    }
                    else if (m.role == "tool")
                    {
                        if (!string.IsNullOrEmpty(text)) sb.AppendLine("  ⤷ " + (m.name ?? "result") + ": " + Clip(FirstLine(text), 200));
                    }
                }
                string digest = sb.ToString();
                const int digestMaxChars = 6000;
                if (digest.Length > digestMaxChars)
                    digest = ClipMiddle(digest, digestMaxChars, "\n…(older steps elided)…\n");

                var output = new List<HFWrapper.HFMessage>(source.Count - (cut - keepVerbatimBefore) + 1);
                for (int i = 0; i < keepVerbatimBefore; i++) output.Add(source[i]);
                output.Add(new HFWrapper.HFMessage { role = "user", content = digest });
                for (int i = cut; i < source.Count; i++) output.Add(source[i]);
                return output;
            }

            static void TrimStringMessagesToBudget(
                List<HFWrapper.HFMessage> messages,
                int systemCount,
                int tokenBudget)
            {
                // If a single wake seed or recent tool result is itself too large, middle-truncate
                // non-system strings while retaining both the instructions at the front and the
                // trigger/latest evidence normally placed at the end. Tool IDs/calls stay untouched.
                for (int i = systemCount; i < messages.Count &&
                     EstimateToolSessionTokens(messages) > tokenBudget; i++)
                {
                    if (messages[i].content is not string text || text.Length <= 480) continue;
                    int excessTokens = EstimateToolSessionTokens(messages) - tokenBudget;
                    int targetChars = Math.Max(480, text.Length - excessTokens * 3 - 96);
                    if (targetChars >= text.Length) continue;
                    var m = messages[i];
                    messages[i] = new HFWrapper.HFMessage
                    {
                        role = m.role,
                        content = ClipMiddle(text, targetChars, "\n[…middle omitted to fit the active model context…]\n"),
                        tool_calls = m.tool_calls,
                        tool_call_id = m.tool_call_id,
                        name = m.name,
                        GemmaTextualToolTurn = m.GemmaTextualToolTurn,
                    };
                }
            }

            static string Clip(string x, int n) =>
                string.IsNullOrEmpty(x) ? "" : (x.Length <= n ? x : x.Substring(0, n) + "…");

            static string FirstLine(string x)
            {
                int nl = x.IndexOf('\n');
                return nl < 0 ? x : x.Substring(0, nl);
            }

            static string ClipMiddle(string text, int maxChars, string marker)
            {
                if (text.Length <= maxChars) return text;
                if (maxChars <= marker.Length) return text[..maxChars];
                int available = maxChars - marker.Length;
                int front = (int)Math.Ceiling(available * 0.58);
                int back = available - front;
                return text[..front] + marker + text[^back..];
            }
        }

        /// <summary>Send the session's current structured message log (plus the tool definitions) to the
        /// remote provider. Appends the assistant response — including any requested tool_calls — back to
        /// the log, and returns it. ToolCalls is populated when the model wants to invoke tools.</summary>
        /// <param name="workClass">
        /// What this request is for, which decides how it competes for one of AIRouter's three slots.
        /// Left null it is inferred from the session id, which is right for most callers; the sites
        /// whose intent a session id cannot express (a one-shot summary sitting in the same id-space as
        /// a real multi-turn session, for instance) state it explicitly.
        /// </param>
        /// <param name="honourThinkingOnAIRouter">
        /// Send the (ceiling-clamped) thinking level to AIRouter as its own <c>reasoning_effort</c>.
        /// Off by default so every existing AIRouter caller keeps the provider's default reasoning;
        /// KliveAgent opts in, which is what makes its adaptive low/medium/high real on AIRouter.
        /// </param>
        /// <param name="streamLongAnswer">
        /// For a caller that takes its answer whole: when it may be long, receive it as a stream all the same
        /// (<see cref="SendLongAnswerAsync"/>), so the five minutes one request may take do not cut it off.
        /// </param>
        /// <param name="fixedThinking">
        /// The level Klives picked for this caller on the OmniSettings page (<see cref="ThinkingChoice"/>). Unlike
        /// <paramref name="thinkingOverride"/> it is not held down to ThinkingType, and AIRouter is always sent it.
        /// Only a level set for the lane on the KliveLLM page still limits it.
        /// </param>
        public async Task<KliveLLMResponse> QueryToolSessionAsync(string sessionId, List<HFWrapper.HFTool> tools, int? maxTokensOverride = null, string? modelOverride = null, CancellationToken cancellationToken = default, Action<string>? onToken = null, string? thinkingOverride = null, Action<HFWrapper.HFToolCall>? onToolCallComplete = null, IReadOnlyList<string>? modelRoutes = null, int? compactAboveTokensOverride = null, int? compactKeepRecentMessagesOverride = null, int? contextWindowTokensOverride = null, bool enableOpenRouterContextCompression = false, ModelSamplingParameters? samplingParameters = null, int compactProtectPrefixMessages = 0, AIRouterWorkClass? workClass = null, bool honourThinkingOnAIRouter = false, object? toolChoice = null, object? responseFormat = null,
            LlmCaller? caller = null, [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "", bool streamLongAnswer = false, string? fixedThinking = null)
        {
            KliveLLMSession session;
            List<HFWrapper.HFMessage> snapshot;
            bool contextWasCompacted = false;
            int previousCacheMessageCount = 0;
            string cacheEpochID = "", cachePrefixID = "";
            int cacheEpochTurnIndex = 0;
            bool afterPause = false;
            int? preflightMessageBudget = null;
            bool fixedRequestExceedsWindow = false;
            int irreducibleSystemTokens = 0;
            lock (sessions)
            {
                if (!sessions.TryGetValue(sessionId, out session))
                    return new KliveLLMResponse { Success = false, ErrorMessage = "Tool session not found. Call StartToolSession first.", SessionId = sessionId };
                // Most callers use the conservative global compactor. Long-running orchestrators can
                // supply their own context-window policy; zero disables this lossy compactor so their
                // measured provider usage and durable rollover mechanism remain authoritative.
                int compactAbove = compactAboveTokensOverride ?? InTaskCompactAboveTokens;
                int keepRecent = compactKeepRecentMessagesOverride ?? InTaskKeepRecentMessages;
                if (contextWindowTokensOverride is > 0)
                {
                    int safeTotal = Math.Max(1,
                        (int)Math.Floor(contextWindowTokensOverride.Value * 0.90));
                    int fixedRequestTokens = Math.Max(0, maxTokensOverride ?? 0)
                        + EstimateToolDefinitionTokens(tools)
                        + 256;
                    fixedRequestExceedsWindow = fixedRequestTokens >= safeTotal;
                    preflightMessageBudget = MessageBudgetInEstimatedTokens(
                        contextWindowTokensOverride.Value,
                        Math.Max(0, maxTokensOverride ?? 0),
                        tools, session.measuredPerEstimated);
                    // A real provider window is a hard policy and therefore overrides an old
                    // compactAbove=0 "disable generic compaction" choice made by Demiurge.
                    compactAbove = compactAbove > 0
                        ? Math.Min(InEstimatedTokens(compactAbove, session.measuredPerEstimated), preflightMessageBudget.Value)
                        : preflightMessageBudget.Value;
                }
                // THE DEAD ZONE. A wake that goes quiet mid-flight — a long tool call, a timer
                // stimulus, a queue wait — comes back to a prefix the provider dropped while it was
                // away, and the session-start rotation cannot help because it only runs at wake START.
                // Continuing here re-prefills the WHOLE retained transcript against a cache entry that
                // no longer exists: measured over the live journal, those turns got ~20% of their
                // prompt back and, on the fleet's healthiest day, were 5% of requests and 51% of all
                // wasted prefill. Re-seeding costs nothing in cache terms (there is nothing left to
                // lose) and every later turn extends a small warm prompt instead of a large dead one.
                bool prefixDied = PrefixIsGone(session, DateTime.UtcNow);
                if (prefixDied)
                {
                    int reseedBudget = IrreducibleSessionTokens(session) + MaxRetainedHistoryTokens;
                    if (EstimateToolSessionTokens(session.structuredMessages) > reseedBudget)
                        contextWasCompacted = CompactToolSessionIfNeeded(session, reseedBudget, keepRecent,
                            Math.Max(1, compactProtectPrefixMessages));
                }
                if (compactAbove > 0 && !contextWasCompacted)
                    contextWasCompacted = CompactToolSessionIfNeeded(session, compactAbove, keepRecent, compactProtectPrefixMessages);
                snapshot = new List<HFWrapper.HFMessage>(session.structuredMessages);
                // A dead prefix ends the epoch whether or not anything was rewritten: carrying the old id
                // forward would have the analytics score the miss as a lost warm prefix rather than the
                // cold start it is expected to be. The queue keeps knowing the conversation, though, unless
                // its text was rewritten: with a new name it lines up behind every conversation under way,
                // and whether the provider still had the prefix after such a pause is never learned.
                previousCacheMessageCount = contextWasCompacted || prefixDied ? 0 : session.lastCacheMessageCount;
                if (contextWasCompacted) session.StartNewPrefix();
                else if (prefixDied) session.StartNewCacheEpoch();
                afterPause = prefixDied && !contextWasCompacted;
                cachePrefixID = session.cachePrefixID;
                cacheEpochID = session.cacheEpochID;
                cacheEpochTurnIndex = session.cacheEpochTurnIndex + 1;
                irreducibleSystemTokens = snapshot
                    .TakeWhile(message => message.role == "system")
                    .Sum(EstimateMessageTokens);
                if (session.briefState != null)
                    irreducibleSystemTokens += snapshot.Where(message => session.briefState.BriefMessages.Contains(message))
                        .Sum(EstimateMessageTokens);
            }

            LlmCaller who = caller ?? session.caller ?? LlmConsumerCatalog.FromCallSite(callerFile);
            using var call = BeginCall(who, "tool", sessionId, workClass, onToken != null);
            call.Trace.CacheEpoch = cacheEpochID;
            call.Trace.CacheEpochTurn = cacheEpochTurnIndex;
            if (contextWasCompacted) call.Trace.Flags |= Telemetry.LlmCallFlags.Compacted;
            if (afterPause) call.Trace.Flags |= Telemetry.LlmCallFlags.AfterPause;

            if (fixedRequestExceedsWindow
                || (preflightMessageBudget.HasValue
                    && irreducibleSystemTokens > preflightMessageBudget.Value))
            {
                var refused = new KliveLLMResponse
                {
                    Success = false,
                    ErrorMessage = $"The fixed system prompt, authoritative brief, tool schemas and output reserve cannot fit the configured {contextWindowTokensOverride} token context window.",
                    SessionId = sessionId,
                    ContextWindowTokens = contextWindowTokensOverride,
                    ContextWasCompacted = contextWasCompacted,
                    CacheEpochID = cacheEpochID,
                    CacheEpochTurnIndex = cacheEpochTurnIndex,
                };
                call.Refuse(refused.ErrorMessage);
                return refused;
            }

            // If local deterministic compaction cannot fit an irreducible system prompt + tool
            // schema, only OpenRouter's exact-token compression may proceed. Without that backstop,
            // fail before dispatch instead of knowingly sending an over-window request.
            if (preflightMessageBudget.HasValue
                && EstimateToolSessionTokens(snapshot) > preflightMessageBudget.Value
                && !enableOpenRouterContextCompression)
            {
                var refused = new KliveLLMResponse
                {
                    Success = false,
                    ErrorMessage = $"Tool session cannot fit the configured {contextWindowTokensOverride} token context window after safe compaction.",
                    SessionId = sessionId,
                    ContextWindowTokens = contextWindowTokensOverride,
                    ContextWasCompacted = contextWasCompacted,
                    CacheEpochID = cacheEpochID,
                    CacheEpochTurnIndex = cacheEpochTurnIndex,
                };
                call.Refuse(refused.ErrorMessage);
                return refused;
            }

            HFWrapper.HFLLMInferenceResponse response;
            try
            {
                var plan = await PlanCallAsync(who, forceFreeModel: false, toolSession: true);
                if (fixedThinking != null)
                {
                    thinkingOverride = fixedThinking;
                    plan.UseThinkingCeiling(fixedThinking);
                    snapshot = WithThinkingDirective(snapshot, ResolveThinkingLevel(fixedThinking, plan.Primary.Config?.ThinkingCeiling));
                }
                string plannedRouter = plan.Primary.Router.Id;
                lock (sessions)
                {
                    // A different router never holds this conversation's prefix: start a new cache epoch,
                    // exactly as a compaction does, so the scheduler and the ledger read it as a cold start.
                    if (session.lastRouterId != null && !string.Equals(session.lastRouterId, plannedRouter, StringComparison.OrdinalIgnoreCase))
                    {
                        session.StartNewPrefix();
                        previousCacheMessageCount = 0;
                        cachePrefixID = session.cachePrefixID;
                        cacheEpochID = session.cacheEpochID;
                        cacheEpochTurnIndex = 1;
                        call.Trace.CacheEpoch = cacheEpochID;
                        call.Trace.CacheEpochTurn = 1;
                    }
                }
                using var laneGate = await EnterLaneGateAsync(who, plan.Decision.MaxParallel, call.Trace, cancellationToken);
                Task<HFWrapper.HFLLMInferenceResponse> SendAsync() => SendRemoteToolRequestAsync(snapshot, tools, maxTokensOverride,
                    cacheSessionId: sessionId, previousCacheMessageCount: previousCacheMessageCount, modelOverride: modelOverride,
                    cancellationToken: cancellationToken, onToken: onToken,
                    thinkingOverride: thinkingOverride, onToolCallComplete: onToolCallComplete,
                    modelRoutes: modelRoutes,
                    enableOpenRouterContextCompression: enableOpenRouterContextCompression,
                    samplingParameters: samplingParameters,
                    // Session id AND prefix id: the second is what makes a compaction or brief rotation
                    // read as a genuinely new prefix rather than a continuation of one that no longer exists.
                    cachePrefixHint: $"{sessionId}#{cachePrefixID}",
                    workClass: workClass,
                    honourThinkingOnAIRouter: honourThinkingOnAIRouter,
                    toolChoice: toolChoice,
                    responseFormat: responseFormat,
                    plan: plan,
                    lane: who,
                    streamLongAnswer: streamLongAnswer);
                try { response = await SendAsync(); }
                // A request refused over its own history is refused again however long the caller waits. Put the
                // history right and ask once more; a history with nothing wrong in it is not what was refused.
                catch (RemoteLLMException ex) when (ex.Kind is RemoteLLMFailureKind.InvalidRequest
                    or RemoteLLMFailureKind.ProviderUnavailable or RemoteLLMFailureKind.Unknown)
                {
                    string? healed;
                    lock (sessions)
                    {
                        healed = ToolCallArguments.HealHistory(session.structuredMessages);
                        if (healed != null)
                        {
                            snapshot = new List<HFWrapper.HFMessage>(session.structuredMessages);
                            session.StartNewPrefix();
                            cachePrefixID = session.cachePrefixID;
                            cacheEpochID = session.cacheEpochID;
                            cacheEpochTurnIndex = 1;
                            previousCacheMessageCount = 0;
                            call.Trace.Flags &= ~Telemetry.LlmCallFlags.AfterPause;
                            call.Trace.CacheEpoch = cacheEpochID;
                            call.Trace.CacheEpochTurn = 1;
                        }
                    }
                    if (healed == null) throw;
                    try { await ServiceLog($"{who}: the provider refused this conversation's history ({ex.Kind}). Put right and sent again: {healed}."); } catch { }
                    response = await SendAsync();
                }
            }
            catch (Exception ex)
            {
                call.Fail(ex, cancellationToken.IsCancellationRequested);
                throw;
            }
            var msg = response.choices[0].message;
            var rawContent = HFWrapper.ContentToText(msg?.content);
            var nativeToolCalls = (msg?.tool_calls != null && msg.tool_calls.Count > 0) ? msg.tool_calls : null;
            var normalized = GemmaToolCallCompatibility.Normalize(rawContent, nativeToolCalls, tools);
            if (!normalized.Success)
            {
                // Do not append the raw envelope to the session: a later retry must start from the
                // last clean user/tool turn, and no caller should mistake provider protocol markup
                // for prose. Demiurge resets sessions that do not end at a clean assistant turn.
                var protocolRecord = call.Succeed(response, Telemetry.LlmOutcome.Error, normalized.Error);
                var protocolFailure = new KliveLLMResponse
                {
                    Success = false,
                    ErrorMessage = normalized.Error,
                    RawResponse = rawContent,
                    FinishReason = response.choices[0].finish_reason,
                    SessionId = sessionId,
                    PromptTokens = response.usage?.prompt_tokens ?? 0,
                    CachedPromptTokens = response.usage?.prompt_tokens_details?.cached_tokens ?? 0,
                    CacheWritePromptTokens = response.usage?.prompt_tokens_details?.cache_write_tokens ?? 0,
                    CacheMetricsAvailable = response.usage?.prompt_tokens_details?.HasCacheReadMetrics == true,
                    CompletionTokens = response.usage?.completion_tokens ?? 0,
                    GenerationId = response.id,
                    CostUsd = response.usage?.cost,
                    UpstreamInferenceCostUsd = response.usage?.cost_details?.upstream_inference_cost,
                    Model = response.model,
                    Provider = response.request_provider,
                    RoutedProvider = SelectedOpenRouterProvider(response.openrouter_metadata),
                    RouterStrategy = response.openrouter_metadata?.strategy,
                    RouterAttempt = response.openrouter_metadata?.attempt,
                    RequestDurationMs = response.request_duration_ms,
                    QueueDurationMs = response.queue_duration_ms,
                    ProviderDurationMs = response.provider_duration_ms,
                    LatencyBreakdownAvailable = response.latency_breakdown_available,
                    ResponseCacheStatus = response.response_cache_status,
                    ContextWindowTokens = contextWindowTokensOverride,
                    ContextWasCompacted = contextWasCompacted,
                    CacheEpochID = cacheEpochID,
                    CacheEpochTurnIndex = cacheEpochTurnIndex,
                };
                Decorate(protocolFailure, call.Trace, protocolRecord);
                return protocolFailure;
            }

            var content = normalized.Content;
            // What is stored goes back to the provider with every later request, so it holds only calls with
            // arguments that are a JSON object. The caller is told about a call it must not run.
            var (storedCalls, toolCalls, callNotes) = ToolCallArguments.Settle(normalized.ToolCalls, response.choices[0].finish_reason);
            if (callNotes.Count > 0)
                try { await ServiceLog($"{who}: tool-call arguments that were not valid JSON from {response.model}: {string.Join("; ", callNotes)}"); } catch { }
            if (normalized.Adapted && onToolCallComplete != null && toolCalls != null)
                foreach (var toolCall in toolCalls)
                    try { onToolCallComplete(toolCall); } catch { }

            lock (sessions)
            {
                // Persist the assistant turn so the next round-trip carries the tool_calls it must answer.
                session.structuredMessages.Add(new HFWrapper.HFMessage
                {
                    role = "assistant",
                    content = content, // "" not null — strict providers reject null content
                    tool_calls = storedCalls,
                    GemmaTextualToolTurn = normalized.Adapted,
                    // Anthropic's own blocks, replayed as they came (thinking signatures included).
                    AnthropicBlocks = normalized.Adapted ? null : msg?.AnthropicBlocks,
                });
                session.lastPromptTokens = response.usage?.prompt_tokens ?? 0;
                session.measuredPerEstimated = MeasuredPerEstimated(session.lastPromptTokens, snapshot, tools, session.measuredPerEstimated);
                session.lastCompletionTokens = response.usage?.completion_tokens ?? 0;
                session.lastUpdated = DateTime.UtcNow;
                session.lastCacheMessageCount = snapshot.Count;
                session.cacheEpochTurnIndex = cacheEpochTurnIndex;
                if (!string.IsNullOrEmpty(call.Trace.Router)) session.lastRouterId = call.Trace.Router;
            }

            var successRecord = call.Succeed(response);
            var result = new KliveLLMResponse
            {
                Response = content,
                RawResponse = rawContent,
                SessionId = sessionId,
                Success = true,
                ToolCalls = toolCalls,
                FinishReason = response.choices[0].finish_reason,
                PromptTokens = response.usage?.prompt_tokens ?? 0,
                CachedPromptTokens = response.usage?.prompt_tokens_details?.cached_tokens ?? 0,
                CacheWritePromptTokens = response.usage?.prompt_tokens_details?.cache_write_tokens ?? 0,
                CacheMetricsAvailable = response.usage?.prompt_tokens_details?.HasCacheReadMetrics == true,
                CompletionTokens = response.usage?.completion_tokens ?? 0,
                GenerationId = response.id,
                CostUsd = response.usage?.cost,
                UpstreamInferenceCostUsd = response.usage?.cost_details?.upstream_inference_cost,
                Model = response.model,
                Provider = response.request_provider,
                RoutedProvider = SelectedOpenRouterProvider(response.openrouter_metadata),
                RouterStrategy = response.openrouter_metadata?.strategy,
                RouterAttempt = response.openrouter_metadata?.attempt,
                RequestDurationMs = response.request_duration_ms,
                QueueDurationMs = response.queue_duration_ms,
                ProviderDurationMs = response.provider_duration_ms,
                LatencyBreakdownAvailable = response.latency_breakdown_available,
                ResponseCacheStatus = response.response_cache_status,
                RequestBytes = response.request_bytes,
                ContextWindowTokens = contextWindowTokensOverride,
                ContextWasCompacted = contextWasCompacted,
                CacheEpochID = cacheEpochID,
                CacheEpochTurnIndex = cacheEpochTurnIndex,
            };
            Decorate(result, call.Trace, successRecord);
            return result;
        }

        internal static string? SelectedOpenRouterProvider(HFWrapper.OpenRouterMetadata? metadata)
        {
            string? selected = metadata?.endpoints?.available?
                .FirstOrDefault(endpoint => endpoint.selected)?.provider;
            if (!string.IsNullOrWhiteSpace(selected)) return selected;
            return metadata?.attempts?
                .LastOrDefault(attempt => !string.IsNullOrWhiteSpace(attempt.provider))?.provider;
        }

        private async Task<KliveLLMResponse> QueryRemoteLLMAsync(string prompt, string? sessionId, int? maxTokensOverride, string? systemPrompt = null, bool forceFreeModel = false, CancellationToken cancellationToken = default, Action<string>? onToken = null, string? thinkingOverride = null, bool honourThinkingOnAIRouter = false, LlmCallPlan? plan = null)
        {
            // A call without a session id is one-shot: nobody can continue or end its conversation, so
            // it is never kept (it held the whole prompt and reply until the process restarted).
            bool oneShot = string.IsNullOrEmpty(sessionId);
            KliveLLMSession session;
            if (oneShot)
            {
                session = new KliveLLMSession(this, false) { sessionId = Guid.NewGuid().ToString(), isChat = true };
                if (!string.IsNullOrWhiteSpace(systemPrompt))
                {
                    session.chatHistory.Messages.Clear();
                    session.chatHistory.AddMessage(AuthorRole.System, systemPrompt + ThinkingDirective);
                }
            }
            else
            {
                List<KliveLLMSession> swept;
                lock (sessions)
                {
                    swept = SweepIdleChatSessionsLocked(DateTime.UtcNow);
                    if (!sessions.TryGetValue(sessionId!, out session))
                    {
                        session = new KliveLLMSession(this, false) { sessionId = sessionId!, isChat = true };
                        if (!string.IsNullOrWhiteSpace(systemPrompt))
                        {
                            session.chatHistory.Messages.Clear();
                            session.chatHistory.AddMessage(AuthorRole.System, systemPrompt + ThinkingDirective);
                        }
                        sessions[sessionId!] = session;
                    }
                }
                foreach (var stale in swept) _ = DisposeSessionAsync(stale);
            }

            // One turn at a time per conversation: two quick messages on one Discord channel interleaved
            // their turns, or failed with "Collection was modified" while the history was serialized.
            await session.sessionLock.WaitAsync(cancellationToken);
            try
            {
                var userTurn = new ChatHistory.Message(AuthorRole.User, StampIncoming(prompt));
                session.chatHistory.Messages.Add(userTurn);
                HFWrapper.HFLLMInferenceResponse response;
                try
                {
                    response = await SendRemoteInferenceRequestAsync(session.chatHistory, maxTokensOverride, forceFreeModel, cancellationToken, onToken, thinkingOverride, honourThinkingOnAIRouter, plan);
                }
                catch
                {
                    // An unanswered user turn would be sent again, unanswered, with the next message.
                    session.chatHistory.Messages.Remove(userTurn);
                    throw;
                }

                // Providers occasionally return an assistant turn with null content. Coalesce to an
                // empty string so it neither crashes downstream parsing nor poisons the session
                // history — a stored null re-serializes as "content": null on the next turn and is
                // rejected by strict providers (Alibaba/Qwen) with a 400.
                var content = HFWrapper.ContentToText(response.choices[0].message.content);
                session.chatHistory.AddMessage(AuthorRole.Assistant, content);
                session.lastUpdated = DateTime.UtcNow;

                return new KliveLLMResponse()
                {
                    Response = content,
                    RawResponse = content,
                    // A one-shot call has no session to come back to.
                    SessionId = oneShot ? null : sessionId,
                    Conversation = session.chatHistory,
                    Success = true,
                    PromptTokens = response.usage?.prompt_tokens ?? 0,
                    CachedPromptTokens = response.usage?.prompt_tokens_details?.cached_tokens ?? 0,
                    CompletionTokens = response.usage?.completion_tokens ?? 0,
                    GenerationId = response.id,
                    CostUsd = response.usage?.cost,
                    // Without it a caller cannot tell a finished reply from one its max_tokens cut off.
                    FinishReason = response.choices[0].finish_reason,
                };
            }
            finally
            {
                session.sessionLock.Release();
            }
        }

        // Best-effort: open (and pool) the HTTPS connection to the active remote provider so the first
        // real inference call on a turn reuses a warm connection instead of paying the TLS/connect RTT.
        // Meant to be fired fire-and-forget at the START of an agent run so it overlaps with prompt
        // assembly. Errors are swallowed — a failed warm-up must never affect the actual request.
        public async Task WarmUpConnectionAsync(CancellationToken cancellationToken = default, LlmCaller? caller = null,
            [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "")
        {
            try
            {
                if (client == null) return;
                var decision = await ResolveRouteAsync(LlmConsumerCatalog.Resolve(caller, callerFile));
                if (decision.Primary == null || decision.IsLocal) return;
                var remoteProvider = await BuildRouterConfigurationAsync(decision.Primary, decision);
                if (remoteProvider == null) return;
                using var request = new HttpRequestMessage(HttpMethod.Get, remoteProvider.ChatCompletionsEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", remoteProvider.ApiKey);
                // We don't care about the status (a GET to the completions endpoint may 404/405) — the
                // point is to complete the TLS handshake and leave a pooled connection behind.
                using var _ = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch { /* warm-up is best-effort */ }
        }

        /// <summary>
        /// The configuration of the DEFAULT route: what every call used before per-service routing, and
        /// still what a call with no routing set gets. The free-model flag selects OpenRouter's free model;
        /// switched off, it falls back to the default router when that is free or flat-fee, as it always has.
        /// </summary>
        private async Task<RemoteLLMProviderConfiguration> GetRemoteProviderConfigurationAsync(bool forceFreeModel = false)
        {
            if (forceFreeModel)
            {
                var free = await BuildRouterConfigurationAsync(RouterById(LlmRouterIds.OpenRouterFree)!);
                if (free != null) return free;
                string freeModel = await GetStringOmniSetting("FreeOpenRouterModelID", DefaultFreeOpenRouterModel, false, true);
                // Free-model callers (Omniscience profiles, extraction, detective, search, replica) exist to
                // spend nothing. With the free route switched off they still cost nothing extra on a
                // flat-fee router, so they run there; on a per-token provider they would start billing, so
                // they stop with a reason instead. Sending the setting verbatim made every one of them a
                // 400 ("nothing is not a valid model ID") — 2026-10-27/28 the whole nightly failed that way.
                if (await IsFlatFeeProviderAsync(LlmConsumerCatalog.Callers.Internal)) return await GetRemoteProviderConfigurationAsync(forceFreeModel: false);
                throw new InvalidOperationException(
                    $"The free model is switched off (FreeOpenRouterModelID = '{freeModel}') and the active provider bills per token, "
                    + "so free-model work is not run. Set FreeOpenRouterModelID to an OpenRouter free model (e.g. openrouter/free) to resume it.");
            }

            string configuredProvider = await GetDropdownOmniSetting("RemoteLLMProvider", "HuggingFace", ProviderOptions, false, true);
            var provider = ParseProvider(configuredProvider);
            cachedActiveProvider = (int)provider;
            var router = RouterById(LlmRouterRegistry.FromProvider(provider))!;
            return (await BuildRouterConfigurationAsync(router))!;
        }

        // Bounded retry policy for the remote LLM call. Only transient failures (timeouts,
        // 408/429, 5xx, empty payloads, network resets) are retried; 4xx auth/validation errors
        // fail fast. Without this, a single blip from the provider aborts the whole agent loop.
        private const int RemoteInferenceMaxAttempts = 3;
        private const int RemoteInferenceBaseDelayMs = 800;

        // Upstream rate-limits / anti-abuse blocks (which OpenRouter frequently WRAPS as a top-level 400 —
        // see IsUpstreamRateLimitBody) clear after a short cool-off, so they warrant more attempts and a
        // longer wait than an ordinary blip. The per-try wait is capped so a single wake is never blocked
        // for minutes; if it still can't get through, the wake fails gracefully as before.
        private const int RateLimitMaxAttempts = 5;
        private const int RateLimitBaseDelayMs = 3000;
        private const int RateLimitMaxDelayMs = 20000;
        private const double AffordableTokenSafetyFraction = 0.90;

        // Short AIRouter rate limits can recover inside a wake. Longer provider Retry-After values
        // are respected in full and surfaced to the Steward scheduler rather than retried early.
        private const int AIRouterRateLimitMaxAttempts = 6;
        private static readonly TimeSpan AIRouterMaxCoolOff = TimeSpan.FromSeconds(75);
        private static readonly TimeSpan AIRouterDefaultCoolOff = TimeSpan.FromSeconds(10);

        // What a request with no explicit max_tokens is assumed to be allowed to generate, for
        // fair-use token accounting only. Uncapped requests routinely default to tens of thousands
        // of completion tokens, so reserving a small number would under-count the window.
        private const int FairUseDefaultCompletionReserve = 16_384;

        /// <summary>
        /// Token estimate for the full prompt plus the entire permitted completion. Prompt size
        /// uses the existing local estimator, not the provider's tokenizer. Reconciliation can
        /// increase or decrease the reservation when actual usage arrives.
        /// </summary>
        internal static long EstimateRequestTokens(HFWrapper.HFLLMInferenceRequest payload)
            => EstimatePromptTokens(payload) + CompletionReserve(payload);

        private static long CompletionReserve(HFWrapper.HFLLMInferenceRequest payload)
            => payload.max_tokens is > 0 ? payload.max_tokens.Value : FairUseDefaultCompletionReserve;

        internal static long EstimatePromptTokens(HFWrapper.HFLLMInferenceRequest payload)
        {
            long total = 0;
            if (payload.messages != null)
                foreach (var message in payload.messages)
                    if (message != null)
                        total += EstimateMessageTokens(message);
            total += EstimateToolDefinitionTokens(payload.tools);
            return total;
        }

        /// <summary>Queue behind the flat-fee router's fair-use envelope, or pass straight through for
        /// every other provider. Null means "no limiter applies".
        ///
        /// NOTE ON ORDERING: this completes BEFORE client.SendAsync, so the HttpClient timeout (5 min)
        /// does not cover the queue wait — which is what makes a long park safe. Do not "tidy" the
        /// acquisition inside the send, or a queued request starts burning its own request timeout.</summary>
        private async Task<AIRouterFairUseLease?> AcquireFairUseAsync(
            RemoteLLMProviderConfiguration remoteProvider,
            HFWrapper.HFLLMInferenceRequest payload,
            CancellationToken cancellationToken,
            string? cachePrefixHint = null,
            AIRouterWorkClass? workClass = null,
            AIRouterSlotIntent intent = AIRouterSlotIntent.Turn)
        {
            if (remoteProvider.Provider != LLMProvider.AIRouter) return null;
            long promptTokens = EstimatePromptTokens(payload);
            var ticket = BuildWorkTicket(cachePrefixHint, workClass, payload.model ?? remoteProvider.Model, intent)
                with { PromptTokens = ShortQuestionEstimate(payload, cachePrefixHint, promptTokens) };
            var trace = CurrentTrace;
            var acquire = FairUse.AcquireAsync(promptTokens + CompletionReserve(payload), ticket, cancellationToken,
                onRaised: () => { if (trace != null) trace.WorkClass = nameof(AIRouterWorkClass.Interactive); });
            if (acquire.IsCompleted) return await acquire;
            trace?.SetState(Telemetry.LlmCallState.Queued);
            if (CurrentActivityScope == null) return await acquire;

            // A queued request is healthy but silent. Say so, so a caller's stall detector can tell
            // "waiting for one of three shared slots" from "wedged".
            var limiter = FairUse;
            using var pulse = StartActivityPulse(KliveLLMActivityKind.Queued, () => DescribeQueue(limiter));
            return await acquire;
        }

        private static string DescribeQueue(AIRouterFairUseLimiter limiter)
        {
            var state = limiter.Describe();
            string penalty = state.PenaltyRemaining > TimeSpan.Zero
                ? $"; provider cool-off {state.PenaltyRemaining.TotalSeconds:0}s"
                : string.Empty;
            return $"waiting for an AIRouter slot ({state.InFlight}/{PolicyMaxParallelForDisplay} busy, {state.Waiting} queued{penalty})";
        }

        private const int PolicyMaxParallelForDisplay = AIRouterFairUseLimiter.PolicyMaxParallelRequests;

        /// <summary>
        /// Identity of the cached prefix this request will extend.
        ///
        /// The model belongs in the key because the same session can be routed elsewhere mid-wake via
        /// modelOverride/modelRoutes, and a different model is a different cache. The hint itself
        /// carries the session id AND its cache epoch, so a compaction or brief rotation produces a new
        /// key — which correctly ENDS the old residency instead of leaving the scheduler believing a
        /// prefix that no longer exists is still warm.
        /// </summary>
        private static AIRouterWorkTicket BuildWorkTicket(string? cachePrefixHint, AIRouterWorkClass? workClass,
            string? model, AIRouterSlotIntent intent)
        {
            if (string.IsNullOrWhiteSpace(cachePrefixHint))
                return AIRouterWorkTicket.Anonymous("no-session") with { Intent = intent };

            string sessionId = cachePrefixHint;
            int hash = cachePrefixHint.IndexOf('#');
            if (hash > 0) sessionId = cachePrefixHint[..hash];

            return new AIRouterWorkTicket(
                $"{cachePrefixHint}|{model ?? ""}",
                workClass ?? AIRouterWorkClassifier.Classify(sessionId),
                intent);
        }

        // ── AIRouter model resolution ──
        // AIRouter serves a small catalogue under its OWN names ("Qwen3.8", "DeepSeek-V4-Flash"),
        // not the "vendor/model" slugs OpenRouter uses. Every Demiurge role and KliveAgent route is
        // configured in slug form, so pointing the provider dropdown at AIRouter would send it a
        // model it has never heard of — a 404, classified ModelUnavailable, which opens the Steward
        // circuit and DEFERS the wake. That is the exact failure this integration exists to remove,
        // and it would hit on the very first turn after switching provider. So a request whose model
        // AIRouter does not serve is redirected to the configured AIRouterModelID instead.
        private static readonly HttpClient aiRouterCatalogHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
        private readonly object aiRouterCatalogLock = new();
        private HashSet<string>? aiRouterModels;
        private DateTime aiRouterModelsFetchedUtc = DateTime.MinValue;
        private DateTime aiRouterModelsFailedUtc = DateTime.MinValue;
        private static readonly TimeSpan AIRouterCatalogTtl = TimeSpan.FromHours(6);

        /// <summary>
        /// A model id in "vendor/model" form is an OpenRouter/HuggingFace slug, which AIRouter's flat
        /// namespace never uses. Used as the offline verdict when the live catalogue is unreachable:
        /// better to serve the configured AIRouter model than to send a slug we can already tell is
        /// foreign and take a deferral for it.
        /// </summary>
        internal static bool LooksLikeForeignModelSlug(string? model) =>
            !string.IsNullOrWhiteSpace(model) && model.Contains('/', StringComparison.Ordinal);

        /// <summary>Chooses the model to actually send AIRouter: the caller's, when AIRouter serves it,
        /// otherwise the configured <c>AIRouterModelID</c>. Non-AIRouter providers are untouched.</summary>
        private async Task<string> ResolveAIRouterModelAsync(
            string? requested, RemoteLLMProviderConfiguration remoteProvider, CancellationToken cancellationToken, string? fallbackModel = null)
        {
            string fallback = string.IsNullOrWhiteSpace(fallbackModel) ? remoteProvider.Model : fallbackModel;
            string model = (requested ?? string.Empty).Trim();
            if (model.Length == 0) return fallback;

            var catalog = await GetAIRouterCatalogAsync(remoteProvider, cancellationToken);
            bool served = catalog != null
                ? catalog.Contains(model)
                : !LooksLikeForeignModelSlug(model);
            if (served) return model;

            try
            {
                await ServiceLog($"AIRouter does not serve '{model}'; using the configured AIRouter model '{fallback}' " +
                    "instead of failing the turn on an unknown model.");
            }
            catch { }
            return fallback;
        }

        /// <summary>Fetches + caches AIRouter's advertised model ids. Returns null on any failure so the
        /// caller falls back to the slug heuristic — a catalogue probe must never break a request.</summary>
        private async Task<HashSet<string>?> GetAIRouterCatalogAsync(
            RemoteLLMProviderConfiguration remoteProvider, CancellationToken cancellationToken)
        {
            lock (aiRouterCatalogLock)
            {
                if (aiRouterModels != null && DateTime.UtcNow - aiRouterModelsFetchedUtc < AIRouterCatalogTtl)
                    return aiRouterModels;
                // Recently failed: the last good catalogue (even past its TTL) beats another wait.
                if (DateTime.UtcNow - aiRouterModelsFailedUtc < CatalogRetryAfterFailure)
                    return aiRouterModels;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, AIRouterEndpoint.TrimEnd('/') + "/models");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", remoteProvider.ApiKey);
                using var response = await aiRouterCatalogHttp.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode) return AIRouterCatalogFailed();

                var json = JObject.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                var ids = ((json["data"] as JArray) ?? new JArray())
                    .Select(entry => (string?)entry["id"])
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
                if (ids.Count == 0) return AIRouterCatalogFailed();

                lock (aiRouterCatalogLock)
                {
                    aiRouterModels = ids;
                    aiRouterModelsFetchedUtc = DateTime.UtcNow;
                }
                return ids;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var last = AIRouterCatalogFailed();
                try { await ServiceLog($"AIRouter model catalogue unavailable ({ex.Message}); using {(last != null ? "the last catalogue" : "the slug heuristic")}."); } catch { }
                return last;
            }
        }

        private HashSet<string>? AIRouterCatalogFailed()
        {
            lock (aiRouterCatalogLock)
            {
                aiRouterModelsFailedUtc = DateTime.UtcNow;
                return aiRouterModels;
            }
        }

        /// <summary>Reconcile a fair-use reservation against the provider's reported usage. A response
        /// without a usage block leaves the pessimistic reservation standing — under-counting the
        /// window is the one failure mode this whole mechanism exists to prevent.</summary>
        private void ReportFairUseUsage(
            LLMProvider provider,
            AIRouterFairUseLease? lease,
            HFWrapper.HFLLMInferenceResponse.UsageDetails? usage)
        {
            if (usage == null) return;
            if (lease != null)
            {
                long total = usage.total_tokens > 0
                    ? usage.total_tokens
                    : (long)usage.prompt_tokens + usage.completion_tokens;
                if (total > 0) lease.ReportActualTokens(total);
            }

            // Meter both routers. Previously this lived behind `lease != null`, which meant the
            // OpenRouter validation path the website relies on recorded nothing at all.
            if (provider is not (LLMProvider.OpenRouter or LLMProvider.AIRouter)
                || usage.prompt_tokens_details?.HasCacheReadMetrics != true)
                return;

            // Close the scheduler's learning loop. The lease already knows how long this exact prefix
            // had been idle; the response says how much of it survived. That pairing is the only way to
            // learn a cache lifetime the provider never tells us and we cannot configure.
            lease?.ReportCacheOutcome(usage.prompt_tokens, usage.prompt_tokens_details.cached_tokens);

            string? warning = PrefixCacheMeter.Shared.Record(
                usage.prompt_tokens, usage.prompt_tokens_details.cached_tokens);
            if (warning != null)
            {
                try { _ = ServiceLog(warning); } catch { }
            }

            string? capacity = FairUse.ConsumeCapacityReport();
            if (capacity != null)
            {
                try { _ = ServiceLog(capacity); } catch { }
            }
        }

        /// <summary>The cool-off to hold the shared AIRouter queue for after a 429 that slipped through
        /// admission control (another client on the same key, or a window boundary landing badly).</summary>
        private static TimeSpan ResolveAIRouterCoolOff(TimeSpan? providerRetryAfter)
        {
            var coolOff = providerRetryAfter is { } requested && requested > TimeSpan.Zero
                ? requested
                : AIRouterDefaultCoolOff;
            return coolOff;
        }

        private async Task<HFWrapper.HFLLMInferenceResponse> SendRemoteInferenceRequestAsync(ChatHistory messages, int? maxTokensOverride, bool forceFreeModel = false, CancellationToken cancellationToken = default, Action<string>? onToken = null, string? thinkingOverride = null, bool honourThinkingOnAIRouter = false, LlmCallPlan? plan = null)
        {
            plan ??= await PlanCallAsync(LlmConsumerCatalog.Callers.Internal, forceFreeModel, toolSession: false);
            return await SendWithFallbackAsync(plan, LlmConsumerCatalog.Callers.Internal, cancellationToken, requestedModel: null, async (route, model) =>
            {
                RemoteLLMProviderConfiguration remoteProvider = route.Config!;
                HFWrapper.HFLLMInferenceRequest payload = new HFWrapper.HFLLMInferenceRequest()
                {
                    model = model,
                    stream = false,
                    max_tokens = maxTokensOverride,
                };
                ApplyServiceTier(ref payload, remoteProvider);
                ApplyUsageAccounting(ref payload, remoteProvider);
                ApplyThinkingPreference(ref payload, remoteProvider, thinkingOverride, honourThinkingOnAIRouter);
                payload.BuildMessagesFromChatHistory(messages);
                ApplyPromptCaching(ref payload, remoteProvider);

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var response = await SendInferencePayloadAsync(remoteProvider, payload, cancellationToken, onToken);
                stopwatch.Stop();
                response.request_provider = remoteProvider.Provider.ToString();
                response.request_duration_ms = stopwatch.ElapsedMilliseconds;
                return response;
            });
        }

        /// <summary>
        /// Sends one call along its plan: the primary router, then each fallback in turn when the router
        /// before it failed on its own side (never for a bad request, a cancel, or a stream that already
        /// produced output). Each router gets a payload built for it, so the primary's request is exactly
        /// the request this call made before routing existed.
        /// </summary>
        private async Task<HFWrapper.HFLLMInferenceResponse> SendWithFallbackAsync(LlmCallPlan plan, LlmCaller lane, CancellationToken cancellationToken,
            string? requestedModel, Func<LlmPlannedRoute, string, Task<HFWrapper.HFLLMInferenceResponse>> send)
        {
            var trace = CurrentTrace;
            string laneKey = trace?.Caller.Key ?? lane.Key;
            string service = trace?.Caller.Service ?? lane.Service;
            // With a fallback to go to, the circuit decides (see LlmCircuitBreaker).
            bool holds = plan.Decision.Fallbacks.Count == 0 && trace?.WorkClass == nameof(AIRouterWorkClass.Background)
                && await SwitchedOnAsync(ProviderHoldSwitch);
            long revision = Routing.Peek.Revision;
            for (int i = 0; ; i++)
            {
                var route = plan.Routes[i];
                var (model, redirected) = await ChooseModelAsync(route, requestedModel, cancellationToken);
                if (trace != null)
                {
                    trace.ModelRequested ??= string.IsNullOrWhiteSpace(requestedModel) ? model : requestedModel.Trim();
                    trace.SetRoute(route.Router.Id, route.Router.Name, model, Telemetry.LlmCosting.BillingName(route.Router.Billing));
                    if (redirected) trace.Flags |= Telemetry.LlmCallFlags.Redirected;
                    if (route.Pin) trace.Flags |= Telemetry.LlmCallFlags.Pinned;
                }
                long probe = holds ? EnterProviderHold(route, model, revision) : 0;
                try
                {
                    HFWrapper.HFLLMInferenceResponse response;
                    try { response = await send(route, model); }
                    catch (RemoteLLMException ex) { ex.RouterId = route.Router.Id; throw; }
                    Gates.ClearProvider(route.Router.Id, model);
                    probe = 0;
                    if (plan.Routes.Count > 1) Circuits.RecordSuccess(laneKey, route.Router.Id);
                    if (trace != null) trace.LastResponse = response;
                    return response;
                }
                catch (Exception ex) when (i + 1 < plan.Routes.Count && IsFallbackable(ex, cancellationToken))
                {
                    Circuits.RecordFailure(laneKey, route.Router.Id, ex.Message);
                    try { await ServiceLog($"{service}: {route.Router.Name} failed ({ex.Message}); falling back to {plan.Routes[i + 1].Router.Name}."); } catch { }
                }
                catch (Exception ex) when (plan.Routes.Count > 1 && IsFallbackable(ex, cancellationToken))
                {
                    Circuits.RecordFailure(laneKey, route.Router.Id, ex.Message);
                    throw;
                }
                catch (RemoteLLMException ex) when (holds && !cancellationToken.IsCancellationRequested && IsRefusingEverything(ex, route.Config!))
                {
                    await HoldProviderAsync(route, model, ex, revision, probe);
                    probe = 0;
                    throw;
                }
                finally
                {
                    if (probe != 0) Gates.EndProbe(route.Router.Id, model, probe);
                }
            }
        }

        /// <summary>
        /// Tool-calling variant: builds the payload from a structured message list (which can include
        /// assistant-with-tool_calls and role:"tool" turns) and attaches the tool definitions. Shares
        /// the same provider config + retry policy as the plain text path.
        /// </summary>
        private async Task<HFWrapper.HFLLMInferenceResponse> SendRemoteToolRequestAsync(
            List<HFWrapper.HFMessage> structuredMessages,
            List<HFWrapper.HFTool> tools,
            int? maxTokensOverride,
            bool forceFreeModel = false,
            string? cacheSessionId = null,
            int previousCacheMessageCount = 0,
            string? modelOverride = null,
            CancellationToken cancellationToken = default,
            Action<string>? onToken = null,
            string? thinkingOverride = null,
            Action<HFWrapper.HFToolCall>? onToolCallComplete = null,
            IReadOnlyList<string>? modelRoutes = null,
            bool enableOpenRouterContextCompression = false,
            ModelSamplingParameters? samplingParameters = null,
            string? cachePrefixHint = null,
            AIRouterWorkClass? workClass = null,
            bool honourThinkingOnAIRouter = false,
            object? toolChoice = null,
            object? responseFormat = null,
            LlmCallPlan? plan = null,
            LlmCaller? lane = null,
            bool streamLongAnswer = false)
        {
            var who = lane ?? LlmConsumerCatalog.Callers.Internal;
            plan ??= await PlanCallAsync(who, forceFreeModel, toolSession: true);

            // An explicit override pins a route that already succeeded earlier in this wake. Otherwise
            // use the first configured route, then the provider default. Remaining routes become
            // OpenRouter's own fallback list (see ApplyModelFallback) rather than an app-side retry loop.
            string? requested = !string.IsNullOrWhiteSpace(modelOverride)
                ? modelOverride.Trim()
                : (modelRoutes != null && modelRoutes.Count > 0 && !string.IsNullOrWhiteSpace(modelRoutes[0])
                    ? modelRoutes[0].Trim()
                    : null);

            return await SendWithFallbackAsync(plan, who, cancellationToken, requested, async (route, primaryModel) =>
            {
                RemoteLLMProviderConfiguration remoteProvider = route.Config!;
                // Added routers and OpenAI refuse an empty tools array ("omit the field entirely"): every call that offers no
                // tools failed there. AIRouter and OpenRouter take one, and keep the bytes they have always been sent.
                bool omitTools = tools is { Count: 0 }
                    && remoteProvider.Provider is LLMProvider.CustomOpenAI or LLMProvider.OpenAI
                    && await SwitchedOnAsync(OmitEmptyToolsSwitch);
                HFWrapper.HFLLMInferenceRequest payload = new HFWrapper.HFLLMInferenceRequest()
                {
                    model = primaryModel,
                    stream = false,
                    max_tokens = maxTokensOverride,
                    // Otherwise sent as given, an empty list included. A caller that must never send an empty
                    // array passes none (the gateway does), and the key is left out.
                    tools = omitTools ? null : tools,
                    tool_choice = toolChoice,
                    response_format = responseFormat,
                };
                ApplyOpenRouterSession(ref payload, remoteProvider, cacheSessionId);
                // A pinned model replaces the caller's whole route list, so OpenRouter is not handed
                // the caller's backups for a model the policy chose instead.
                ApplyModelFallback(ref payload, remoteProvider, route.Pin ? null : modelRoutes);
                ApplyServiceTier(ref payload, remoteProvider);
                ApplyUsageAccounting(ref payload, remoteProvider);
                ApplyThinkingPreference(ref payload, remoteProvider, thinkingOverride, honourThinkingOnAIRouter);
                ApplyContextCompression(ref payload, remoteProvider, enableOpenRouterContextCompression);
                ApplySamplingParameters(ref payload, remoteProvider, samplingParameters);
                ApplyTextualToolProtocolStops(ref payload, remoteProvider, structuredMessages);
                // A raw Gemma call is only half of that model's control-token handshake. Once its tools
                // have run, fold the synthetic assistant/tool messages into a native tool-response turn
                // before calling the model again. Ordinary provider-native calls remain byte-for-byte on
                // the standard OpenAI path.
                var providerMessages = GemmaToolCallCompatibility.PrepareContinuationMessages(structuredMessages);
                payload.BuildMessagesFromList(providerMessages);
                ApplyPromptCaching(ref payload, remoteProvider, previousCacheMessageCount);

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var response = await SendInferencePayloadAsync(
                    remoteProvider, payload, cancellationToken, onToken, onToolCallComplete,
                    cachePrefixHint, workClass, streamLongAnswer);
                stopwatch.Stop();
                response.request_provider = remoteProvider.Provider.ToString();
                response.request_duration_ms = stopwatch.ElapsedMilliseconds;
                return response;
            });
        }

        internal static void ApplyOpenRouterSession(
            ref HFWrapper.HFLLMInferenceRequest payload,
            RemoteLLMProviderConfiguration remoteProvider,
            string? sessionId)
        {
            if (remoteProvider.Provider != LLMProvider.OpenRouter
                || string.IsNullOrWhiteSpace(sessionId))
                return;

            string clean = sessionId.Trim();
            payload.session_id = clean.Length <= 256 ? clean : clean[..256];
        }

        // Marker that KliveAgent's BuildSystemPrompt inserts between the STABLE system-prompt skeleton
        // (personality + rules + patterns + memory discipline — identical across tasks) and the VOLATILE
        // tail (task tool guide + repo map + memories). On OpenRouter the system message is split here and
        // the skeleton is tagged with cache_control so its prefill is served from cache on every turn after
        // the first. On any other provider the marker is simply stripped so the model never sees it.
        public const string CacheBreakpointMarker = "KLIVE_CACHE_BREAKPOINT";

        private static readonly object EphemeralCacheControl = new { type = "ephemeral" };

        /// <summary>Rewrites the leading system message to enable OpenRouter prompt caching. The stable
        /// skeleton (text before <see cref="CacheBreakpointMarker"/>, or the whole system message when the
        /// marker is absent) becomes a content-part tagged with cache_control; the volatile remainder
        /// follows as a plain part. For non-OpenRouter providers this only strips the marker.</summary>
        internal static void ApplyPromptCaching(ref HFWrapper.HFLLMInferenceRequest payload, RemoteLLMProviderConfiguration remoteProvider, int previousCacheMessageCount = 0)
        {
            if (payload.messages == null || payload.messages.Length == 0) return;

            var system = payload.messages.FirstOrDefault(m => m != null && m.role == "system");
            if (system == null) return;

            string text = HFWrapper.ContentToText(system.content);
            if (string.IsNullOrEmpty(text)) return;

            int markerIdx = text.IndexOf(CacheBreakpointMarker, StringComparison.Ordinal);
            string stable = markerIdx >= 0 ? text.Substring(0, markerIdx) : text;
            string volatileTail = markerIdx >= 0 ? text.Substring(markerIdx + CacheBreakpointMarker.Length) : string.Empty;

            if (remoteProvider.Provider == LLMProvider.Anthropic)
            {
                // Anthropic's Messages API: a breakpoint on the stable system part (tools render before
                // system, so they are cached with it) plus top-level automatic caching for the growing
                // conversation, which KliveLLM.Anthropic.cs turns into the request's cache_control.
                payload.cache_control = EphemeralCacheControl;
                var anthropicParts = new List<object> { new HFWrapper.HFTextPart { text = stable, cache_control = EphemeralCacheControl } };
                if (!string.IsNullOrEmpty(volatileTail)) anthropicParts.Add(new HFWrapper.HFTextPart { text = volatileTail });
                system.content = anthropicParts;
                return;
            }

            if (remoteProvider.Provider != LLMProvider.OpenRouter)
            {
                // No native caching switch here — just guarantee the marker can never reach the model.
                if (markerIdx >= 0) system.content = stable + volatileTail;
                return;
            }

            // OpenRouter uses this top-level control for automatic caching providers. Keep the
            // explicit content-part breakpoint as well for Anthropic/Qwen-compatible routes.
            payload.cache_control = EphemeralCacheControl;

            var parts = new List<object>
            {
                new HFWrapper.HFTextPart { text = stable, cache_control = EphemeralCacheControl }
            };
            if (!string.IsNullOrEmpty(volatileTail))
                parts.Add(new HFWrapper.HFTextPart { text = volatileTail });

            system.content = parts;

            ApplyConversationCacheBreakpoint(payload, previousCacheMessageCount);
        }

        /// <summary>Write at the growing transcript frontier, including tool results. Also retain
        /// the previous request's write boundary: a large batch can exceed a provider's lookback
        /// window. With the system marker these use at most three explicit breakpoints.</summary>
        internal static void ApplyConversationCacheBreakpoint(HFWrapper.HFLLMInferenceRequest payload,
            int previousCacheMessageCount = 0)
        {
            if (payload.messages == null) return;
            int last = FindCacheable(payload.messages.Length - 1);
            if (last < 0) return;
            int previous = FindCacheable(Math.Min(previousCacheMessageCount, payload.messages.Length) - 1);
            if (previous >= 0 && previous != last) Mark(payload.messages[previous]);
            Mark(payload.messages[last]);

            int FindCacheable(int from)
            {
                for (int i = from; i >= 0; i--)
                {
                    var message = payload.messages[i];
                    if (message == null || message.role == "system") continue;
                    if (message.role is not ("user" or "assistant" or "tool")) continue;
                    if (message.content is string text && !string.IsNullOrEmpty(text)) return i;
                    if (message.content is System.Collections.IEnumerable parts and not string)
                        foreach (var part in parts)
                            if (part is HFWrapper.HFTextPart { text.Length: > 0 }
                                || part is Newtonsoft.Json.Linq.JObject jo && (string?)jo["type"] == "text"
                                    && !string.IsNullOrEmpty((string?)jo["text"])) return i;
                }
                return -1;
            }

            static void Mark(HFWrapper.HFMessage target)
            {
                // Payload messages are copies, but their content objects belong to the session.
                // Copy the marked part; never edit history or insert placeholder text around media.
                if (target.content is string text)
                {
                    target.content = new List<object> { new HFWrapper.HFTextPart { text = text, cache_control = EphemeralCacheControl } };
                    return;
                }
                var copy = ((System.Collections.IEnumerable)target.content).Cast<object>().ToList();
                for (int i = copy.Count - 1; i >= 0; i--)
                {
                    if (copy[i] is HFWrapper.HFTextPart part && !string.IsNullOrEmpty(part.text))
                    {
                        copy[i] = new HFWrapper.HFTextPart { text = part.text, cache_control = EphemeralCacheControl };
                        break;
                    }
                    if (copy[i] is Newtonsoft.Json.Linq.JObject jo && (string?)jo["type"] == "text"
                        && !string.IsNullOrEmpty((string?)jo["text"]))
                    {
                        var clone = (Newtonsoft.Json.Linq.JObject)jo.DeepClone();
                        clone["cache_control"] = Newtonsoft.Json.Linq.JToken.FromObject(EphemeralCacheControl);
                        copy[i] = clone;
                        break;
                    }
                }
                target.content = copy;
            }
        }

        /// <summary>
        /// Turns an ordered route list into OpenRouter-native fallback routing. The request's
        /// <c>model</c> remains the primary and only routes after it are sent in the <c>models</c> array,
        /// which OpenRouter treats as its ordered fallback list. Repeating the primary in <c>models</c>
        /// makes OpenRouter retry the already-rate-limited route before it reaches a real backup.
        /// This replaces app-side "try model A, on failure re-query with model B" loops. Only applied for
        /// OpenRouter (the only provider that understands the parameter) and only when at least one
        /// distinct backup route exists.
        ///
        /// On every other provider — HuggingFace and a custom OpenAI-compatible endpoint — a caller's route
        /// list still selects the model (route 0 becomes the request's `model`), but the backup entries are
        /// simply not sent: a strict endpoint would reject the unknown parameter. So a Demiurge role
        /// configured with several routes runs on its PRIMARY route there, with no provider-side failover.
        /// </summary>
        internal static void ApplyModelFallback(ref HFWrapper.HFLLMInferenceRequest payload,
            RemoteLLMProviderConfiguration remoteProvider, IReadOnlyList<string>? modelRoutes)
        {
            if (remoteProvider.Provider != LLMProvider.OpenRouter || modelRoutes == null) return;
            var routes = modelRoutes
                .Select(m => (m ?? "").Trim())
                .Where(m => m.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string? primary = payload.model;
            int primaryIndex = routes.FindIndex(m => string.Equals(m, primary, StringComparison.OrdinalIgnoreCase));
            var fallbacks = primaryIndex < 0
                ? routes.Take(3).ToList()
                : routes.Skip(primaryIndex + 1).Concat(routes.Take(primaryIndex)).Take(3).ToList();
            if (fallbacks.Count > 0) payload.models = fallbacks;
        }

        /// <summary>
        /// Attaches the caller's pinned sampling parameters. Only values that were actually set are
        /// written, so an unpinned parameter stays absent from the request and the provider's default
        /// applies — a caller passing null produces the identical payload it did before.
        ///
        /// Local has no HTTP payload at all, and the OpenRouter-only extensions (top_k,
        /// repetition_penalty, min_p, top_a) are withheld from HuggingFace and custom OpenAI-compatible
        /// endpoints, matching the rule every other proprietary field here follows: a strict endpoint
        /// must never see a parameter it does not know.
        /// </summary>
        internal static void ApplySamplingParameters(
            ref HFWrapper.HFLLMInferenceRequest payload,
            RemoteLLMProviderConfiguration remoteProvider,
            ModelSamplingParameters? parameters)
        {
            if (parameters == null || parameters.IsEmpty) return;

            payload.temperature = parameters.Temperature;
            payload.top_p = parameters.TopP;
            payload.frequency_penalty = parameters.FrequencyPenalty;
            payload.presence_penalty = parameters.PresencePenalty;
            payload.seed = parameters.Seed;

            if (remoteProvider.Provider != LLMProvider.OpenRouter) return;
            payload.top_k = parameters.TopK;
            payload.repetition_penalty = parameters.RepetitionPenalty;
            payload.min_p = parameters.MinP;
            payload.top_a = parameters.TopA;
            // Route-level values are applied after the global OpenRouter configuration. An explicit
            // `default` service tier therefore resets a globally pinned flex/priority tier for this route.
            if (!string.IsNullOrWhiteSpace(parameters.ServiceTier))
                payload.service_tier = parameters.ServiceTier;

            // OpenRouter's `provider.only` is deliberately restrictive: once Klives selects one or
            // more model-aware provider tags, every unselected endpoint is excluded for this request.
            if (parameters.ProviderOnly is { Count: > 0 })
            {
                payload.provider = new HFWrapper.HFProviderRouting
                {
                    only = parameters.ProviderOnly.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                };
            }
        }

        /// <summary>
        /// Gives a textual-tool-protocol model an end-of-turn the gateway can actually act on.
        ///
        /// A model that emits calls as Gemma control tokens never produces the finish signal an
        /// OpenAI-compatible gateway watches for, so generation does not stop when the call is complete —
        /// it continues straight into a fabricated tool result and the turns after it, all the way to
        /// max_tokens. That is a multi-minute generation whose useful part was the first few hundred
        /// tokens, and whose tail is invented evidence the agent then acts on. Stopping at the protocol's
        /// own terminators ends the turn where the call ends.
        ///
        /// Applied only when the route speaks that protocol, so a native tool-calling request — which has
        /// a real finish_reason and may legitimately batch several calls in one turn — is untouched. Local
        /// has no HTTP payload at all.
        /// </summary>
        internal static void ApplyTextualToolProtocolStops(
            ref HFWrapper.HFLLMInferenceRequest payload,
            RemoteLLMProviderConfiguration remoteProvider,
            IEnumerable<HFWrapper.HFMessage>? structuredMessages)
        {
            if (remoteProvider.Provider == LLMProvider.Local) return;
            if (!GemmaToolCallCompatibility.SpeaksTextualToolProtocol(
                    payload.model, payload.models, structuredMessages))
                return;

            payload.stop = GemmaToolCallCompatibility.StopSequences.ToList();
        }

        private static void ApplyServiceTier(ref HFWrapper.HFLLMInferenceRequest payload, RemoteLLMProviderConfiguration remoteProvider)
        {
            if (remoteProvider.Provider == LLMProvider.OpenRouter
                && !string.IsNullOrWhiteSpace(remoteProvider.ServiceTier)
                && !string.Equals(remoteProvider.ServiceTier, "default", StringComparison.OrdinalIgnoreCase))
            {
                payload.service_tier = remoteProvider.ServiceTier;
            }
        }

        // Ask OpenRouter to report the REAL per-request cost back in the response usage object
        // (usage.cost, in credits == USD). This is the authoritative figure the Demiurge budget ledger
        // meters against — accurate for whatever model is actually in use, instead of a flat per-million
        // estimate that is wildly wrong for cheap/free models. It arrives in the same response (and the
        // final streamed usage chunk), so there's no separate round-trip. No-op for other providers.
        private static void ApplyUsageAccounting(ref HFWrapper.HFLLMInferenceRequest payload, RemoteLLMProviderConfiguration remoteProvider)
        {
            if (remoteProvider.Provider == LLMProvider.OpenRouter)
                payload.usage = new { include = true };
        }

        /// <summary>
        /// Enables OpenRouter's exact-token context compression as a final safety net. Demiurge first
        /// performs deterministic local compaction so its durable digest/recent-tail semantics are
        /// preserved; this plugin handles tokenizer variance or an irreducible request envelope that
        /// local character estimates cannot measure exactly. It is never sent to other providers.
        /// </summary>
        internal static void ApplyContextCompression(
            ref HFWrapper.HFLLMInferenceRequest payload,
            RemoteLLMProviderConfiguration remoteProvider,
            bool enabled)
        {
            if (!enabled || remoteProvider.Provider != LLMProvider.OpenRouter) return;
            payload.plugins = new List<HFWrapper.HFPlugin>
            {
                new() { id = "context-compression", enabled = true }
            };
        }

        /// <summary>True when the configured thinking type means "no reasoning at all".</summary>
        private bool ThinkingDisabled => string.Equals(thinkingType, "Off", StringComparison.OrdinalIgnoreCase);

        /// <summary>Suffix folded into the system prompt so Qwen-family models (and the local model)
        /// honour the thinking preference even on providers without a native reasoning switch. Only
        /// "Off" needs a directive (/no_think); the effort levels rely on the provider/model default.</summary>
        internal string ThinkingDirective => ThinkingDisabled ? NoThinkDirective : string.Empty;

        private const string NoThinkDirective = " /no_think";

        /// <summary>The messages with <see cref="ThinkingDirective"/> as <paramref name="level"/> needs it. The session's
        /// system prompt was given it by ThinkingType, which a caller's own level takes the place of: "high" with
        /// "/no_think" still in the prompt would ask for both.</summary>
        internal static List<HFWrapper.HFMessage> WithThinkingDirective(List<HFWrapper.HFMessage> messages, string level)
        {
            if (messages.Count == 0 || messages[0] is not { role: "system", content: string system }) return messages;
            string bare = system.EndsWith(NoThinkDirective, StringComparison.Ordinal) ? system[..^NoThinkDirective.Length] : system;
            string wanted = level == "off" ? bare + NoThinkDirective : bare;
            if (wanted == system) return messages;
            return new List<HFWrapper.HFMessage>(messages) { [0] = new HFWrapper.HFMessage { role = "system", content = wanted } };
        }

        // Canonical low→high ordering of the reasoning effort levels. Used to clamp a per-call
        // request against the user's configured ceiling (ThinkingType).
        private static readonly string[] ThinkingLevelOrder = { "off", "low", "medium", "high" };

        private static int ThinkingRank(string? level)
        {
            if (string.IsNullOrWhiteSpace(level)) return -1;
            for (int i = 0; i < ThinkingLevelOrder.Length; i++)
                if (string.Equals(ThinkingLevelOrder[i], level, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        /// <summary>Resolves the effective reasoning effort for a single call. The per-call
        /// <paramref name="requested"/> level is clamped so it never exceeds the user's configured
        /// ThinkingType (the ceiling); a null/unknown request falls back to the ceiling. This keeps the
        /// user's setting authoritative while letting the agent dial effort DOWN for cheap turns and UP
        /// (toward the ceiling) for hard ones. Returns a canonical lowercase level (off/low/medium/high).</summary>
        internal string ResolveThinkingLevel(string? requested) => ResolveThinkingLevel(requested, null);

        /// <summary>As <see cref="ResolveThinkingLevel(string?)"/>, with a lane's own ceiling in place of ThinkingType.</summary>
        internal string ResolveThinkingLevel(string? requested, string? ceilingOverride)
        {
            int ceiling = ThinkingRank(string.IsNullOrWhiteSpace(ceilingOverride) ? thinkingType : ceilingOverride);
            if (ceiling < 0) ceiling = ThinkingRank("Medium"); // defensive: unknown setting → Medium
            int want = ThinkingRank(requested);
            int effective = want < 0 ? ceiling : Math.Min(want, ceiling);
            return ThinkingLevelOrder[effective];
        }

        /// <summary>Maps the (clamped) thinking level to the provider's native reasoning control:
        /// OpenRouter's <c>reasoning</c> object, or — for callers that opted in — AIRouter's
        /// <c>reasoning_effort</c>. Other providers rely on <see cref="ThinkingDirective"/> already present
        /// in the system prompt. <paramref name="thinkingOverride"/> is the agent's per-call request
        /// (null = use the ceiling).
        ///
        /// AIRouter is opt-in because it never received a level before: every AIRouter call ran at the
        /// model's own default ("medium" for Qwen3.8). Turning the mapping on for everyone at once would
        /// silently change the reasoning of every fleet caller that happens to pass a level.</summary>
        private void ApplyThinkingPreference(ref HFWrapper.HFLLMInferenceRequest payload, RemoteLLMProviderConfiguration remoteProvider, string? thinkingOverride = null, bool honourThinkingOnAIRouter = false)
        {
            if (remoteProvider.Provider == LLMProvider.OpenAI)
            {
                payload.reasoning_effort = OpenAIReasoningEffort(payload.model ?? remoteProvider.Model,
                    ResolveThinkingLevel(thinkingOverride, remoteProvider.ThinkingCeiling),
                    hasTools: payload.tools is { Count: > 0 });
                return;
            }
            if (remoteProvider.Provider == LLMProvider.Anthropic)
            {
                // Read by KliveLLM.Anthropic.cs as the request's effort (off/low → low). Thinking itself is
                // chosen per model there.
                payload.reasoning_effort = ResolveThinkingLevel(thinkingOverride, remoteProvider.ThinkingCeiling);
                return;
            }
            if (remoteProvider.Provider == LLMProvider.AIRouter)
            {
                // A lane with its own reasoning ceiling has opted in, whatever the caller said.
                if (honourThinkingOnAIRouter || !string.IsNullOrWhiteSpace(remoteProvider.ThinkingCeiling))
                    payload.reasoning_effort = AIRouterReasoningEffort(payload.model ?? remoteProvider.Model,
                        ResolveThinkingLevel(thinkingOverride, remoteProvider.ThinkingCeiling));
                return;
            }
            if (remoteProvider.Provider != LLMProvider.OpenRouter) return;
            string effective = ResolveThinkingLevel(thinkingOverride, remoteProvider.ThinkingCeiling);
            payload.reasoning = string.Equals(effective, "off", StringComparison.OrdinalIgnoreCase)
                ? new { enabled = false }
                : new { effort = effective };
        }

        /// <summary>
        /// Translates a canonical thinking level (off/low/medium/high) into the value AIRouter accepts
        /// for <paramref name="model"/>. Qwen3.8 takes none/low/medium/xhigh and rejects "max" with a 400;
        /// DeepSeek-V4-Flash only takes high/xhigh and has no non-thinking mode, so every lower level
        /// becomes its floor. Null for a model whose vocabulary is unknown, so nothing is sent rather
        /// than a value the router would reject.
        /// </summary>
        internal static string? AIRouterReasoningEffort(string? model, string? level)
        {
            string id = (model ?? string.Empty).Trim().ToLowerInvariant();
            string canonical = (level ?? string.Empty).Trim().ToLowerInvariant();
            if (id.StartsWith("qwen", StringComparison.Ordinal))
                return canonical switch
                {
                    "off" => "none",
                    "low" => "low",
                    "medium" => "medium",
                    "high" => "xhigh",
                    _ => null,
                };
            if (id.StartsWith("deepseek", StringComparison.Ordinal))
                return canonical == "high" ? "xhigh" : "high";
            return null;
        }

        /// <summary>
        /// The <c>reasoning_effort</c> to send OpenAI for <paramref name="model"/>, or null to send none.
        /// Only OpenAI's reasoning families (gpt-5 and later, the o-series) take the field; older models
        /// reject it, so they get nothing. Over Chat Completions OpenAI calls functions only at effort
        /// "none" (its gpt-6-luna model page, Nov 2026), so a request that carries tools asks for "none"
        /// whatever the caller's level — otherwise every KliveAgent tool turn routed here would be
        /// refused. Without tools the canonical level maps straight across (off → none).
        /// </summary>
        internal static string? OpenAIReasoningEffort(string? model, string? level, bool hasTools)
        {
            string id = (model ?? string.Empty).Trim().ToLowerInvariant();
            int slash = id.LastIndexOf('/');
            if (slash >= 0) id = id[(slash + 1)..];
            bool reasoningFamily = id.StartsWith("o1", StringComparison.Ordinal) || id.StartsWith("o3", StringComparison.Ordinal)
                || id.StartsWith("o4", StringComparison.Ordinal)
                || (id.StartsWith("gpt-", StringComparison.Ordinal) && id.Length > 4 && char.IsDigit(id[4]) && id[4] >= '5');
            if (!reasoningFamily) return null;
            if (hasTools) return "none";
            return (level ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "off" => "none",
                "low" => "low",
                "medium" => "medium",
                "high" => "high",
                _ => null,
            };
        }

        /// <summary>
        /// OpenAI's current models refuse <c>max_tokens</c> in favour of <c>max_completion_tokens</c>.
        /// Every other provider keeps the field it has always been sent, byte for byte.
        /// </summary>
        internal static void ApplyOpenAIWireRules(ref HFWrapper.HFLLMInferenceRequest payload, RemoteLLMProviderConfiguration remoteProvider)
        {
            if (remoteProvider.Provider != LLMProvider.OpenAI || payload.max_tokens is not { } cap) return;
            payload.max_completion_tokens = cap;
            payload.max_tokens = null;
        }

        // Chooses the transport: when a token sink is supplied we stream (stream=true + SSE) so the UI
        // can show tokens as they generate; otherwise we use the buffered request with its retry policy.
        // If a streaming attempt fails (connect/headers/auth, or a drop before the reply finished), we
        // fall back to the buffered path so streaming never reduces reliability.
        internal async Task<HFWrapper.HFLLMInferenceResponse> SendInferencePayloadAsync(
            RemoteLLMProviderConfiguration remoteProvider,
            HFWrapper.HFLLMInferenceRequest payload,
            CancellationToken cancellationToken,
            Action<string>? onToken,
            Action<HFWrapper.HFToolCall>? onToolCallComplete = null,
            string? cachePrefixHint = null,
            AIRouterWorkClass? workClass = null,
            bool streamLongAnswer = false)
        {
            if (remoteProvider.Provider == LLMProvider.Anthropic)
                return await SendAnthropicPayloadAsync(remoteProvider, payload, cancellationToken, onToken, onToolCallComplete);
            if (onToken == null && streamLongAnswer && workClass == AIRouterWorkClass.Background
                && payload.max_tokens >= LongAnswerTokens && await SwitchedOnAsync(StreamLongAnswersSwitch + remoteProvider.RouterId))
                return await SendLongAnswerAsync(remoteProvider, payload, cancellationToken, onToolCallComplete, cachePrefixHint, workClass);
            if (onToken == null)
                return await SendPayloadWithRetryAsync(remoteProvider, payload, cancellationToken,
                    cachePrefixHint, workClass);

            try
            {
                return await SendStreamingPayloadAsync(remoteProvider, payload, onToken, cancellationToken,
                    onToolCallComplete, cachePrefixHint, workClass);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (KliveLLMStreamStalledException)
            {
                // The buffered fallback exists for streams that fail to START (connect, headers,
                // auth). A provider that went silent mid-request would hold a buffered retry for the
                // full HttpClient timeout as well; hand the stall to the caller's own retry instead.
                throw;
            }
            catch (RemoteLLMException ex) when (!ex.IsRetryable
                || (ex.Kind == RemoteLLMFailureKind.RateLimited && ex.RetryAfter > AIRouterMaxCoolOff))
            {
                throw;
            }
            catch (Exception ex)
            {
                try { await ServiceLog($"Streaming attempt failed ({ex.Message}); falling back to non-streaming."); } catch { }
                payload.stream = false;
                payload.stream_options = null;
                // The streaming lease is already released by its using-scope, and the prefix key is
                // identical because it comes from the same hint — so the fallback re-acquires against
                // the same conversation rather than reading as a new cold one.
                return await SendPayloadWithRetryAsync(remoteProvider, payload, cancellationToken,
                    cachePrefixHint, workClass, AIRouterSlotIntent.StreamFallback);
            }
        }

        private static void ApplyOpenRouterHeaders(HttpRequestMessage request)
        {
            request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/Klivess/Omnipotent");
            request.Headers.TryAddWithoutValidation("X-Title", "Omnipotent");
            // Ask for provider-selection/attempt metadata, and make the experiment unambiguous:
            // OpenRouter's whole-response cache is separate from provider prompt-prefix caching.
            request.Headers.TryAddWithoutValidation("X-OpenRouter-Metadata", "enabled");
            request.Headers.TryAddWithoutValidation("X-OpenRouter-Cache", "false");
        }

        private static string? ReadHeader(HttpResponseMessage response, string name)
            => response.Headers.TryGetValues(name, out var values)
                ? values.FirstOrDefault()
                : response.Content.Headers.TryGetValues(name, out values)
                    ? values.FirstOrDefault()
                    : null;

        // Streams an OpenAI-compatible chat completion: posts stream=true, reads the SSE body as it
        // arrives, invokes onToken per content delta, merges any tool_call deltas by index, and
        // synthesizes a normal HFLLMInferenceResponse so the rest of the pipeline is unchanged. A drop
        // after the provider's finish_reason returns the (complete) result; any other failure throws,
        // and the caller falls back to a buffered request rather than keep a cut-off reply.
        private async Task<HFWrapper.HFLLMInferenceResponse> SendStreamingPayloadAsync(
            RemoteLLMProviderConfiguration remoteProvider,
            HFWrapper.HFLLMInferenceRequest payload,
            Action<string> onToken,
            CancellationToken cancellationToken,
            Action<HFWrapper.HFToolCall>? onToolCallComplete = null,
            string? cachePrefixHint = null,
            AIRouterWorkClass? workClass = null,
            AIRouterSlotIntent intent = AIRouterSlotIntent.Turn,
            LongAnswerLimits? limits = null)
        {
            payload.stream = true;
            payload.stream_options = new { include_usage = true };
            ApplyOpenAIWireRules(ref payload, remoteProvider);
            string payloadJson = JsonConvert.SerializeObject(payload);
            var trace = CurrentTrace;
            if (trace is { CaptureContent: true }) trace.CapturedRequest = payloadJson;

            // A streamed generation occupies a parallel slot for its WHOLE duration, not just the
            // request/response round-trip, so the lease is method-scoped: it is released when the SSE
            // body ends. Non-flat-fee providers get null and pass straight through.
            using AIRouterFairUseLease? fairUse = await AcquireFairUseAsync(remoteProvider, payload,
                cancellationToken, cachePrefixHint, workClass, intent);
            using var routerGate = await EnterRouterGateAsync(remoteProvider, trace, cancellationToken);
            long attemptQueueMs = fairUse?.QueueDurationMs ?? 0;
            trace?.AddQueue(attemptQueueMs);
            trace?.NoteParked(fairUse?.ParkedMs);
            trace?.SetState(Telemetry.LlmCallState.AwaitingProvider);
            var providerStopwatch = System.Diagnostics.Stopwatch.StartNew();
            // Only an observing caller or a long answer (see SendLongAnswerAsync) has an idle bound; everyone
            // else keeps the historical unbounded read. The pulse is legitimate only because every wait it covers is bounded:
            // headers by the HttpClient timeout, each silent read by the idle limit.
            TimeSpan? idleLimit = CurrentActivityScope?.StreamIdleTimeout ?? limits?.Silence;
            using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (limits != null) ceiling.CancelAfter(limits.Ceiling);
            string providerName = remoteProvider.DisplayName;
            using var pulse = StartActivityPulse(KliveLLMActivityKind.AwaitingProvider,
                () => $"waiting for {providerName} to start answering");

            using var request = new HttpRequestMessage(HttpMethod.Post, remoteProvider.ChatCompletionsEndpoint)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", remoteProvider.ApiKey);
            if (remoteProvider.Provider == LLMProvider.OpenRouter)
                ApplyOpenRouterHeaders(request);

            HttpResponseMessage sent;
            try
            {
                sent = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                trace?.NoteAttempt(Telemetry.LlmOutcome.Of(ex), null, attemptQueueMs, providerStopwatch.ElapsedMilliseconds);
                // Left as it is, a failure to connect lets a long answer go on to the buffered path. A provider that took
                // the request and kept it for minutes may be writing the answer: that one is not sent again from here.
                if (limits == null || (ex is not OperationCanceledException && providerStopwatch.Elapsed < limits.QuickFailure)) throw;
                throw new RemoteLLMException(ex is OperationCanceledException ? RemoteLLMFailureKind.Timeout : RemoteLLMFailureKind.Network,
                    $"{remoteProvider.DisplayName} did not start answering: {ex.Message}", remoteProvider.DisplayName,
                    payload.model ?? remoteProvider.Model, requestedMaxTokens: payload.max_tokens, innerException: ex);
            }
            using var response = sent;
            if (!response.IsSuccessStatusCode)
            {
                string body;
                using (var bodyLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    if (limits != null) bodyLimit.CancelAfter(limits.Silence);
                    try { body = await response.Content.ReadAsStringAsync(bodyLimit.Token); }
                    catch (Exception) when (limits != null && !cancellationToken.IsCancellationRequested) { body = ""; } // the status says enough
                }
                trace?.NoteAttempt(Telemetry.LlmOutcome.OfStatus(response.StatusCode, body), (int)response.StatusCode,
                    attemptQueueMs, providerStopwatch.ElapsedMilliseconds, GetProviderRetryAfter(response));
                // The caller falls back to the buffered path on any streaming failure. If this was a
                // fair-use rejection, hold the shared queue first so that fallback waits out the
                // cool-off instead of immediately reproducing the same 429.
                if (remoteProvider.Provider == LLMProvider.AIRouter
                    && ((int)response.StatusCode == 429 || IsUpstreamRateLimitBody(body)))
                {
                    var coolOff = ResolveAIRouterCoolOff(GetProviderRetryAfter(response));
                    FairUse.Penalize(coolOff);
                    if (coolOff > AIRouterMaxCoolOff)
                        throw new RemoteLLMException(RemoteLLMFailureKind.RateLimited,
                            $"AIRouter requested a {coolOff.TotalSeconds:0}s pause.", remoteProvider.DisplayName,
                            payload.model, response.StatusCode, retryAfter: coolOff);
                }
                var failureKind = ClassifyRemoteFailure(response.StatusCode, body);
                if (limits != null || failureKind is RemoteLLMFailureKind.Authentication or RemoteLLMFailureKind.ModelUnavailable)
                    throw new RemoteLLMException(failureKind,
                        $"{remoteProvider.DisplayName} streaming request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}). Body: {body}",
                        remoteProvider.DisplayName, payload.model ?? remoteProvider.Model,
                        response.StatusCode, payload.max_tokens, limits == null ? null : ParseAffordableMaxTokens(body), GetProviderRetryAfter(response));
                throw new HttpRequestException(
                    $"{remoteProvider.DisplayName} streaming request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}). Body: {body}");
            }

            var contentSb = new StringBuilder();
            var toolCallsByIndex = new SortedDictionary<int, HFWrapper.HFToolCall>();
            var argsByIndex = new Dictionary<int, StringBuilder>();
            HFWrapper.HFLLMInferenceResponse.UsageDetails usage = null;
            string finishReason = null;
            bool sawDone = false;
            string streamError = null;
            Exception streamDrop = null;
            bool sawData = false;
            StringBuilder plainReply = null; // a long answer from a router that ignored stream=true: one ordinary JSON reply
            // The generation id and the model that actually served the request (which may be an
            // OpenRouter fallback, not the one we asked for). Callers meter cost and pin routes on
            // these, so a streamed response must report them exactly as the buffered path does.
            string generationId = null;
            string servedModel = null;
            HFWrapper.OpenRouterMetadata openRouterMetadata = null;

            // #9 Speculative dispatch: notify the caller the moment a tool_call's arguments are fully
            // streamed so it can start executing that tool while the model is still generating later
            // tool_calls. An index is COMPLETE once a higher index begins streaming (OpenAI emits
            // tool_calls in index order); at stream end every remaining index is complete.
            var firedToolCalls = new HashSet<int>();
            void FireCompletedToolCalls(bool all)
            {
                if (onToolCallComplete == null || toolCallsByIndex.Count == 0) return;
                int maxIdx = toolCallsByIndex.Keys.Max();
                foreach (var kv in toolCallsByIndex)
                {
                    int idx = kv.Key;
                    if (!all && idx >= maxIdx) continue;          // the highest index may still be streaming
                    if (!firedToolCalls.Add(idx)) continue;       // already fired
                    var tc = kv.Value;
                    if (string.IsNullOrEmpty(tc.id) || string.IsNullOrEmpty(tc.function?.name)) { firedToolCalls.Remove(idx); continue; }
                    tc.function.arguments = argsByIndex[idx].ToString();
                    try { onToolCallComplete(tc); } catch { }
                }
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ceiling.Token);
                if (idleLimit is { } firstLimit) idle.CancelAfter(firstLimit);
                long reasoningChars = 0;

                string line;
                while (true)
                {
                    try
                    {
                        line = await reader.ReadLineAsync(idle.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && idleLimit.HasValue)
                    {
                        if (limits != null && finishReason != null) break; // the answer is whole; only the end of the stream is missing
                        trace?.NoteAttempt(Telemetry.LlmOutcome.Stalled, (int)response.StatusCode, attemptQueueMs, providerStopwatch.ElapsedMilliseconds);
                        // The timeout this was on the buffered path: nobody has seen any of the answer, so a lane's
                        // fallback router may still take the call.
                        if (limits != null)
                            throw new RemoteLLMException(RemoteLLMFailureKind.Timeout, ceiling.IsCancellationRequested
                                    ? $"{remoteProvider.DisplayName} was still answering after {limits.Ceiling.TotalMinutes:0.#} minutes."
                                    : $"{remoteProvider.DisplayName} stopped sending data for {idleLimit.Value.TotalSeconds:0}s.",
                                remoteProvider.DisplayName, payload.model ?? remoteProvider.Model, requestedMaxTokens: payload.max_tokens);
                        throw new KliveLLMStreamStalledException(idleLimit.Value,
                            contentSb.Length > 0 || toolCallsByIndex.Count > 0);
                    }
                    if (line == null) break;
                    // Any line — data, keep-alive comment or blank separator — proves the connection
                    // is alive, so each one restarts the silence clock.
                    if (idleLimit is { } limit && (limits == null || finishReason == null)) idle.CancelAfter(limit);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (line.Length == 0) continue;
                    if (limits != null && !sawData && (plainReply != null || line.TrimStart().StartsWith('{')))
                    {
                        (plainReply ??= new StringBuilder()).Append(line).Append('\n');
                        continue;
                    }
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    sawData = true;

                    var data = line.Substring(5).Trim();
                    if (data == "[DONE]") { sawDone = true; break; }

                    HFWrapper.HFLLMStreamChunk chunk;
                    try { chunk = JsonConvert.DeserializeObject<HFWrapper.HFLLMStreamChunk>(data); }
                    catch { continue; } // skip keep-alive/comment lines and malformed fragments

                    if (chunk == null) continue;
                    if (chunk.usage != null) usage = chunk.usage;
                    if (!string.IsNullOrEmpty(chunk.id)) generationId = chunk.id;
                    if (!string.IsNullOrEmpty(chunk.model)) servedModel = chunk.model;
                    if (chunk.openrouter_metadata != null) openRouterMetadata = chunk.openrouter_metadata;

                    var choice = chunk.choices != null && chunk.choices.Count > 0 ? chunk.choices[0] : null;
                    streamError = DescribeReplyError(chunk.error, choice?.finish_reason);
                    if (streamError != null) break;
                    if (choice == null) continue;
                    if (!string.IsNullOrEmpty(choice.finish_reason)) finishReason = choice.finish_reason;
                    if (limits != null && finishReason != null) idle.CancelAfter(limits.AfterFinish);

                    var delta = choice.delta;
                    if (delta == null) continue;

                    // Reasoning never reaches the visible answer, but it is the provider working. A
                    // long think used to read as total silence to anyone watching only content.
                    string? reasoning = delta.ReasoningText;
                    if (!string.IsNullOrEmpty(reasoning) || !string.IsNullOrEmpty(delta.content) || delta.tool_calls != null) fairUse?.PrefillIsOver();
                    if (!string.IsNullOrEmpty(reasoning))
                    {
                        reasoningChars += reasoning.Length;
                        pulse?.Set(KliveLLMActivityKind.Reasoning,
                            () => $"reasoning ({Interlocked.Read(ref reasoningChars):N0} chars so far)");
                        if (trace != null) { trace.NoteFirstToken(); trace.SetState(Telemetry.LlmCallState.Reasoning); trace.NoteStreamed(reasoning.Length); }
                    }

                    if (!string.IsNullOrEmpty(delta.content))
                    {
                        contentSb.Append(delta.content);
                        try { onToken(delta.content); } catch { }
                        pulse?.Set(KliveLLMActivityKind.Streaming, () => "writing the reply");
                        if (trace != null) { trace.NoteFirstToken(); trace.SetState(Telemetry.LlmCallState.Streaming); trace.NoteStreamed(delta.content.Length); }
                    }

                    if (delta.tool_calls != null)
                    {
                        pulse?.Set(KliveLLMActivityKind.Streaming, () => "writing tool calls");
                        if (trace != null) { trace.NoteFirstToken(); trace.SetState(Telemetry.LlmCallState.Streaming); }
                        foreach (var tcd in delta.tool_calls)
                        {
                            if (!toolCallsByIndex.TryGetValue(tcd.index, out var tc))
                            {
                                tc = new HFWrapper.HFToolCall { function = new HFWrapper.HFFunctionCall() };
                                toolCallsByIndex[tcd.index] = tc;
                                argsByIndex[tcd.index] = new StringBuilder();
                            }
                            if (!string.IsNullOrEmpty(tcd.id)) tc.id = tcd.id;
                            if (!string.IsNullOrEmpty(tcd.type)) tc.type = tcd.type;
                            if (tcd.function != null)
                            {
                                if (!string.IsNullOrEmpty(tcd.function.name)) tc.function.name = tcd.function.name;
                                if (tcd.function.arguments != null) argsByIndex[tcd.index].Append(tcd.function.arguments);
                            }
                        }
                    }

                    // A tool_call becomes dispatchable as soon as a later index starts streaming.
                    FireCompletedToolCalls(all: false);
                }

                // Read as the buffered path reads it. Half a reply does not parse, and is a dropped stream below.
                if (plainReply != null && JsonConvert.DeserializeObject<HFWrapper.HFLLMInferenceResponse>(plainReply.ToString()) is { } whole)
                {
                    sawDone = true;
                    (generationId, servedModel, usage, openRouterMetadata) = (whole.id, whole.model, whole.usage, whole.openrouter_metadata);
                    var choice = whole.choices?.FirstOrDefault();
                    finishReason = choice?.finish_reason;
                    if (DescribeReplyError(null, finishReason) != null)
                    {
                        var body = JObject.Parse(plainReply.ToString());
                        streamError = DescribeReplyError(body.SelectToken("choices[0].error") ?? body["error"], finishReason);
                    }
                    contentSb.Append(HFWrapper.ContentToText(choice?.message?.content));
                    foreach (var call in choice?.message?.tool_calls?.Where(c => c?.function != null) ?? Enumerable.Empty<HFWrapper.HFToolCall>())
                    {
                        argsByIndex[toolCallsByIndex.Count] = new StringBuilder(call.function.arguments);
                        toolCallsByIndex[toolCallsByIndex.Count] = call;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not (KliveLLMStreamStalledException or RemoteLLMException)
                && (limits != null || contentSb.Length > 0 || toolCallsByIndex.Count > 0))
            {
                // Mid-stream drop after output had started (in a long answer, after the headers); judged below.
                streamDrop = ex;
            }

            // Once the provider has sent its finish_reason (or [DONE]) the reply is whole and at most the
            // trailing usage chunk was lost. Before that the text is cut off and the last tool call's
            // arguments may be half-written, so it must neither be run nor stored as a finished turn:
            // fail the attempt as a network error, which the caller retries as a fresh request. A gateway
            // whose upstream died often closes the body normally, so a plain end of stream counts too, and
            // OpenRouter says so in the stream itself, with an error and finish_reason "error".
            if (streamError != null || (finishReason == null && !sawDone))
            {
                var kind = streamError != null ? RemoteLLMFailureKind.ProviderUnavailable : RemoteLLMFailureKind.Network;
                trace?.NoteAttempt(Telemetry.LlmOutcome.Of(kind), (int)response.StatusCode, attemptQueueMs, providerStopwatch.ElapsedMilliseconds);
                throw new RemoteLLMException(kind,
                    streamError != null
                        ? $"{remoteProvider.DisplayName} failed mid-stream: {streamError}"
                        : $"{remoteProvider.DisplayName} stream dropped before the reply finished ({streamDrop?.Message ?? "the body ended early"}).",
                    remoteProvider.DisplayName, payload.model ?? remoteProvider.Model,
                    requestedMaxTokens: payload.max_tokens, innerException: streamDrop);
            }

            // A stream that ended in good order without ever holding an answer is the buffered path's empty completion.
            if (limits != null && finishReason == null && contentSb.Length == 0 && toolCallsByIndex.Count == 0)
            {
                trace?.NoteAttempt(Telemetry.LlmOutcome.Empty, (int)response.StatusCode, attemptQueueMs, providerStopwatch.ElapsedMilliseconds);
                throw new RemoteLLMException(RemoteLLMFailureKind.EmptyResponse, $"{remoteProvider.DisplayName} returned an empty completion payload.",
                    remoteProvider.DisplayName, payload.model ?? remoteProvider.Model, requestedMaxTokens: payload.max_tokens);
            }

            // Stream finished — every remaining tool_call is now complete.
            FireCompletedToolCalls(all: true);

            List<HFWrapper.HFToolCall> toolCalls = null;
            if (toolCallsByIndex.Count > 0)
            {
                toolCalls = new List<HFWrapper.HFToolCall>();
                foreach (var kv in toolCallsByIndex)
                {
                    kv.Value.function.arguments = argsByIndex[kv.Key].ToString();
                    toolCalls.Add(kv.Value);
                }
            }

            // The final SSE chunk carries usage; reconcile the reservation before returning.
            ReportFairUseUsage(remoteProvider.Provider, fairUse, usage);
            providerStopwatch.Stop();
            trace?.NoteAttempt(Telemetry.LlmOutcome.Ok, (int)response.StatusCode, attemptQueueMs, providerStopwatch.ElapsedMilliseconds);
            if (trace is { CaptureContent: true })
                trace.CapturedResponse = JsonConvert.SerializeObject(new { content = contentSb.ToString(), tool_calls = toolCalls, finish_reason = finishReason, usage },
                    new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

            return new HFWrapper.HFLLMInferenceResponse
            {
                id = generationId,
                model = servedModel,
                openrouter_metadata = openRouterMetadata,
                response_cache_status = ReadHeader(response, "X-OpenRouter-Cache-Status"),
                queue_duration_ms = fairUse?.QueueDurationMs ?? 0,
                provider_duration_ms = providerStopwatch.ElapsedMilliseconds,
                latency_breakdown_available = true,
                request_bytes = Encoding.UTF8.GetByteCount(payloadJson),
                choices = new List<HFWrapper.HFLLMInferenceResponse.Choice>
                {
                    new HFWrapper.HFLLMInferenceResponse.Choice
                    {
                        index = 0,
                        finish_reason = finishReason,
                        message = new HFWrapper.HFMessage
                        {
                            role = "assistant",
                            content = contentSb.ToString(),
                            tool_calls = toolCalls
                        }
                    }
                },
                usage = usage
            };
        }

        internal async Task<HFWrapper.HFLLMInferenceResponse> SendPayloadWithRetryAsync(
            RemoteLLMProviderConfiguration remoteProvider,
            HFWrapper.HFLLMInferenceRequest payload,
            CancellationToken cancellationToken = default,
            string? cachePrefixHint = null,
            AIRouterWorkClass? workClass = null,
            AIRouterSlotIntent firstAttemptIntent = AIRouterSlotIntent.Turn)
        {
            // The router test, the talk warm-up and the buffered path all land here: an Anthropic router
            // speaks the Messages API, not this OpenAI-shaped exchange.
            if (remoteProvider.Provider == LLMProvider.Anthropic)
                return await SendAnthropicPayloadAsync(remoteProvider, payload, cancellationToken);
            // Serialize once; HttpRequestMessage/StringContent can only be sent once, so build a
            // fresh request per attempt from this cached body.
            ApplyOpenAIWireRules(ref payload, remoteProvider);
            string payloadJson = JsonConvert.SerializeObject(payload);
            var trace = CurrentTrace;
            if (trace is { CaptureContent: true }) trace.CapturedRequest = payloadJson;

            Exception lastError = null;
            bool affordableTokenRetryUsed = false;
            long totalQueueDurationMs = 0;
            long totalProviderDurationMs = 0;
            int maxAttempts = RemoteInferenceMaxAttempts; // raised to RateLimitMaxAttempts if we hit a rate-limit
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                HttpResponseMessage response;
                string responseContent;
                string? responseCacheStatus = null;
                TimeSpan? coolOffSet = null; // the shared AIRouter pause, once this attempt has set it
                // Every ATTEMPT is another request against the per-minute windows, so admission is
                // re-acquired per attempt rather than once per call. The lease holds the parallel slot
                // only for the HTTP exchange; its window entry outlives disposal for the full minute.
                AIRouterFairUseLease? fairUse = null;
                IDisposable? routerGate = null;
                long attemptQueueMs = 0;
                System.Diagnostics.Stopwatch? providerStopwatch = null;
                try
                {
                    // A retry is another request against the windows, but it is NOT another turn: it
                    // must not consume the allowance that keeps a genuine tool loop holding its slot.
                    fairUse = await AcquireFairUseAsync(remoteProvider, payload, cancellationToken,
                        cachePrefixHint, workClass,
                        attempt > 1 ? AIRouterSlotIntent.Retry : firstAttemptIntent);
                    routerGate = await EnterRouterGateAsync(remoteProvider, trace, cancellationToken);
                    attemptQueueMs = fairUse?.QueueDurationMs ?? 0;
                    fairUse?.AnswerIsBuffered();
                    totalQueueDurationMs += attemptQueueMs;
                    trace?.AddQueue(attemptQueueMs);
                    trace?.NoteParked(fairUse?.ParkedMs);
                    trace?.SetState(Telemetry.LlmCallState.AwaitingProvider);
                    using var request = new HttpRequestMessage(HttpMethod.Post, remoteProvider.ChatCompletionsEndpoint)
                    {
                        Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                    };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", remoteProvider.ApiKey);

                    if (remoteProvider.Provider == LLMProvider.OpenRouter)
                        ApplyOpenRouterHeaders(request);

                    providerStopwatch = System.Diagnostics.Stopwatch.StartNew();
                    // A buffered call shows nothing until the whole completion is back. The
                    // exchange is bounded by the HttpClient timeout, so pulsing it is honest.
                    string bufferedProvider = remoteProvider.DisplayName;
                    int bufferedAttempt = attempt;
                    using (StartActivityPulse(KliveLLMActivityKind.AwaitingProvider,
                        () => $"waiting for {bufferedProvider}'s complete reply (attempt {bufferedAttempt})"))
                    {
                        response = await client.SendAsync(request, cancellationToken);
                        responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
                    }
                    responseCacheStatus = ReadHeader(response, "X-OpenRouter-Cache-Status");
                    // The pause is set while this call still holds its slot. Handing the slot back dispatches the next
                    // caller at once, and set after that, the pause let one more request leave to be refused as well.
                    if (remoteProvider.Provider == LLMProvider.AIRouter && !response.IsSuccessStatusCode
                        && ((int)response.StatusCode == 429 || IsUpstreamRateLimitBody(responseContent))
                        && await SwitchedOnAsync(PauseBeforeReleaseSwitch))
                    {
                        coolOffSet = ResolveAIRouterCoolOff(GetProviderRetryAfter(response));
                        FairUse.Penalize(coolOffSet.Value);
                    }
                }
                // A deliberate cancellation (manual Stop / stall watchdog) surfaces as an
                // OperationCanceledException tied to our token — it is NOT a transient blip, so
                // propagate it immediately instead of burning retries on a run we're killing.
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not RemoteLLMException && IsTransientNetworkError(ex))
                {
                    // Connection reset / timeout / DNS blip — retry with backoff.
                    var kind = ex is TaskCanceledException
                        ? RemoteLLMFailureKind.Timeout
                        : RemoteLLMFailureKind.Network;
                    trace?.NoteAttempt(Telemetry.LlmOutcome.Of(kind), null, attemptQueueMs, providerStopwatch?.ElapsedMilliseconds ?? 0);
                    var remoteEx = new RemoteLLMException(
                        kind,
                        $"{remoteProvider.DisplayName} network request failed: {ex.Message}",
                        remoteProvider.DisplayName,
                        payload.model ?? remoteProvider.Model,
                        requestedMaxTokens: payload.max_tokens,
                        innerException: ex);
                    lastError = remoteEx;
                    if (attempt >= RemoteInferenceMaxAttempts) throw remoteEx;
                    try { await ServiceLog($"Remote LLM network error (attempt {attempt}/{RemoteInferenceMaxAttempts}): {ex.Message}. Retrying."); } catch { }
                    await DelayBeforeRetryAsync(attempt, null, cancellationToken);
                    continue;
                }
                finally
                {
                    if (providerStopwatch != null)
                    {
                        providerStopwatch.Stop();
                        totalProviderDurationMs += providerStopwatch.ElapsedMilliseconds;
                    }
                    // The HTTP exchange is over (body fully read, or it failed) — hand the parallel
                    // slot back immediately so a queued caller can use it while we parse. The window
                    // entry survives disposal, so the per-minute limits still count this request.
                    fairUse?.Dispose();
                    routerGate?.Dispose();
                }

                using (response)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        int status = (int)response.StatusCode;
                        trace?.NoteAttempt(Telemetry.LlmOutcome.OfStatus(response.StatusCode, responseContent), status,
                            attemptQueueMs, providerStopwatch?.ElapsedMilliseconds ?? 0, GetProviderRetryAfter(response));
                        // OpenRouter often surfaces an UPSTREAM rate-limit / anti-abuse block as a top-level
                        // 400 whose body carries the real code (a 429 "temporarily rate-limited upstream", or
                        // Xiaomi/MiMo's 441 "risk_control" for high-frequency requests). A naive status check
                        // treats that 400 as a permanent client error and fails the whole wake; in reality it's
                        // transient and clears after a cool-off, so we retry it with a longer, gentler backoff.
                        bool rateLimited = status == 429 || IsUpstreamRateLimitBody(responseContent);
                        bool transient = status == 408 || status >= 500 || rateLimited;
                        if (rateLimited) maxAttempts = Math.Max(maxAttempts, RateLimitMaxAttempts);

                        // Hold the shared queue after any AIRouter rate limit. Short pauses can be
                        // retried in this wake; longer restrictions are passed to the scheduler with
                        // the original retry time. Public per-minute limits do not bound every 429.
                        if (rateLimited && remoteProvider.Provider == LLMProvider.AIRouter)
                        {
                            var coolOff = coolOffSet ?? ResolveAIRouterCoolOff(GetProviderRetryAfter(response));
                            if (coolOffSet == null) FairUse.Penalize(coolOff);
                            maxAttempts = Math.Max(maxAttempts, AIRouterRateLimitMaxAttempts);
                            if (attempt < maxAttempts && coolOff <= AIRouterMaxCoolOff)
                            {
                                try
                                {
                                    // The window state is the diagnostic that matters here: it says
                                    // whether our own admission control drifted, or whether something
                                    // outside this process is spending the same key.
                                    var window = FairUse.Describe();
                                    await ServiceLog($"AIRouter fair-use limit reached (attempt {attempt}/{maxAttempts}); " +
                                        $"queue held for {coolOff.TotalSeconds:0.#}s, then retrying in-wake. " +
                                        $"Our window: {window.RequestsInWindow}/{window.RequestCeiling} requests, " +
                                        $"{window.TokensInWindow:N0}/{window.TokenCeiling:N0} tokens, {window.InFlight} in flight.");
                                }
                                catch { }
                                continue;
                            }
                        }

                        // OpenRouter's 402 response includes the maximum completion length the current
                        // account can fund. A missing max_tokens lets a model default to a very large
                        // value (often 65,536), so retry exactly once with a 10% safety margin. This is
                        // an adaptation of the rejected request, not a generic retry: the same 402 can
                        // never loop, and other providers retain fail-fast 402 behaviour.
                        int? affordableMaxTokens = ParseAffordableMaxTokens(responseContent);
                        int? affordableRetryMax = remoteProvider.Provider == LLMProvider.OpenRouter && !affordableTokenRetryUsed
                            ? CalculateAffordableRetryMaxTokens(responseContent, payload.max_tokens)
                            : null;
                        if (affordableRetryMax.HasValue)
                        {
                            affordableTokenRetryUsed = true;
                            payload.max_tokens = affordableRetryMax.Value;
                            payloadJson = JsonConvert.SerializeObject(payload);
                            maxAttempts = Math.Max(maxAttempts, attempt + 1); // preserve the one adaptive retry even if ordinary attempts were consumed
                            try
                            {
                                await ServiceLog(
                                    $"OpenRouter could not fund the requested completion size; retrying once with max_tokens={affordableRetryMax.Value} " +
                                    $"(provider affordability {affordableMaxTokens}).");
                            }
                            catch { }
                            continue;
                        }

                        var retryAfter = GetProviderRetryAfter(response);
                        var httpEx = new RemoteLLMException(
                            ClassifyRemoteFailure(response.StatusCode, responseContent),
                            $"{remoteProvider.DisplayName} request failed with status {status} ({response.ReasonPhrase}). Body: {responseContent}",
                            remoteProvider.DisplayName,
                            payload.model ?? remoteProvider.Model,
                            response.StatusCode,
                            payload.max_tokens,
                            affordableMaxTokens,
                            retryAfter);

                        // A long Retry-After is the provider telling us this wake cannot recover yet.
                        // Do not send another full native-fallback chain before that window expires; the
                        // Steward circuit will defer the next wake using the unbounded provider hint.
                        bool retryFitsThisWake = !rateLimited || !retryAfter.HasValue
                            || retryAfter.Value <= TimeSpan.FromMilliseconds(RateLimitMaxDelayMs);
                        if (transient && retryFitsThisWake && attempt < maxAttempts)
                        {
                            lastError = httpEx;
                            try { await ServiceLog($"Remote LLM {(rateLimited ? "rate-limit" : "transient")} {status} (attempt {attempt}/{maxAttempts}). Retrying."); } catch { }
                            await DelayBeforeRetryAsync(attempt, response, cancellationToken, rateLimited);
                            continue;
                        }
                        throw httpEx; // non-transient (4xx) or out of attempts
                    }

                    var hfResponse = JsonConvert.DeserializeObject<HFWrapper.HFLLMInferenceResponse>(responseContent);

                    if (hfResponse?.choices == null || hfResponse.choices.Count == 0)
                    {
                        trace?.NoteAttempt(Telemetry.LlmOutcome.Empty, (int)response.StatusCode, attemptQueueMs, providerStopwatch?.ElapsedMilliseconds ?? 0);
                        var emptyEx = new RemoteLLMException(
                            RemoteLLMFailureKind.EmptyResponse,
                            $"{remoteProvider.DisplayName} returned an empty completion payload.",
                            remoteProvider.DisplayName,
                            payload.model ?? remoteProvider.Model,
                            requestedMaxTokens: payload.max_tokens);
                        if (attempt < RemoteInferenceMaxAttempts)
                        {
                            lastError = emptyEx;
                            await DelayBeforeRetryAsync(attempt, null, cancellationToken);
                            continue;
                        }
                        throw emptyEx;
                    }

                    // The buffered form of a mid-reply upstream failure: a 200 whose text or tool call is cut off.
                    string? replyError = DescribeReplyError(null, hfResponse.choices[0]?.finish_reason);
                    if (replyError != null)
                    {
                        trace?.NoteAttempt(Telemetry.LlmOutcome.Unavailable, (int)response.StatusCode, attemptQueueMs, providerStopwatch?.ElapsedMilliseconds ?? 0);
                        var body = JObject.Parse(responseContent);
                        replyError = DescribeReplyError(body.SelectToken("choices[0].error") ?? body["error"], "error");
                        var cutOffEx = new RemoteLLMException(
                            RemoteLLMFailureKind.ProviderUnavailable,
                            $"{remoteProvider.DisplayName} failed mid-reply: {replyError}",
                            remoteProvider.DisplayName,
                            payload.model ?? remoteProvider.Model,
                            requestedMaxTokens: payload.max_tokens);
                        if (attempt < RemoteInferenceMaxAttempts)
                        {
                            lastError = cutOffEx;
                            await DelayBeforeRetryAsync(attempt, null, cancellationToken);
                            continue;
                        }
                        throw cutOffEx;
                    }

                    // Swap our pessimistic reservation for what the router actually counted, releasing
                    // the difference to the callers queued behind us.
                    hfResponse.request_provider = remoteProvider.Provider.ToString();
                    hfResponse.response_cache_status = responseCacheStatus;
                    hfResponse.queue_duration_ms = totalQueueDurationMs;
                    hfResponse.provider_duration_ms = totalProviderDurationMs;
                    hfResponse.latency_breakdown_available = true;
                    hfResponse.request_bytes = Encoding.UTF8.GetByteCount(payloadJson);
                    ReportFairUseUsage(remoteProvider.Provider, fairUse, hfResponse.usage);
                    trace?.NoteAttempt(Telemetry.LlmOutcome.Ok, (int)response.StatusCode, attemptQueueMs, providerStopwatch?.ElapsedMilliseconds ?? 0);
                    if (trace is { CaptureContent: true }) trace.CapturedResponse = responseContent;
                    return hfResponse;
                }
            }

            throw lastError ?? new InvalidOperationException("Remote inference failed for an unknown reason.");
        }

        /// <summary>
        /// Extracts OpenRouter's affordable completion-token limit. The top-level structured error
        /// message is authoritative; named numeric fields and nested messages support compatible
        /// provider shapes, and raw-text matching is the final fallback.
        /// </summary>
        internal static int? ParseAffordableMaxTokens(string? responseContent)
        {
            if (string.IsNullOrWhiteSpace(responseContent)) return null;

            try
            {
                var root = JToken.Parse(responseContent);
                var error = (root as JObject)?["error"] ?? root;

                // Prefer a direct structured field when a provider exposes one.
                if (error is JObject errorObject)
                {
                    foreach (var property in errorObject.Properties())
                    {
                        if (IsAffordableTokenProperty(property.Name) && TryPositiveInt(property.Value, out int structured))
                            return structured;
                    }

                    // OpenRouter's current contract carries the value in error.message.
                    if (TryParseAffordableTokenText(errorObject["message"]?.ToString(), out int fromMainMessage))
                        return fromMainMessage;
                }

                // Be liberal for routed-provider metadata without allowing a requested max_tokens
                // field to masquerade as an affordable limit.
                var descendants = root is JContainer container
                    ? container.Descendants().ToList()
                    : new List<JToken>();
                foreach (var property in descendants.OfType<JProperty>())
                {
                    if (IsAffordableTokenProperty(property.Name) && TryPositiveInt(property.Value, out int structured))
                        return structured;
                }
                foreach (var value in descendants.OfType<JValue>().Where(v => v.Type == JTokenType.String))
                {
                    if (TryParseAffordableTokenText(value.ToString(), out int nestedMessage))
                        return nestedMessage;
                }
            }
            catch (JsonException)
            {
                // Some OpenAI-compatible providers return plain text rather than JSON.
            }

            return TryParseAffordableTokenText(responseContent, out int raw) ? raw : null;
        }

        /// <summary>Returns the sole safe 402 retry size, or null when downshifting cannot help.</summary>
        internal static int? CalculateAffordableRetryMaxTokens(string? responseContent, int? requestedMaxTokens) =>
            AffordableRetryMaxTokens(ParseAffordableMaxTokens(responseContent), requestedMaxTokens);

        private static int? AffordableRetryMaxTokens(int? affordable, int? requestedMaxTokens)
        {
            if (!affordable.HasValue) return null;

            long withSafetyMargin = (long)Math.Floor(affordable.Value * AffordableTokenSafetyFraction);
            if (withSafetyMargin < 1) return null;

            if (requestedMaxTokens.HasValue)
            {
                withSafetyMargin = Math.Min(withSafetyMargin, requestedMaxTokens.Value);
                // A retry must actually reduce the rejected request. If the provider says it can
                // afford at least the caller's explicit cap, this 402 has a different root cause.
                if (withSafetyMargin >= requestedMaxTokens.Value) return null;
            }

            return (int)Math.Min(withSafetyMargin, int.MaxValue);
        }

        private static bool IsAffordableTokenProperty(string name)
        {
            string normalized = new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            return normalized.Contains("afford", StringComparison.Ordinal)
                && normalized.Contains("token", StringComparison.Ordinal);
        }

        private static bool TryPositiveInt(JToken token, out int value)
        {
            value = 0;
            if (token.Type == JTokenType.Integer)
            {
                long n = token.Value<long>();
                if (n is > 0 and <= int.MaxValue) { value = (int)n; return true; }
                return false;
            }
            return int.TryParse(token.ToString().Replace(",", "", StringComparison.Ordinal), out value) && value > 0;
        }

        private static bool TryParseAffordableTokenText(string? text, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var match = System.Text.RegularExpressions.Regex.Match(
                text,
                @"can\s+only\s+afford(?:\s+up\s+to)?\s+([0-9][0-9,]*)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            return match.Success
                && int.TryParse(match.Groups[1].Value.Replace(",", "", StringComparison.Ordinal), out value)
                && value > 0;
        }

        internal static RemoteLLMFailureKind ClassifyRemoteFailure(HttpStatusCode status, string? responseContent)
        {
            int code = (int)status;
            if (status == HttpStatusCode.PaymentRequired) return RemoteLLMFailureKind.InsufficientProviderCredit;
            // A model-specific access gate says nothing about the account credential or other
            // routes. Misclassifying it as authentication opens a Steward-wide provider circuit.
            if (status == HttpStatusCode.Forbidden && IsModelAccessRestriction(responseContent))
                return RemoteLLMFailureKind.ModelUnavailable;
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return RemoteLLMFailureKind.Authentication;
            if (status == HttpStatusCode.NotFound) return RemoteLLMFailureKind.ModelUnavailable;
            if (status == HttpStatusCode.RequestTimeout) return RemoteLLMFailureKind.Timeout;
            if (code == 429 || IsUpstreamRateLimitBody(responseContent)) return RemoteLLMFailureKind.RateLimited;
            if (code >= 500) return RemoteLLMFailureKind.ProviderUnavailable;
            if (code >= 400) return RemoteLLMFailureKind.InvalidRequest;
            return RemoteLLMFailureKind.Unknown;
        }

        private static bool IsModelAccessRestriction(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return false;
            try
            {
                // Inspect the final error only; earlier fallback failures are not authoritative.
                var error = (JToken.Parse(body) as JObject)?["error"] as JObject;
                if (error == null) return false;
                return string.Equals(error.SelectToken("metadata.failed_routing_step")?.ToString(),
                        "Gate Free Endpoints by Agentic Harness", StringComparison.OrdinalIgnoreCase)
                    || (error["message"]?.ToString().Contains("is only available on agentic harnesses",
                        StringComparison.OrdinalIgnoreCase) ?? false);
            }
            catch (JsonException) { return false; }
        }

        /// <summary>The provider's own words when it reports, inside a 200, that the reply failed part-way
        /// (an error object, or finish_reason "error"); null when it reports no failure.</summary>
        private static string? DescribeReplyError(JToken? error, string? finishReason)
        {
            bool reported = error != null && error.Type != JTokenType.Null;
            if (!reported)
                return string.Equals(finishReason, "error", StringComparison.OrdinalIgnoreCase) ? "finish_reason \"error\"" : null;
            string? message = (error as JObject)?["message"]?.ToString();
            return string.IsNullOrWhiteSpace(message) ? error!.ToString(Formatting.None) : message;
        }

        private static bool IsTransientNetworkError(Exception ex)
            => ex is HttpRequestException
            || ex is TaskCanceledException        // HttpClient timeout surfaces as this (no cancellation token in use)
            || ex is System.IO.IOException
            || ex is System.Net.Sockets.SocketException;

        private static Task DelayBeforeRetryAsync(int attempt, HttpResponseMessage? response, CancellationToken cancellationToken = default, bool rateLimited = false) =>
            WaitBeforeRetryAsync(attempt, GetProviderRetryAfter(response), cancellationToken, rateLimited);

        private static async Task WaitBeforeRetryAsync(int attempt, TimeSpan? providerRetryAfter, CancellationToken cancellationToken, bool rateLimited)
        {
            TimeSpan delay;
            if (providerRetryAfter is { } requested && BoundProviderRetryAfter(requested) is var retryAfter && retryAfter > TimeSpan.Zero)
            {
                delay = retryAfter; // honour provider's Retry-After, bounded to the in-wake policy
            }
            else
            {
                double baseMs = rateLimited ? RateLimitBaseDelayMs : RemoteInferenceBaseDelayMs;
                double ms = baseMs * Math.Pow(2, attempt - 1);
                if (rateLimited) ms = Math.Min(ms, RateLimitMaxDelayMs); // cap so a wake isn't blocked for minutes
                delay = TimeSpan.FromMilliseconds(ms + Random.Shared.Next(0, 250)); // exp backoff + jitter
            }
            string reason = rateLimited ? "provider rate-limited the request" : "transient provider error";
            CurrentTrace?.SetState(Telemetry.LlmCallState.Retrying);
            using var pulse = StartActivityPulse(KliveLLMActivityKind.Retrying,
                () => $"{reason}; retrying in {delay.TotalSeconds:0}s (attempt {attempt + 1})");
            await Task.Delay(delay, cancellationToken);
        }

        private static TimeSpan? GetProviderRetryAfter(HttpResponseMessage? response)
        {
            if (response?.Headers?.RetryAfter == null) return null;
            TimeSpan? requested = response.Headers.RetryAfter.Delta;
            if (!requested.HasValue && response.Headers.RetryAfter.Date.HasValue)
                requested = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
            if (!requested.HasValue || requested.Value <= TimeSpan.Zero) return null;
            return requested;
        }


        internal static TimeSpan BoundProviderRetryAfter(TimeSpan requested)
        {
            if (requested <= TimeSpan.Zero) return TimeSpan.Zero;
            var maximum = TimeSpan.FromMilliseconds(RateLimitMaxDelayMs);
            return requested > maximum ? maximum : requested;
        }

        // OpenRouter can wrap an upstream 429/441 in a top-level 400. Inspect the FINAL structured error,
        // rather than its nested history: native fallback responses can contain an earlier route's 429 even
        // when the final route failed for a permanent validation/configuration reason.
        private static bool IsUpstreamRateLimitBody(string? body)
        {
            if (string.IsNullOrEmpty(body)) return false;
            try
            {
                var root = JToken.Parse(body);
                var error = (root as JObject)?["error"] ?? root;
                if (error is JObject errorObject)
                {
                    string? errorType = errorObject.SelectToken("metadata.error_type")?.ToString()
                        ?? errorObject["error_type"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(errorType))
                        return string.Equals(errorType, "rate_limit_exceeded", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(errorType, "rate_limited", StringComparison.OrdinalIgnoreCase)
                            || errorType.Contains("risk_control", StringComparison.OrdinalIgnoreCase);

                    if (IsRateLimitCode(errorObject["code"])) return true;
                    return HasRateLimitMarker(errorObject["message"]?.ToString());
                }
            }
            catch (JsonException)
            {
                // Plain-text compatible-provider errors have no structured final error to inspect.
            }

            return HasRateLimitMarker(body);
        }

        private static bool IsRateLimitCode(JToken? code) => int.TryParse(code?.ToString(), out int value)
            && value is 429 or 441;

        private static bool HasRateLimitMarker(string? text) => !string.IsNullOrEmpty(text)
            && (text.Contains("risk_control", StringComparison.OrdinalIgnoreCase)
                || text.Contains("rate-limited", StringComparison.OrdinalIgnoreCase)
                || text.Contains("rate limited", StringComparison.OrdinalIgnoreCase)
                || text.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || text.Contains("too many requests", StringComparison.OrdinalIgnoreCase));
        private async Task EnsureModelDownloadedAsync()
        {
            try { await ServiceLog($"Ensuring model exists at startup: {ModelDownloadUrl}"); } catch { }
            // store models under configured OmniPaths LLM models directory
            string modelsDir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveLLMModelsDirectory);
            Directory.CreateDirectory(modelsDir);
            string fileName = Path.GetFileName(new Uri(ModelDownloadUrl).AbsolutePath);
            modelPath = Path.Combine(modelsDir, fileName);
            if (File.Exists(modelPath)) return;

            string tempModelPath = Path.Combine(Path.GetTempPath(), $"{fileName}.{Guid.NewGuid():N}.download");

            // Attempt to download the file. The provided HF link is adjusted to the raw 'resolve' path above.
            using var request = new HttpRequestMessage(HttpMethod.Get, ModelDownloadUrl);
            if (Uri.TryCreate(ModelDownloadUrl, UriKind.Absolute, out var modelUri)
                && modelUri.Host.Contains("huggingface.co", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(huggingFaceToken) == false)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", huggingFaceToken);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            long totalBytes = response.Content.Headers.ContentLength ?? -1;
            DiscordMessage? progressMessage = null;

            try
            {
                var msgObj = await ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>(
                    "SendMessageToKlives",
                    totalBytes > 0
                        ? $"Starting local LLM model download: 0% ({fileName})"
                        : $"Starting local LLM model download (size unknown): {fileName}");
                progressMessage = msgObj as DiscordMessage;
            }
            catch { }

            try
            {
                using (var remoteStream = await response.Content.ReadAsStreamAsync())
                using (var fs = new FileStream(tempModelPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] buffer = new byte[1024 * 1024];
                    long downloadedBytes = 0;
                    int lastReportedPercent = -1;
                    int bytesRead;
                    while ((bytesRead = await remoteStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await fs.WriteAsync(buffer, 0, bytesRead);
                        downloadedBytes += bytesRead;

                        if (totalBytes > 0)
                        {
                            int percent = (int)((downloadedBytes * 100L) / totalBytes);
                            if (percent >= 100) percent = 100;

                            if (percent == 100 || percent >= lastReportedPercent + 1)
                            {
                                lastReportedPercent = percent;
                                try
                                {
                                    if (progressMessage != null)
                                    {
                                        await progressMessage.ModifyAsync($"Local LLM model download progress: {percent}% ({fileName})");
                                    }
                                    else
                                    {
                                        await ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>(
                                            "SendMessageToKlives",
                                            $"Local LLM model download progress: {percent}% ({fileName})");
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                }

                File.Move(tempModelPath, modelPath, true);

                try
                {
                    if (progressMessage != null)
                    {
                        await progressMessage.ModifyAsync($"Local LLM model downloaded: 100% ({fileName})");
                    }
                }
                catch { }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempModelPath))
                    {
                        File.Delete(tempModelPath);
                    }
                }
                catch { }
            }
            ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", $"Local LLM model downloaded.");
            try { await ServiceLog($"Downloaded model to {modelPath}"); } catch { }
        }
        private async Task InitializeLocalModelAsync()
        {
            await Task.Yield();
            try
            {
                await ServiceLog("Initializing local LLamaSharp model");

                modelParams = new ModelParams(modelPath)
                {
                    ContextSize = Convert.ToUInt32(GetIntOmniSetting("ModelParameterContextSize", 26000).GetAwaiter().GetResult()),
                    //ContextSize=4096,
                    GpuLayerCount = 0,    // Explicitly force CPU
                    Threads = Math.Max(1, Environment.ProcessorCount - 1),
                };

                // Load weights once; contexts/executors are created per session
                modelWeights = LLamaWeights.LoadFromFile(modelParams);

                localModelReady = true;
                await ServiceLog("Local model initialized successfully");
            }
            catch (Exception e)
            {
                // ignore errors - leave localModelReady false
                try { await ServiceLogError(e, "Failed to initialize local model"); } catch { }
            }
        }
        public class KliveLLMResponse
        {
            public string Response { get; set; }
            public string RawResponse { get; set; }
            public string SessionId { get; set; }
            public ChatHistory Conversation { get; set; }
            public bool Success { get; set; }
            public string ErrorMessage { get; set; }
            public int PromptTokens { get; set; }
            public int CompletionTokens { get; set; }

            /// <summary>
            /// How many of <see cref="PromptTokens"/> were served from the provider's prompt cache.
            /// Deserialized from usage.prompt_tokens_details.cached_tokens. This is the ONLY way to tell
            /// whether the cache_control breakpoints are actually landing: explicit caching is honoured
            /// by Anthropic and Gemini, automatic on OpenAI/DeepSeek/Grok, and silently ignored by
            /// everything else — so a route change can quietly stop it working with no other symptom.
            /// </summary>
            public int CachedPromptTokens { get; set; }

            /// <summary>Provider-reported cache-write tokens. A zero value is meaningful only when
            /// <see cref="CacheMetricsAvailable"/> is true; automatic caches often omit this counter.</summary>
            public int CacheWritePromptTokens { get; set; }

            /// <summary>True when prompt_tokens_details was present, so a real zero cache hit can be
            /// distinguished from a provider that returned no cache telemetry.</summary>
            public bool CacheMetricsAvailable { get; set; }

            /// <summary>The provider's generation/response id (OpenRouter's `id`), used to fetch
            /// the authoritative per-request cost from /generation. Null when unavailable.</summary>
            public string? GenerationId { get; set; }

            /// <summary>The REAL USD cost of this turn, reported by OpenRouter in the response's usage
            /// object (usage.cost, credits == USD). This is authoritative and needs no /generation
            /// round-trip. Null when the provider doesn't report a cost (HuggingFace/local), in which
            /// case callers fall back to a provisional estimate + optional /generation reconciliation.</summary>
            public double? CostUsd { get; set; }

            /// <summary>OpenRouter's provider-side inference cost before router fees, when reported.</summary>
            public double? UpstreamInferenceCostUsd { get; set; }

            /// <summary>The model that actually served this turn, as reported by the provider (OpenRouter's
            /// response `model`). With OpenRouter fallback routing this may be a later route than the primary
            /// one requested. Null when the provider doesn't echo it.</summary>
            public string? Model { get; set; }

            /// <summary>The configured transport (OpenRouter, AIRouter, HuggingFace, etc.).</summary>
            public string? Provider { get; set; }

            /// <summary>The endpoint provider OpenRouter actually selected for this generation.</summary>
            public string? RoutedProvider { get; set; }

            public string? RouterStrategy { get; set; }
            public int? RouterAttempt { get; set; }
            public long RequestDurationMs { get; set; }
            public long QueueDurationMs { get; set; }
            public long ProviderDurationMs { get; set; }
            public bool LatencyBreakdownAvailable { get; set; }
            public string? ResponseCacheStatus { get; set; }
            /// <summary>UTF-8 size of the request body sent; 0 when unknown.</summary>
            public long RequestBytes { get; set; }

            /// <summary>The live model-window limit applied to this request, when the caller supplied
            /// one (Demiurge/OpenRouter).</summary>
            public int? ContextWindowTokens { get; set; }

            /// <summary>Whether KliveLLM compacted the structured session before dispatch.</summary>
            public bool ContextWasCompacted { get; set; }
            public string? CacheEpochID { get; set; }
            public int CacheEpochTurnIndex { get; set; }

            // Native tool-calling path: populated when the model requested tool invocations
            // (finish_reason == "tool_calls"). Null/empty on an ordinary text completion.
            public List<HFWrapper.HFToolCall> ToolCalls { get; set; }

            /// <summary>The provider's finish_reason for this turn ("stop", "tool_calls", "length"…). "length"
            /// means the reply hit the output cap: its text, and any tool call still being written, are cut off.
            /// Null when the provider did not report one, and on the local model.</summary>
            public string? FinishReason { get; set; }

            /// <summary>This call's row in the KliveLLM ledger.</summary>
            public long CallId { get; set; }
            /// <summary>The KliveLLM router that served the call (openrouter, airouter, an added router's id…).</summary>
            public string? RouterId { get; set; }
            /// <summary>The model the request named; <see cref="Model"/> is the one the answer names.</summary>
            public string? ModelSent { get; set; }
            public string? RouterName { get; set; }
            /// <summary>per_token, flat or free.</summary>
            public string? Billing { get; set; }
            /// <summary>The router charges nothing per token (flat fee or free): book zero for this turn.</summary>
            public bool FlatFee { get; set; }
            public int ReasoningTokens { get; set; }
            public long? TimeToFirstTokenMs { get; set; }
            /// <summary>HTTP attempts, across fallbacks.</summary>
            public int Attempts { get; set; }
            /// <summary>The router that failed before a fallback served the call, or null.</summary>
            public string? FallbackFrom { get; set; }
        }
        public void ResetSession(string? sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return;
            }

            KliveLLMSession? removed;
            lock (sessions)
            {
                sessions.Remove(sessionId, out removed);
            }
            if (removed is { isLocalLLM: true }) _ = DisposeSessionAsync(removed);
        }

        /// <summary>How long a QueryLLM conversation may sit unused before it is dropped. Tool sessions
        /// are not swept here: their owners end them, and brief sessions have their own expiry.</summary>
        internal static TimeSpan ChatSessionIdleLimit { get; set; } = TimeSpan.FromHours(24);
        private DateTime lastChatSweepUtc = DateTime.MinValue;

        /// <summary>Drops chat sessions idle past <see cref="ChatSessionIdleLimit"/>, at most every ten
        /// minutes. Call with the <see cref="sessions"/> lock held; returns the local ones to dispose.</summary>
        private List<KliveLLMSession> SweepIdleChatSessionsLocked(DateTime nowUtc)
        {
            var dropped = new List<KliveLLMSession>();
            if (nowUtc - lastChatSweepUtc < TimeSpan.FromMinutes(10)) return dropped;
            lastChatSweepUtc = nowUtc;
            foreach (var stale in sessions.Values.Where(s => s.isChat && nowUtc - s.lastUpdated > ChatSessionIdleLimit).ToList())
            {
                sessions.Remove(stale.sessionId);
                if (stale.isLocalLLM) dropped.Add(stale);
            }
            return dropped;
        }

        private async Task<KliveLLMResponse> QueryLocalLLMAsync(
            string prompt,
            string? sessionId = null,
            int? maxTokensOverride = null,
            string? systemPrompt = null,
            bool resetSessionBeforeQuery = false,
            bool resetSessionAfterQuery = false,
            CancellationToken cancellationToken = default,
            Action<string>? onToken = null)
        {
            var resp = new KliveLLMResponse() { Response = string.Empty, Conversation = new ChatHistory(), Success = false, ErrorMessage = string.Empty };
            if (!localModelReady || modelWeights == null)
            {
                resp.ErrorMessage = "Local model not available";
                await ServiceLogError(resp.ErrorMessage);
                return resp;
            }

            if (resetSessionBeforeQuery && !string.IsNullOrWhiteSpace(sessionId))
            {
                ResetSession(sessionId);
            }

            // A one-shot call's session (and its native context, ~26K tokens of KV cache) lives only
            // for this call; it used to stay in the session map until the process restarted.
            bool oneShot = string.IsNullOrEmpty(sessionId);
            KliveLLMSession? session = null;
            try
            {
                List<KliveLLMSession> swept;
                if (oneShot)
                {
                    sessionId = Guid.NewGuid().ToString();
                    session = new KliveLLMSession(this, true) { sessionId = sessionId, isChat = true };
                    ApplyExplicitSystemPrompt(session.chatHistory, systemPrompt, ThinkingDirective);
                    swept = new List<KliveLLMSession>();
                }
                else
                {
                    lock (sessions)
                    {
                        swept = SweepIdleChatSessionsLocked(DateTime.UtcNow);
                        if (!sessions.TryGetValue(sessionId!, out session))
                        {
                            session = new KliveLLMSession(this, true) { sessionId = sessionId!, isChat = true };
                            ApplyExplicitSystemPrompt(session.chatHistory, systemPrompt, ThinkingDirective);
                            sessions[sessionId!] = session;
                        }
                    }
                }
                foreach (var stale in swept) _ = DisposeSessionAsync(stale);

                await session.sessionLock.WaitAsync();
                try
                {
                    session.lastUpdated = DateTime.UtcNow;
                    try { await ServiceLog($"Querying local model for session {sessionId}"); } catch { }

                    // A session from a model that has since been released or replaced has no usable
                    // context: drop it, so the next message starts a fresh one on the current model.
                    if (session.released || !session.isLocalLLM || !ReferenceEquals(session.weights, modelWeights))
                    {
                        lock (sessions)
                        {
                            if (sessions.TryGetValue(sessionId!, out var held) && ReferenceEquals(held, session)) sessions.Remove(sessionId!);
                        }
                        session.ReleaseNative();
                        throw new InvalidOperationException("The local model was reloaded or released during this conversation; send the message again.");
                    }

                    // Use LLama ChatSession to generate response
                    if (session.executor == null || session.chatSession == null)
                    {
                        throw new InvalidOperationException("Local LLama executor or session not initialized");
                    }

                    var inferenceParams = new InferenceParams()
                    {
                        MaxTokens = Math.Clamp(
                            maxTokensOverride ?? GetIntOmniSetting("InferenceParameterMaxTokens", 1024).GetAwaiter().GetResult(),
                            32,
                            2048),
                        AntiPrompts = new List<string> { "User:", "\nUser:", "System:", "\nSystem:", "Assistant:", "\nAssistant:", "<|im_start|>", "<|im_end|>" },
                        SamplingPipeline = new DefaultSamplingPipeline
                        {
                            Temperature = (float)Convert.ToDouble(GetStringOmniSetting("InferenceParameterTemperature", "0.6").GetAwaiter().GetResult()),
                            TopK = GetIntOmniSetting("InferenceParameterTopK", 40).GetAwaiter().GetResult(),
                            TopP = (float)Convert.ToDouble(GetStringOmniSetting("InferenceParameterTopP", "0.95").GetAwaiter().GetResult()),
                            MinP = (float)Convert.ToDouble(GetStringOmniSetting("InferenceParameterMinimumP", "0.05").GetAwaiter().GetResult()),
                            RepeatPenalty = (float)Convert.ToDouble(GetStringOmniSetting("InferenceParameterRepeatPenalty", "1.1").GetAwaiter().GetResult()),
                            PresencePenalty = (float)Convert.ToDouble(GetStringOmniSetting("InferenceParameterPresencePenalty", "1.5").GetAwaiter().GetResult()),
                            FrequencyPenalty = (float)Convert.ToDouble(GetStringOmniSetting("InferenceParameterFrequencyPenalty", "0.5").GetAwaiter().GetResult()),
                        }
                    };

                    var chatMsg = new ChatHistory.Message(AuthorRole.User, StampIncoming(prompt));
                    StringBuilder sb = new StringBuilder();
                    await foreach (var chunk in session.chatSession.ChatAsync(chatMsg, inferenceParams, cancellationToken))
                    {
                        sb.Append(chunk);
                        try { onToken?.Invoke(chunk); } catch { }
                    }
                    string raw = sb.ToString();

                    string outStr = SanitizeLocalModelOutput(raw);
                    if (string.IsNullOrWhiteSpace(outStr))
                        outStr = "[No response. Error?]";

                    session.lastUpdated = DateTime.UtcNow;

                    resp.RawResponse = raw;
                    resp.Response = outStr;
                    resp.SessionId = oneShot ? null : sessionId;
                    resp.Conversation = session.chatHistory;
                    resp.Success = true;
                    if (resetSessionAfterQuery && !string.IsNullOrWhiteSpace(sessionId))
                    {
                        ResetSession(sessionId);
                    }
                    try { await ServiceLog($"Local model returned response for session {sessionId}"); } catch { }
                    return resp;
                }
                finally
                {
                    session.sessionLock.Release();
                }
            }
            catch (TargetInvocationException tie)
            {
                string fullError = $"{tie.GetType().Name}: {tie.Message} | Inner: {tie.InnerException?.GetType().Name}: {tie.InnerException?.Message} | Stack: {tie.StackTrace}";
                await ServiceLogError(tie, fullError);
                if (resetSessionAfterQuery && !string.IsNullOrWhiteSpace(sessionId))
                {
                    ResetSession(sessionId);
                }
                return new KliveLLMResponse() { Response = string.Empty, Conversation = new ChatHistory(), Success = false, ErrorMessage = fullError };
            }
            catch (Exception ex)
            {
                string fullError = $"{ex.GetType().Name}: {ex.Message} | Inner: {ex.InnerException?.GetType().Name}: {ex.InnerException?.Message} | Stack: {ex.StackTrace}";
                await ServiceLogError(ex, fullError);
                if (resetSessionAfterQuery && !string.IsNullOrWhiteSpace(sessionId))
                {
                    ResetSession(sessionId);
                }
                return new KliveLLMResponse() { Response = string.Empty, Conversation = new ChatHistory(), Success = false, ErrorMessage = fullError };
            }
            finally
            {
                if (oneShot) session?.ReleaseNative();
            }
        }

        /// <summary>
        /// Applies a caller-supplied system prompt when a session is created. Local and
        /// remote inference must receive the same persona/extraction instructions.
        /// </summary>
        internal static void ApplyExplicitSystemPrompt(ChatHistory history, string? systemPrompt, string thinkingDirective)
        {
            if (string.IsNullOrWhiteSpace(systemPrompt)) return;
            history.Messages.Clear();
            history.AddMessage(AuthorRole.System, systemPrompt + thinkingDirective);
        }

        private static string SanitizeLocalModelOutput(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string text = raw
                .Replace("\r\n", "\n")
                .Replace("<|im_start|>", "")
                .Replace("<|im_end|>", "")
                .Replace("<|endoftext|>", "")
                .Trim();

            int thinkEndIdx = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (thinkEndIdx >= 0)
            {
                text = text.Substring(thinkEndIdx + "</think>".Length).TrimStart();
            }

            // Clean up potentially unclosed or badly formatted XML-like thoughts common in some local agent models
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(?s)<analysis>.*?(</analysis>|$)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(?s)<decision>.*?(</decision>|</analysis>|$)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(?s)Analysis:.*?(</analysis>|$)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            // If the output is enveloped entirely in a response block or contains one, try to extract the inner content
            var responseMatch = System.Text.RegularExpressions.Regex.Match(text, @"<response>(.*?)</response>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
            if (responseMatch.Success)
            {
                text = responseMatch.Groups[1].Value;
            }
            else
            {
                text = text.Replace("<response>", "").Replace("</response>", "");
            }

            // Remove common leading role prefixes emitted by chat-tuned models.
            string[] leadingPrefixes = ["Assistant:", "assistant:", "[Assistant]", "[assistant]", "System:", "system:"];
            bool removedPrefix;
            do
            {
                removedPrefix = false;
                foreach (var prefix in leadingPrefixes)
                {
                    if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        text = text.Substring(prefix.Length).TrimStart();
                        removedPrefix = true;
                    }
                }
            } while (removedPrefix);

            // Cut off when the model starts printing another role block.
            string[] stopMarkers = ["\nUser:", "\nSystem:", "\nAssistant:", "User:", "System:", "Assistant:"];
            int cutIndex = -1;
            foreach (var marker in stopMarkers)
            {
                int idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx > 0 && (cutIndex < 0 || idx < cutIndex))
                {
                    cutIndex = idx;
                }
            }

            if (cutIndex >= 0)
            {
                text = text.Substring(0, cutIndex).Trim();
            }

            var lines = text
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Where(line => !line.StartsWith("Processing Time:", StringComparison.OrdinalIgnoreCase))
                .ToList();

            return string.Join("\n", lines).Trim('`', '\n', '\r', ' ');
        }

        public class KliveLLMSession
        {
            private KliveLLM parentService;

            public string sessionId;
            public DateTime lastUpdated;
            public int lastPromptTokens;
            /// <summary>Real tokens for each estimated one, from the last large request; 0 before there was one.</summary>
            internal double measuredPerEstimated;
            public int lastCompletionTokens;
            public ChatHistory chatHistory;

            // Tool-calling path only: a structured message log that can represent assistant turns
            // carrying tool_calls and role:"tool" result turns — neither of which LLama's ChatHistory
            // (role+content only) can hold. The remote tool path uses this instead of chatHistory.
            public List<HFWrapper.HFMessage> structuredMessages = new();
            internal ToolSessionBriefState? briefState;
            internal int lastCacheMessageCount;
            /// <summary>What the calls that should be able to reuse each other's cache are counted under. A pause
            /// after which the prefix is expected to be gone starts a new one, whatever the text.</summary>
            internal string cacheEpochID = Guid.NewGuid().ToString("N");
            internal int cacheEpochTurnIndex;
            /// <summary>What the queue knows the prompt by: the same for as long as only messages were added to it.</summary>
            internal string cachePrefixID = Guid.NewGuid().ToString("N");

            internal void StartNewCacheEpoch()
            {
                cacheEpochID = Guid.NewGuid().ToString("N");
                cacheEpochTurnIndex = 0;
            }

            /// <summary>The text was rewritten, or goes to a router that never read it.</summary>
            internal void StartNewPrefix()
            {
                cachePrefixID = Guid.NewGuid().ToString("N");
                StartNewCacheEpoch();
            }
            /// <summary>The lane this session's turns are routed and attributed as.</summary>
            internal LlmCaller? caller;
            /// <summary>The router that served the last turn: a different one starts a new cache epoch.</summary>
            internal string? lastRouterId;


            /// <summary>A QueryLLM conversation (chatHistory), as opposed to a tool session: these are
            /// swept once idle, because nothing else ever ends them.</summary>
            internal bool isChat;

            //local
            public LLamaContext? context;
            public InteractiveExecutor? executor;
            public bool isLocalLLM;
            public readonly System.Threading.SemaphoreSlim sessionLock = new System.Threading.SemaphoreSlim(1, 1);
            public ChatSession? chatSession;
            /// <summary>The weights <see cref="context"/> was built on: a session from a model since
            /// replaced or released must not run again.</summary>
            internal LLamaWeights? weights;
            internal bool released;

            public KliveLLMSession(KliveLLM parentService, bool isLocalLLM, LLamaWeights modelWeights=null, ModelParams modelParams=null)
            {
                this.isLocalLLM = isLocalLLM;
                this.parentService = parentService;
                this.lastUpdated = DateTime.UtcNow;
                chatHistory = new ChatHistory();
                if (isLocalLLM)
                {
                    modelWeights ??= parentService.modelWeights;
                    modelParams ??= parentService.modelParams;
                    if (modelWeights == null) throw new InvalidOperationException("Local model not available");
                    weights = modelWeights;
                    context = modelWeights.CreateContext(modelParams);
                    executor = new InteractiveExecutor(context);
                    chatSession = new ChatSession(executor, chatHistory);
                }
                // Seed system prompt - can be customized. The thinking directive (/no_think when thinking
                // is Off) follows the configured ThinkingType.
                chatHistory.AddMessage(AuthorRole.System, "You are a helpful assistant." + parentService.ThinkingDirective);
            }

            /// <summary>Frees the native context. Call with <see cref="sessionLock"/> held, after the
            /// session has left the session map.</summary>
            internal void ReleaseNative()
            {
                released = true;
                chatSession = null;
                executor = null;
                context?.Dispose();
                context = null;
            }
        }
    }
}
