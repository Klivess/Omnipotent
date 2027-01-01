using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Scheduler
{
    /// <summary>
    /// One named recurring job: an id, a cron expression, and the name of an allow-listed action
    /// with an optional text payload. It is NOT a command line: <see cref="Action"/> must be a
    /// name some service registered in code (SchedulerService.RegisterAction), so a schedule can
    /// never become "run this string".
    /// </summary>
    public sealed class SchedulerTask
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>Five-field cron (minute hour day-of-month month day-of-week), evaluated in UTC.</summary>
        public string Cron { get; set; } = "";
        /// <summary>An allow-listed action name, e.g. "timemanager.prefire".</summary>
        public string Action { get; set; } = "";
        public string Payload { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public string? CreatedBy { get; set; }
        public DateTime? LastRunAtUtc { get; set; }
        public string? LastRunOutcome { get; set; }
        public long RunCount { get; set; }
        public long FailureCount { get; set; }
    }

    /// <summary>One firing of a schedule, as it appears in the bounded run log.</summary>
    public sealed class SchedulerRunRecord
    {
        public string Id { get; set; } = "";
        public string TaskId { get; set; } = "";
        public string TaskName { get; set; } = "";
        public string Action { get; set; } = "";
        public DateTime ScheduledForUtc { get; set; }
        public DateTime StartedAtUtc { get; set; }
        public bool Ok { get; set; }
        public string? Outcome { get; set; }
        public long DurationMs { get; set; }
        /// <summary>True when a person fired it with /scheduler/tasks/run rather than the clock.</summary>
        public bool Manual { get; set; }
    }

    /// <summary>What an action handler is given when its schedule fires.</summary>
    public sealed class SchedulerActionContext
    {
        public string TaskId { get; set; } = "";
        public string TaskName { get; set; } = "";
        public string Action { get; set; } = "";
        public string Payload { get; set; } = "";
        public bool Manual { get; set; }
        public DateTime OccurredAtUtc { get; set; }
    }

    /// <summary>
    /// Every rule of the scheduler that can be decided without a clock, a socket or a database:
    /// what a task name may be, what a payload may be, which cron expression is acceptable and
    /// when a schedule next fires. The service, the routes and the contract tests all call these.
    /// </summary>
    public static class SchedulerRules
    {
        public const int MaxTasks = 200;
        public const int MaxNameLength = 64;
        public const int MaxPayloadLength = 2000;
        public const int MaxRunsRetained = 200;
        public const int MaxCronLength = 200;
        /// <summary>
        /// Prefix of the TimeManager task name that carries a schedule's next firing. TimeManager
        /// keys a waiting task (and its .omnitask file) by name, so one schedule is one name.
        /// </summary>
        public const string TimeTaskPrefix = "scheduler-";
        /// <summary>The built-in action that only records that the schedule fired.</summary>
        public const string NoopAction = "noop";
        /// <summary>Fires a named TimeManager task now (TimeManager.PrefireTask).</summary>
        public const string PrefireAction = "timemanager.prefire";

        private static readonly Regex NameFormat = new(@"^[a-z0-9][a-z0-9_.-]*$", RegexOptions.Compiled);

        public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

        /// <summary>The TimeManager task name that carries this schedule's next firing.</summary>
        public static string TimeTaskName(string taskId) => TimeTaskPrefix + taskId;

        /// <summary>True when a TimeManager task name belongs to a schedule (the due handler
        /// ignores every other task: the clock is shared with the rest of the platform).</summary>
        public static bool IsOwnTimeTask(string? timeTaskName) =>
            !string.IsNullOrEmpty(timeTaskName) && timeTaskName.StartsWith(TimeTaskPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>Lower-cases and trims a task name. A name is the human handle AND must be
        /// unique (ignoring case), like a TimeManager task name.</summary>
        public static bool TryNormalizeName(string? raw, out string name, out string? error)
        {
            name = "";
            error = null;
            string text = (raw ?? "").Trim().ToLowerInvariant();
            if (text.Length == 0) { error = "'name' is required."; return false; }
            if (text.Length > MaxNameLength)
            {
                error = $"'name' is too long ({MaxNameLength} characters at most).";
                return false;
            }
            if (!NameFormat.IsMatch(text))
            {
                error = "'name' may only use lowercase letters, digits and the characters _ . - (it must start with a letter or digit).";
                return false;
            }
            name = text;
            return true;
        }

        public static bool IsValidName(string? name) => TryNormalizeName(name, out _, out _);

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

        /// <summary>Parses a cron expression and reports the next UTC time it fires after
        /// <paramref name="afterUtc"/>. The one gate every create/update route goes through.</summary>
        public static bool TryNextDueUtc(string? cron, DateTime afterUtc, out DateTime nextUtc, out string? error)
        {
            nextUtc = default;
            if (!CronExpression.TryParse(cron, out CronExpression? parsed, out error) || parsed == null)
                return false;
            DateTime? next = parsed.NextOccurrenceUtc(afterUtc);
            if (next == null)
            {
                error = "That cron expression never fires.";
                return false;
            }
            nextUtc = DateTime.SpecifyKind(next.Value, DateTimeKind.Utc);
            return true;
        }

        /// <summary>The ISO-8601 UTC text every route and log line uses.</summary>
        public static string Iso(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        public static string Iso(DateTime? utc) => utc.HasValue ? Iso(utc.Value) : null!;

        /// <summary>How many times the expression fires in the next <paramref name="days"/> days:
        /// used by the create route's sanity reply and by the tests (a schedule that fires 1440
        /// times a day is legitimate but worth showing back to whoever made it).</summary>
        public static int CountOccurrences(string? cron, DateTime fromUtc, int days)
        {
            if (days <= 0) return 0;
            if (!CronExpression.TryParse(cron, out CronExpression? parsed, out _) || parsed == null) return 0;
            DateTime limit = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc).AddDays(days);
            DateTime cursor = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
            int count = 0;
            while (count < 100000)
            {
                DateTime? next = parsed.NextOccurrenceUtc(cursor);
                if (next == null || next.Value > limit) break;
                count++;
                cursor = next.Value;
            }
            return count;
        }
    }

    /// <summary>
    /// The bounded run log: the newest <see cref="SchedulerRules.MaxRunsRetained"/> firings, oldest
    /// dropped first. In memory only (the same shape as the event-delivery log), guarded by a lock
    /// so the reader route and the firing thread can use it at once.
    /// </summary>
    public sealed class BoundedRunLog
    {
        private readonly object gate = new();
        private readonly List<SchedulerRunRecord> records = new();
        private readonly int capacity;

        public BoundedRunLog(int capacity = SchedulerRules.MaxRunsRetained)
        {
            this.capacity = capacity < 1 ? 1 : capacity;
        }

        public int Count { get { lock (gate) return records.Count; } }

        public void Add(SchedulerRunRecord record)
        {
            if (record == null) return;
            lock (gate)
            {
                records.Add(record);
                while (records.Count > capacity) records.RemoveAt(0);
            }
        }

        /// <summary>Newest first; optionally only one task's runs.</summary>
        public List<SchedulerRunRecord> Snapshot(string? taskId = null, int limit = 50)
        {
            if (limit <= 0) limit = 50;
            if (limit > SchedulerRules.MaxRunsRetained) limit = SchedulerRules.MaxRunsRetained;
            lock (gate)
            {
                IEnumerable<SchedulerRunRecord> source = records;
                if (!string.IsNullOrWhiteSpace(taskId))
                    source = source.Where(r => string.Equals(r.TaskId, taskId, StringComparison.Ordinal));
                var list = source.Reverse().Take(limit).ToList();
                return list;
            }
        }
    }

    /// <summary>
    /// The one JSON body reader this service uses, so no POST route can turn a wrong-typed or
    /// missing field into a 500 that echoes a .NET cast error. Parsing goes through JsonTextReader
    /// with DateParseHandling.None (the StimulusHookStore idiom), so a field that is only a
    /// timestamp stays the string it was typed as.
    ///
    /// When the shared Omnipotent/Services/JsonBody.cs (PR #58) is merged this file is the only
    /// thing to delete: the service namespace Omnipotent.Services.Scheduler resolves that type
    /// through the enclosing namespace, and TryParse/Text/Flag/Int32 have the same shape.
    /// </summary>
    public static class SchedulerBody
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

        /// <summary>A string field. A number or boolean is refused with a message naming the field
        /// (never coerced). A Date token is rendered back to its round-trip ISO text.</summary>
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
