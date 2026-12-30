using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HubService = Omnipotent.Services.KliveTechHub.KliveTechHub;

namespace Omnipotent.Tests.KliveTechHub
{
    /// <summary>
    /// The live failure (24 Dec 2026): the OLED Hub reconnected all day, each time "Replaced by a newer
    /// connection from the same hub". Pings are only answered while the server reads the socket, and it
    /// waited for a gadget's file to reach a busy disk first, so the hub gave up on it. Real sockets here,
    /// because the answers to pings come from the HTTP listener.
    /// </summary>
    [Collection("KliveTech gadget files")]
    public sealed class KliveTechRelayHeartbeatTests : IDisposable
    {
        private const BindingFlags Members =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const string Token = "right-token";

        private readonly HubService hub = new();
        /// <summary>Accepts writes and never does them: a disk that has stalled.</summary>
        private readonly DataUtil stalledDisk = new();
        private readonly HttpListener listener = new();
        private readonly CancellationTokenSource hubStop;

        public KliveTechRelayHeartbeatTests()
        {
            OmniServiceManager manager =
                (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService>();
            OmniLogging logger = new();
            Field(typeof(OmniService), "ServiceActive").SetValue(logger, true);
            Field(typeof(OmniServiceManager), "logger").SetValue(manager, logger);
            Field(typeof(OmniService), "ServiceActive").SetValue(stalledDisk, true);
            manager.fileHandlerService = stalledDisk;

            hub.ReplaceDataManager(manager);
            typeof(HubService).GetMethod("ResetRuntimeState", Members)!.Invoke(hub, new object[] { false });
            Field(typeof(HubService), "relayAccessToken").SetValue(hub, Token);
            hubStop = (CancellationTokenSource)Field(typeof(OmniService), "cancellationToken").GetValue(hub)!;
            typeof(HubService).GetMethod("SendDataLoopAsync", Members)!.Invoke(hub, new object[] { hubStop.Token });
        }

        public void Dispose()
        {
            hubStop.Cancel();
            listener.Close();
        }

        [Fact]
        public async Task ASlowDisk_DoesNotStopTheServerAnsweringAHubsPings()
        {
            string hubId = NewAddress();
            using ClientWebSocket client = new();
            client.Options.KeepAliveInterval = TimeSpan.FromMilliseconds(250);
            client.Options.KeepAliveTimeout = TimeSpan.FromSeconds(1);
            await client.ConnectAsync(StartListening(), CancellationToken.None);
            await Say(client, new { Type = "hello", Protocol = 2, HubId = hubId, HubName = "Kitchen Hub", Token });
            await Say(client, new
            {
                Type = "inventory",
                HubId = hubId,
                Gadgets = new[] { new { DeviceId = NewAddress(), Name = "Lamp" } }
            });

            // The hub's side: it reads until a ping goes unanswered, which ends the read with an error.
            byte[] buffer = new byte[4096];
            Task reading = Task.Run(async () =>
            {
                while (true) await client.ReceiveAsync(buffer, CancellationToken.None);
            });
            Task ended = await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(4)));

            Assert.False(ReferenceEquals(ended, reading), "The hub dropped the link: " + reading.Exception?.InnerException?.Message);
            Assert.Equal(WebSocketState.Open, client.State);
            Assert.Equal(new[] { "Kitchen Hub", "Lamp" }, hub.connectedGadgets.Where(g => g.isOnline).Select(g => g.name));
            client.Abort();
        }

        [Fact]
        public async Task AGadgetIsSavedOnlyWhenSomethingChanged_AndAgainAfterAFailure()
        {
            HubService.KliveTechGadget gadget = new() { deviceName = "Lamp", IPAddress = NewAddress(), gadgetID = "lamp-id" };

            Task first = hub.RememberKliveTechDevice(gadget);
            Assert.Equal(1, QueuedWrites());
            await hub.RememberKliveTechDevice(gadget).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, QueuedWrites());

