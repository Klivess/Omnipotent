using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveRAG
{
    /// <summary>
    /// Someone whose mentions in Klives' own records are to be withheld.
    /// </summary>
    /// <param name="PersonId">Kept with what is withheld so that it can be released again; null for someone erased, whose
    /// id may not be kept.</param>
    /// <param name="Names">What they are shown as: a text that says one of these names them.</param>
    /// <param name="Others">Their other names, nicknames and account names. These back up a name that is also an ordinary
    /// word; on their own only a distinctive account name counts.</param>
    public sealed record NamedPerson(string? PersonId, IReadOnlyCollection<string> Names, IReadOnlyCollection<string> Others);

    /// <summary>
    /// Decides whether a text names a person. Names are matched as whole words in their exact casing, and one that is
    /// also an ordinary word ("Will", "Mark", "May") counts only beside another of the person's names: withholding every
    /// reply that says "Will do" would lose Klives' own records and protect nobody.
    /// </summary>
    internal sealed class PersonNames
    {
        /// <summary>A name to look for, and what must stand beside it (nothing when it is enough on its own).</summary>
        internal sealed record Clue(string Name, Regex Match, IReadOnlyList<(string Name, Regex Match)> Beside, bool NeedsBeside);

        private const int MinNameChars = 3;

        /// <summary>First names that are ordinary words too, and words every conversation holds. Function words come from
        /// <see cref="HybridRetriever.StopWords"/>, and the repository's documents supply the words of Klives' own work.</summary>
        private static readonly HashSet<string> WordNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "ace", "amber", "angel", "april", "art", "ash", "august", "autumn", "bear", "bill", "blaze", "blue", "brook", "buck",
            "bud", "buddy", "carter", "cash", "chance", "charity", "chase", "chip", "clay", "cliff", "cooper", "crystal",
            "daisy", "dale", "dash", "dawn", "dean", "destiny", "don", "drew", "duke", "earl", "echo", "eve", "faith", "fern",
            "flash", "ford", "forest", "fox", "frank", "gay", "gene", "ghost", "ginger", "glen", "grace", "grant", "guy", "harry",
            "hawk", "hazel", "heather", "holly", "honey", "hope", "hunter", "iris", "ivy", "jack", "jade", "jet", "josh", "joy",
            "june", "king", "kit", "lance", "lane", "lily", "link", "major", "mark", "mason", "max", "may", "melody", "mercy",
            "miles", "misty", "moon", "nick", "norm", "nova", "olive", "parker", "pat", "patience", "pearl", "penny", "phoenix",
            "pierce", "pilot", "prince", "queen", "ranger", "ray", "reed", "rich", "ridge", "river", "rob", "robin", "rocky", "rose",
            "rosemary", "ruby", "rusty", "sage", "sandy", "scout", "serenity", "shadow", "sky", "spike", "star", "stone", "storm",
            "sue", "summer", "sunny", "tanner", "trinity", "victor", "violet", "wade", "ward", "will", "wolf", "woody",
            "admin", "agent", "anonymous", "assistant", "boss", "bot", "bro", "dad", "friend", "klive", "kliveagent", "klives",
            "me", "mom", "mum", "nobody", "someone", "steward", "system", "unknown", "user",
        };

        /// <summary>A name's words without what only decorates them ("Jane 🌸" is "Jane").</summary>
        private static string Bare(string? name) =>
            string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => Regex.Replace(w, @"^[^\p{L}\p{N}_]+|[^\p{L}\p{N}_]+$", "")).Where(w => w.Length > 0));

        private static Regex Whole(string bare, bool anyCase) =>
            new(@"(?<![\p{L}\p{N}_])" + string.Join(@"\s+", bare.Split(' ').Select(Regex.Escape)) + @"(?![\p{L}\p{N}_])",
                RegexOptions.CultureInvariant | (anyCase ? RegexOptions.IgnoreCase : RegexOptions.None));

        /// <summary>Whether <paramref name="text"/> uses this word in lower case, as one uses a word rather than a name.</summary>
        internal static bool UsesAsWord(string text, string word) => Whole(word.ToLowerInvariant(), anyCase: false).IsMatch(text);

        /// <summary>An account name ("jane_d", "wolf92") or a platform's number for an account, rather than a word or a figure.</summary>
        private static bool HandleShaped(string bare) =>
            !bare.Contains(' ') && (bare.All(char.IsDigit) ? bare.Length >= 10 : bare.Length >= 5 && bare.Any(c => c == '_' || char.IsDigit(c)));

        /// <summary>What to look for to find this person. <paramref name="usedAsWord"/> says whether Klives' own documents
        /// use a word (given in lower case) as an ordinary one.</summary>
        internal static List<Clue> CluesFor(NamedPerson person, Func<string, bool> usedAsWord)
        {
            bool Ordinary(string bare)
            {
                if (bare.All(char.IsDigit)) return !HandleShaped(bare);
                var words = bare.Split(' ');
                // "Mark Young", written so, is a name; "big man" may be anything.
                if (words.Length > 1 && !words.Any(w => char.IsLower(w[0]))) return false;
                return words.All(w => w.Length < MinNameChars || WordNames.Contains(w) || HybridRetriever.StopWords.Contains(w.ToLowerInvariant())
                    || usedAsWord(w.ToLowerInvariant()));
            }

            static List<string> Distinct(IEnumerable<string> names) =>
                names.Select(Bare).Where(n => n.Length >= MinNameChars).Distinct(StringComparer.Ordinal).ToList();

            var names = Distinct(person.Names);
            var others = Distinct(person.Others.Concat(person.Names));
            var telling = others.Where(o => !Ordinary(o)).ToList();
            var clues = new List<Clue>();
            foreach (string name in names)
            {
                bool ordinary = Ordinary(name);
                var beside = !ordinary ? new List<(string, Regex)>()
                    : telling.Where(o => !string.Equals(o, name, StringComparison.OrdinalIgnoreCase)).Select(o => (o, Whole(o, anyCase: true))).ToList();
                if (ordinary && beside.Count == 0) continue; // nothing to tell the person from the word
                clues.Add(new Clue(name, Whole(name, anyCase: false), beside, ordinary));
            }
            foreach (string handle in telling.Where(o => HandleShaped(o) && !names.Contains(o)))
                clues.Add(new Clue(handle, Whole(handle, anyCase: false), Array.Empty<(string, Regex)>(), NeedsBeside: false));
            return clues;
        }

        internal static bool Names(Clue clue, string text) =>
            clue.Match.IsMatch(text) && (!clue.NeedsBeside || clue.Beside.Any(b => b.Match.IsMatch(text)));
    }
}
