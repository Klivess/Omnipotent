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
    /// every order and disarms itself while a control covers it.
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

        /// <summary>Why a live deployment may not place orders now; null when nothing blocks it. Kill switches
        /// scoped to a strategy match the strategy class or the deployment id.</summary>
        public static string? BlockReason(string deploymentId, string strategyClass)
        {
            var controls = emergency;
            if (controls == null) return null;
            if (controls.IsBlocked(VenueId.Kraken, KrakenAccountId, strategyClass, out var reason)) return reason ?? "an emergency control is engaged";
            if (controls.IsBlocked(VenueId.Kraken, KrakenAccountId, deploymentId, out reason)) return reason ?? "an emergency control is engaged";
            return null;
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
