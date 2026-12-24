using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.OmniscienceV3.Llm
{
    /// <summary>The narrow LLM surface v3 depends on (KliveLLM in production, a fake in tests).</summary>
    public interface ILlmClient
    {
        Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct);
        Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct);
        void EndSession(string sessionKey);

        /// <summary>
        /// Why KliveLLM would refuse calls of this work class before sending them (paused from the KliveLLM page, over
        /// budget, not allowed to spend), or null when it would send them. That lasts until Klives changes it. Background
        /// calls are also refused, for minutes at a time, while the provider refuses everything it is sent.
        /// </summary>
        Task<string?> RefusalAsync(AIRouterWorkClass workClass, CancellationToken ct) => Task.FromResult<string?>(null);

        /// <summary>
        /// How many tokens an answer may run to and still leave the provider's prefix cache warm for the next question over
        /// the same evidence, or null when the provider keeps a prefix long enough not to matter. A provider that drops a
        /// prefix a minute or two after reading it drops it while a long answer is being written.
        /// </summary>
        int? AnswerTokensWithinCacheLife(AIRouterWorkClass workClass) => null;

        /// <summary>Whether one of KliveLLM's off switches is on, which it is unless Klives switched it off.</summary>
        Task<bool> SwitchedOnAsync(string name) => Task.FromResult(true);
    }

    /// <summary>Adapter over the live KliveLLM service (resolved lazily: it may start after Omniscience).</summary>
    public sealed class KliveLlmClient : ILlmClient
    {
        private readonly Func<Task<KliveLLM.KliveLLM?>> resolve;
        private volatile KliveLLM.KliveLLM? resolved;

        public KliveLlmClient(Func<Task<KliveLLM.KliveLLM?>> resolve) => this.resolve = resolve;

        private async Task<KliveLLM.KliveLLM> Llm()
        {
            if (resolved != null) return resolved;
            var llm = await resolve().ConfigureAwait(false);
            return resolved = llm ?? throw new InvalidOperationException("KliveLLM is not running.");
        }

        public async Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) =>
            await (await Llm().ConfigureAwait(false)).QueryAsync(Named(request), ct).ConfigureAwait(false);

        /// <summary>
        /// Says which of v3's two lanes a request belongs to, unless it already names its caller. KliveLLM routes,
        /// budgets and logs by lane: what someone is waiting for is "interactive", everything the engine does on
        /// its own is "background".
        /// </summary>
        public static LlmRequest Named(LlmRequest request) => request.Caller != null ? request : request with { Caller = CallerFor(request.WorkClass) };

        private static LlmCaller CallerFor(AIRouterWorkClass workClass) => workClass == AIRouterWorkClass.Interactive
            ? LlmConsumerCatalog.Callers.OmniscienceV3Interactive
            : LlmConsumerCatalog.Callers.OmniscienceV3Background;

        /// <summary>
        /// The limits of the model v3's own lane is routed to, which is what a prompt has to be packed for. Asked
        /// of the background lane: the callers do not say which lane the prompt is for, and the engine's own work
        /// is what fills a window. If the two lanes are ever routed to models with different windows, this has to
        /// be told the work class as a request is.
        /// </summary>
        public async Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) =>
            await (await Llm().ConfigureAwait(false)).GetActiveModelContextAsync(model, ct, LlmConsumerCatalog.Callers.OmniscienceV3Background).ConfigureAwait(false);

        public async Task<string?> RefusalAsync(AIRouterWorkClass workClass, CancellationToken ct)
        {
            var llm = await Llm().ConfigureAwait(false);
            var (ok, reason) = await llm.CheckRouteAsync(CallerFor(workClass)).ConfigureAwait(false);
            if (!ok) return reason ?? "KliveLLM refuses these calls.";
            return workClass == AIRouterWorkClass.Background ? await llm.ProviderHoldAsync(CallerFor(workClass), ct).ConfigureAwait(false) : null;
        }

        public int? AnswerTokensWithinCacheLife(AIRouterWorkClass workClass) => resolved?.AnswerTokensWithinPrefixLife(CallerFor(workClass));

        public async Task<bool> SwitchedOnAsync(string name) => await (await Llm().ConfigureAwait(false)).SwitchedOnAsync(name).ConfigureAwait(false);

        /// <summary>Ends a kept session. A session can only exist once a query resolved the service.</summary>
        public void EndSession(string sessionKey) => resolved?.EndGatewaySession(sessionKey);
    }
}
