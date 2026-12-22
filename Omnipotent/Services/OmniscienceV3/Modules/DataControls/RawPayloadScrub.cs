using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Omnipotent.Services.OmniscienceV3.Modules.DataControls
{
    /// <summary>
    /// Takes forgotten accounts out of somebody else's stored platform payload (<c>messages.raw_json</c>, N20). A Discord
    /// message carries the user objects it mentions and a copy of the message it replies to (its author and its text): the
    /// mention rows of a forgotten person are not kept, and neither may the payload keep them.
    /// <para>Structural and platform-neutral: any object whose <c>id</c> is one of the forgotten accounts or one of their
    /// messages, or whose <c>author</c> or <c>user</c> is one of the accounts, leaves the payload (an array drops it, a
    /// property becomes null). The message itself, the root, always stays.</para>
    /// </summary>
    public static class RawPayloadScrub
    {
        private static readonly string[] WhoKeys = { "author", "user" };

        /// <param name="json">The stored payload.</param>
        /// <param name="userIds">Platform user ids of the forgotten accounts (the native part of their identity ids).</param>
        /// <param name="messageIds">Platform message ids of their messages, if known: a quoted copy of one goes too.</param>
        /// <returns>The payload without them, or null when it does not name them (keep it as it is).</returns>
        public static string? Scrub(string? json, IReadOnlySet<string> userIds, IReadOnlySet<string>? messageIds = null)
        {
            if (string.IsNullOrEmpty(json) || userIds.Count + (messageIds?.Count ?? 0) == 0) return null;
            // Most payloads name none of them: only those that contain one of the ids at all are parsed.
            if (!userIds.Any(id => json.Contains(id, StringComparison.Ordinal)) && !(messageIds?.Any(id => json.Contains(id, StringComparison.Ordinal)) ?? false)) return null;
            JsonNode? root;
            try { root = JsonNode.Parse(json); }
            catch (JsonException) { return null; /* not JSON this can read: nothing structural to take out */ }
            if (root == null) return null;
            return Walk(root, userIds, messageIds) ? root.ToJsonString() : null;
        }

        private static bool Walk(JsonNode node, IReadOnlySet<string> userIds, IReadOnlySet<string>? messageIds)
        {
            bool changed = false;
            if (node is JsonObject o)
            {
                foreach (string key in o.Select(kv => kv.Key).ToList())
                {
                    if (o[key] is not { } child) continue;
                    if (Names(child, userIds, messageIds)) { o[key] = null; changed = true; }
                    else changed |= Walk(child, userIds, messageIds);
                }
            }
            else if (node is JsonArray a)
            {
                for (int i = a.Count - 1; i >= 0; i--)
                {
                    if (a[i] is not { } child) continue;
                    if (Names(child, userIds, messageIds)) { a.RemoveAt(i); changed = true; }
                    else changed |= Walk(child, userIds, messageIds);
                }
            }
            return changed;
        }

        private static bool Names(JsonNode node, IReadOnlySet<string> userIds, IReadOnlySet<string>? messageIds)
        {
            if (node is not JsonObject o) return false;
            if (IdOf(o["id"]) is { } id && (userIds.Contains(id) || messageIds?.Contains(id) == true)) return true;
            foreach (string key in WhoKeys)
                if (o[key] is JsonObject who && IdOf(who["id"]) is { } w && userIds.Contains(w)) return true;
            return false;
        }

        private static string? IdOf(JsonNode? node) => node is JsonValue v
            ? v.TryGetValue(out string? s) ? s : v.TryGetValue(out long l) ? l.ToString(CultureInfo.InvariantCulture) : null
            : null;
    }
}
