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
            int? code = ReadStatusCode(lower);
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

        /// <summary>
        /// Status codes only count as whole numbers that are not durations, counts, ports or positions:
        /// "timed out after 14020 ms", "at character 402." or "429 tokens" must not read as a status.
        /// A number named by "HTTP", "status" or "error" wins over a bare one, and within each a code
        /// providers really send wins over any other 4xx/5xx.
        /// </summary>
        private static int? ReadStatusCode(string lower)
        {
            static bool Recognised(int code) => code is 400 or 401 or 402 or 403 or 429 or >= 500 and <= 504 or >= 520 and <= 530;
            static List<int> Codes(Regex pattern, string text) => pattern.Matches(text)
                .Select(m => int.Parse(m.Groups["status"].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
            foreach (var codes in new[] { Codes(LabelledStatusPattern(), lower), Codes(StatusCodePattern(), lower) })
            {
                if (codes.Count == 0) continue;
                int preferred = codes.FirstOrDefault(Recognised);
                return preferred != 0 ? preferred : codes[0];
            }
            return null;
        }

        private static string Safe(string? text, int max)
        {
            string value = text ?? "";
            value = BearerPattern().Replace(value, "Bearer [REDACTED]");
            value = SecretAssignmentPattern().Replace(value, "$1=[REDACTED]");
            value = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return value.Length <= max ? value : value[..Math.Max(0, max - 1)] + "…";
        }

        // What may not follow a status: more of the same word or number, or a unit that makes it a count or duration.
        private const string NotACount = @"(?!\w|[.,]\d)(?!\s*(?:(?:input|output|prompt|completion|total|max|new)\s+)?(?:ms|milliseconds?|s|secs?|seconds?|minutes?|bytes|kb|mb|chars?|characters?|tokens?)\b)";

        // "HTTP 429", "HTTP/1.1 429", "status code: 401", "error 402", "error:429".
        [GeneratedRegex(@"\b(?:http(?:/\d(?:\.\d)?)?|(?:status|error)(?:[ _]?code)?)[\W_]{0,4}(?<status>[45]\d{2})" + NotACount, RegexOptions.CultureInvariant)]
        private static partial Regex LabelledStatusPattern();

        // A bare 4xx/5xx that is not part of a word or longer number, a "line N"/"character N"/"max_tokens N"
        // reference, or the port in "host:N".
        [GeneratedRegex(@"(?<![\w.]|\d,|[\w\]]:)(?<!\b(?:line|port|position|pos|column|col|character|char|offset|index|\w*tokens?)(?:\s+(?:of|to|is|was))?[""']?[ =:]{1,3})(?<status>[45]\d{2})" + NotACount, RegexOptions.CultureInvariant)]
        private static partial Regex StatusCodePattern();

        [GeneratedRegex(@"(?i)Bearer\s+[A-Za-z0-9._~+\-/=]+", RegexOptions.CultureInvariant)]
        private static partial Regex BearerPattern();

        [GeneratedRegex(@"(?i)\b(api[_-]?key|token|authorization)\s*[:=]\s*[^\s,;]+", RegexOptions.CultureInvariant)]
        private static partial Regex SecretAssignmentPattern();
    }
}
