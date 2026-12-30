using System.Text.RegularExpressions;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Whether Klives was asked for the same help before, in other words, and what he wrote after that. An agent starts
    /// every conversation without the last one, so a request he had answered came back reworded days later.
    /// </summary>
    public static class StewardAskedBefore
    {
        internal static readonly TimeSpan Remembered = TimeSpan.FromDays(30);

        /// <param name="events">Requests for his help and his messages, oldest first.</param>
        /// <returns>The newest similar request and his first message after it, if there was one; null when he was not asked.</returns>
        public static (StewardEvent Request, StewardEvent? Answer)? Find(IReadOnlyList<StewardEvent> events, string what, DateTime now)
        {
            var asked = Words(what);
            if (asked.Count < 3) return null; // too little to compare
            for (int i = events.Count - 1; i >= 0; i--)
            {
                var earlier = events[i];
                if (earlier.Type != StewardEventTypes.HumanAssistanceRequested || now - earlier.Timestamp > Remembered) continue;
                var words = Words(earlier.Text ?? "");
                if (words.Count < 3) continue;
                int shared = asked.Count(words.Contains);
                // Of the shorter one: a request that adds a paragraph of reasons is still the same request.
                if (shared < 0.7 * Math.Min(asked.Count, words.Count) || shared < 0.35 * Math.Max(asked.Count, words.Count)) continue;
                return (earlier, events.Skip(i + 1).FirstOrDefault(e => e.Type == StewardEventTypes.KlivesMessage));
            }
            return null;
        }

        private static readonly HashSet<string> Everywhere = new(StringComparer.Ordinal)
        {
            "human", "assistance", "requested", "required", "klives", "please", "this", "that", "with", "from", "have", "need", "needs",
            "cannot", "because", "which", "into", "only", "will", "your", "account", "verification",
        };

        private static HashSet<string> Words(string text) =>
            Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}@._-]{4,}").Select(m => m.Value.Trim('.', '-', '_'))
                .Where(w => w.Length >= 4 && !Everywhere.Contains(w)).ToHashSet(StringComparer.Ordinal);
    }
}
