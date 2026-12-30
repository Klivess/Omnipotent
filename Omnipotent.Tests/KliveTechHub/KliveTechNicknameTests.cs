using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveTechHub;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using HubService = Omnipotent.Services.KliveTechHub.KliveTechHub;

namespace Omnipotent.Tests.KliveTechHub
{
    /// <summary>Nicknames for gadgets, with their real files in the test's data folder.</summary>
    // These classes take turns: loading or forgetting gadgets opens every file in the one shared folder.
    [Collection("KliveTech gadget files")]
    public sealed class KliveTechNicknameTests : IDisposable
    {
        private const BindingFlags Members =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private readonly string address = Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);
        private readonly string otherAddress = Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);

        public void Dispose()
        {
            File.Delete(FileOf(address));
            File.Delete(FileOf(otherAddress));
        }

        [Fact]
        public async Task ANickname_ReplacesTheNameEverywhere_AndSurvivesARestart()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget lamp = Gadget(address, "lamp-id", "KliveTech-01");
            Assert.True(hub.TryRegisterDirectGadget(address, lamp));
            await hub.RememberKliveTechDevice(lamp);

            HubService.GadgetNames names = await hub.SetNicknameAsync("lamp-id", "  Desk \n lamp ", "Klives");

            Assert.Equal(new HubService.GadgetNames("lamp-id", "Desk lamp", "KliveTech-01", "Desk lamp"), names);
            JObject json = JObject.Parse(JsonConvert.SerializeObject(Assert.Single(hub.connectedGadgets)));
            Assert.Equal("Desk lamp", json["name"]!.Value<string>());
            Assert.Equal("KliveTech-01", json["deviceName"]!.Value<string>());
            HubService.HubStatus status = hub.BuildHubStatus();
            Assert.Equal("Desk lamp", Assert.Single(status.remembered).name);
            HubService.HubEvent renamed = Assert.Single(status.events, e => e.kind == "renamed");
            Assert.Equal("KliveTech-01 is now called Desk lamp.", renamed.text);
            Assert.Equal("Klives", renamed.by);
            Assert.StartsWith("**Desk lamp**", hub.DescribeFleetText());

            // The file keeps the gadget's own name where a server from before nicknames looks for it.
            Assert.Equal("KliveTech-01", JObject.Parse(File.ReadAllText(FileOf(address)))["name"]!.Value<string>());

            HubService restarted = NewHub();
            await restarted.LoadRememberedDevicesAsync(CancellationToken.None);
            Assert.Equal("Desk lamp", Remembered(restarted, "lamp-id").name);
            // New firmware may report another name; the nickname stays.
            HubService.KliveTechGadget back = Gadget(address, "lamp-id", "KliveTech Lamp v2");
            Assert.True(restarted.TryRegisterDirectGadget(address, back));
            await restarted.RememberKliveTechDevice(back);
            Assert.Equal("Desk lamp", back.name);
            Assert.Equal("KliveTech Lamp v2", Remembered(restarted, "lamp-id").deviceName);
        }

        [Fact]
        public async Task AnOfflineGadget_CanBeNicknamed_AndGetsItsOwnNameBack()
        {
            HubService hub = NewHub();
            hub.AddRememberedForTests(address, "KliveTech-01", "lamp-id");

            await hub.SetNicknameAsync("lamp-id", "Desk lamp", "Klives");
            Assert.Equal("Desk lamp", Remembered(hub, "lamp-id").name);
            Assert.Equal("Desk lamp", JObject.Parse(File.ReadAllText(FileOf(address)))["nickname"]!.Value<string>());

            await hub.SetNicknameAsync("lamp-id", "", "Klives");
            Assert.Equal("KliveTech-01", Remembered(hub, "lamp-id").name);
            Assert.Equal("", JObject.Parse(File.ReadAllText(FileOf(address)))["nickname"]!.Value<string>());
        }

        [Fact]
        public async Task AReplacedConnectionThatSavesLate_DoesNotBringTheOldNicknameBack()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget old = Gadget(address, "lamp-id", "KliveTech-01");
            hub.TryRegisterDirectGadget(address, old);
            await hub.RememberKliveTechDevice(old);
            await hub.SetNicknameAsync("lamp-id", "Desk lamp", "Klives");

            old.DisconnectDevice();
            HubService.KliveTechGadget current = Gadget(address, "lamp-id", "KliveTech-01");
            Assert.True(hub.TryRegisterDirectGadget(address, current));
            await hub.SetNicknameAsync("lamp-id", "Reading light", "Klives");
            await hub.RememberKliveTechDevice(old); // a battery reading that was still being handled

            Assert.Equal("Reading light", JObject.Parse(File.ReadAllText(FileOf(address)))["nickname"]!.Value<string>());
            Assert.Equal("Reading light", current.name);
        }

        [Fact]
        public async Task ANicknameGivenWhileTheGadgetIsBeingForgotten_DoesNotBringItBack()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget lamp = Gadget(address, "lamp-id", "KliveTech-01");
            Assert.True(hub.TryRegisterDirectGadget(address, lamp));
            await hub.RememberKliveTechDevice(lamp);
            lamp.DisconnectDevice();

            // Out of memory already, but its file is still waiting to be deleted.
            Task<string> forgetting = hub.ForgetGadgetAsync("lamp-id", "Klives");
            await Assert.ThrowsAsync<KeyNotFoundException>(() => hub.SetNicknameAsync("lamp-id", "Desk lamp", "Klives"));

            Assert.Equal("KliveTech-01", await forgetting);
            Assert.Empty(hub.BuildHubStatus().remembered);
            Assert.False(File.Exists(FileOf(address)));
        }

        [Fact]
        public async Task TwoAlikeGadgets_AreToldApartByNickname()
        {
            HubService hub = NewHub();
            HubService.KliveTechGadget left = Gadget(address, "left-id", "KliveTech Blind");
            HubService.KliveTechGadget right = Gadget(otherAddress, "right-id", "KliveTech Blind");
            hub.AddLiveGadgetForTests(left);
            hub.AddLiveGadgetForTests(right);

            await hub.SetNicknameAsync("left-id", "Left blind", "Klives");
            Assert.Same(left, hub.GetKliveTechGadgetByName("left blind"));
            Assert.Same(right, hub.GetKliveTechGadgetByName("KliveTech Blind"));
            await hub.SetNicknameAsync("right-id", "Right blind", "Klives");
            Assert.NotNull(hub.GetKliveTechGadgetByName("KliveTech Blind")); // callers from before the nicknames

            // Neither the other's nickname nor its own name can be taken.
            await Assert.ThrowsAsync<InvalidOperationException>(() => hub.SetNicknameAsync("right-id", "LEFT BLIND", "Klives"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => hub.SetNicknameAsync("right-id", "KliveTech Blind", "Klives"));
            Assert.Equal("Right blind", right.name);
        }

        [Fact]
        public async Task TheRoute_SetsAndRemovesANickname_AndSaysWhatIsWrong()
        {
            HubService hub = NewHub();
            hub.AddRememberedForTests(address, "KliveTech-01", "lamp-id");
            hub.AddRememberedForTests(otherAddress, "KliveTech-02", "fan-id");

            (int status, JObject reply) = await Post(hub, new { gadgetID = "lamp-id", nickname = "Desk lamp" });
            Assert.Equal(200, status);
            Assert.Equal("Desk lamp", reply["name"]!.Value<string>());
            Assert.Equal("KliveTech-01", reply["deviceName"]!.Value<string>());

            Assert.Equal(404, (await Post(hub, new { gadgetID = "nope", nickname = "x" })).Status);
            Assert.Equal(409, (await Post(hub, new { gadgetID = "fan-id", nickname = "Desk lamp" })).Status);
            Assert.Equal(400, (await Post(hub, new { gadgetID = "lamp-id", nickname = new string('x', 49) })).Status);
            // A misspelt field is not a request to remove the nickname.
            Assert.Equal(400, (await Post(hub, new { gadgetID = "lamp-id", nick = "x" })).Status);
            Assert.Equal("Desk lamp", Remembered(hub, "lamp-id").name);

            (status, reply) = await Post(hub, new { gadgetID = "lamp-id", nickname = " " });
            Assert.Equal(200, status);
            Assert.Equal("KliveTech-01", reply["name"]!.Value<string>());
        }

        private static HubService.KliveTechGadget Gadget(string address, string id, string deviceName) => new()
        {
            deviceName = deviceName,
            IPAddress = address,
            IPAddressLong = Convert.ToInt64(address, 16),
            gadgetID = id,
            isOnline = true
        };

        private static HubService.RememberedStatus Remembered(HubService hub, string id) =>
            Assert.Single(hub.BuildHubStatus().remembered, entry => entry.gadgetID == id);

        private static string FileOf(string address) => Path.Combine(
            Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveTechHubGadgetsDirectory)),
            address + ".kliveTechGadget");

        private static async Task<(int Status, JObject Body)> Post(HubService hub, object body)
        {
            ApiService.UserRequest request = new()
            {
                userParameters = new(),
                userMessageContent = JsonConvert.SerializeObject(body),
                capture = new ApiService.CapturedResponse()
            };
            await (Task)typeof(KliveTechRoutes).GetMethod("SetGadgetNickname", Members)!
                .Invoke(new KliveTechRoutes(hub), new object[] { request })!;
            return (request.capture!.StatusCode, JObject.Parse(Encoding.UTF8.GetString(request.capture.Body)));
        }

        private static HubService NewHub()
        {
            OmniServiceManager manager =
                (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService>();
            OmniLogging logger = new();
            typeof(OmniService).GetField("ServiceActive", Members)!.SetValue(logger, true);
            typeof(OmniServiceManager).GetField("logger", Members)!.SetValue(manager, logger);
            DataUtil files = new();
            files.ReplaceDataManager(manager);
            manager.fileHandlerService = files;
            files.ServiceStart();

            HubService hub = new();
            hub.ReplaceDataManager(manager);
            hub.ResetHubStatusForTests(true);
            return hub;
        }
    }
}
