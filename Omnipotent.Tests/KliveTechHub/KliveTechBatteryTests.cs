using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using HubService = Omnipotent.Services.KliveTechHub.KliveTechHub;

namespace Omnipotent.Tests.KliveTechHub
{
    public sealed class KliveTechBatteryTests
    {
        private readonly List<string> sent = new();
        private bool discordWorks = true;

        private HubService NewHub()
        {
            HubService hub = new();
            hub.ResetHubStatusForTests(true);
            hub.BatteryAlertSenderForTests = message =>
            {
                sent.Add(message);
                return Task.FromResult(discordWorks);
            };
            return hub;
        }

        private static HubService.KliveTechGadget Flipper() => new()
        {
            deviceName = "KliveTech Light Flipper", IPAddress = "0A1B2C3D4E5F", gadgetID = "flipper-id", isOnline = true
        };

        [Fact]
        public async Task LowBattery_SendsOneMessage_UntilTheBatteriesAreReplaced()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget gadget = Flipper();

            await hub.ApplyBatteryReading(gadget, JObject.Parse("{\"volts\":2.71,\"low\":false}"));
            Assert.Empty(sent);

            // Dips, rests back up a little, dips again: still the same flat batteries.
            foreach (string reading in new[]
            {
                "{\"volts\":2.30,\"low\":true}", "{\"volts\":2.28,\"low\":true}",
                "{\"volts\":2.36,\"low\":false}", "{\"volts\":2.25,\"low\":true}"
            })
            {
                await hub.ApplyBatteryReading(gadget, JObject.Parse(reading));
            }
            Assert.Contains("2.30 V", Assert.Single(sent));

            await hub.ApplyBatteryReading(gadget, JObject.Parse("{\"volts\":3.10,\"low\":false}"));
            await hub.ApplyBatteryReading(gadget, JObject.Parse("{\"volts\":2.29,\"low\":true}"));
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task FailedMessage_IsTriedAgainOnTheNextReading()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget gadget = Flipper();
            JObject low = JObject.Parse("{\"volts\":2.2,\"low\":true}");

            discordWorks = false;
            await hub.ApplyBatteryReading(gadget, low);
            discordWorks = true;
            await hub.ApplyBatteryReading(gadget, low);
            await hub.ApplyBatteryReading(gadget, low);

            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task ReadingsWhileAMessageIsBeingSent_DoNotSendAnother()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget gadget = Flipper();
            TaskCompletionSource<bool> discord = new();
            int calls = 0;
            hub.BatteryAlertSenderForTests = _ => { calls++; return discord.Task; };
            JObject low = JObject.Parse("{\"volts\":2.2,\"low\":true}");

            Task first = hub.ApplyBatteryReading(gadget, low);
            await hub.ApplyBatteryReading(gadget, low);
            discord.SetResult(true);
            await first;

            Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData("{\"volts\":3.7,\"percent\":15}", true)]
        [InlineData("{\"volts\":3.7,\"percent\":16}", false)]
        [InlineData("{\"volts\":3.7,\"percent\":5,\"low\":false}", false)]
        [InlineData("{\"volts\":1.0}", false)]
        public void Low_IsTheGadgetsVerdict_OrFifteenPercent(string json, bool low)
        {
            Assert.Equal(low, HubService.ParseBattery(JObject.Parse(json), DateTime.UtcNow)!.low);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"volts\":\"2.7\"}")]
        [InlineData("{\"volts\":0}")]
        [InlineData("{\"volts\":-1}")]
        [InlineData("[2.7]")]
        [InlineData("2.7")]
        public async Task MalformedReading_IsIgnored(string json)
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget gadget = Flipper();
            await hub.ApplyBatteryReading(gadget, JToken.Parse(json));
            Assert.Null(gadget.battery);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task GadgetJson_CarriesTheBattery_InTheShapeTheWebsiteReads()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget gadget = Flipper();
            await hub.ApplyBatteryReading(gadget, JObject.Parse("{\"volts\":2.71,\"percent\":60,\"low\":false}"));

            JObject json = JObject.Parse(JsonConvert.SerializeObject(gadget));
            Assert.Equal(2.71, json["battery"]!["volts"]!.Value<double>());
            Assert.Equal(60, json["battery"]!["percent"]!.Value<int>());
            Assert.False(json["battery"]!["low"]!.Value<bool>());
            Assert.Null(json["BatteryAlertVolts"]);
        }
    }
}
