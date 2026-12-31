using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;

namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    /// <summary>The CSFloat inventory could not be read before a relist, so nothing was offered to CSFloat.</summary>
    public sealed class InventoryUnreadableException : Exception
    {
        public InventoryUnreadableException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>The inventory was read and holds no unit that can be the position's, so nothing was offered to CSFloat.</summary>
    public sealed class UnitNotInInventoryException : Exception
    {
        public UnitNotInInventoryException(string message) : base(message) { }
    }

    /// <summary>What the exit manager needs from its owning service. Implemented by CS2ArbitrageBot (and fakes in tests).</summary>
    public interface IExitHost
    {
        ExitSignalsProvider ExitSignals { get; }
        EngineSettings Settings { get; }
        double GbpPerUsd { get; }
        double ConversionCoefficient { get; }
        MarketDriftModel MarketModel { get; }
        ExitCalibrationSnapshot ExitCalibration { get; }
        /// <summary>Trade locks and holds (measured), the conversion route's hold risk, account limits and away mode.</summary>
        ExitEnvironment ExitEnvironment { get; }
        string? OwnSteamId { get; }
        /// <summary>The bot can send what sells on CSFloat itself at this moment.</summary>
        bool SendsSales { get; }
        /// <summary>Lists the unit on the Steam market (into the buy order), or says what stopped it.</summary>
        Task<SteamSellResult> SellOnSteamAsync(PurchasedListing position, int pricePence);
        /// <summary>
        /// Lists the unit on CSFloat; null when it is not yet tradable in the CSFloat inventory. Throws
        /// <see cref="InventoryUnreadableException"/> or <see cref="UnitNotInInventoryException"/> when it stopped before
        /// offering anything; any other failure is the create-listing call's.
        /// </summary>
        Task<string?> ListOnCSFloatAsync(PurchasedListing position, int priceCents, CancellationToken ct);
        Task<bool> RepriceOnCSFloatAsync(PurchasedListing position, int priceCents, CancellationToken ct);
        Task DelistFromCSFloatAsync(PurchasedListing position, CancellationToken ct);
        /// <summary>Reads what CSFloat says became of the position's relist and whether its unit is still in the inventory.</summary>
        Task<RelistFacts> InspectRelistAsync(PurchasedListing position, CancellationToken ct);
        /// <summary>
        /// Claims the position for a sale and runs <paramref name="sale"/> in the background: until it ends, the sale
        /// scheduler and the inventory check leave the position alone. False (and nothing runs) when a sale already has it.
        /// </summary>
        bool TryStartSale(PurchasedListing position, Func<Task> sale);
        Task SaveAsync(PurchasedListing position);
        Task NotifyAsync(PurchasedListing position, string title, string message);
        Task AlertAsync(string key, string title, string message);
        void Log(string message);
    }

    /// <summary>
    /// Turns positions back into CSFloat cash with the exit model: picks the exit when trade protection lifts,
    /// then keeps re-checking a CSFloat relist (re-pricing it, or switching to Steam) as evidence arrives.
    /// </summary>
    public sealed class ExitManager
    {
        public const int MaxSaleDeferrals = 8;
        public static readonly TimeSpan DeferralDelay = TimeSpan.FromHours(1);
        /// <summary>CSFloat's inventory can lag the unlock; look again this soon rather than after the 6-hour retry.</summary>
        public static readonly TimeSpan NotTradableRetry = TimeSpan.FromMinutes(30);
        /// <summary>While the CSFloat account is away, check back this often.</summary>
        public static readonly TimeSpan PausedRetry = TimeSpan.FromHours(6);
        public const int MaxRelistChanges = 10;
        /// <summary>A relist that sat through this many expected sales without one gets a person's attention.</summary>
        public const double OverdueExpectedSales = 8;
        /// <summary>After this many expected sales since CSFloat last showed the listing as live, ask it again.</summary>
        public const double CheckLiveAfterExpectedSales = 1.5;
        public static readonly TimeSpan MinTimeBetweenChanges = TimeSpan.FromHours(6);
        /// <summary>
        /// After a re-price CSFloat refused, look again this much later. A refusal is usually the listing no longer
        /// being live (sold, or taken down), and the 10-minute review loop retried it 107 times a day with no change.
        /// </summary>
        public static readonly TimeSpan FailedChangeRetry = TimeSpan.FromHours(1);
        /// <summary>
        /// While the Steam login is down, a sale that needs Steam looks again this often (the service also wakes it as
        /// soon as the login works again).
        /// </summary>
        public static readonly TimeSpan SteamLoginRetry = TimeSpan.FromHours(6);
        /// <summary>
        /// How long a sale waits for the Steam login when Steam is the better exit. After that, holding the item costs
        /// more than the gap to the next-best exit, so an available CSFloat relist is taken instead.
        /// </summary>
        public static readonly TimeSpan SteamOutageRelistAfter = TimeSpan.FromDays(2);
        /// <summary>The inventory (Steam's, or CSFloat's view of it) could not be read (rate limit, server error): look again this much later.</summary>
        public static readonly TimeSpan SteamInventoryRetry = TimeSpan.FromHours(1);

        /// <summary>CSFloat or Steam failed or never answered while selling: look again this much later, without counting an attempt.</summary>
        public static readonly TimeSpan OutageRetry = TimeSpan.FromHours(6);
        /// <summary>An outage that has held a sale up this long is reported once; the bot keeps retrying.</summary>
        public static readonly TimeSpan OutageAlertAfter = TimeSpan.FromDays(3);

        /// <summary>
        /// Tries an outage stops are <see cref="OutageRetry"/> apart. After a gap this long the sale was held by something else
        /// (account away, Steam login, trade lock, server off), so the next failure starts a new outage.
        /// </summary>
        public static readonly TimeSpan OutageGap = TimeSpan.FromHours(24);

        private readonly IExitHost host;
        private readonly Func<DateTime> utcNow;
        private (string? ListingId, DateTime AtUtc, RelistFacts? Facts) lastInspection;

        public ExitManager(IExitHost host, Func<DateTime>? utcNow = null)
        {
            this.host = host;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// Decides and executes the exit for a position whose trade protection has lifted. Returns what happened
        /// ("steam", "relist", "deferred" (missing data or an outage), "paused", "waiting for steam login", "steam unavailable", "not tradable",
        /// "unsellable" or "failed"). Only "unsellable" and "failed" count towards the position's failed-sale limit.
        /// </summary>
        public async Task<string> RunSaleAsync(PurchasedListing p, CancellationToken ct)
        {
            var settings = host.Settings;
            if (!settings.Evaluation.AllowSteamExit && !settings.Evaluation.AllowRelistExit)
            {
                // Both exits are switched off: hold the item. Counting this as a failed sale would give the position up for good.
                p.SaleDeferredUntilUtc = utcNow() + DeferralDelay;
                await host.SaveAsync(p);
                host.Log($"Sale of {p.ItemMarketHashName} waits: the Steam and CSFloat exits are both switched off.");
                return "paused";
            }
            var signals = await host.ExitSignals.GetAsync(p.ItemMarketHashName, SignalUse.Sale, ct);

            // The old scheduler sold on Steam whenever the relist could not be priced, e.g. because the
            // listing search budget was spent. Without CSFloat evidence the decision waits instead.
            bool relistPossible = settings.Evaluation.AllowRelistExit && host.GbpPerUsd > 0;
            if (relistPossible && (!signals.HasCSFloatDemand || signals.Competitors == null) && p.SaleDeferrals < MaxSaleDeferrals)
            {
                p.SaleDeferrals++;
                p.SaleDeferredUntilUtc = utcNow() + DeferralDelay;
                await host.SaveAsync(p);
                host.Log($"Sale of {p.ItemMarketHashName} postponed ({p.SaleDeferrals}/{MaxSaleDeferrals}): {string.Join("; ", signals.Missing)}");
                return "deferred";
            }

            DateTime now = utcNow();
            var environment = host.ExitEnvironment;
            var (plan, demand, anchor) = PlanFor(p, signals, listedPrice: null, exposure: 0, environment);
            if (environment.CSFloatSellingPaused && relistPossible)
            {
                // The CSFloat account is away, so a relist cannot sell now. Sell on Steam only if it would win anyway;
                // otherwise wait for the account to come back rather than dump the item on Steam.
                var (unpaused, _, _) = PlanFor(p, signals, listedPrice: null, exposure: 0, environment with { CSFloatSellingPaused = false });
                if (unpaused.Best?.Route == ExitRoute.CSFloatRelist)
                {
                    p.SaleDeferredUntilUtc = now + PausedRetry;
                    await host.SaveAsync(p);
                    host.Log($"Sale of {p.ItemMarketHashName} waits: CSFloat selling is paused (away) and the relist is the better exit — {unpaused.Rationale}");
                    return "paused";
                }
            }

            if (environment.SteamUnavailableReason is string steamDown)
            {
                // Selling on Steam needs the bot's Steam login, which only Klives can approve. When Steam is the better
                // exit the sale waits for it (the service asks him, once) rather than relist for less — until the outage
                // has lasted SteamOutageRelistAfter, when an available relist is taken instead. Waiting never counts as
                // a failed sale: counting it is how a lapsed login turned every waiting item into a manual-look alert.
                var (withSteam, _, _) = PlanFor(p, signals, listedPrice: null, exposure: 0, environment with { SteamUnavailableReason = null });
                if (withSteam.Best?.Route == ExitRoute.SteamMarket)
                {
                    if (p.WaitingForSteamLoginSinceUtc == default) p.WaitingForSteamLoginSinceUtc = now;
                    TimeSpan waited = now - p.WaitingForSteamLoginSinceUtc;
                    if (plan.Best == null || waited < SteamOutageRelistAfter)
                        return await WaitForSteamLoginAsync(p, now, steamDown);
                    host.Log($"The Steam login has been down {waited.TotalHours:F0} h; {p.ItemMarketHashName} takes the best exit without Steam — {plan.Rationale}");
                }
            }

            var best = plan.Best;
            if (best == null && (host.GbpPerUsd <= 0 || signals.Book == null || relistPossible && (!signals.HasCSFloatDemand || signals.Competitors == null)))
            {
                // Nothing could be priced because the prices couldn't be read: that says nothing about the position.
                p.LastSaleAttemptUtc = now;
                return await WaitOutOutageAsync(p, now, "no exit could be priced: " + (signals.Missing.Count > 0 ? string.Join("; ", signals.Missing) : plan.Rationale));
            }
            if (best == null)
            {
                // Logged, not alerted: if it keeps happening the position stops being sold automatically and the
                // service reports it once, with this reason.
                p.SaleAttempts++;
                p.LastSaleAttemptUtc = now;
                p.LastSaleFailure = "no exit could be priced: " + plan.Rationale;
                await host.SaveAsync(p);
                host.Log($"Can't price a sale of {p.ItemMarketHashName} ({p.SaleAttempts} of the allowed attempts): {plan.Rationale}. Retrying in 6 hours.");
                return "unsellable";
            }

            int depthBid = signals.Book?.PriceAtBuyDepth(3) ?? 0;
            if (best.Route == ExitRoute.SteamMarket)
            {
                p.RecordExitDecision(ExitDecision.From(plan, "sale", "steam", depthBid, anchor));
                return await SellOnSteamCountedAsync(p, best.Price, now);
            }

            // Counted before listing, like the Steam sale: a listing CSFloat keeps refusing used to be retried every
            // five minutes for ever, never reaching the attempt limit (so never reported, and never tried on Steam).
            // Given back below when what stopped it was not the position (not tradable yet, an unreadable inventory, rate limit,
            // the API key, CSFloat failing or not answering).
            DateTime lastAttempt = p.LastSaleAttemptUtc;
            p.SaleAttempts++;
            p.LastSaleAttemptUtc = now;
            await host.SaveAsync(p);
            string? listingId;
            try { listingId = await host.ListOnCSFloatAsync(p, best.Price, ct); }
            catch (Exception ex) when (ex is CSFloatRateLimitedException or CSFloatAuthException or InventoryUnreadableException)
            {
                p.SaleAttempts--;
                p.LastSaleAttemptUtc = lastAttempt;
                p.SaleDeferredUntilUtc = ex is CSFloatRateLimitedException limited && limited.RetryAtUtc > now ? limited.RetryAtUtc : now + SteamInventoryRetry;
                await host.SaveAsync(p);
                host.Log($"Relisting {p.ItemMarketHashName} on CSFloat postponed: {ex.Message}");
                return "deferred";
            }
            catch (Exception ex) when (ex is not UnitNotInInventoryException && !IsRefusal(ex) && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                // CSFloat failed, or its answer never came: that says nothing about the position. The listing may exist; then
                // the next try is refused (a unit can only be listed once) and that refusal counts.
                p.SaleAttempts--;
                return await WaitOutOutageAsync(p, now, "relist outcome unknown (check CSFloat for a listing of it): " + ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // CSFloat refused it, or the inventory has no such unit and nothing was offered: either way it counts.
                p.LastSaleFailure = ex is UnitNotInInventoryException ? ex.Message : "CSFloat refused the relist: " + ex.Message;
                EndOutage(p);
                await host.SaveAsync(p);
                host.Log($"Relisting {p.ItemMarketHashName} on CSFloat failed ({p.SaleAttempts} of the allowed attempts): {ex.Message}");
                return "failed";
            }
            if (listingId == null)
            {
                // CSFloat still sees the item inside Valve's trade protection (its inventory lags the unlock, or a new
                // lock appeared). Look again shortly, and don't count it as a failed sale.
                p.SaleAttempts--;
                p.LastSaleAttemptUtc = lastAttempt;
                p.SaleDeferredUntilUtc = now + NotTradableRetry;
                await host.SaveAsync(p);
                if (p.PredictedTimeToBeResoldOnSteam != default && now - p.PredictedTimeToBeResoldOnSteam.ToUniversalTime() > TimeSpan.FromDays(1))
                    await host.AlertAsync("still-locked:" + p.CSFloatListingID, "CS2 Arbitrage — item still trade-locked",
                        $"**{p.ItemMarketHashName}** should have unlocked at {p.PredictedTimeToBeResoldOnSteam.ToUniversalTime():dd/MM HH:mm} UTC, but CSFloat still shows it as not tradable. " +
                        "A new lock (a trade reversal, or a Steam trade/Market restriction on the account)?");
                return "not tradable";
            }
            p.WaitingForSteamLoginSinceUtc = default;
            p.LastSaleFailure = "";
            EndOutage(p);
            p.RecordExitDecision(ExitDecision.From(plan, "sale", "relist", depthBid, anchor));
            StartRelistEpisode(p, listingId, best.Price, demand!, anchor);
            await host.SaveAsync(p);
            await host.NotifyAsync(p, "CS2 item relisted on CSFloat",
                $"**{p.ItemMarketHashName}** listed at **${best.Price / 100.0:F2}**.\n{Explain(plan)}\nYou'll be told when it sells.");
            return "relist";
        }

        /// <summary>
        /// Re-checks a live relist: keep it, re-price it, or take it down and sell on Steam. Every unsold hour is
        /// evidence that demand is weaker than modelled, so a listing that does not sell drifts towards a price
        /// (or exit) that does. Returns "keep", "reprice", "steam", "cooldown", "capped", "deferred" or "skip".
        /// </summary>
        public async Task<string> ReviewListingAsync(PurchasedListing p, CancellationToken ct)
        {
            if (p.CurrentStrategicStage != StrategicStages.WaitingForCSFloatResale || string.IsNullOrEmpty(p.CSFloatResaleListingID)) return "skip";
            DateTime now = utcNow();
            // A sale the bot inferred from the listing (its trade never showed up) is checked again until the unit
            // leaves (completed) or the sale lapses (sell it again); a sale the trade monitor follows is left to it.
            if (p.LastTradeState == RelistReconciliation.InferredSoldState)
            {
                if (await SettleRelistAsync(p, now, ct) is string settled) return settled;
                if (p.LastTradeState == RelistReconciliation.InferredSoldState) return await PostponeAsync(p, now + RelistReconciliation.SoldRecheck, "sold");
                // Listed again: review it like any other live listing.
            }
            if (p.ResaleSoldAtUtc != default || SaleSender.IsBeingDelivered(p)) return "skip"; // a buyer has it, or can still take it
            // A cancelled sale normally puts the listing back up, but CSFloat may have taken it down instead: ask once.
            if (p.LastTradeState is "resale:cancelled" or "resale:failed" && p.RelistCheckedAfterTradeId != p.ResaleTradeId)
            {
                if (await SettleRelistAsync(p, now, ct) is string gone) return gone;
                if (p.RelistConfirmedLiveUtc == now) p.RelistCheckedAfterTradeId = p.ResaleTradeId;
            }
            var environment = host.ExitEnvironment;
            if (environment.CSFloatSellingPaused)
            {
                // Away: the listing is hidden, so unsold time is no evidence against its price, and nothing should change.
                p.RelistExposureUpdatedUtc = now;
                p.NextExitReviewUtc = now + PausedRetry;
                await host.SaveAsync(p);
                return "paused";
            }
            AccrueExposure(p, now);
            // The market keeps buying this item but not ours: often the listing itself (sold with its trade out of sight,
            // taken down, hidden) rather than the price. Ask CSFloat early and again as the wait grows, because every
            // unsold hour counts against how the bot values all its other purchases.
            if (p.RelistTotalExposure - p.RelistConfirmedExposure >= CheckLiveAfterExpectedSales
                && await SettleRelistAsync(p, now, ct) is string notLive) return notLive;
            if (p.RelistTotalExposure >= OverdueExpectedSales)
            {
                // Only a listing CSFloat still shows as live needs a person.
                await host.AlertAsync("relist-overdue:" + p.CSFloatListingID, "CS2 Arbitrage — relist overdue",
                    $"**{p.ItemMarketHashName}** has been listed {(now - p.ListedOnCSFloatAtUtc).TotalDays:F1} days (now ${p.CSFloatResalePriceCents / 100.0:F2}) " +
                    $"and should have sold ~{p.RelistTotalExposure:F0} times by now at the rates CSFloat shows. Check the listing is live and visible: https://csfloat.com/item/{p.CSFloatResaleListingID}");
            }

            var signals = await host.ExitSignals.GetAsync(p.ItemMarketHashName, SignalUse.Review, ct);
            if (SaleSender.IsBeingDelivered(p)) return "skip"; // sold while all this was read
            if (!signals.HasCSFloatDemand || signals.Competitors == null)
            {
                // Never touch a live listing on missing data (the proxies are pessimistic); look again soon.
                p.NextExitReviewUtc = now.AddHours(1);
                await host.SaveAsync(p);
                host.Log($"Relist review of {p.ItemMarketHashName} postponed: {string.Join("; ", signals.Missing)}");
                return "deferred";
            }
            var (plan, demand, anchor) = PlanFor(p, signals, p.CSFloatResalePriceCents, p.RelistModelExposure, environment);
            var best = plan.Best;
            int depthBid = signals.Book?.PriceAtBuyDepth(3) ?? 0;
            string outcome;

            if (best == null || best.IsCurrentListing || demand == null)
            {
                outcome = "keep";
            }
            else if (now - p.LastRelistChangeUtc < MinTimeBetweenChanges)
            {
                outcome = "cooldown";
            }
            else if (p.RelistRepriceCount >= MaxRelistChanges)
            {
                outcome = "capped";
                await host.AlertAsync("relist-capped:" + p.CSFloatListingID, "CS2 Arbitrage — relist needs a look",
                    $"**{p.ItemMarketHashName}** has been re-priced {p.RelistRepriceCount} times without selling. {plan.Rationale}");
            }
            else if (!host.Settings.AutoManageRelists)
            {
                outcome = "keep";
                await host.AlertAsync("relist-advice:" + p.CSFloatListingID, "CS2 Arbitrage — relist advice",
                    $"**{p.ItemMarketHashName}** (listed at ${p.CSFloatResalePriceCents / 100.0:F2}): the model would act — {plan.Rationale}. Automatic re-pricing is off.");
            }
            else if (best.Route == ExitRoute.CSFloatRelist)
            {
                int from = p.CSFloatResalePriceCents;
                if (!await host.RepriceOnCSFloatAsync(p, best.Price, ct))
                {
                    // Refused: find out why (sold, taken down) instead of retrying the same change every hour for ever.
                    if (await SettleRelistAsync(p, now, ct) is string settled) return settled;
                    p.NextExitReviewUtc = now + FailedChangeRetry;
                    await host.SaveAsync(p);
                    return "failed";
                }
                p.RelistRepriceCount++;
                // Only the part of the no-sale evidence that bears on the new price carries over.
                if (anchor > 0) p.RelistModelExposure *= ExitPlanner.EvidenceWeight(demand, from / (double)anchor, best.Price / (double)anchor);
                p.CSFloatResalePriceCents = best.Price;
                p.LastRelistChangeUtc = now;
                host.ExitSignals.InvalidateCompetition(p.ItemMarketHashName);
                outcome = "reprice";
                await host.NotifyAsync(p, "CS2 relist re-priced",
                    $"**{p.ItemMarketHashName}**: ${from / 100.0:F2} → **${best.Price / 100.0:F2}** after {(now - p.ListedOnCSFloatAtUtc).TotalDays:F1} days unsold.\n{Explain(plan)}");
            }
            else
            {
                // The Steam sale waits for Klives to confirm it in the Steam app (up to a day), so it runs as a claimed
                // background sale: the review loop moves on to the other relists, and the sale scheduler can't pick the
                // unit up and sell it a second time while it waits. If the withdrawal fails, the review looks again later.
                p.NextExitReviewUtc = now + FailedChangeRetry;
                int price = best.Price;
                if (!host.TryStartSale(p, () => WithdrawAndSellOnSteamAsync(p, plan, price, depthBid, anchor, now, ct))) return "skip";
                return "steam";
            }

            if (demand != null && p.CSFloatResalePriceCents > 0 && anchor > 0)
                p.RelistBaseDaysToSell = demand.ExpectedDaysToSell(p.CSFloatResalePriceCents / (double)anchor);
            p.NextExitReviewUtc = now + ReviewInterval(best?.ExpectedDaysToSell ?? 7);
            if (outcome is "reprice" or "capped" || p.ExitHistory.Count == 0 || p.ExitHistory[^1].AtUtc < now.AddHours(-24))
                p.RecordExitDecision(ExitDecision.From(plan, "review", outcome, depthBid, anchor));
            await host.SaveAsync(p);
            return outcome;
        }

        /// <summary>
        /// Asks CSFloat what became of the relist (and the inventory whether its unit is still there) and settles the
        /// position when the answer says it is no longer a live listing. Returns the outcome when the position moved on
        /// ("sold", "completed", "relist-gone", "left-inventory"), or null when it is still a live listing, when nothing could
        /// be read, or when the trade check is delivering it.
        /// </summary>
        public async Task<string?> SettleRelistAsync(PurchasedListing p, DateTime now, CancellationToken ct)
        {
            if (SaleSender.IsBeingDelivered(p)) return null;
            RelistFacts facts;
            // One review can ask twice (overdue, then a refused re-price): the first answer serves both.
            var earlier = lastInspection;
            if (earlier.ListingId == p.CSFloatResaleListingID && earlier.AtUtc == now && earlier.Facts != null) facts = earlier.Facts;
            else
            {
                try { facts = await host.InspectRelistAsync(p, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    host.Log($"Couldn't read what became of the relist of {p.ItemMarketHashName}: {ex.Message}");
                    return null;
                }
                lastInspection = (p.CSFloatResaleListingID, now, facts);
                if (SaleSender.IsBeingDelivered(p)) return null; // its trade showed up while CSFloat was asked
            }
            var verdict = RelistReconciliation.Decide(facts, p, now);
            bool wasInferredSale = p.LastTradeState == RelistReconciliation.InferredSoldState;
            string listing = p.CSFloatResaleListingID;
            if (verdict is RelistVerdict.Unknown or RelistVerdict.StillListed)
            {
                if (verdict == RelistVerdict.StillListed)
                {
                    if (wasInferredSale)
                    {
                        // Back on the market (the buyer's purchase was cancelled and CSFloat relisted it): the clock resumes.
                        p.ResaleSoldAtUtc = default;
                        p.LastTradeState = "resale:listed";
                        p.RelistExposureUpdatedUtc = now;
                    }
                    p.RelistConfirmedExposure = p.RelistTotalExposure;
                    p.RelistConfirmedLiveUtc = now;
                    await host.SaveAsync(p);
                }
                return null;
            }
            if (verdict == RelistVerdict.SoldAwaitingTrade && wasInferredSale)
            {
                RelistReconciliation.Apply(verdict, facts, p, now, host.GbpPerUsd, host.Settings.Exit.SellerFee);
                await host.SaveAsync(p);
                if (p.RelistSoldUnseenAlertDue)
                {
                    p.RelistSoldUnseenAlertDue = false;
                    await host.SaveAsync(p);
                    await AlertSoldUnseenAsync(p, listing);
                }
                return "sold";
            }

            string? note = RelistReconciliation.Apply(verdict, facts, p, now, host.GbpPerUsd, host.Settings.Exit.SellerFee);
            await host.SaveAsync(p);
            host.Log($"{p.ItemMarketHashName}: {note}");
            switch (verdict)
            {
                case RelistVerdict.SoldAwaitingTrade:
                    if (host.SendsSales)
                    {
                        // Sold a moment ago, most likely: the bot sends it as soon as its trade is in the list. Only one
                        // that still isn't there at the next look is Klives's.
                        p.RelistSoldUnseenAlertDue = true;
                        p.NextExitReviewUtc = now + TradeShowsUpWithin;
                        await host.SaveAsync(p);
                        return "sold";
                    }
                    await AlertSoldUnseenAsync(p, listing);
                    return "sold";
                case RelistVerdict.SoldAndDelivered:
                    await host.NotifyAsync(p, "CS2 arbitrage completed ✓ (inferred)",
                        $"**{p.ItemMarketHashName}** sold on CSFloat for ${p.CSFloatResalePriceCents / 100.0:F2} and has left the inventory: " +
                        $"profit £{p.ActualAbsoluteProfitInPounds:F2} ({p.ActualProfitPercentage:F1}%). The trade itself was never seen, so this is worked out from the listing price.");
                    return "completed";
                case RelistVerdict.BackToSale:
                    await host.NotifyAsync(p, "CS2 relist is no longer up — selling again",
                        $"CSFloat shows the relist of **{p.ItemMarketHashName}** as {facts.ListingState} and the unit is still in the inventory, so the bot will decide its exit again.");
                    return "relist-gone";
                default:
                    await host.NotifyAsync(p, "CS2 position closed",
                        $"The relist of **{p.ItemMarketHashName}** is {facts.ListingState} on CSFloat and the unit has left the inventory (sold or moved outside the bot).");
                    return "left-inventory";
            }
        }

        /// <summary>The trade check reads the sales every five minutes, so a sale's trade is in its list well within this.</summary>
        internal static readonly TimeSpan TradeShowsUpWithin = TimeSpan.FromMinutes(20);

        private Task AlertSoldUnseenAsync(PurchasedListing p, string listing) =>
            host.AlertAsync("relist-sold-unseen:" + listing, "CS2 Arbitrage — relist sold, send the trade",
                $"CSFloat shows the relist of **{p.ItemMarketHashName}** (${p.CSFloatResalePriceCents / 100.0:F2}) as sold, but its trade isn't among the recent trades. " +
                $"If CSFloat's Trades page shows it waiting, send it (2-hour deadline): https://csfloat.com/item/{listing}");

        /// <summary>The review's switch to Steam: takes the relist down, then sells the unit like any other Steam sale.</summary>
        private async Task WithdrawAndSellOnSteamAsync(PurchasedListing p, ExitPlan plan, int pricePence, int depthBid, int anchor, DateTime now, CancellationToken ct)
        {
            await host.DelistFromCSFloatAsync(p, ct);
            p.CSFloatResaleListingID = "";
            p.CurrentStrategicStage = StrategicStages.JustRetrieved;
            p.LastRelistChangeUtc = now;
            host.ExitSignals.InvalidateCompetition(p.ItemMarketHashName);
            p.RecordExitDecision(ExitDecision.From(plan, "review", "delist+steam", depthBid, anchor));
            await host.SaveAsync(p);
            await host.NotifyAsync(p, "CS2 relist withdrawn — selling on Steam",
                $"**{p.ItemMarketHashName}** didn't sell on CSFloat in {(now - p.ListedOnCSFloatAtUtc).TotalDays:F1} days.\n{Explain(plan)}");
            // If it isn't listed, the sale scheduler takes it from here like any other sale (an outage waits and never counts).
            string outcome = await SellOnSteamCountedAsync(p, pricePence, now);
            host.Log($"Steam sale of the withdrawn relist of {p.ItemMarketHashName}: {outcome}.");
        }

        /// <summary>Lists the unit on Steam, counting the attempt towards the position's failed-sale limit unless an outage stopped it.</summary>
        private async Task<string> SellOnSteamCountedAsync(PurchasedListing p, int pricePence, DateTime now)
        {
            // Counted before listing, so a sale that crashes mid-way still runs out of attempts; given back below
            // when what stopped it was an outage rather than the position.
            DateTime previousAttempt = p.LastSaleAttemptUtc;
            p.SaleAttempts++;
            p.LastSaleAttemptUtc = now;
            await host.SaveAsync(p);
            var result = await host.SellOnSteamAsync(p, pricePence);
            if (result.Listed)
            {
                p.WaitingForSteamLoginSinceUtc = default;
                p.LastSaleFailure = "";
                EndOutage(p);
                await host.SaveAsync(p);
                return "steam";
            }
            if (!result.CountsAsFailedAttempt)
            {
                p.SaleAttempts--;
                if (result.Outcome == SteamSellOutcome.MarketUnavailable) return await WaitOutOutageAsync(p, now, "Steam listing outcome unknown: " + result.Detail);
                p.LastSaleAttemptUtc = previousAttempt;
                if (result.Outcome == SteamSellOutcome.LoginUnavailable) return await WaitForSteamLoginAsync(p, now, result.Detail);
                p.SaleDeferredUntilUtc = now + (result.Outcome == SteamSellOutcome.NotMarketableYet ? NotTradableRetry : SteamInventoryRetry);
                await host.SaveAsync(p);
                host.Log($"Sale of {p.ItemMarketHashName} on Steam postponed: {result.Detail}.");
                return result.Outcome == SteamSellOutcome.NotMarketableYet ? "not tradable" : "steam unavailable";
            }
            p.LastSaleFailure = result.Detail;
            EndOutage(p);
            await host.SaveAsync(p);
            host.Log($"Selling {p.ItemMarketHashName} on Steam failed ({p.SaleAttempts} of the allowed attempts): {result.Detail}.");
            return "failed";
        }

        /// <summary>
        /// Whether CSFloat answered that it won't list this unit. A server error is not that, and neither is a 403 that is not
        /// about the key (Cloudflare in front of CSFloat).
        /// </summary>
        private static bool IsRefusal(Exception ex) =>
            ex is HttpRequestException { StatusCode: { } status } && (int)status is >= 400 and < 500
            && status is not (System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.RequestTimeout);

        /// <summary>
        /// Postpones a sale CSFloat or Steam failed on, without counting it: a day of server errors used up every attempt, and
        /// the position was never sold again. Klives is told once when it goes on for days.
        /// </summary>
        private async Task<string> WaitOutOutageAsync(PurchasedListing p, DateTime now, string failure)
        {
            if (p.SaleOutageSinceUtc == default || now - p.SaleOutageLastUtc > OutageGap)
            {
                p.SaleOutageSinceUtc = now;
                p.SaleOutageAlertedUtc = default;
            }
            p.SaleOutageLastUtc = now;
            p.SaleDeferredUntilUtc = now + OutageRetry;
            p.LastSaleFailure = failure;
            bool tell = now - p.SaleOutageSinceUtc >= OutageAlertAfter && p.SaleOutageAlertedUtc == default;
            if (tell) p.SaleOutageAlertedUtc = now;
            await host.SaveAsync(p);
            host.Log($"Sale of {p.ItemMarketHashName} postponed (not counted): {failure}");
            if (tell)
                await host.AlertAsync("sale-outage:" + p.CSFloatListingID, "CS2 Arbitrage — a sale is held up by an outage",
                    $"**{p.ItemMarketHashName}** could not be sold since {p.SaleOutageSinceUtc:dd/MM HH:mm} UTC ({failure}). " +
                    $"The bot still tries every {OutageRetry.TotalHours:0} hours; nothing waits for you, and you won't be told about this again.");
            return "deferred";
        }

        private static void EndOutage(PurchasedListing p)
        {
            p.SaleOutageSinceUtc = default;
            p.SaleOutageLastUtc = default;
            p.SaleOutageAlertedUtc = default;
        }

        private async Task<string> PostponeAsync(PurchasedListing p, DateTime nextReviewUtc, string outcome)
        {
            p.NextExitReviewUtc = nextReviewUtc;
            await host.SaveAsync(p);
            return outcome;
        }

        /// <summary>Plans an exit for a held (tradable) unit from fresh signals.</summary>
        public (ExitPlan Plan, CSFloatDemand? Demand, int AnchorCents) PlanFor(PurchasedListing p, ExitSignals signals, int? listedPrice, double exposure, ExitEnvironment? environment = null)
        {
            DateTime now = utcNow();
            int anchor = AnchorCents(p, signals, host.GbpPerUsd);
            var demand = anchor > 0
                ? CSFloatDemand.Build(p.ItemMarketHashName, anchor, signals.SalesGraph, signals.RecentSales, signals.Competitors,
                    signals.ReferenceQuantity, host.OwnSteamId, p.CSFloatResaleListingID, now)
                : null;
            var context = new ExitContext
            {
                MarketHashName = p.ItemMarketHashName,
                CostPence = p.PurchaseCostPence > 0 ? p.PurchaseCostPence : (int)Math.Round((p.comparison?.CSFloatListing.PriceInPounds ?? 0) * 100),
                DaysUntilTradable = 0,
                AnchorCents = anchor,
                GbpPerUsd = host.GbpPerUsd,
                ConversionCoefficient = host.ConversionCoefficient,
                Book = signals.Book,
                Forecast = PriceForecaster.Forecast(signals.SteamHistory, p.ItemMarketHashName, now, host.MarketModel),
                Demand = demand,
                AllowRelist = host.Settings.Evaluation.AllowRelistExit,
                AllowSteam = host.Settings.Evaluation.AllowSteamExit,
                ListedPriceCents = listedPrice,
                ListedHazardExposure = exposure,
                Calibration = host.ExitCalibration,
                Environment = environment ?? host.ExitEnvironment,
            };
            return (ExitPlanner.Plan(context, host.Settings.Exit, now), demand, anchor);
        }

        /// <summary>CSFloat's value for this unit now: today's base value × the unit's float factor at purchase.</summary>
        public static int AnchorCents(PurchasedListing p, ExitSignals signals, double gbpPerUsd)
        {
            double factor = p.AnchorFloatFactor > 0 ? Math.Min(p.AnchorFloatFactor, 1.0) : 1.0; // never count a float premium
            if (signals.ReferenceBaseCents is int baseNow && baseNow > 0) return (int)Math.Round(baseNow * factor);
            if (p.AnchorCentsAtPurchase > 0) return p.AnchorCentsAtPurchase;
            int legacyPence = p.comparison?.CSFloatListing.AppraisalBasePriceInPence ?? 0;
            return legacyPence > 0 && gbpPerUsd > 0 ? (int)Math.Floor(legacyPence / gbpPerUsd) : 0;
        }

        private async Task<string> WaitForSteamLoginAsync(PurchasedListing p, DateTime now, string why)
        {
            if (p.WaitingForSteamLoginSinceUtc == default) p.WaitingForSteamLoginSinceUtc = now;
            p.SaleDeferredUntilUtc = now + SteamLoginRetry;
            await host.SaveAsync(p);
            host.Log($"Sale of {p.ItemMarketHashName} waits for the Steam login ({why}); waiting since {p.WaitingForSteamLoginSinceUtc:u}.");
            return "waiting for steam login";
        }

        private void StartRelistEpisode(PurchasedListing p, string listingId, int priceCents, CSFloatDemand demand, int anchor)
        {
            DateTime now = utcNow();
            SaleSender.Forget(p); // a finished delivery belongs to the last sale
            p.ResaleTradeId = "";
            p.CSFloatResaleListingID = listingId;
            p.CSFloatResalePriceCents = priceCents;
            p.CurrentStrategicStage = StrategicStages.WaitingForCSFloatResale;
            if (p.ListedOnCSFloatAtUtc == default) p.ListedOnCSFloatAtUtc = now;
            p.LastRelistChangeUtc = now;
            p.RelistExposureUpdatedUtc = now;
            p.RelistBaseDaysToSell = anchor > 0 ? demand.ExpectedDaysToSell(priceCents / (double)anchor) : 0;
            p.ResaleSoldAtUtc = default;
            p.NextExitReviewUtc = now + ReviewInterval(p.RelistBaseDaysToSell);
        }

        /// <summary>Adds the expected sales (base model) the listing sat through since the last update.</summary>
        public static void AccrueExposure(PurchasedListing p, DateTime nowUtc)
        {
            if (p.RelistBaseDaysToSell > 0 && p.RelistExposureUpdatedUtc != default && nowUtc > p.RelistExposureUpdatedUtc)
            {
                double expectedSales = (nowUtc - p.RelistExposureUpdatedUtc).TotalDays / p.RelistBaseDaysToSell;
                p.RelistModelExposure += expectedSales;
                p.RelistTotalExposure += expectedSales;
            }
            p.RelistExposureUpdatedUtc = nowUtc;
        }

        /// <summary>
        /// Takes back the unsold time counted since CSFloat last showed the listing as live. Nobody could have bought a
        /// listing that was not up, so that time says nothing about the price.
        /// </summary>
        public static void DropUnconfirmedExposure(PurchasedListing p, DateTime nowUtc)
        {
            double assumed = Math.Max(0, p.RelistTotalExposure - p.RelistConfirmedExposure);
            p.RelistTotalExposure -= assumed;
            p.RelistModelExposure = Math.Max(0, p.RelistModelExposure - assumed);
            p.RelistExposureUpdatedUtc = nowUtc;
        }

        /// <summary>Review a third of the way through the expected wait, between 2 and 12 hours.</summary>
        public static TimeSpan ReviewInterval(double expectedDaysToSell) =>
            TimeSpan.FromHours(Math.Clamp(expectedDaysToSell * 24 / 3, 2, 12));

        public static string Explain(ExitPlan plan)
        {
            string evidence = plan.SalesPerDay > 0
                ? $"CSFloat demand: {plan.SalesPerDay:0.##} sales/day ({plan.SalesRateBasis})" +
                  (double.IsFinite(plan.DaysSinceLastCSFloatSale) ? $", last sale {ExitOption.FormatDays(plan.DaysSinceLastCSFloatSale)} ago" : "") +
                  (plan.MedianValueRatio > 0 ? $", buyers pay ~{plan.MedianValueRatio:P0} of CSFloat's value" : "") +
                  (plan.DemandMultiplier < 0.95 ? $"; demand marked down to {plan.DemandMultiplier:P0} on the evidence so far" : "")
                : "";
            return plan.Rationale + (evidence.Length > 0 ? "\n" + evidence : "");
        }
    }
}
