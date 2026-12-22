using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>
    /// The firm's emergency authority as the live deployments see it. Live sessions send Kraken orders
    /// straight through the order router rather than through the firm's <c>OrderService</c>, so safe mode
    /// and the Firm, Kraken, account and strategy kill switches never reached them: an armed deployment kept
    /// trading every bar after Klives stopped trading on the Risk page. Each session asks here before
    /// every order and disarms itself when it was stopped on purpose: by a kill switch that covers it, or by
    /// safe mode set by hand.
    /// <para>Safe mode a check tripped does not disarm anything. It clears itself once its cause is gone, and a
    /// disarmed deployment can neither exit nor resume. <see cref="Execution.FirmGatedOrderRouter"/> holds back
    /// what adds exposure while it lasts, except for causes that are none of the sessions' (a drawdown of the whole
    /// firm, trouble at a venue they do not trade; see <see cref="EmergencyControls.IsSessionBlocked"/>).</para>
    /// <para>The firm layer attaches its controls when it is built; until then nothing is blocked, as before.</para>
    /// </summary>
    public static class LiveOrderGate
    {
        /// <summary>The firm's id for the account these orders go to, in the form its ledger and kill switches use.</summary>
        private static readonly string KrakenAccountId = $"{VenueId.Kraken}-{TradingEnvironment.Live}".ToLowerInvariant();

        private static volatile EmergencyControls? emergency;
        private static volatile AlertService? alerts;

        public static void Attach(EmergencyControls controls, AlertService? alertService = null)
        {
            emergency = controls;
            alerts = alertService;
        }

        public static void Detach()
        {
            emergency = null;
            alerts = null;
        }

        /// <summary>Why a live deployment has to stop; null when nobody stopped it. Kill switches
        /// scoped to a strategy match the strategy class or the deployment id.</summary>
        public static string? BlockReason(string deploymentId, string strategyClass)
        {
            var controls = emergency;
            if (controls == null) return null;
            if (controls.IsStoppedByHand(VenueId.Kraken, KrakenAccountId, strategyClass, out var reason)) return reason ?? "an emergency control is engaged";
            if (controls.IsStoppedByHand(VenueId.Kraken, KrakenAccountId, deploymentId, out reason)) return reason ?? "an emergency control is engaged";
            return null;
        }

        /// <summary>Says so when a deployment that was just disarmed still holds something: its strategy can no
        /// longer close it.</summary>
        public static Task ReportDisarmedAsync(string deploymentId, string strategyClass, string reason,
            IReadOnlyDictionary<string, decimal> holdings, bool openOrders)
        {
            var left = holdings.Where(h => h.Value != 0m).Select(h => $"{h.Value:0.########} {h.Key}").ToList();
            if (openOrders) left.Add("orders still being followed at Kraken");
            if (left.Count == 0) return Task.CompletedTask;
            return AlertAsync("Live deployment disarmed while holding",
                $"{strategyClass} ({deploymentId}) was disarmed ({reason}) and still has {string.Join(", ", left)}. Stops resting at Kraken stay in place, "
                + "but its strategy can no longer close the position. Pause or stop the deployment to sell, or clear the control and arm it again.",
                $"disarmed-holding:{deploymentId}:{DateTime.UtcNow:yyyyMMddHHmm}");
        }

        /// <summary>A critical alert (stored, pushed to Discord) when the firm layer is attached.</summary>
        public static async Task AlertAsync(string title, string message, string dedupeKey)
        {
            var sink = alerts;
            if (sink == null) return;
            try { await sink.CriticalAsync("execution", title, message, dedupeKey); } catch { }
        }
    }
}
