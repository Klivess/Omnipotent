using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.Omniscience.Replica
{
    /// <summary>
    /// Deterministic style enforcement after generation: instead of hoping the LLM
    /// complies with the voice rulebook, the person's measured habits (casing, terminal
    /// punctuation, laughter tokens) are applied mechanically. The habits, and the
    /// thresholds behind them, come from <see cref="ReplicaTemporalAnalyzer.ComputeStyle"/>
    /// for the era and context of the turn; this class measures nothing itself.
    /// Conservative by design — only strong habits are applied.
    /// </summary>
    public class ReplicaStylePostProcessor
    {
        private static readonly Regex LaughToken = new(
            @"\b(lo+l+|lmao+|rofl|(?:ha){2,}|(?:he){2,}|ke+k+|x+d+)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // The database is not read here; the parameter stays because the chat orchestrator passes it.
        public ReplicaStylePostProcessor(OmniscienceDb _) { }

        /// <summary>Applies the exact era/facet style measured for this turn.</summary>
        public string Apply(ReplicaStyleProfile style, string draft)
        {
            if (string.IsNullOrWhiteSpace(draft)) return draft;
            if (style.SampleSize < 50) return draft; // not enough data to enforce anything
            string text = draft.Trim();

            // Casing: if they almost never start with a capital, neither does the replica.
            if (style.LowercaseStartRate >= 0.75)
            {
                text = string.Join("\n", text.Split('\n').Select(line =>
                {
                    string t = line.TrimStart();
                    return t.Length > 0 && char.IsUpper(t[0]) && !t.StartsWith("I ") && !t.StartsWith("I'")
                        ? line.Replace(t, char.ToLowerInvariant(t[0]) + t[1..])
                        : line;
                }));
            }

            // Terminal punctuation: chat-casual people don't end with a full stop.
            if (style.TerminalPeriodRate <= 0.15 && text.EndsWith('.') && !text.EndsWith("..."))
                text = text[..^1];

            // Laughter: swap generated laugh tokens to their dominant family.
            if (!string.IsNullOrEmpty(style.DominantLaughFamily))
            {
                string replacement = style.DominantLaughFamily switch
                {
                    "lol" => "lol",
                    "lmao" => "lmao",
                    "haha" => "haha",
                    "hehe" => "hehe",
                    "kek" => "kek",
                    "xd" => "xd",
                    "rofl" => "rofl",
                    _ => "",
                };
                if (replacement.Length > 0)
                    text = LaughToken.Replace(text, m =>
                        Classify(m.Value) == style.DominantLaughFamily ? m.Value : replacement);
            }

            return text;
        }

        private static string Classify(string token)
        {
            string low = token.ToLowerInvariant();
            if (low.StartsWith("lol")) return "lol";
            if (low.StartsWith("lmao")) return "lmao";
            if (low.StartsWith("rofl")) return "rofl";
            if (low.StartsWith("ha")) return "haha";
            if (low.StartsWith("he")) return "hehe";
            if (low.StartsWith("ke")) return "kek";
            return "xd";
        }
    }
}
