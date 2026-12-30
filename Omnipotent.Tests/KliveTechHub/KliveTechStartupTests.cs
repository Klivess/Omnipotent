using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Xunit.Abstractions;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using HubService = Omnipotent.Services.KliveTechHub.KliveTechHub;

namespace Omnipotent.Tests.KliveTechHub
{
    /// <summary>
    /// The live failure (25 Dec 2026): after an update a hub got 404 for about 7 minutes, because its address
    /// was registered after every setting and every other address of the service. The service's real start
    /// runs here, against a real settings store and the API's real route table.
    /// </summary>
    [Collection("KliveTech gadget files")]
    public sealed class KliveTechStartupTests : IDisposable
    {
        private const BindingFlags Members =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const string HubRoute = "/klivetech/hub/connect";
        private const string Token = "right-token";

        private readonly string root =
            Path.Combine(Path.GetTempPath(), "klivetech-start-" + Guid.NewGuid().ToString("N"));
        private readonly string hubId = Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);
        private readonly string hubFile;
        private readonly ITestOutputHelper output;
        private readonly HubService hub = new();
        private readonly ApiService api = new();
        private readonly DataUtil files = new();
        private readonly OmniLogging logger = new();
        private readonly OmniSettingsProtector protector;
        private readonly OmniGlobalSettingsManager settings;
        private readonly HttpListener listener = new();
        private readonly ManualResetEventSlim released = new(false);

        public KliveTechStartupTests(ITestOutputHelper output)
        {
            this.output = output;
            string gadgets = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveTechHubGadgetsDirectory));
            Directory.CreateDirectory(gadgets);
            hubFile = Path.Combine(gadgets, hubId + ".kliveTechGadget");
            File.WriteAllText(hubFile, JsonConvert.SerializeObject(new
            {
                name = "Kitchen Hub",
                IPAddress = hubId,
                IPAddressLong = Convert.ToInt64(hubId, 16),
                gadgetID = "stored-hub-id",
                connectionType = "Hub",
                isHub = true
            }));

            protector = new OmniSettingsProtector(Path.Combine(root, "keys"));
            settings = new OmniGlobalSettingsManager(Path.Combine(root, "settings"), protector);

            OmniServiceManager manager =
                (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            Field(typeof(OmniServiceManager), "OverallUptime").SetValue(manager, Stopwatch.StartNew());
            Field(typeof(OmniServiceManager), "logger").SetValue(manager, logger);
            manager.activeServices = new List<OmniService> { settings, api };
            manager.fileHandlerService = files;
            foreach (OmniService service in new OmniService[] { logger, settings, api, files, hub })
            {
                service.ReplaceDataManager(manager);
            }
            foreach (OmniService running in new OmniService[] { logger, settings, api })
            {
                Field(typeof(OmniService), "ServiceActive").SetValue(running, true);
            }
            files.ServiceStart();
        }

        public void Dispose()
        {
            released.Set();
            hub.TerminateService().GetAwaiter().GetResult();
            files.TerminateService().GetAwaiter().GetResult();
            listener.Close();
            protector.Dispose();
            File.Delete(hubFile);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }

        [WindowsDpapiFact]
        public async Task AHubCanConnect_AndKeepsItsStoredId_WhileTheRestOfTheStartIsStillWaiting()
        {
            await settings.InitializeAsync();
            await settings.GetStringOmniSetting("KliveTechHubAccessToken", Token, sensitive: true,
                parentServiceId: "0", parentServiceName: hub.GetName());
            // Raised by the read that creates a setting, before the reader gets it back: the start hangs there.
            settings.OnSettingsChanged += (_, change) =>
            {
                if (change.Setting.Name == "KliveTechAllowNewDevices") released.Wait(TimeSpan.FromSeconds(30));
            };

            bool? addressCameFirst = null;
            hub.BluetoothCheck = () =>
            {
                addressCameFirst = api.WebSocketRouteLookup.ContainsKey(HubRoute);
                return false;
            };

            hub.ServiceStart();
            await Until(() => api.WebSocketRouteLookup.ContainsKey(HubRoute), "the hub's address exists");
            Assert.False(api.ControllerLookup.ContainsKey("/klivetech/GetAllGadgets"));

            using ClientWebSocket client = new();
            await client.ConnectAsync(ServeTheHubsAddress(), CancellationToken.None);
            await client.SendAsync(
                Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(
                    new { Type = "hello", Protocol = 2, HubId = hubId, HubName = "Kitchen Hub", Token })),
                WebSocketMessageType.Text, true, CancellationToken.None);
            await Until(() => hub.connectedGadgets.Any(gadget => gadget.isOnline), "the hub is online");
            Assert.Equal("stored-hub-id", Assert.Single(hub.connectedGadgets).gadgetID);
            Assert.False(released.IsSet);
            Assert.True(addressCameFirst, "Looking for a Bluetooth adapter must not hold up the hub's address.");

            released.Set();
            await Until(() => api.ControllerLookup.ContainsKey("/klivetech/streamables/control"), "the start finishes");
            await Until(() => Logged("KliveTech start-up steps:") != null, "the step times are logged");
            string steps = Logged("KliveTech start-up steps:")!;
            output.WriteLine(steps);
            Assert.All(
                new[] { "access token", "remembered gadgets", "hub address", "Bluetooth check", "enrolment setting", "firmware settings", "other addresses" },
                step => Assert.Contains(step + " ", steps));
            client.Abort();
        }

        private string? Logged(string start) => logger.messagesToLog
            .Concat(logger.overallMessages)
            .Select(line => line.message)
            .FirstOrDefault(message => message?.StartsWith(start) == true);

        /// <summary>A listener that hands its sockets to the handler the service registered.</summary>
        private Uri ServeTheHubsAddress()
        {
            using TcpListener probe = new(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            _ = Task.Run(async () =>
            {
                HttpListenerContext context = await listener.GetContextAsync();
                WebSocket socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                await api.WebSocketRouteLookup[HubRoute].handler(context, socket, new NameValueCollection(), null);
            });
            return new Uri($"ws://localhost:{port}/");
        }

        private static async Task Until(Func<bool> condition, string what)
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, $"Not in time: {what}.");
                await Task.Delay(10);
            }
        }

        private static FieldInfo Field(Type type, string name) => type.GetField(name, Members)!;
    }
}
