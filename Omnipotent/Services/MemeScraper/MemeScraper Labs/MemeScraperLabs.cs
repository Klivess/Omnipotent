using static Omnipotent.Services.MemeScraper.MemeScraperSources;
using static Omnipotent.Services.MemeScraper.MemeScraperMedia;

namespace Omnipotent.Services.MemeScraper.MemeScraper_Labs
{
    public class MemeScraperLabs
    {
        MemeScraper parent;
        public MemeScraperLabs(MemeScraper parent)
        {
            this.parent = parent;
        }

        public class MemeScraperAnalytics
        {
            public DateTime DateTimeOfAnalyticsProduced;

            public List<InstagramSource> InstagramSources;
            public int TotalInstagramSources;
            public int TotalReelsDownloaded;
            public double AverageReelsPerSource;
            public DateTime? EarliestReelDownload;
            public DateTime? LatestReelDownload;
            public InstagramSource? MostActiveSource;
            public Int128 TotalViewCount;
            public double AverageViewCountPerReel;
            public Dictionary<DateTime, int> MemesDownloadedPerDay;
            public Dictionary<DateTime, int> CumulativeDownloadedMemesPerDay;

            public Dictionary<string, int> ReelsDownloadedPerSource;
            public DateTime? MostActiveDownloadDay;
            public List<InstagramSource> InactiveSources;
            public double GrowthRateOfDownloads;
            public double SourceDiversityIndex;

            public Dictionary<string, int> TopNichesByDownload;
            public List<InstagramScrapeUtilities.InstagramReel> ReelsWithHighEngagement;
            public int DownloadGaps;
            public double ReelsPerSourceStdDev;
            public double PercentageOfSourcesWithRecentActivity;
            public DayOfWeek? MostCommonDownloadDayOfWeek;
            /// <summary>How many reels have no view count (the full list of them used to be returned).</summary>
            public int ReelsWithNoViewsCount;

