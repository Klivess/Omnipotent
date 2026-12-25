using System.Text.RegularExpressions;
using Omnipotent.Services.OmniBlox.Core;

namespace Omnipotent.Services.OmniBlox.Marketing
{
    /// <summary>
    /// A game's genre in Roblox's own list (experience-genre-api, taxonomy 1), worked out from the genre the studio wrote
    /// in its own words. Roblox does not rate an experience that has none; the owner can change it in the Creator Dashboard.
    /// </summary>
    public static class RobloxGenre
    {
        /// <summary>Roblox's genre and the words that mean it, the more telling ones first.</summary>
        private static readonly (string Genre, string Words)[] Known =
        {
            ("tower_defense", "tower defen[cs]e"),
            ("escape_room", "escape room"),
            ("tower_obby", "tower obby|obby tower|tower climb"),
            ("runner", "endless runner|runner"),
            ("classic_obby", "obby|obbies|parkour|platformer|obstacle course"),
            ("tycoon", "tycoon"),
            ("childhood_game", "hide and seek|hide-and-seek|tag|freeze tag|playground"),
            ("minigame", "mini-?games?|party"),
            ("quiz", "quiz|trivia"),
            ("racing", "racing|racer|race|kart"),
            ("sports", "sports?|football|soccer|basketball|golf"),
            ("pet_care", "pet care|vet"),
            ("dress_up", "dress[- ]up|fashion|makeover"),
            ("animal_sim", "animal sim(ulator)?"),
            ("life", "role-?play|town life|life sim(ulator)?"),
            ("idle", "idle|afk"),
            ("incremental_simulator", "simulator|incremental|clicker|collect(ing|ion|or)?|farm(ing)?|harvest(ing)?|mining|smash(ing)?|squash(ing)?|pets?"),
            ("turn_based_rpg", "turn[- ]based"),
            ("action_rpg", "rpg|dungeons?"),
            ("escape", "horror|escape|surviv(e|al)"),
            ("battlegrounds_and_fighting", "fighting|battlegrounds?|combat|sword|brawler"),
            ("other_puzzle", "puzzles?"),
            ("sandbox", "sandbox|building"),
            ("exploration", "adventure|explor(e|ing|ation)|quest"),
        };

        public const string Fallback = "other_party_and_casual";

        /// <summary>The genre the studio gave the game decides; its pitch and title only when that says nothing Roblox knows.</summary>
        public static string For(GameDossier game) =>
            Match(game.Store.Genre) ?? Match(game.Brief?.Genre) ?? Match($"{game.Store.Title} {game.Brief?.Pitch} {game.Brief?.CoreLoop}") ?? Fallback;

        private static string? Match(string? text) =>
            string.IsNullOrWhiteSpace(text) ? null : Known.FirstOrDefault(k => Regex.IsMatch(text, $@"\b(?:{k.Words})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).Genre;
    }
}
