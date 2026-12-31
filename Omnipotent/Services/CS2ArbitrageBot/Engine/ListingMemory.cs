using System.Collections.Concurrent;

namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    /// <summary>
    /// What the engine already decided about a listing at its current price. Sweeps read the same listings again and
    /// again: live on 2026-12-30 one sticker went through the exit model every ten minutes and the funnel counted it
    /// each time (15,884 "checked" with nothing bought), while every check spent sales-history and competitor lookups
    /// that new listings needed. A price change makes the listing new again. In memory only: a restart looks afresh.
    /// </summary>
    public sealed class ListingMemory
    {
        /// <summary>A listing the exit model rejected on full evidence is looked at again after this long (values and sales move).</summary>
        public static readonly TimeSpan RejectionHolds = TimeSpan.FromHours(2);
        /// <summary>A listing still up at the same price counts once per this long in the funnel.</summary>
        public static readonly TimeSpan CountedFor = TimeSpan.FromHours(24);

        private sealed class Entry
        {
            public int PriceCents;
            public DateTime TouchedUtc;
            public DateTime RejectedUtc;
            public readonly Dictionary<string, DateTime> Counted = new(StringComparer.Ordinal);
        }

        private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);
        private readonly int capacity;

        public ListingMemory(int capacity = 40_000) { this.capacity = Math.Max(1, capacity); }

        public int Count => entries.Count;

        /// <summary>True the first time <paramref name="what"/> happens to this listing at this price (within <see cref="CountedFor"/>).</summary>
        public bool FirstTime(string listingId, int priceCents, string what, DateTime nowUtc)
        {
            var entry = At(listingId, priceCents, nowUtc);
            lock (entry)
            {
                if (entry.Counted.TryGetValue(what, out var at) && nowUtc - at < CountedFor) return false;
                entry.Counted[what] = nowUtc;
                return true;
            }
        }

        public void Rejected(string listingId, int priceCents, DateTime nowUtc)
        {
            var entry = At(listingId, priceCents, nowUtc);
            lock (entry) entry.RejectedUtc = nowUtc;
        }

        public bool RejectedRecently(string listingId, int priceCents, DateTime nowUtc)
        {
            if (!entries.TryGetValue(listingId, out var entry)) return false;
            lock (entry) return entry.PriceCents == priceCents && entry.RejectedUtc != default && nowUtc - entry.RejectedUtc < RejectionHolds;
        }

        /// <summary>Makes every rejected listing worth another look (what the bot asks for has changed).</summary>
        public void ForgetRejections()
        {
            foreach (var entry in entries.Values) lock (entry) entry.RejectedUtc = default;
        }

        private Entry At(string listingId, int priceCents, DateTime nowUtc)
        {
            if (entries.Count >= capacity) Prune();
            var entry = entries.GetOrAdd(listingId, _ => new Entry { PriceCents = priceCents });
            lock (entry)
            {
                if (entry.PriceCents != priceCents)
                {
                    entry.PriceCents = priceCents;
                    entry.RejectedUtc = default;
                    entry.Counted.Clear();
                }
                entry.TouchedUtc = nowUtc;
            }
            return entry;
        }

        /// <summary>Drops the quarter that has gone longest without being seen.</summary>
        private void Prune()
        {
            lock (entries)
            {
                if (entries.Count < capacity) return;
                foreach (var old in entries.OrderBy(e => e.Value.TouchedUtc).Take(Math.Max(1, capacity / 4)).ToList()) entries.TryRemove(old.Key, out _);
            }
        }
    }
}
