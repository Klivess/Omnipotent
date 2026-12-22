using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.KlivesWorkoutManager
{
    /// <summary>Checks on a workout delivery before it may cost a Hevy API call.</summary>
    public static class WorkoutWebhook
    {
        /// <summary>True when no secret is set, or the Authorization header carries it (bare or as a Bearer token).</summary>
        public static bool IsAuthorised(string? secret, string? authorizationHeader)
        {
            if (string.IsNullOrWhiteSpace(secret)) return true;
            byte[] expected = Hash(secret);
            string given = authorizationHeader ?? "";
            // Hevy sends the header exactly as typed on its site, so either side may include "Bearer ".
            return CryptographicOperations.FixedTimeEquals(expected, Hash(given));

            static byte[] Hash(string value)
            {
                value = value.Trim();
                if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) value = value[7..].Trim();
                return SHA256.HashData(Encoding.UTF8.GetBytes(value));
            }
        }

        /// <summary>The workout id in a delivery body, or null when the body is not one. Hevy's ids are UUIDs.</summary>
        public static string? ReadWorkoutId(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                return JToken.Parse(body) is JObject json && json["workoutId"] is JValue { Type: JTokenType.String } value
                    && Guid.TryParseExact((string?)value, "D", out var id) ? id.ToString("D") : null;
            }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>A sliding-window limit per caller and over all callers together.</summary>
    public sealed class WebhookLimiter
    {
        private readonly int perCaller;
        private readonly int overall;
        private readonly TimeSpan window;
        private readonly Func<DateTime> utcNow;
        private readonly Queue<(DateTime At, string Caller)> taken = new();

        public WebhookLimiter(int perCaller, int overall, TimeSpan window, Func<DateTime>? utcNow = null)
        {
            this.perCaller = perCaller;
            this.overall = overall;
            this.window = window;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public bool TryTake(string caller)
        {
            lock (taken)
            {
                DateTime now = utcNow();
                while (taken.Count > 0 && now - taken.Peek().At >= window) taken.Dequeue();
                if (taken.Count >= overall || taken.Count(t => t.Caller == caller) >= perCaller) return false;
                taken.Enqueue((now, caller));
                return true;
            }
        }
    }
}
