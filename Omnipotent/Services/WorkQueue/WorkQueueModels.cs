using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.WorkQueue
{
    /// <summary>
    /// The five states a work item can be in. Kept as strings so the persisted JSON, the HTTP
    /// responses and the logs all read the same.
    /// </summary>
    public static class WorkItemStates
    {
        /// <summary>Waiting for a worker.</summary>
        public const string Queued = "queued";
        /// <summary>A worker holds a lease on it right now (a lost lease is reclaimed).</summary>
        public const string Leased = "leased";
        /// <summary>The handler finished it.</summary>
        public const string Succeeded = "succeeded";
        /// <summary>Failed permanently, or ran out of attempts. Retryable by id.</summary>
        public const string Dead = "dead";
        /// <summary>Withdrawn before a worker took it.</summary>
        public const string Cancelled = "cancelled";
    }

    /// <summary>
    /// One unit of work any service can hand to the platform queue: a handler NAME (an
    /// allow-listed handler registered in code), a text payload, a priority, an optional
    /// dedupe key and how many attempts it may have.
    /// </summary>
    public sealed class WorkItem
    {
        public string Id { get; set; } = "";
        /// <summary>The producer's channel, e.g. "klivemail" or "omnitrader". Lower-case.</summary>
        public string Queue { get; set; } = "";
        /// <summary>Name of an allow-listed handler registered in code (WorkQueueService.RegisterHandler).</summary>
        public string Handler { get; set; } = "";
        public string Payload { get; set; } = "";
        /// <summary>Higher runs first. 0..9, default 5.</summary>
        public int Priority { get; set; } = 5;
        /// <summary>When non-empty: only one queued-or-leased item may exist with this key.</summary>
        public string? DedupeKey { get; set; }
        public int MaxAttempts { get; set; } = 5;
        public int Attempts { get; set; }
        public string State { get; set; } = WorkItemStates.Queued;
        /// <summary>Not due before this instant (a delay, or a retry's backoff).</summary>
        public DateTime NotBeforeUtc { get; set; } = DateTime.UtcNow;
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public string? CreatedBy { get; set; }
        public DateTime? LastAttemptAtUtc { get; set; }
        public DateTime? StartedAtUtc { get; set; }
        public DateTime? FinishedAtUtc { get; set; }
        public string? LeasedBy { get; set; }
        public DateTime? LeaseExpiresUtc { get; set; }
        public string? LastError { get; set; }
        public string? Result { get; set; }

        [JsonIgnore]
        public bool IsLive => WorkQueueRules.IsLiveState(State);
    }

    /// <summary>
    /// What a handler reports back. Success completes the item; Transient retries with
    /// exponential backoff (to the attempt cap, then dead); Permanent dead-letters it at once.
    /// </summary>
    public sealed class WorkQueueOutcome
    {
        public bool Ok { get; set; }
        public bool Transient { get; set; }
        public string? Message { get; set; }

        public static WorkQueueOutcome Success(string? message = null) =>
            new WorkQueueOutcome { Ok = true, Message = message };

        /// <summary>The work can succeed later (a provider was down, a lock was busy).</summary>
        public static WorkQueueOutcome RetryLater(string? message = null) =>
            new WorkQueueOutcome { Ok = false, Transient = true, Message = message };

        /// <summary>The work can never succeed as it is: dead-letter it now.</summary>
        public static WorkQueueOutcome Failed(string? message = null) =>
            new WorkQueueOutcome { Ok = false, Transient = false, Message = message };
    }

    /// <summary>What a handler is given when the queue runs an item for it.</summary>
    public sealed class WorkQueueHandlerContext
    {
        public string ItemId { get; set; } = "";
        public string Queue { get; set; } = "";
        public string Handler { get; set; } = "";
        public string Payload { get; set; } = "";
        public int Attempt { get; set; }
        public string Worker { get; set; } = "";
        public DateTime ClaimedAtUtc { get; set; }
    }

    /// <summary>
    /// The JSON body reader this service uses for every POST route, so a wrong-typed or a
    /// missing field answers 400 NAMING the field instead of a 500 that echoes a .NET cast error.
    /// Parsing goes through JsonTextReader with DateParseHandling.None (the StimulusHookStore
    /// idiom, StimulusHookStore.cs:82), so a field that is only a timestamp stays text.
    /// </summary>
    public static class WorkQueueBody
    {
        public static bool TryParse(string? raw, out JObject? body, out string? error)
        {
            body = null;
            error = null;
            if (string.IsNullOrWhiteSpace(raw)) { error = "A JSON request body is required."; return false; }
            try
            {
                using var reader = new JsonTextReader(new System.IO.StringReader(raw))
                {
                    DateParseHandling = DateParseHandling.None,
                };
                JToken token = JToken.ReadFrom(reader);
                if (!(token is JObject obj)) { error = "The request body must be a JSON object."; return false; }
                body = obj;
                return true;
            }
            catch (JsonException)
            {
                error = "The request body is not valid JSON.";
                return false;
            }
        }

        /// <summary>A string field. A number or a boolean is refused by NAME (never coerced).</summary>
        public static bool Text(JObject? body, string field, bool required, out string value, out string? error)
        {
            value = "";
            error = null;
            JToken? token = body?[field];
            if (token == null || token.Type == JTokenType.Null)
            {
                if (required) { error = $"'{field}' is required."; return false; }
                return true;
            }
            if (token.Type == JTokenType.String) { value = (string)token! ?? ""; return true; }
            if (token.Type == JTokenType.Date) { value = token.ToString(Formatting.None).Trim('"'); return true; }
            error = $"'{field}' must be a string.";
            return false;
        }

        /// <summary>A boolean field, accepted only as a real JSON boolean.</summary>
        public static bool Flag(JObject? body, string field, bool fallback, out bool value, out string? error)
        {
            value = fallback;
            error = null;
            JToken? token = body?[field];
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type == JTokenType.Boolean) { value = (bool)token!; return true; }
            error = $"'{field}' must be true or false.";
            return false;
        }

        /// <summary>An integer field: a JSON integer only, in range. Null/absent gives the fallback.</summary>
        public static bool Int32(JObject? body, string field, int fallback, out int value, out string? error)
        {
            value = fallback;
            error = null;
            JToken? token = body?[field];
            if (token == null || token.Type == JTokenType.Null) return true;
            if (token.Type == JTokenType.Integer)
            {
                long parsed = token.Value<long>();
                if (parsed < int.MinValue || parsed > int.MaxValue)
                {
                    error = $"'{field}' is out of range.";
                    return false;
                }
                value = (int)parsed;
                return true;
            }
            error = $"'{field}' must be a whole number.";
            return false;
        }
    }
}
