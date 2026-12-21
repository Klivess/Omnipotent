using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.MemeScraper.Scraping;

namespace Omnipotent.Services.MemeScraper
{
    public class MemeScraperSources
    {
        MemeScraper parent;
        private readonly object gate = new();
        private List<InstagramSource> instagramSources = new();
        public List<Niche> AllNiches;

        /// <summary>Cheap: call <see cref="LoadNiches"/> and <see cref="LoadAllInstagramSources"/> to populate.</summary>
        public MemeScraperSources(MemeScraper parent)
        {
            this.parent = parent;
            AllNiches = new List<Niche>();
        }

        /// <summary>Snapshot of all sources (safe to enumerate/serialize while scrapes update them).</summary>
        public List<InstagramSource> InstagramSources
        {
            get { lock (gate) return new List<InstagramSource>(instagramSources); }
        }

        public class Source
        {
            public string SourceID;
            public DateTime DateTimeAdded;
            public DateTime LastScraped;
            public DateTime LastUpdated;
            public List<Niche> Niches;
        }

        public class InstagramSource : Source
        {
            public string Username;
            public int Followers;
            public string AccountID;
            public string FullName;
            public string ProfilePictureUrl;
            public string Bio;
            public bool DownloadReels;
            public bool DownloadPosts;
            public float AverageLikes;
            public float AverageComments;
            public List<AccountTopHashtag> AccountTopHashtags;

            // ── Scrape health (all UTC). Lets the website/KliveAgent see a source that has stopped
            // producing reels instead of it silently scraping nothing for months. ──
            public DateTime? NextScrapeDueUtc;
            public DateTime? LastScrapeAttemptUtc;
            public DateTime? LastSuccessfulScrapeUtc;
            public int ConsecutiveScrapeFailures;
            public string? LastScrapeError;
            /// <summary>Which providers were tried and what each said, e.g. "inflact: ok, 24 reels, 2 page(s)".</summary>
            public string? LastScrapeSummary;
            public int LastScrapeReelsFound;
            public int LastScrapeReelsDownloaded;
            public int LastScrapeDownloadFailures;
            public long TotalReelsDownloaded;
            /// <summary>Shortcodes found but not downloaded yet (failed, or the scrape was cut off); retried by shortcode next scrape.</summary>
            public Dictionary<string, PendingDownload>? PendingDownloadRetries;

            public sealed class PendingDownload
            {
                /// <summary>Scrapes that really tried this reel; blocked or unreached ones don't count.</summary>
                public int Tries;
                public DateTime SinceUtc;
            }

            public struct AccountTopHashtag
            {
                public string Hashtag;
                public int Count;
                public string InflactHashtagUrl;
            }
        }

        public class Niche
        {
            public string NicheTagName;
            public DateTime CreatedAt;
            public DateTime LastUpdated;
        }

