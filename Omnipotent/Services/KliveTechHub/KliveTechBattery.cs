using Newtonsoft.Json.Linq;
using System.Globalization;

namespace Omnipotent.Services.KliveTechHub
{
    // Battery level: gadgets report it on the reserved "battery" Streamable (ReportBattery in the
    // KliveTech library). The latest reading sits on the gadget, and a low one messages Klives once.
    public sealed partial class KliveTechHub
    {
        internal const string BatteryStreamID = "battery";
        internal const int BatteryLowPercent = 15;
        internal const int BatteryRecoveredPercent = 30;
        private const double BatteryRecoveredVoltsFactor = 1.08;
        private const double BatteryPersistVoltsStep = 0.05;

        /// <summary>Replaces the Discord message in tests. Returns whether it was delivered.</summary>
        internal Func<string, Task<bool>>? BatteryAlertSenderForTests { get; set; }

        public sealed class BatteryStatus
        {
            public double volts { get; init; }
            /// <summary>Null when the gadget cannot estimate its charge.</summary>
            public int? percent { get; init; }
            public bool low { get; init; }
            public DateTime updatedUtc { get; init; }
        }

        internal static BatteryStatus? ParseBattery(JToken? value, DateTime receivedUtc)
        {
            if (value is not JObject reading ||
                reading["volts"] is not JValue { Type: JTokenType.Float or JTokenType.Integer } voltsToken)
            {
                return null;
            }
            double volts = voltsToken.Value<double>();
            if (!double.IsFinite(volts) || volts <= 0 || volts > 1000)
            {
                return null;
            }

            int? percent = null;
            if (reading["percent"] is JValue { Type: JTokenType.Float or JTokenType.Integer } percentToken)
            {
                double supplied = percentToken.Value<double>();
                if (supplied is >= 0 and <= 100)
                {
                    percent = (int)Math.Round(supplied);
                }
            }

            // The gadget knows its own cells, so its verdict wins over the percentage.
            bool low = reading["low"] is JValue { Type: JTokenType.Boolean } lowToken
                ? lowToken.Value<bool>()
                : percent <= BatteryLowPercent;
            return new BatteryStatus { volts = volts, percent = percent, low = low, updatedUtc = receivedUtc };
        }

        private static bool BatteryHasRecovered(BatteryStatus reading, double alertVolts)
        {
            // A battery rests back up a little after a load, which must not count as a new one.
            return !reading.low &&
                (reading.percent >= BatteryRecoveredPercent ||
                 reading.volts >= alertVolts * BatteryRecoveredVoltsFactor);
        }

        /// <summary>Records a reading. The returned task covers the alert and the save, and never throws.</summary>
        internal Task ApplyBatteryReading(KliveTechGadget gadget, JToken? value)
        {
            BatteryStatus? reading = ParseBattery(value, DateTime.UtcNow);
            if (reading == null)
            {
                return Task.CompletedTask;
            }

            bool alert = false;
            bool save;
            lock (gadget.BatteryLock)
            {
                BatteryStatus? previous = gadget.battery;
                gadget.battery = reading;
                save = previous == null || previous.low != reading.low ||
                    Math.Abs(previous.volts - reading.volts) >= BatteryPersistVoltsStep;

                if (gadget.BatteryAlertVolts is double alertVolts)
                {
                    if (!gadget.BatteryAlertInFlight && BatteryHasRecovered(reading, alertVolts))
                    {
                        gadget.BatteryAlertVolts = null;
                        save = true;
                    }
                }
                else if (reading.low)
                {
                    // Claimed before sending, so readings arriving meanwhile do not send another.
                    gadget.BatteryAlertVolts = reading.volts;
                    gadget.BatteryAlertInFlight = true;
                    alert = true;
                }
            }
            return alert || save ? FinishBatteryReadingAsync(gadget, reading, alert) : Task.CompletedTask;
        }

        private async Task FinishBatteryReadingAsync(KliveTechGadget gadget, BatteryStatus reading, bool alert)
        {
            if (alert)
            {
                bool delivered = false;
                try
                {
                    delivered = await SendBatteryAlertAsync(DescribeLowBattery(gadget.name, reading));
                }
                catch
                {
                    // Discord being down must not disturb the gadget. The next reading tries again.
                }
                lock (gadget.BatteryLock)
                {
                    gadget.BatteryAlertInFlight = false;
                    if (!delivered)
                    {
                        gadget.BatteryAlertVolts = null;
                    }
                }
                if (delivered)
                {
                    RecordHubEvent("battery-low", "warn", $"{gadget.name} has a low battery.", gadget);
                }
            }

            try
            {
                await SaveBatteryAsync(gadget);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Could not save the battery reading of {gadget.name}.");
            }
        }

        private async Task<bool> SendBatteryAlertAsync(string message)
        {
            if (BatteryAlertSenderForTests != null)
            {
                return await BatteryAlertSenderForTests(message);
            }
            // SendMessageToKlives reports failure by returning null rather than throwing.
            return await ExecuteServiceMethod<KliveBot_Discord.KliveBotDiscord>(
                "SendMessageToKlives", message) != null;
        }

        internal static string DescribeLowBattery(string gadgetName, BatteryStatus reading)
        {
            string volts = reading.volts.ToString("0.00", CultureInfo.InvariantCulture);
            string level = reading.percent.HasValue ? $"about {reading.percent}%, {volts} V" : $"{volts} V";
            return $"🪫 {gadgetName} has a low battery ({level}). Replace or recharge it soon.";
        }

        /// <summary>Saves only onto a gadget that is still remembered, so forgetting one stays final.</summary>
        private Task SaveBatteryAsync(KliveTechGadget gadget)
        {
            string address = NormalizeAddress(gadget.IPAddress);
            return rememberedDevices.ContainsKey(address) && BatteryAlertSenderForTests == null
                ? RememberKliveTechDevice(gadget)
                : Task.CompletedTask;
        }

        private static void RestoreBattery(KliveTechGadget gadget, RememberedGadget? remembered)
        {
            if (remembered == null)
            {
                return;
            }
            lock (gadget.BatteryLock)
            {
                gadget.battery ??= remembered.battery;
                gadget.BatteryAlertVolts ??= remembered.batteryAlertVolts;
            }
        }
    }
}