            public MemeScraperAnalytics(List<InstagramSource> sources, List<InstagramScrapeUtilities.InstagramReel> reels)
            {
                // One pass over the reels (grouped by owner and by day). This used to rescan every reel for every day in
                // the library and for every source, and returned every zero-view reel in full.
                sources ??= new List<InstagramSource>();
                reels ??= new List<InstagramScrapeUtilities.InstagramReel>();
                DateTimeOfAnalyticsProduced = DateTime.Now;
                InstagramSources = sources;
                TotalInstagramSources = sources.Count;
                TotalReelsDownloaded = reels.Count;
                AverageReelsPerSource = (TotalInstagramSources > 0) ? (double)TotalReelsDownloaded / TotalInstagramSources : 0;

                var perOwner = new Dictionary<string, int>(StringComparer.Ordinal);
                var perDay = new Dictionary<DateTime, int>();
                var recentOwners = new HashSet<string>(StringComparer.Ordinal);
                DateTime threshold = DateTime.Now.AddDays(-7);
                TotalViewCount = 0;
                long commentSum = 0;
                foreach (var r in reels)
                {
                    TotalViewCount += (Int128)r.ViewCount;
                    commentSum += r.CommentCount;
                    if (r.ViewCount == 0) ReelsWithNoViewsCount++;
                    string owner = r.OwnerUsername ?? "";
                    perOwner[owner] = perOwner.GetValueOrDefault(owner) + 1;
                    if (r.DateTimeReelDownloaded >= threshold) recentOwners.Add(owner);
                    // A default (year 1) date would stretch the day range across two millennia.
                    if (r.DateTimeReelDownloaded.Year < 2000) continue;
                    var day = r.DateTimeReelDownloaded.Date;
                    perDay[day] = perDay.GetValueOrDefault(day) + 1;
                    if (EarliestReelDownload == null || r.DateTimeReelDownloaded < EarliestReelDownload) EarliestReelDownload = r.DateTimeReelDownloaded;
                    if (LatestReelDownload == null || r.DateTimeReelDownloaded > LatestReelDownload) LatestReelDownload = r.DateTimeReelDownloaded;
                }
                AverageViewCountPerReel = (TotalReelsDownloaded > 0) ? (double)TotalViewCount / TotalReelsDownloaded : 0;

                ReelsDownloadedPerSource = new Dictionary<string, int>();
                foreach (var src in sources)
                {
                    if (src.Username != null) ReelsDownloadedPerSource[src.Username] = perOwner.GetValueOrDefault(src.Username);
                }
                if (sources.Count > 0 && reels.Count > 0)
                {
                    MostActiveSource = sources.OrderByDescending(s => s.Username == null ? 0 : perOwner.GetValueOrDefault(s.Username)).FirstOrDefault();
                }

                MemesDownloadedPerDay = new Dictionary<DateTime, int>();
                if (EarliestReelDownload.HasValue && LatestReelDownload.HasValue)
                {
                    var end = LatestReelDownload.Value.Date;
                    for (var date = EarliestReelDownload.Value.Date; date <= end; date = date.AddDays(1))
                    {
                        MemesDownloadedPerDay[date] = perDay.GetValueOrDefault(date);
                    }
                }

                CumulativeDownloadedMemesPerDay = new Dictionary<DateTime, int>();
                int cumulativeCount = 0;
                foreach (var kv in MemesDownloadedPerDay.OrderBy(kv => kv.Key))
                {
                    cumulativeCount += kv.Value;
                    CumulativeDownloadedMemesPerDay[kv.Key] = cumulativeCount;
                }

                MostActiveDownloadDay = MemesDownloadedPerDay.Count > 0 ?
                    MemesDownloadedPerDay.OrderByDescending(kv => kv.Value).FirstOrDefault().Key : (DateTime?)null;

                InactiveSources = sources.Where(s => s.Username == null || !perOwner.ContainsKey(s.Username)).ToList();

                // Growth: first 7 days vs last 7 days.
                GrowthRateOfDownloads = 0;
                if (MemesDownloadedPerDay.Count >= 14)
                {
                    var orderedDays = MemesDownloadedPerDay.OrderBy(kv => kv.Key).ToList();
                    double first7 = orderedDays.Take(7).Sum(kv => kv.Value);
                    double last7 = orderedDays.Skip(orderedDays.Count - 7).Sum(kv => kv.Value);
                    if (first7 > 0)
                        GrowthRateOfDownloads = ((last7 - first7) / first7) * 100.0;
                    else if (last7 > 0)
                        GrowthRateOfDownloads = 100.0;
                }

                int sourcesWithDownloads = ReelsDownloadedPerSource.Count(kv => kv.Value > 0);
                SourceDiversityIndex = (TotalInstagramSources > 0) ? (double)sourcesWithDownloads / TotalInstagramSources : 0;

                TopNichesByDownload = new Dictionary<string, int>();
                foreach (var src in sources)
                {
                    if (src.Niches == null) continue;
                    int count = src.Username == null ? 0 : perOwner.GetValueOrDefault(src.Username);
                    foreach (var niche in src.Niches)
                    {
                        if (niche?.NicheTagName == null) continue;
                        TopNichesByDownload[niche.NicheTagName] = TopNichesByDownload.GetValueOrDefault(niche.NicheTagName) + count;
                    }
                }

                // Above-average views or comments; the first 100 only.
                double avgViews = AverageViewCountPerReel;
                double avgComments = reels.Count > 0 ? (double)commentSum / reels.Count : 0;
                ReelsWithHighEngagement = reels.Where(r => r.ViewCount > avgViews || r.CommentCount > avgComments).Take(100).ToList();

                // Longest run of days with no downloads.
                DownloadGaps = 0;
                int currentGap = 0;
                foreach (var day in MemesDownloadedPerDay.OrderBy(kv => kv.Key))
                {
                    if (day.Value == 0)
                        currentGap++;
                    else
                    {
                        if (currentGap > DownloadGaps)
                            DownloadGaps = currentGap;
                        currentGap = 0;
                    }
                }
                if (currentGap > DownloadGaps)
                    DownloadGaps = currentGap;

                ReelsPerSourceStdDev = 0;
                if (ReelsDownloadedPerSource.Count > 0)
                {
                    double mean = ReelsDownloadedPerSource.Values.Average();
                    double sumSq = ReelsDownloadedPerSource.Values.Sum(v => (v - mean) * (v - mean));
                    ReelsPerSourceStdDev = Math.Sqrt(sumSq / ReelsDownloadedPerSource.Count);
                }

                PercentageOfSourcesWithRecentActivity = 0;
                if (reels.Count > 0 && TotalInstagramSources > 0)
                {
                    int activeSources = sources.Count(s => s.Username != null && recentOwners.Contains(s.Username));
                    PercentageOfSourcesWithRecentActivity = (double)activeSources / TotalInstagramSources * 100.0;
                }

                MostCommonDownloadDayOfWeek = null;
                if (MemesDownloadedPerDay.Count > 0)
                {
                    MostCommonDownloadDayOfWeek = MemesDownloadedPerDay
                        .GroupBy(kv => kv.Key.DayOfWeek)
                        .OrderByDescending(g => g.Sum(kv => kv.Value))
                        .First().Key;
                }
            }
        }
    }
}
