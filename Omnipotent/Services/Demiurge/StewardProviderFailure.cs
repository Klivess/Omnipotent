using Omnipotent.Services.KliveLLM;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>One canonical, secret-safe representation of remote inference failures. Timeline,
    /// checkpoint, blocker, and logs therefore retain the same provider/model/status/request facts
    /// instead of reducing an actionable 4xx response to a bare enum.</summary>
    internal static partial class StewardProviderFailure
    {
        public const string DependencyKey = "llm-provider";

        /// <summary>Fallback for a flat-fee router rate limit when it supplies no retry time.</summary>
        private static readonly TimeSpan FlatFeeRateLimitRetry = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Stewards never permanently stop because an autonomous model route is unavailable or
        /// misconfigured. Even failures providers classify as non-retryable get a bounded
        /// automatic retry window, allowing a changed route, restored credit, or repaired
        /// configuration to recover without an agent having to unblock the Steward.
        ///
        /// <paramref name="flatFeeProvider"/> shortens exactly one case: a rate limit on a flat-fee
        /// router without an explicit Retry-After. KliveLLM normally absorbs short delays inside
        /// the wake; the scheduler preserves any longer pause requested by the provider.
        /// </summary>
        public static DateTime AutomaticRetryAt(RemoteLLMException ex, DateTime? nowUtc = null,
            bool flatFeeProvider = false)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            bool rateLimited = ex.Kind == RemoteLLMFailureKind.RateLimited;
            TimeSpan fallback = flatFeeProvider && rateLimited ? FlatFeeRateLimitRetry : TimeSpan.FromMinutes(15);
            TimeSpan delay = ex.RetryAfter is { } requested && requested > TimeSpan.Zero
                ? requested : fallback;
            // A provider can impose a longer restriction than its advertised RPM/TPM windows.
            // Its explicit retry time must survive all the way to the scheduler.
            return now + delay;
        }

        public static StewardExecutionFailure ToExecutionFailure(RemoteLLMException ex, string wakeID) => new()
        {
            Category = ex.Kind switch
            {
                RemoteLLMFailureKind.RateLimited => StewardFailureCategory.RateLimited,
                RemoteLLMFailureKind.InsufficientProviderCredit => StewardFailureCategory.Capacity,
                RemoteLLMFailureKind.Authentication => StewardFailureCategory.Authentication,
                RemoteLLMFailureKind.InvalidRequest or RemoteLLMFailureKind.ModelUnavailable => StewardFailureCategory.Configuration,
                RemoteLLMFailureKind.EmptyResponse or RemoteLLMFailureKind.Network
                    or RemoteLLMFailureKind.Timeout or RemoteLLMFailureKind.ProviderUnavailable => StewardFailureCategory.Transient,
                // Refusals set on the KliveLLM page: nothing for the agent to fix, a setting for Klives.
                RemoteLLMFailureKind.Paused or RemoteLLMFailureKind.SpendingNotAllowed
                    or RemoteLLMFailureKind.RouterUnavailable => StewardFailureCategory.Configuration,
                RemoteLLMFailureKind.BudgetExceeded => StewardFailureCategory.Capacity,
                _ => StewardFailureCategory.Unknown,
            },
            Code = ex.Kind.ToString(),
            Summary = Describe(ex, 1_500),
            Retryable = ex.IsRetryable,
            RetryAt = ex.RetryAfter is { } retry && retry > TimeSpan.Zero ? DateTime.UtcNow + retry : null,
            WakeID = wakeID,
            Provider = Safe(ex.Provider, 120),
            Model = Safe(ex.Model, 240),
            HttpStatus = ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : null,
            RequestedMaxTokens = ex.RequestedMaxTokens,
            AffordableMaxTokens = ex.AffordableMaxTokens,
        };

        public static string Describe(RemoteLLMException ex, int max = 1_500)
        {
            string facts = $"{ex.Kind}; provider={Safe(ex.Provider, 120)}; model={Safe(ex.Model, 240)}; " +
                $"http={(ex.StatusCode.HasValue ? ((int)ex.StatusCode.Value).ToString() : "n/a")}; " +
                $"requestedMaxTokens={ex.RequestedMaxTokens?.ToString() ?? "n/a"}; " +
                $"affordableMaxTokens={ex.AffordableMaxTokens?.ToString() ?? "n/a"}; " +
                $"retryAfter={ex.RetryAfter?.ToString() ?? "n/a"}; detail={Safe(ex.Message, max)}";
            return facts.Length <= max ? facts : facts[..Math.Max(0, max - 1)] + "…";
        }

        public static string ToPayloadJson(RemoteLLMException ex) => JsonSerializer.Serialize(new
        {
            kind = ex.Kind.ToString(),
            provider = Safe(ex.Provider, 120),
            model = Safe(ex.Model, 240),
            httpStatus = ex.StatusCode.HasValue ? (int?)ex.StatusCode.Value : null,
            requestedMaxTokens = ex.RequestedMaxTokens,
            affordableMaxTokens = ex.AffordableMaxTokens,
            retryAfterSeconds = ex.RetryAfter?.TotalSeconds,
            retryable = ex.IsRetryable,
            detail = Safe(ex.Message, 2_000),
        });

        public static string SafeDetail(string? text, int max = 1_500) => Safe(text, max);

        /// <summary>Some legacy/local KliveLLM paths return Success=false instead of throwing the
        /// structured remote exception used by HTTP providers. Convert that result at the Demiurge
        /// boundary so the timeline never collapses back to an opaque "InvalidRequest" or generic
        /// Exception. Unknown unsuccessful responses are treated as retryable provider availability
        /// failures; explicit configuration/auth/request failures remain action-required.</summary>
        public static RemoteLLMException FromUnsuccessfulResponse(string? detail, string? model,
            int? requestedMaxTokens = null)
        {
            string message = Safe(detail, 2_000);
            string lower = message.ToLowerInvariant();
            // Status codes only count as whole numbers that are not durations, ports or source line
            // numbers: "timed out after 14020 ms" or ":line 4012" must not read as a 402 or 401.
            int? code = null;
            foreach (Match candidate in StatusCodePattern().Matches(lower))
            {
                code = int.Parse(candidate.Groups["status"].Value, System.Globalization.CultureInfo.InvariantCulture);
                break;
            }
            RemoteLLMFailureKind kind = lower switch
            {
                _ when code == 402
                    || lower.Contains("payment required", StringComparison.Ordinal)
                    || lower.Contains("insufficient credit", StringComparison.Ordinal)
                    || lower.Contains("can afford", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.InsufficientProviderCredit,
                _ when code == 429
                    || lower.Contains("rate limit", StringComparison.Ordinal)
                    || lower.Contains("throttl", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.RateLimited,
                _ when code is 401 or 403
                    || lower.Contains("unauthor", StringComparison.Ordinal)
                    || lower.Contains("authentication", StringComparison.Ordinal)
                    || lower.Contains("api key", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.Authentication,
                _ when lower.Contains("empty response", StringComparison.Ordinal)
                    || lower.Contains("empty completion", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.EmptyResponse,
                _ when lower.Contains("timeout", StringComparison.Ordinal)
                    || lower.Contains("timed out", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.Timeout,
                _ when lower.Contains("model not available", StringComparison.Ordinal)
                    || lower.Contains("model unavailable", StringComparison.Ordinal)
                    || lower.Contains("model not found", StringComparison.Ordinal)
                    || lower.Contains("local model not available", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.ModelUnavailable,
                _ when code == 400
                    || lower.Contains("bad request", StringComparison.Ordinal)
                    || lower.Contains("invalid request", StringComparison.Ordinal)
                    || lower.Contains("tool session not found", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.InvalidRequest,
                _ when lower.Contains("network", StringComparison.Ordinal)
                    || lower.Contains("dns", StringComparison.Ordinal)
                    || lower.Contains("connection", StringComparison.Ordinal)
                    => RemoteLLMFailureKind.Network,
                _ => RemoteLLMFailureKind.ProviderUnavailable,
            };
            HttpStatusCode? status = code.HasValue ? (HttpStatusCode)code.Value : null;
            string provider = lower.Contains("openrouter", StringComparison.Ordinal) ? "OpenRouter"
                : lower.Contains("custom openai", StringComparison.Ordinal) ? "CustomOpenAI"
                : lower.Contains("huggingface", StringComparison.Ordinal) ? "HuggingFace"
                : "KliveLLM";
            return new RemoteLLMException(kind,
                message.Length == 0 ? "KliveLLM returned Success=false without an error detail." : message,
                provider, Safe(model, 240), status, requestedMaxTokens);
        }

        private static string Safe(string? text, int max)
        {
            string value = text ?? "";
            value = BearerPattern().Replace(value, "Bearer [REDACTED]");
            value = SecretAssignmentPattern().Replace(value, "$1=[REDACTED]");
            value = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return value.Length <= max ? value : value[..Math.Max(0, max - 1)] + "…";
        }

        // A 4xx/5xx that is not part of a longer number, a decimal, a "line N"/"port N" reference or a
        // duration such as "500 ms".
        [GeneratedRegex(@"(?<![\d.])(?<!line\s)(?<!port\s)(?<status>[45]\d{2})(?!\d|\.\d)(?!\s*(?:ms|milliseconds|s|sec|secs|seconds)\b)", RegexOptions.CultureInvariant)]
        private static partial Regex StatusCodePattern();

        [GeneratedRegex(@"(?i)Bearer\s+[A-Za-z0-9._~+\-/=]+", RegexOptions.CultureInvariant)]
        private static partial Regex BearerPattern();

        [GeneratedRegex(@"(?i)\b(api[_-]?key|token|authorization)\s*[:=]\s*[^\s,;]+", RegexOptions.CultureInvariant)]
        private static partial Regex SecretAssignmentPattern();
    }
}