            FailNextWrite();
            await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            _ = hub.RememberKliveTechDevice(gadget);
            Assert.Equal(1, QueuedWrites());

            gadget.deviceName = "Desk lamp";
            _ = hub.RememberKliveTechDevice(gadget);
            Assert.Equal(2, QueuedWrites());
        }

        /// <summary>
        /// Hubs wait for these files at start-up, and one read on a stalled disk takes up to a minute. The
        /// answers arrive in the wrong order here: a gadget with an old file beside its current one must not
        /// get its ID from whichever happens to be read first.
        /// </summary>
        [Fact]
        public async Task RememberedGadgets_AreReadSideBySide_AndTakenInFileOrder()
        {
            string directory = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveTechHubGadgetsDirectory));
            Directory.CreateDirectory(directory);
            string address = NewAddress();
            string[] files =
            {
                Path.Combine(directory, address + ".kliveTechGadget"),
                Path.Combine(directory, address + "-old-name.kliveTechGadget")
            };
            try
            {
                foreach (string file in files) File.WriteAllText(file, "{}");
                string first = Directory.EnumerateFiles(directory, address + "*").First();

                Task loading = hub.LoadRememberedDevicesAsync(hubStop.Token);
                List<(string Path, TaskCompletionSource<string> Result)> reads = new();
                while (QueuedWrites() > 0) reads.Add(TakeNext());
                Assert.Equal(2, reads.Count(read => files.Contains(read.Path)));

                foreach ((string path, TaskCompletionSource<string> result) in reads.OrderBy(read => read.Path == first))
                {
                    // Time to act on the others before the first one arrives.
                    if (path == first) await Task.Delay(300);
                    result.SetResult(!files.Contains(path) ? "{}" : JsonConvert.SerializeObject(new
                    {
                        name = "Lamp",
                        IPAddress = address,
                        IPAddressLong = Convert.ToInt64(address, 16),
                        gadgetID = path == first ? "first-id" : "second-id"
                    }));
                }
                await loading.WaitAsync(TimeSpan.FromSeconds(5));

                System.Collections.IDictionary remembered =
                    (System.Collections.IDictionary)Field(typeof(HubService), "rememberedDevices").GetValue(hub)!;
                object gadget = remembered[address]!;
                Assert.Equal("first-id", gadget.GetType().GetProperty("gadgetID")!.GetValue(gadget));
            }
            finally
            {
                foreach (string file in files) File.Delete(file);
            }
        }

        private (string Path, TaskCompletionSource<string> Result) TakeNext()
        {
            object queue = WriteQueue();
            object?[] taken = { null };
            Assert.True((bool)queue.GetType().GetMethod("TryRead")!.Invoke(queue, taken)!);
            Type type = taken[0]!.GetType();
            return ((string)Field(type, "path").GetValue(taken[0])!,
                (TaskCompletionSource<string>)Field(type, "result").GetValue(taken[0])!);
        }

        private static FieldInfo Field(Type type, string name) => type.GetField(name, Members)!;

        private static string NewAddress() => Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);

        private object WriteQueue()
        {
            object channel = Field(typeof(DataUtil), "_queue").GetValue(stalledDisk)!;
            Type type = channel.GetType();
            while (type.Name != "Channel`2") type = type.BaseType!;
            return type.GetProperty("Reader")!.GetValue(channel)!;
        }

        private int QueuedWrites()
        {
            object queue = WriteQueue();
            return (int)queue.GetType().GetProperty("Count")!.GetValue(queue)!;
        }

        private void FailNextWrite()
        {
            TakeNext().Result.SetException(new IOException("The disk is full."));
        }

        private Uri StartListening()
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
                WebSocket socket = (await context.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
                await hub.HandleRelayHubConnectionAsync(socket, "127.0.0.1", "test");
            });
            return new Uri($"ws://localhost:{port}/");
        }

        private static Task Say(ClientWebSocket client, object message) => client.SendAsync(
            Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message)),
            WebSocketMessageType.Text,
            endOfMessage: true,
            CancellationToken.None);
    }
}
