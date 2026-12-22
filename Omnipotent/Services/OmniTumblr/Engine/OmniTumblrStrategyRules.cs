using Omnipotent.Services.OmniTumblr.Api;
using Omnipotent.Services.OmniTumblr.Models;

namespace Omnipotent.Services.OmniTumblr.Engine
{
    /// <summary>Validation, normalization and presets for blog strategies.</summary>
    public static class OmniTumblrStrategyRules
    {
        /// <summary>
        /// The server folders a blog may post from, subfolders included (OmniSetting OmniTumblr_ContentRoots).
        /// What is in a blog's folder is shown to everyone who can see the blog and is posted publicly, so whoever
        /// edits a strategy must not be able to point it anywhere on the server. Empty allows none.
        /// </summary>
        public static IReadOnlyList<string> FolderRoots { get; set; } = Array.Empty<string>();

        /// <summary>The folder is one of <see cref="FolderRoots"/> or inside one, once ".." and the like are resolved.</summary>
        public static bool IsAllowedFolder(string? path)
        {
            if (FullPath(path) is not string full) return false;
            return FolderRoots.Select(FullPath).Any(root => root != null && (full.Equals(root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
        }

        private static string? FullPath(string? path)
        {
            string text = (path ?? "").Trim().Trim('"');
            try { return Path.IsPathFullyQualified(text) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)) : null; }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
        }

        public static readonly string[] PresetNames = { "weekly-memes", "daily-memes", "manual" };

        public static OmniTumblrStrategy Preset(string? name)
        {
            var strategy = OmniTumblrStrategy.CreateDefault();
            switch ((name ?? "weekly-memes").Trim().ToLowerInvariant())
            {
                case "daily-memes":
                    strategy.Slots = Enum.GetValues<DayOfWeek>().Select(d => new WeeklySlot(d, 18 * 60)).ToList();
                    break;
                case "manual":
                    strategy.Slots = new List<WeeklySlot>();
                    strategy.Source = ContentSourceKind.None;
                    strategy.CaptionMode = CaptionMode.None;
                    strategy.FixedTags = new List<string>();
                    break;
            }
            return strategy;
        }

        /// <summary>Trims and de-duplicates lists and clamps numbers into their allowed ranges (in place).</summary>
        public static OmniTumblrStrategy Normalize(OmniTumblrStrategy s)
        {
            s.TimeZone = string.IsNullOrWhiteSpace(s.TimeZone) ? "UTC" : s.TimeZone.Trim();
            s.Slots = (s.Slots ?? new())
                .Where(x => x != null)
                .Select(x => new WeeklySlot(x.Day, Math.Clamp(x.Minute, 0, 1439)))
                .GroupBy(x => (x.Day, x.Minute))
                .Select(g => g.First())
                .OrderBy(x => x.Day).ThenBy(x => x.Minute)
                .ToList();
            s.JitterMinutes = Math.Clamp(s.JitterMinutes, 0, 120);
            s.PlanAheadDays = Math.Clamp(s.PlanAheadDays, 1, 30);
            s.MaxPostsPerDay = Math.Clamp(s.MaxPostsPerDay, 1, 250);
            s.MinGapMinutes = Math.Clamp(s.MinGapMinutes, 0, 24 * 60);
            s.MissedSlotGraceHours = Math.Clamp(s.MissedSlotGraceHours, 0, 72);

            s.MemeScraper ??= new MemeScraperContentFilter();
            s.MemeScraper.Niches = CleanList(s.MemeScraper.Niches, 50);
            s.MemeScraper.Sources = CleanList(s.MemeScraper.Sources?.Select(x => x.Trim().TrimStart('@')), 200);
            s.MemeScraper.MaxAgeDays = Math.Clamp(s.MemeScraper.MaxAgeDays, 0, 3650);
            s.MemeScraper.MinViews = Math.Max(0, s.MemeScraper.MinViews);
            s.MemeScraper.MaxDurationSeconds = Math.Clamp(s.MemeScraper.MaxDurationSeconds, 0, 3600);
            s.Folder ??= new FolderContentSettings();
            s.Folder.Path = (s.Folder.Path ?? "").Trim().Trim('"');
            if (s.Folder.Path.Length > 0 && !IsAllowedFolder(s.Folder.Path))
            {
                // Taken out here, not only refused by Validate: a caption preview uses the strategy without validating it.
                s.Folder.RefusedPath = s.Folder.Path;
                s.Folder.Path = "";
            }

            s.FixedCaption = (s.FixedCaption ?? "").Trim();
            s.CaptionPool = CleanList(s.CaptionPool, 500, distinct: false);
            s.Ai ??= new AiCaptionSettings();
            s.Ai.Persona = (s.Ai.Persona ?? "").Trim();
            s.Ai.Instructions = (s.Ai.Instructions ?? "").Trim();
            s.Ai.Examples = CleanList(s.Ai.Examples, 20, distinct: true);
            s.Ai.MaxLength = Math.Clamp(s.Ai.MaxLength, 20, 2000);
            s.Ai.MaxSuggestedTags = Math.Clamp(s.Ai.MaxSuggestedTags, 0, 15);
            s.Ai.Language = string.IsNullOrWhiteSpace(s.Ai.Language) ? "English" : s.Ai.Language.Trim();
            s.Ai.Model = string.IsNullOrWhiteSpace(s.Ai.Model) ? null : s.Ai.Model.Trim();

            s.FixedTags = TumblrNpf.NormalizeTags(s.FixedTags, TumblrNpf.MaxTags);
            s.RotatingTags = TumblrNpf.NormalizeTags(s.RotatingTags, 200);
            s.RotatingTagsPerPost = Math.Clamp(s.RotatingTagsPerPost, 0, TumblrNpf.MaxTags);
            s.MaxTags = Math.Clamp(s.MaxTags, 1, TumblrNpf.MaxTags);

            s.Reblogs ??= new ReblogSettings();
            s.Reblogs.PerDay = Math.Clamp(s.Reblogs.PerDay, 1, 12);
            s.Reblogs.Tags = TumblrNpf.NormalizeTags(s.Reblogs.Tags, 30);
            s.Reblogs.MinNotes = Math.Clamp(s.Reblogs.MinNotes, 0, 1_000_000);
            s.Reblogs.MaxAgeHours = Math.Clamp(s.Reblogs.MaxAgeHours, 6, 24 * 14);
            s.Reblogs.StartHour = Math.Clamp(s.Reblogs.StartHour, 0, 23);
            s.Reblogs.EndHour = Math.Clamp(s.Reblogs.EndHour, 1, 24);
            if (s.Reblogs.EndHour <= s.Reblogs.StartHour) { s.Reblogs.StartHour = 9; s.Reblogs.EndHour = 23; }
            s.Reblogs.Guidance = (s.Reblogs.Guidance ?? "").Trim();
            if (s.Reblogs.Guidance.Length > 1000) s.Reblogs.Guidance = s.Reblogs.Guidance[..1000];
            return s;
        }

        /// <summary>Problems that make a strategy unusable; empty when it is valid.</summary>
        public static List<string> Validate(OmniTumblrStrategy s, bool autopilot)
        {
            var errors = new List<string>();
            if (!OmniTumblrScheduleMath.IsValidTimeZone(s.TimeZone))
                errors.Add($"Unknown time zone \"{s.TimeZone}\". Use an IANA name such as Europe/London.");
            if (autopilot)
            {
                if (s.Slots.Count == 0) errors.Add("Autopilot needs at least one weekly time slot.");
                if (s.Source == ContentSourceKind.None) errors.Add("Autopilot needs a content source (MemeScraper, a folder or the blog's library).");
            }
            if (s.Source == ContentSourceKind.Folder)
            {
                // Never says whether a folder outside the allowed ones exists.
                if (s.Folder.RefusedPath != null || (!string.IsNullOrWhiteSpace(s.Folder.Path) && !IsAllowedFolder(s.Folder.Path)))
                    errors.Add($"The folder \"{s.Folder.RefusedPath ?? s.Folder.Path}\" is not in a folder blogs may post from. Add it, or a folder above it, to the OmniSetting OmniTumblr_ContentRoots.");
                else if (string.IsNullOrWhiteSpace(s.Folder.Path)) errors.Add("Choose the folder to post from.");
                else if (!Directory.Exists(s.Folder.Path)) errors.Add($"The folder \"{s.Folder.Path}\" does not exist on the server.");
                if (!s.Folder.Images && !s.Folder.Videos) errors.Add("Allow images, videos or both from the folder.");
            }
            if (s.CaptionMode == CaptionMode.Fixed && s.FixedCaption.Length == 0)
                errors.Add("Fixed caption mode needs a caption.");
            if (s.CaptionMode == CaptionMode.Rotate && s.CaptionPool.Count == 0)
                errors.Add("Rotating caption mode needs at least one caption in the pool.");
            if (s.CaptionMode == CaptionMode.AI && s.Ai.Fallback == CaptionFallback.Fixed && s.FixedCaption.Length == 0)
                errors.Add("The AI fallback is set to the fixed caption, but no fixed caption is set.");
            if (s.FixedCaption.Length > 4000) errors.Add("The fixed caption is too long (4,000 characters max).");
            if (s.Reblogs is { Enabled: true } r)
            {
                if (!r.Images && !r.Videos && !r.Text) errors.Add("Curated reblogs need at least one kind of post to pick from (images, text or videos).");
                if (r.Tags.Count == 0 && s.FixedTags.Count == 0 && s.RotatingTags.Count == 0) errors.Add("Curated reblogs need tags to look in: add some, or give the blog fixed tags.");
            }
            return errors;
        }

        private static List<string> CleanList(IEnumerable<string>? values, int max, bool distinct = true)
        {
            var cleaned = (values ?? Enumerable.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim());
            if (distinct) cleaned = cleaned.Distinct(StringComparer.OrdinalIgnoreCase);
            return cleaned.Take(max).ToList();
        }
    }
}