        public async Task SaveNiche(Niche niche)
        {
            string dir = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.MemeScraperNichesDirectory));
            string name = niche?.NicheTagName ?? "";
            // The name comes from request bodies: it must stay one file inside the niches folder.
            if (name.Trim().Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '/', '\\' }) >= 0)
                throw new ArgumentException($"“{name}” is not a usable niche name (no path characters).");
            string path = Path.GetFullPath(Path.Combine(dir, "Niche" + name + ".json"));
            if (!string.Equals(Path.GetDirectoryName(path), dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"“{name}” is not a usable niche name (no path characters).");
            await parent.GetDataHandler().WriteToFile(path, JsonConvert.SerializeObject(niche, Formatting.Indented));
        }

        public async Task LoadNiches()
        {
            var result = await JsonDirectoryLoader.LoadAsync<Niche>(OmniPaths.GetPath(OmniPaths.GlobalPaths.MemeScraperNichesDirectory));
            AllNiches = result.Items;
            if (result.Failures > 0)
            {
                _ = parent.ServiceLogError($"Couldn't load {result.Failures} niche file(s), e.g. {result.FirstError}");
            }
        }

        public async Task LoadAllInstagramSources()
        {
            var result = await JsonDirectoryLoader.LoadAsync<InstagramSource>(
                OmniPaths.GetPath(OmniPaths.GlobalPaths.MemeScraperInstagramSourcesDirectory),
                source => !string.IsNullOrEmpty(source.AccountID));
            lock (gate) instagramSources = result.Items;
            if (result.Failures > 0)
            {
                _ = parent.ServiceLogError($"Couldn't load {result.Failures} Instagram source file(s), e.g. {result.FirstError}");
            }
        }

        public async Task SaveInstagramSource(InstagramSource source)
        {
            string filePath = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.MemeScraperInstagramSourcesDirectory), source.AccountID + ".json");
            string json;
            lock (source) json = JsonConvert.SerializeObject(source, Formatting.Indented);
            await parent.GetDataHandler().WriteToFile(filePath, json);
        }

        public async Task UpdateInstagramSource(InstagramSource source)
        {
            lock (gate)
            {
                //Replace the existing source in the list if it exists
                instagramSources.RemoveAll(s => s.AccountID == source.AccountID);
                instagramSources.Add(source);
            }
            //Save the updated source to file
            await SaveInstagramSource(source);
        }

        /// <summary>
        /// Registers an Instagram account as a source. Looks it up via inflact, falling back to
        /// Instagram's own profile page, with a hard timeout — the previous version spun in
        /// <c>while (!dataAcquired)</c> forever if inflact never answered, holding a Chrome open.
        /// Re-adding an existing username updates its flags/niches instead of duplicating it.
        /// </summary>
        public async Task<InstagramSource> ProduceNewInstagramSource(string username, bool DownloadReels, bool DownloadPosts, List<Niche> Niches)
        {
            username = NormalizeUsername(username);
            if (string.IsNullOrEmpty(username)) throw new ArgumentException("No Instagram username given.");

            var existing = InstagramSources.FirstOrDefault(s => string.Equals(s.Username, username, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                lock (existing)
                {
                    existing.DownloadReels = DownloadReels;
                    existing.DownloadPosts = DownloadPosts;
                    existing.Niches = Niches;
                    existing.LastUpdated = DateTime.Now;
                    existing.NextScrapeDueUtc = DateTime.UtcNow;
                }
                await SaveInstagramSource(existing);
                parent.WakeScheduler();
                return existing;
            }

            // Behind any running scrape (one Chrome at a time), and the account is checked again under the gate below:
            // two adds of the same handle (a double click) used to both register it.
            var profile = await parent.FetchProfileExclusiveAsync(username, TimeSpan.FromMinutes(6));

            var source = NewSource(username, profile, DownloadReels, DownloadPosts, Niches);
            InstagramSource? duplicate;
            lock (gate)
            {
                duplicate = instagramSources.FirstOrDefault(s => s.AccountID == profile.AccountID);
                if (duplicate == null) instagramSources.Add(source);
            }
            if (duplicate != null)
            {
                // Same account under a new handle (renamed): keep one source, update the username.
                lock (duplicate)
                {
                    duplicate.Username = string.IsNullOrEmpty(profile.Username) ? username : profile.Username;
                    duplicate.DownloadReels = DownloadReels;
                    duplicate.DownloadPosts = DownloadPosts;
                    duplicate.Niches = Niches;
                    duplicate.LastUpdated = DateTime.Now;
                    duplicate.NextScrapeDueUtc = DateTime.UtcNow;
                }
                await SaveInstagramSource(duplicate);
                parent.WakeScheduler();
                return duplicate;
            }

            try
            {
                await SaveInstagramSource(source);
            }
            catch
            {
                lock (gate) instagramSources.Remove(source);
                throw;
            }
            parent.WakeScheduler();
            return source;
        }

        private static InstagramSource NewSource(string username, DiscoveredProfile profile, bool DownloadReels, bool DownloadPosts, List<Niche> Niches) =>
            new()
            {
                SourceID = Guid.NewGuid().ToString(),
                Username = string.IsNullOrEmpty(profile.Username) ? username : profile.Username,
                AccountID = profile.AccountID,
                Followers = profile.Followers,
                FullName = profile.FullName,
                ProfilePictureUrl = profile.ProfilePictureUrl,
                Bio = profile.Bio,
                DownloadReels = DownloadReels,
                DownloadPosts = DownloadPosts,
                AverageLikes = profile.AverageLikes,
                AverageComments = profile.AverageComments,
                AccountTopHashtags = profile.Hashtags.Select(h => new InstagramSource.AccountTopHashtag
                {
                    Hashtag = h.Name,
                    Count = h.Count,
                    InflactHashtagUrl = h.Url,
                }).ToList(),
                DateTimeAdded = DateTime.Now,
                LastUpdated = DateTime.Now,
                Niches = Niches,
                NextScrapeDueUtc = DateTime.UtcNow.AddMinutes(2),
            };

        /// <summary>"@Name", "instagram.com/name/", "https://www.instagram.com/name/reels/" → "name".</summary>
        public static string NormalizeUsername(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "";
            var s = input.Trim();
            var marker = s.IndexOf("instagram.com/", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0) s = s.Substring(marker + "instagram.com/".Length);
            s = s.Split('?', '#')[0].Trim('/').Split('/')[0];
            return s.TrimStart('@').Trim();
        }

        /// <summary>True while this exact source object is still registered (not deleted or replaced).</summary>
        public bool IsRegistered(InstagramSource source)
        {
            lock (gate) return instagramSources.Contains(source);
        }

        public InstagramSource GetInstagramSourceByID(string id)
        {
            lock (gate) return instagramSources.FirstOrDefault(k => k.AccountID == id);
        }

        /// <summary>
        /// True for a reel this source produced: by account id, which survives a rename, or by handle (any case) for reels
        /// whose account id is missing or not a registered source. Same order as the dashboard: a handle another account
        /// used to have must not claim that account's reels.
        /// </summary>
        /// <param name="otherAccountIds">Account ids of the other registered sources.</param>
        public static bool IsReelOf(InstagramSource source, InstagramScrapeUtilities.InstagramReel reel, IReadOnlySet<string> otherAccountIds)
        {
            if (!string.IsNullOrEmpty(reel.OwnerID))
            {
                if (reel.OwnerID == source.AccountID) return true;
                if (otherAccountIds.Contains(reel.OwnerID)) return false;
            }
            return !string.IsNullOrEmpty(source.Username) && string.Equals(reel.OwnerUsername, source.Username, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary><see cref="IsReelOf"/> against the sources registered now.</summary>
        public Func<InstagramScrapeUtilities.InstagramReel, bool> ReelsOf(InstagramSource source)
        {
            HashSet<string> others;
            lock (gate) others = instagramSources.Select(s => s.AccountID).Where(id => !string.IsNullOrEmpty(id) && id != source.AccountID).ToHashSet();
            return reel => IsReelOf(source, reel, others);
        }

        /// <summary>Removes the source; returns how many of its reels were deleted with it.</summary>
        public async Task<int> DeleteInstagramSource(InstagramSource source, bool DeleteAssociatedMemes)
        {
            if (source == null) return 0;
            string filePath = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.MemeScraperInstagramSourcesDirectory), source.AccountID + ".json");
            lock (gate) instagramSources.RemoveAll(k => k.AccountID == source.AccountID);
            await parent.GetDataHandler().DeleteFile(filePath);
            if (DeleteAssociatedMemes)
            {
                // Delete all associated memes
                var removed = parent.mediaManager.RemoveReels(ReelsOf(source));
                foreach (var meme in removed)
                {
                    try
                    {
                        await parent.GetDataHandler().DeleteFile(meme.GetInstagramReelVideoFilePath());
                        await parent.GetDataHandler().DeleteFile(meme.GetInstagramReelInfoFilePath());
                    }
                    catch (Exception e)
                    {
                        parent.ServiceLogError(e, $"Couldn't delete files for reel {meme.PostID}");
                    }
                }
                return removed.Count;
            }
            return 0;
        }
    }
}
