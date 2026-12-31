namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    /// <summary>One way of looking at CSFloat's existing listings: a sort plus the part of the market it covers.</summary>
    public sealed record SweepLens(string Name, string SortBy, int? MinPriceCents, int? MaxPriceCents, int? MinReferenceQuantity);

    /// <summary>
    /// The views the sweeps rotate through. A sweep reads one page of 50, and it used to ask the same two questions every
    /// time: on 2026-12-30 fourteen sweeps in a row brought 0–1 listings the bot had not seen. Price cuts on listings that
    /// are already up never reach the newest-first feed, and a quarter of the units that sold at a price the bot would pay
    /// had been up for over an hour. Each lens has its own top 50, so more of the market is looked at with the same requests.
    /// </summary>
    public static class SweepPlan
    {
        /// <summary>CSFloat has sold this many lately: the items that resell in days rather than weeks.</summary>
        public const int LiquidReferenceQuantity = 300;

        public static IReadOnlyList<SweepLens> Lenses(int minPriceCents, int? maxPriceCents, int minReferenceQuantity)
        {
            int liquid = Math.Max(minReferenceQuantity, LiquidReferenceQuantity);
            var lenses = new List<SweepLens>
            {
                new("highest_discount", "highest_discount", minPriceCents, maxPriceCents, minReferenceQuantity),
                new("liquid", "highest_discount", minPriceCents, maxPriceCents, liquid),
            };
            // Three price bands, equal in ratio (cheap listings are far more numerous). Without an upper bound, up to $100.
            double low = Math.Max(1, minPriceCents), high = maxPriceCents ?? Math.Max(10_000, minPriceCents * 10);
            if (high >= low * 1.5)
            {
                int a = (int)Math.Round(low * Math.Pow(high / low, 1 / 3.0)), b = (int)Math.Round(low * Math.Pow(high / low, 2 / 3.0));
                lenses.Add(new("low prices", "highest_discount", minPriceCents, a, minReferenceQuantity));
                lenses.Add(new("middle prices", "highest_discount", a + 1, b, minReferenceQuantity));
                lenses.Add(new("high prices", "highest_discount", b + 1, maxPriceCents, minReferenceQuantity));
            }
            lenses.Add(new("best_deal", "best_deal", minPriceCents, maxPriceCents, null));
            return lenses;
        }

        /// <summary>
        /// Listing searches the feed must leave for the sweeps still due in this rate-limit window. Without it the feed
        /// spreads the whole budget over its own polls and the sweeps wait for what is left over.
        /// </summary>
        public static int StillDue(DateTime resetUtc, DateTime nowUtc, TimeSpan interval)
        {
            if (interval <= TimeSpan.Zero || resetUtc <= nowUtc) return 0;
            // CSFloat's window is an hour; a reset further off is a clock or header error, not more sweeps.
            double left = Math.Min((resetUtc - nowUtc).TotalSeconds, 3600);
            return (int)Math.Ceiling(left / interval.TotalSeconds);
        }
    }
}
