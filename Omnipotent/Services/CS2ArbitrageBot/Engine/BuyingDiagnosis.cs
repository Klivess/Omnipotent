namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    /// <summary>What the bot knows about its own buying, gathered from settings, balances and the last days' funnel.</summary>
    public sealed record BuyingFacts
    {
        public bool ScanningOn { get; init; } = true;
        public bool PurchasingOn { get; init; } = true;
        public DateTime? ScanningPausedUntilUtc { get; init; }
        /// <summary>Spendable CSFloat balance, USD cents (null when it could not be read).</summary>
        public int? BalanceCents { get; init; }
        public double MaxShareOfBalancePerItem { get; init; } = 0.4;
        public int MinimumPriceCents { get; init; }
        /// <summary>What the units the bot still holds cost (GBP), and when the next payout is due.</summary>
        public double TiedUpGbp { get; init; }
        public DateTime? NextMoneyBackUtc { get; init; }
        /// <summary>Exit-model verdicts over the last <see cref="WindowDays"/> days.</summary>
        public long Checked { get; init; }
        public long Confirmed { get; init; }
        public long Blocked { get; init; }
        public double? BestValue { get; init; }
        public double MinimumRoiPercent { get; init; }
        public double RelistTimeMultiplier { get; init; } = 1;
        public DateTime? LastPurchaseUtc { get; init; }
        public int WindowDays { get; init; } = 7;
    }

    /// <summary>One thing holding purchases back; <see cref="NeedsKlives"/> when only a person can change it.</summary>
    public sealed record BuyingLimit(string Key, string Text, bool NeedsKlives);

    public sealed class BuyingDiagnosis
    {
        /// <summary>The bot counts as stalled when nothing was bought for this long while it had money to spend.</summary>
        public static readonly TimeSpan StalledAfter = TimeSpan.FromDays(7);
        /// <summary>From here the relist record alone rules out most deals.</summary>
        public const double SlowRecordMultiplier = 2.5;

        /// <summary>What holds buying back, the most important first (empty: nothing does).</summary>
        public IReadOnlyList<BuyingLimit> Limits { get; private init; } = Array.Empty<BuyingLimit>();
        public DateTime? LastPurchaseUtc { get; private init; }
        /// <summary>The most one item may cost now, USD cents.</summary>
        public int? MostPerItemCents { get; private init; }
        public DateTime? NextMoneyBackUtc { get; private init; }
        public double TiedUpGbp { get; private init; }
        /// <summary>Money is there, buying is on, and still nothing was bought for <see cref="StalledAfter"/>.</summary>
        public bool Stalled { get; private init; }

        /// <summary>
        /// Says in plain words why the bot is not buying. Nothing did on 2026-12-30, after 82 days with one purchase: the
        /// switch had been off for five weeks (26 confirmed deals went by) and then the exit model turned everything down.
        /// </summary>
        public static BuyingDiagnosis From(BuyingFacts f, DateTime nowUtc)
        {
            var limits = new List<BuyingLimit>();
            string days = $"the last {f.WindowDays} days";
            if (!f.ScanningOn) limits.Add(new("scanning-off", "Scanning is switched off, so no listing is looked at.", true));
            if (!f.PurchasingOn)
                limits.Add(new("buying-off", "Buying is switched off." + (f.Blocked > 0 ? $" {Count(f.Blocked, "deal")} worth buying went by in {days}." : ""), true));
            if (f.ScanningPausedUntilUtc is DateTime until && until > nowUtc)
                limits.Add(new("csfloat-paused", $"CSFloat asked the bot to wait until {until:HH:mm} UTC.", false));

            int? most = f.BalanceCents is int balance ? (int)Math.Floor(balance * f.MaxShareOfBalancePerItem) : null;
            bool canAfford = most is int m && m >= f.MinimumPriceCents;
            if (f.BalanceCents == null) limits.Add(new("balance-unknown", "The CSFloat balance could not be read, and the bot never buys without it.", false));
            else if (!canAfford)
                limits.Add(new("no-money", $"${f.BalanceCents.Value / 100.0:F2} is left on CSFloat, and one item may cost at most {f.MaxShareOfBalancePerItem:P0} of it (${most!.Value / 100.0:F2}); " +
                    $"the cheapest listing looked at is ${f.MinimumPriceCents / 100.0:F2}." +
                    (f.TiedUpGbp > 0 ? $" £{f.TiedUpGbp:F2} is in items that are being resold" + (f.NextMoneyBackUtc is DateTime back ? $"; the next can be sold from {back:d MMM}." : ".") : ""), f.TiedUpGbp <= 0));

            if (f.Checked > 0 && f.Confirmed == 0)
            {
                string best = f.BestValue is double b ? $"; the best was worth {b:+0.0%;-0.0%} after costs and risk, and {f.MinimumRoiPercent:0.#}% is needed" : "";
                limits.Add(new("nothing-good-enough", $"{Count(f.Checked, "listing")} looked cheap in {days} and none was worth buying{best}.", false));
            }
            if (f.RelistTimeMultiplier >= SlowRecordMultiplier)
                limits.Add(new("slow-resales", $"The bot's own resales took {f.RelistTimeMultiplier:0.0}× longer than predicted, so it asks for a much bigger discount.", false));

            bool quiet = f.LastPurchaseUtc == null || nowUtc - f.LastPurchaseUtc.Value >= StalledAfter;
            return new BuyingDiagnosis
            {
                Limits = limits,
                LastPurchaseUtc = f.LastPurchaseUtc,
                MostPerItemCents = most,
                NextMoneyBackUtc = f.NextMoneyBackUtc,
                TiedUpGbp = Math.Round(f.TiedUpGbp, 2),
                Stalled = quiet && canAfford && f.ScanningOn && f.PurchasingOn,
            };
        }

        /// <summary>The message for Klives when buying needs a look, or null. Each key is sent once per cooldown by the caller.</summary>
        public (string Key, string Title, string Message)? Alert(BuyingFacts f, DateTime nowUtc)
        {
            if (!f.PurchasingOn && f.ScanningOn && f.Blocked >= 3)
                return ("buying-off", "CS2 Arbitrage — buying is switched off",
                    $"{Count(f.Blocked, "deal")} worth buying went by in the last {f.WindowDays} days because buying is off (setting PurchaseCSFloatArbitrageOpportunities).");
            if (!Stalled || f.Checked == 0) return null;
            string since = f.LastPurchaseUtc is DateTime last ? $"since {last:d MMM}" : "yet";
            return ("nothing-bought", "CS2 Arbitrage — nothing bought lately",
                $"The bot has money (${(f.BalanceCents ?? 0) / 100.0:F2}) but has bought nothing {since}.\n" + string.Join("\n", Limits.Select(l => "• " + l.Text)));
        }

        private static string Count(long n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";
    }
}
