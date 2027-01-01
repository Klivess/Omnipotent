using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.WorkQueue
{
    /// <summary>
    /// Every rule of the work queue that can be decided without a database, a clock or a socket:
    /// what a queue/handler name and a payload may be, the attempt cap, the exponential backoff
    /// and which state changes are legal. The service, the routes and the contract tests all call
    /// these, so the test project pins exactly the rules the service enforces.
    /// </summary>
    public static class WorkQueueRules
    {
        public const int MaxItems = 2000;
        public const int MaxQueues = 64;
        public const int MaxQueueNameLength = 40;
        public const int MaxHandlerNameLength = 64;
        public const int MaxPayloadLength = 8000;
        public const int MaxDedupeKeyLength = 120;
        public const int MaxResultLength = 2000;
        public const int MaxErrorLength = 2000;
        public const int MinPriority = 0;
        public const int MaxPriority = 9;
        public const int DefaultPriority = 5;
        public const int MinAttempts = 1;
        public const int MaxAttemptsCap = 20;
        public const int DefaultMaxAttempts = 5;
        /// <summary>How long a worker may hold an item before the lease is up for reclaim.</summary>
        public const int DefaultLeaseSeconds = 60;
        /// <summary>First retry waits this long; each further attempt doubles it.</summary>
        public const int BackoffBaseSeconds = 30;
        /// <summary>No retry waits longer than this.</summary>
        public const int BackoffMaxSeconds = 3600;
        /// <summary>How many finished items are kept for a caller to read back (oldest pruned first).</summary>
        public const int MaxFinishedRetained = 500;
        public const string DefaultHandlerName = "noop";

        private static readonly Regex NameFormat = new(@"^[a-z0-9][a-z0-9_.-]*$", RegexOptions.Compiled);

        public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

        /// <summary>Upper-case-safe normalisation for a queue name; returns false with a reason.</summary>
        public static bool TryNormalizeQueue(string? raw, out string queue, out string? error)
        {
            queue = "";
            error = null;
            string text = (raw ?? "").Trim().ToLowerInvariant();
            if (text.Length == 0) { error = "'queue' is required."; return false; }
            if (text.Length > MaxQueueNameLength) { error = $"'queue' is too long ({MaxQueueNameLength} characters at most)."; return false; }
            if (!NameFormat.IsMatch(text)) { error = "'queue' may only use lowercase letters, digits and the characters _ . - (it must start with a letter or digit)."; return false; }
            queue = text;
            return true;
        }

        /// <summary>The handler name: an allow-listed name registered in code.</summary>
        public static bool TryNormalizeHandler(string? raw, out string handler, out string? error)
        {
            handler = "";
            error = null;
            string text = (raw ?? "").Trim().ToLowerInvariant();
            if (text.Length == 0) { error = "'handler' is required."; return false; }
            if (text.Length > MaxHandlerNameLength) { error = $"'handler' is too long ({MaxHandlerNameLength} characters at most)."; return false; }
            if (!NameFormat.IsMatch(text)) { error = "'handler' may only use lowercase letters, digits and the characters _ . - (it must start with a letter or digit)."; return false; }
            handler = text;
            return true;
        }

        public static bool IsValidQueue(string? queue) => TryNormalizeQueue(queue, out _, out _);
        public static bool IsValidHandler(string? handler) => TryNormalizeHandler(handler, out _, out _);

        /// <summary>Validates a text payload. Empty is fine; length and control characters are not.</summary>
        public static bool TryValidatePayload(string? raw, out string payload, out string? error)
        {
            payload = raw ?? "";
            error = null;
            if (payload.Length > MaxPayloadLength)
            {
                error = $"'payload' is too long ({MaxPayloadLength} characters at most).";
                return false;
            }
            foreach (char c in payload)
            {
                if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
                {
                    error = "'payload' contains a control character.";
                    return false;
                }
            }
            return true;
        }

        /// <summary>A dedupe key is optional; when present it is trimmed and length-checked.</summary>
        public static bool TryNormalizeDedupeKey(string? raw, out string? key, out string? error)
        {
            key = null;
            error = null;
            string text = (raw ?? "").Trim();
            if (text.Length == 0) return true;
            if (text.Length > MaxDedupeKeyLength)
            {
                error = $"'dedupeKey' is too long ({MaxDedupeKeyLength} characters at most).";
                return false;
            }
            foreach (char c in text)
            {
                if (char.IsControl(c)) { error = "'dedupeKey' contains a control character."; return false; }
            }
            key = text;
            return true;
        }

        /// <summary>Clamps a priority into 0..9; an out-of-range value is refused by the route.</summary>
        public static bool IsValidPriority(int priority) => priority >= MinPriority && priority <= MaxPriority;

        public static bool IsValidMaxAttempts(int maxAttempts) => maxAttempts >= MinAttempts && maxAttempts <= MaxAttemptsCap;

        /// <summary>True for the two states that mean "still outstanding".</summary>
        public static bool IsLiveState(string? state) =>
            string.Equals(state, WorkItemStates.Queued, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state, WorkItemStates.Leased, StringComparison.OrdinalIgnoreCase);

        /// <summary>True for the three terminal states.</summary>
        public static bool IsFinalState(string? state) =>
            string.Equals(state, WorkItemStates.Succeeded, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state, WorkItemStates.Dead, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state, WorkItemStates.Cancelled, StringComparison.OrdinalIgnoreCase);

        /// <summary>Only a queued (not yet leased) item can be withdrawn.</summary>
        public static bool CanCancel(string? state) =>
            string.Equals(state, WorkItemStates.Queued, StringComparison.OrdinalIgnoreCase);

        /// <summary>Only a dead item (or a cancelled one a caller wants back) can be retried.</summary>
        public static bool CanRetry(string? state) =>
            string.Equals(state, WorkItemStates.Dead, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state, WorkItemStates.Cancelled, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The wait before attempt <paramref name="attempt"/> (1-based) is tried again:
        /// BackoffBaseSeconds * 2^(attempt-1), capped at BackoffMaxSeconds. attempt &lt;= 1 gives
        /// the base wait. Pure integer arithmetic so it is exactly testable.
        /// </summary>
        public static int BackoffSecondsFor(int attempt)
        {
            if (attempt <= 1) return BackoffBaseSeconds;
            int doublings = Math.Min(attempt - 1, 16);
            long seconds = (long)BackoffBaseSeconds << doublings;
            return (int)Math.Min(seconds, BackoffMaxSeconds);
        }

        /// <summary>
        /// The earliest UTC instant a failed item may be tried again, given a jitter fraction in
        /// [0,1) (0.0 = no jitter, deterministic for tests). Jitter is added, never subtracted, so
        /// an item is never tried EARLIER than its backoff.
        /// </summary>
        public static DateTime NextNotBeforeUtc(DateTime failedAtUtc, int attempt, double jitterFraction = 0.0)
        {
            int seconds = BackoffSecondsFor(attempt);
            double jitter = seconds * Math.Clamp(jitterFraction, 0.0, 0.25);
            DateTime baseUtc = DateTime.SpecifyKind(failedAtUtc, DateTimeKind.Utc);
            return baseUtc.AddSeconds(seconds).AddSeconds(jitter);
        }

        /// <summary>Whether an item is due to be claimed at <paramref name="nowUtc"/>.</summary>
        public static bool IsDue(WorkItem item, DateTime nowUtc) =>
            string.Equals(item.State, WorkItemStates.Queued, StringComparison.Ordinal)
            && DateTime.SpecifyKind(item.NotBeforeUtc, DateTimeKind.Utc) <= DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);

        /// <summary>Whether a leased item's lease has run out (so it may be reclaimed).</summary>
        public static bool IsLeaseExpired(WorkItem item, DateTime nowUtc) =>
            string.Equals(item.State, WorkItemStates.Leased, StringComparison.Ordinal)
            && item.LeaseExpiresUtc.HasValue
            && DateTime.SpecifyKind(item.LeaseExpiresUtc.Value, DateTimeKind.Utc) <= DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);

        /// <summary>
        /// Picks the next item to claim: a due queued item first (highest priority, then oldest
        /// created), otherwise a leased item whose lease has expired (<see cref="IsLeaseExpired"/>).
        /// <paramref name="reclaimed"/> says whether the returned item is a reclaim.
        /// </summary>
        public static WorkItem? SelectNext(IEnumerable<WorkItem> items, DateTime nowUtc, out bool reclaimed, string? queue = null)
        {
            reclaimed = false;
            var all = items.Where(i => i != null).ToList();
            if (!string.IsNullOrWhiteSpace(queue))
                all = all.Where(i => string.Equals(i.Queue, queue, StringComparison.OrdinalIgnoreCase)).ToList();

            var due = all.Where(i => IsDue(i, nowUtc))
                .OrderByDescending(i => i.Priority)
                .ThenBy(i => i.CreatedAtUtc)
                .ThenBy(i => i.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (due != null) return due;

            var expired = all.Where(i => IsLeaseExpired(i, nowUtc))
                .OrderByDescending(i => i.Priority)
                .ThenBy(i => i.CreatedAtUtc)
                .ThenBy(i => i.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (expired != null) { reclaimed = true; return expired; }
            return null;
        }

        /// <summary>A queue snapshot a caller can read: how many items are in each state.</summary>
        public static Dictionary<string, int> CountsByState(IEnumerable<WorkItem> items)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal) { [WorkItemStates.Queued] = 0, [WorkItemStates.Leased] = 0 };
            foreach (var item in items)
            {
                if (item == null) continue;
                string key = string.IsNullOrEmpty(item.State) ? "unknown" : item.State;
                counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;
            }
            return counts;
        }

        public static string Iso(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        public static string Iso(DateTime? utc) => utc.HasValue ? Iso(utc.Value) : null!;

        /// <summary>Trims text to a stored field's limit (a handler's message is caller-influenced).</summary>
        public static string Clamp(string? text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string value = text!;
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}
