namespace Omnipotent.Services.KliveLLM;

/// <summary>
/// Long answers nobody watches being written. A buffered request has to come back whole within the HTTP client's five
/// minutes, so an answer that took longer was given up while the router was still writing it, and the same request was
/// sent again: of the calls sampled in December 2026, 17 readings of Omniscience's timed out that way and 7 of them
/// failed after 15 minutes. Received as a stream, only the wait for the first byte is held to the five minutes.
/// </summary>
public partial class KliveLLM
{
    /// <summary>Answers allowed fewer tokens than this fit in one request's time and stay buffered.</summary>
    internal const int LongAnswerTokens = 8_000;

    /// <summary>One switch per router, by its id: not every added router need stream a forced tool call well.</summary>
    internal const string StreamLongAnswersSwitch = "KliveLLM_StreamLongAnswers_";

    /// <param name="Silence">The longest wait for the next line of an answer that has begun.</param>
    /// <param name="Ceiling">The longest a request may run altogether, however busily it writes: it holds a slot.</param>
    /// <param name="QuickFailure">A connection that fails sooner than this never had a generation behind it.</param>
    internal sealed record LongAnswerLimits(TimeSpan Silence, TimeSpan Ceiling, TimeSpan QuickFailure)
    {
        /// <summary>How long a stream may take to close once the answer is finished: its token counts still come then, but a
        /// router that sends neither them nor an end does not cost the answer.</summary>
        public TimeSpan AfterFinish { get; init; } = TimeSpan.FromSeconds(10);
    }

    internal LongAnswerLimits LongAnswers { get; set; } = new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(30));

    /// <summary>
    /// Sends a request as the buffered path would, but for <c>stream</c> and <c>stream_options</c>, and returns the answer
    /// whole. A refusal the router answers with (429, 5xx, an empty reply) is retried as the buffered path retries it.
    /// Anything that may leave the router still writing the answer (no headers in time, a stream that drops or falls
    /// silent, the ceiling) goes back to the caller, whose own retry comes later. Only a connection that fails at once goes
    /// on to the buffered path.
    /// </summary>
    private async Task<HFWrapper.HFLLMInferenceResponse> SendLongAnswerAsync(
        RemoteLLMProviderConfiguration remoteProvider,
        HFWrapper.HFLLMInferenceRequest payload,
        CancellationToken cancellationToken,
        Action<HFWrapper.HFToolCall>? onToolCallComplete,
        string? cachePrefixHint,
        AIRouterWorkClass? workClass)
    {
        if (CurrentTrace is { } trace) trace.Stream = true;
        int maxAttempts = RemoteInferenceMaxAttempts;
        bool affordableRetryUsed = false;
        for (int attempt = 1; ; attempt++)
        {
            RemoteLLMException refused;
            try
            {
                return await SendStreamingPayloadAsync(remoteProvider, payload, static _ => { }, cancellationToken, onToolCallComplete,
                    cachePrefixHint, workClass, attempt > 1 ? AIRouterSlotIntent.Retry : AIRouterSlotIntent.Turn, LongAnswers);
            }
            catch (RemoteLLMException ex) when (ex.StatusCode != null || ex.Kind == RemoteLLMFailureKind.EmptyResponse)
            {
                refused = ex;
            }
            catch (Exception ex) when (ex is not RemoteLLMException && IsTransientNetworkError(ex) && !cancellationToken.IsCancellationRequested)
            {
                try { await ServiceLog($"Could not connect for a streamed answer ({ex.Message}); falling back to non-streaming."); } catch { }
                payload.stream = false;
                payload.stream_options = null;
                return await SendPayloadWithRetryAsync(remoteProvider, payload, cancellationToken, cachePrefixHint, workClass, AIRouterSlotIntent.StreamFallback);
            }

            // From here on, the buffered path's own rules (see SendPayloadWithRetryAsync).
            bool rateLimited = refused.Kind == RemoteLLMFailureKind.RateLimited;
            bool aiRouterLimit = rateLimited && remoteProvider.Provider == LLMProvider.AIRouter;
            if (rateLimited) maxAttempts = Math.Max(maxAttempts, aiRouterLimit ? AIRouterRateLimitMaxAttempts : RateLimitMaxAttempts);

            if (remoteProvider.Provider == LLMProvider.OpenRouter && !affordableRetryUsed
                && AffordableRetryMaxTokens(refused.AffordableMaxTokens, payload.max_tokens) is { } affordable)
            {
                affordableRetryUsed = true;
                payload.max_tokens = affordable;
                maxAttempts = Math.Max(maxAttempts, attempt + 1);
                continue;
            }

            bool transient = rateLimited || refused.Kind is RemoteLLMFailureKind.Timeout or RemoteLLMFailureKind.ProviderUnavailable or RemoteLLMFailureKind.EmptyResponse;
            TimeSpan longestWait = aiRouterLimit ? AIRouterMaxCoolOff : TimeSpan.FromMilliseconds(RateLimitMaxDelayMs);
            if (!transient || attempt >= maxAttempts || (rateLimited && refused.RetryAfter > longestWait)) throw refused;

            try { await ServiceLog($"Remote LLM {(rateLimited ? "rate-limit" : "transient")} {(refused.StatusCode is { } status ? ((int)status).ToString() : "empty reply")} on a streamed answer (attempt {attempt}/{maxAttempts}). Retrying."); } catch { }
            // AIRouter's pause is already set for everyone: the next attempt waits it out in the queue.
            if (!aiRouterLimit) await WaitBeforeRetryAsync(attempt, refused.RetryAfter, cancellationToken, rateLimited);
        }
    }
}
