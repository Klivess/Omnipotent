using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Profiles;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveTechHub;
using Omnipotent.Services.OmniDefence;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using HubService = Omnipotent.Services.KliveTechHub.KliveTechHub;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.AuditFixes.KliveTechHubPackage
{
    /// <summary>Behaviour fixed in package P074. Addresses and names are made up.</summary>
    [Collection("KliveTech gadget files")]
    public sealed class KliveTechHubAuditTests : IDisposable
    {
        private const string HubAddress = "AABBCCDDEE01";
        private const string LampAddress = "AABBCCDDEE02";
        private const string PublicIp = "203.0.113.7";
        private const string Token = "right-token";
        private const string Session = "00112233445566778899AABBCCDDEEFF";
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

        private readonly List<HubService> started = new();

        public void Dispose()
        {
            foreach (HubService hub in started)
            {
                ((CancellationTokenSource)Field(typeof(OmniService), "cancellationToken").GetValue(hub)!).Cancel();
            }
        }

        /* ------------------------------------------------------------------ firmware --- */

        [Fact]
        public void FirmwareBuilds_KeepOnlyTheNewestOutputs_AndNoWorkFolders()
        {
            string root = Path.Combine(Path.GetTempPath(), "klivetech-builds-" + Guid.NewGuid().ToString("N"));
            try
            {
                string[] ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
                for (int i = 0; i < ids.Length; i++)
                {
                    Directory.CreateDirectory(Path.Combine(root, ids[i], "work", "core"));
                    File.WriteAllText(Path.Combine(root, ids[i], "work", "core", "a.o"), "x");
                    Directory.CreateDirectory(Path.Combine(root, ids[i], "output"));
                    File.WriteAllText(Path.Combine(root, ids[i], "output", "a.bin"), "x");
                    Directory.SetCreationTimeUtc(Path.Combine(root, ids[i]), DateTime.UtcNow.AddHours(-i));
                }
                Directory.CreateDirectory(Path.Combine(root, "notes", "work"));

                HubService.CleanFirmwareBuildDirectories(root, keep: 2, isActive: id => id == ids[4]);

                Assert.False(Directory.Exists(Path.Combine(root, ids[0], "work")));
                Assert.True(File.Exists(Path.Combine(root, ids[0], "output", "a.bin")));
                Assert.True(File.Exists(Path.Combine(root, ids[1], "output", "a.bin")));
                Assert.False(Directory.Exists(Path.Combine(root, ids[2])));
                Assert.False(Directory.Exists(Path.Combine(root, ids[3])));
                Assert.True(File.Exists(Path.Combine(root, ids[4], "work", "core", "a.o"))); // still compiling
                Assert.True(Directory.Exists(Path.Combine(root, "notes", "work")));          // not a job folder
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        /* ------------------------------------------------------------------- actions --- */

        [Fact]
        public async Task UnsendableAction_FailsAlone_AndLeavesTheGadgetConnected()
        {
            HubService hub = StartHub();
            (TestSocket socket, Task connection) = Connect(hub, HubAddress);
            HubService.KliveTechGadget gadget = await OnlineGadget(hub, HubAddress);
            gadget.actions = new()
            {
                new KliveTechActions.KliveTechAction { name = "Say", parameters = KliveTechActions.ActionParameterType.String }
            };

            await Assert.ThrowsAsync<UnsendableCommandException>(
                () => hub.ExecuteActionByName(gadget, "Say", new string('x', 9000)));

            Assert.True(gadget.isOnline);
            Task<bool> next = hub.ExecuteActionByName(gadget, "Say", "hello");
            JObject sent = await socket.WaitForCommand("hello");
            socket.HubSays(Response(HubAddress, sent["Payload"]!["ID"]!.Value<int>()));
            Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5)));

            // A response is not worth a line in the log every service shares.
            Assert.DoesNotContain(Log(hub), line => line.message.StartsWith("Received response", StringComparison.Ordinal));
            socket.Hangup();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task TheActionRoute_TellsAnUnsendableAction_FromOneThatFailedAfterItWasSent()
        {
            HubService hub = StartHub();
            (TestSocket socket, Task connection) = Connect(hub, HubAddress);
            HubService.KliveTechGadget gadget = await OnlineGadget(hub, HubAddress);
            gadget.actions = new()
            {
                new KliveTechActions.KliveTechAction { name = "Say", parameters = KliveTechActions.ActionParameterType.String }
            };

            Assert.Equal(400, await RunActionRoute(hub, gadget, new string('x', 9000)));
            HubService.HubEvent unsent = hub.BuildHubStatus().events.First(e => e.kind == "action-failed");
            Assert.Contains("was not sent", unsent.text);

            // The gadget has the action; then the receiving side fails the request.
            foreach (string failure in new[] { "wrong gadget", "garbage" })
            {
                Task<int> route = RunActionRoute(hub, gadget, failure);
                JObject sent = await socket.WaitForCommand(failure);
                if (failure == "garbage")
                {
                    MarkOffline(hub, gadget, new InvalidDataException("KliveTech frame exceeded 65536 characters."));
                }
                else
                {
                    socket.HubSays(new { Type = "presence", HubId = HubAddress, DeviceId = LampAddress, Name = "Lamp", Connected = true });
                    await OnlineGadget(hub, LampAddress);
                    socket.HubSays(Response(LampAddress, sent["Payload"]!["ID"]!.Value<int>()));
                }

                Assert.Equal(503, await route.WaitAsync(TimeSpan.FromSeconds(5)));
                HubService.HubEvent failed = hub.BuildHubStatus().events.First(
                    e => e.kind == "action-failed" && e.text.Contains(failure));
                Assert.Equal("crit", failed.tone);
                Assert.Contains("the gadget is unavailable", failed.text);
                Assert.DoesNotContain("not sent", failed.text);
            }

            socket.Hangup();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Theory]
        [InlineData("a{endComm}b", false)]
        [InlineData("{startComm}", false)]
        [InlineData("plain {text}", true)]
        public void StringParameters_CannotCarryFramingMarkers(string value, bool valid)
        {
            KliveTechActions.KliveTechAction action = new()
            {
                name = "Say",
                parameters = KliveTechActions.ActionParameterType.String
            };
            Assert.Equal(valid, KliveTechRoutes.IsValidParameter(action, value, out string? error));
            Assert.Equal(valid, error == null);
        }

        /* --------------------------------------------------------------------- relay --- */

        [Fact]
        public async Task RefusedHellos_ShareOneEntry_AndOneLogLine_AndStopAtTheLimit()
        {
            HubService hub = StartHub();
            hub.RecordHubEvent("firmware", "ok", "Flashed Lamp.");

            int attempts = KliveTechRelayGate.MaximumRefusalsPerMinute + 5;
            for (int i = 0; i < attempts; i++)
            {
                (TestSocket socket, Task connection) = Connect(hub, HubAddress, token: "wrong");
                await connection.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.CloseStatus);
            }

            HubService.HubStatus status = hub.BuildHubStatus();
            HubService.HubEvent refused = Assert.Single(status.events, e => e.kind == "relay-refused");
            Assert.Contains($"{KliveTechRelayGate.MaximumRefusalsPerMinute} times", refused.text);
            Assert.Contains(status.events, e => e.kind == "firmware");
            JObject relay = JObject.FromObject(status.relay);
            JToken entry = Assert.Single(relay["attempts"]!);
            Assert.Equal(KliveTechRelayGate.MaximumRefusalsPerMinute, entry["count"]!.Value<int>());
            Assert.Equal(attempts, relay["refusedTotal"]!.Value<int>());
            Assert.Single(Log(hub), line => line.message.StartsWith("Rejected an unauthorized", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ABinaryFrameInsteadOfAHello_IsARefusal_NotAnErrorInTheLog()
        {
            HubService hub = StartHub();
            TestSocket socket = new();
            Task connection = hub.HandleRelayHubConnectionAsync(socket, PublicIp, null);
            socket.HubSaysBinary();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));

            JToken entry = Assert.Single(JObject.FromObject(hub.BuildHubStatus().relay)["attempts"]!);
            Assert.Equal("bad-hello", entry["outcome"]!.Value<string>());
            Assert.Empty(Log(hub));
        }

        [Fact]
        public void RefusalsFromManyAddresses_CannotEmptyTheHistories()
        {
            HubService hub = StartHub();
            for (int i = 0; i < 25; i++)
            {
                HubService.RelayAttempt session = hub.BeginRelayAttempt("198.51.100.1");
                hub.FinishRelayAttempt(session, "connected", string.Empty, HubAddress, "Kitchen Hub");
                hub.FinishRelayAttempt(session, "closed", "bye");
            }
            for (int i = 0; i < 500; i++)
            {
                hub.FinishRelayAttempt(hub.BeginRelayAttempt("203.0.113." + i), "bad-hello", "nonsense");
            }

            HubService.HubStatus status = hub.BuildHubStatus(eventLimit: 200);
            Assert.Equal(20, status.events.Count(e => e.kind == "relay-refused"));
            Assert.Equal(25, status.events.Count(e => e.kind == "relay-connected"));
            JArray attempts = (JArray)JObject.FromObject(status.relay)["attempts"]!;
            Assert.Equal(20, attempts.Count(a => a["outcome"]!.Value<string>() == "bad-hello"));
            Assert.Equal(25, attempts.Count(a => a["outcome"]!.Value<string>() == "closed"));
        }

        [Fact]
        public void RelayGate_CapsOpenHandshakes_AndForgetsRefusalsAfterAMinute()
        {
            KliveTechRelayGate gate = new();
            DateTime now = DateTime.UtcNow;
            for (int i = 0; i < KliveTechRelayGate.MaximumPendingPerAddress; i++)
            {
                Assert.Equal(KliveTechRelayGate.Entry.Allowed, gate.TryEnter("a", now));
            }
            Assert.Equal(KliveTechRelayGate.Entry.Busy, gate.TryEnter("a", now));
            Assert.Equal(KliveTechRelayGate.Entry.Allowed, gate.TryEnter("b", now));
            gate.Leave("a");
            Assert.Equal(KliveTechRelayGate.Entry.Allowed, gate.TryEnter("a", now));

            for (int i = 0; i < KliveTechRelayGate.MaximumRefusalsPerMinute; i++)
            {
                gate.NoteRefusal("c", now);
            }
            Assert.Equal(KliveTechRelayGate.Entry.TooManyRefusals, gate.TryEnter("c", now.AddSeconds(59)));
            Assert.Equal(KliveTechRelayGate.Entry.Allowed, gate.TryEnter("c", now.AddSeconds(61)));

            KliveTechRelayGate full = new();
            for (int i = 0; i < KliveTechRelayGate.MaximumPending; i++)
            {
                Assert.Equal(KliveTechRelayGate.Entry.Allowed, full.TryEnter("n" + i, now));
            }
            Assert.Equal(KliveTechRelayGate.Entry.Busy, full.TryEnter("another", now));
        }

        [Theory]
        [InlineData(PublicIp, RequestOutcome.InvalidPassword)]
        [InlineData("192.168.1.20", RequestOutcome.ClientError)]
        [InlineData("::1", RequestOutcome.ClientError)]
        public void AWrongToken_ScoresAgainstAnInternetAddress_NotTheHomeNetwork(string ip, RequestOutcome expected)
        {
            Assert.Equal(expected, HubService.DefenceOutcomeFor(ip, RequestOutcome.InvalidPassword));
            RequestRow row = HubService.BuildRefusedRelayRow(ip, "agent", "Relay refused");
            Assert.Equal(401, row.StatusCode);
            Assert.Equal("/klivetech/hub/connect", row.Route);
            Assert.Equal(ip, row.Ip);
        }

        [Fact]
        public async Task HubGadget_ComesBackOnTheNextMessage_WithTheSameId()
        {
            HubService hub = StartHub();
            (TestSocket socket, Task connection) = Connect(hub, HubAddress);
            HubService.KliveTechGadget gadget = await OnlineGadget(hub, HubAddress);
            string id = gadget.gadgetID;

            gadget.DisconnectDevice(); // what three failed pings do
            socket.HubSays(new { Type = "presence", HubId = HubAddress, DeviceId = LampAddress, Name = "Lamp", Connected = true });

            HubService.KliveTechGadget back = await OnlineGadget(hub, HubAddress);
            Assert.Equal(id, back.gadgetID);
            await OnlineGadget(hub, LampAddress);

            // A hub that keeps failing its pings is not brought back on every message.
            back.DisconnectDevice();
            socket.HubSays(new { Type = "presence", HubId = HubAddress, DeviceId = LampAddress, Name = "Desk lamp", Connected = true });
            await Until(() => hub.GetKliveTechGadgetByName("Desk lamp") != null);
            Assert.False(back.isOnline);

            socket.Hangup();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Nicknames_StayWhenTheHubReportsItsOwnNames_AndWhenItConnectsAgain()
        {
            HubService hub = StartHub(withFiles: true);
            string hubAddress = Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);
            string lampAddress = Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);
            string directory = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveTechHubGadgetsDirectory));
            try
            {
                (TestSocket socket, Task connection) = Connect(hub, hubAddress);
                HubService.KliveTechGadget kitchen = await OnlineGadget(hub, hubAddress);
                await hub.SetNicknameAsync(kitchen.gadgetID, "Upstairs hub", "Klives");

                object lampSays = new { Type = "presence", HubId = hubAddress, DeviceId = lampAddress, Name = "Lamp", Connected = true };
                socket.HubSays(lampSays);
                HubService.KliveTechGadget lamp = await OnlineGadget(hub, lampAddress);
                await hub.SetNicknameAsync(lamp.gadgetID, "Bed light", "Klives");
                socket.HubSays(new { Type = "presence", HubId = hubAddress, DeviceId = lampAddress, Name = "Lamp v2", Connected = true });
                await Until(() => lamp.deviceName == "Lamp v2");
                Assert.Equal("Bed light", lamp.name);

                socket.Hangup();
                await connection.WaitAsync(TimeSpan.FromSeconds(5));
                (socket, connection) = Connect(hub, hubAddress);
                socket.HubSays(lampSays);
                Assert.Equal("Bed light", (await OnlineGadget(hub, lampAddress)).name);
                kitchen = await OnlineGadget(hub, hubAddress);
                Assert.Equal("Upstairs hub", kitchen.name);
                Assert.Equal("Kitchen Hub", kitchen.deviceName);
                await Until(() => hub.BuildHubStatus().events.Count(e => e.text == "Upstairs hub connected.") == 1);
                Assert.Equal("Upstairs hub", JObject.FromObject(hub.BuildHubStatus().relay)["hubs"]![0]!["name"]!.Value<string>());

                socket.Hangup();
                await connection.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                File.Delete(Path.Combine(directory, hubAddress + ".kliveTechGadget"));
                File.Delete(Path.Combine(directory, lampAddress + ".kliveTechGadget"));
            }
        }

        [Fact]
        public async Task ASilentHub_ThatGoesOfflineTwiceInsideTheBackOff_StillComesBack()
        {
            HubService hub = StartHub();
            hub.MinimumHubRecoveryDelay = TimeSpan.FromMilliseconds(500);
            (TestSocket socket, Task connection) = Connect(hub, HubAddress);
            HubService.KliveTechGadget gadget = await OnlineGadget(hub, HubAddress);

            MarkOffline(hub, gadget, new IOException("stopped responding"));
            socket.HubSays(new { Type = "inventory", HubId = HubAddress, Gadgets = Array.Empty<object>() });
            await Until(() => gadget.isOnline); // stall 1: its late answer brings it back

            MarkOffline(hub, gadget, new IOException("stopped responding"));
            socket.HubSays(new { Type = "inventory", HubId = HubAddress, Gadgets = Array.Empty<object>() });
            await Task.Delay(100);
            Assert.False(gadget.isOnline); // stall 2: its late answer is inside the back-off

            await Until(() => gadget.isOnline); // and nothing more is ever said
            Assert.Same(socket, gadget.RelayConnection!.Socket);

            // A retry that is pending when the connection closes does nothing.
            MarkOffline(hub, gadget, new IOException("stopped responding"));
            socket.Hangup();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(2500); // the back-off has grown to 2 s
            Assert.False(gadget.isOnline);
        }

        [Fact]
        public async Task AHubWhoseActionDiscoveryFailed_IsAskedAgain_WithoutSayingAnything()
        {
            HubService hub = StartHub();
            hub.MinimumHubRecoveryDelay = TimeSpan.FromMilliseconds(100);
            (TestSocket socket, Task connection) = Connect(hub, HubAddress);
            HubService.KliveTechGadget gadget = await OnlineGadget(hub, HubAddress);
            await socket.WaitForCommand("GetActions"); // the first discovery is not counted
            int gets = 0;
            socket.OnCommand = command =>
            {
                JToken payload = command["Payload"]!;
                if (payload["OP"]!.Value<int>() != (int)KliveTechActions.OperationNumber.GetActions) return;
                bool ready = Interlocked.Increment(ref gets) > 3;
                socket.HubSays(new
                {
                    Type = "response",
                    HubId = HubAddress,
                    DeviceId = HubAddress,
                    RequestId = payload["ID"]!.Value<int>(),
                    Payload = new
                    {
                        ID = payload["ID"]!.Value<int>(),
                        STATUS = ready ? 200 : 503,
                        DATA = new { Actions = new[] { new { Name = "Blink", ParamDescription = "", Type = 0 } } }
                    }
                });
            };
            MarkOffline(hub, gadget, new IOException("restart discovery with answers"));

            await Until(() => gadget.isOnline && gadget.actions.Any(a => a.name == "Blink"));
            Assert.Equal(4, gets);

            socket.Hangup();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task ReplacingAHalfOpenConnection_DoesNotWaitForTheOldOne()
        {
            HubService hub = StartHub();
            (TestSocket old, Task oldConnection) = Connect(hub, HubAddress);
            old.NeverAnswersClose = true;
            HubService.KliveTechGadget gadget = await OnlineGadget(hub, HubAddress);
            HubService.RelayHubConnection first = gadget.RelayConnection!;
            bool registeredBeforeTheOldOneEnded = false;
            old.OnAbort = () => registeredBeforeTheOldOneEnded =
                gadget.isOnline && !ReferenceEquals(gadget.RelayConnection, first);

            (TestSocket socket, Task connection) = Connect(hub, HubAddress);
            // The old socket is dropped after the short close deadline rather than kept for ever.
            await oldConnection.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(WebSocketState.Aborted, old.State);
            Assert.True(registeredBeforeTheOldOneEnded);
            Assert.True(gadget.isOnline);
            socket.Hangup();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task AHubThatConnectsAfterARestart_KeepsItsStoredId_WithoutBluetooth()
        {
            string directory = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveTechHubGadgetsDirectory));
            Directory.CreateDirectory(directory);
            string hubAddress = Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);
            string brokenAddress = Convert.ToHexString(Guid.NewGuid().ToByteArray()[..6]);
            string hubFile = Path.Combine(directory, hubAddress + ".kliveTechGadget");
            string brokenFile = Path.Combine(directory, brokenAddress + ".kliveTechGadget");
            File.WriteAllText(hubFile, JsonConvert.SerializeObject(new
            {
                name = "Kitchen Hub",
                IPAddress = hubAddress,
                IPAddressLong = Convert.ToInt64(hubAddress, 16),
                gadgetID = "stored-hub-id",
                connectionType = "Hub",
                isHub = true
            }));
            File.WriteAllText(brokenFile, "{ \"gadgetID\": \"half-writ");
            try
            {
                HubService hub = StartHub(withFiles: true);
                await hub.LoadRememberedDevicesAsync(CancellationToken.None);

                (TestSocket socket, Task connection) = Connect(hub, hubAddress);
                Assert.Equal("stored-hub-id", (await OnlineGadget(hub, hubAddress)).gadgetID);

                // A file that could not be read is set aside, not lost, when the gadget reports again.
                await hub.RememberKliveTechDevice(new HubService.KliveTechGadget { deviceName = "Desk", IPAddress = brokenAddress });
                Assert.Contains("half-writ", File.ReadAllText(brokenFile + ".unreadable"));
                Assert.Contains("Desk", File.ReadAllText(brokenFile));

                socket.Hangup();
                await connection.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                File.Delete(hubFile);
                File.Delete(brokenFile);
                File.Delete(brokenFile + ".unreadable");
            }
        }

        [Fact]
        public async Task AForgottenGadget_StaysForgottenAfterARestart_WhateverItsFileIsCalled()
        {
            string directory = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveTechHubGadgetsDirectory));
            Directory.CreateDirectory(directory);
            string address = "02" + Convert.ToHexString(Guid.NewGuid().ToByteArray()[..5]);
            string otherAddress = "02" + Convert.ToHexString(Guid.NewGuid().ToByteArray()[..5]);
            // Until August 2026 the file was named after the gadget, not its address.
            string oldFile = Path.Combine(directory, $"KliveTechOld-{address}.kliveTechGadget");
            string newFile = Path.Combine(directory, $"{address}.kliveTechGadget");
            string otherFile = Path.Combine(directory, $"KliveTechOther-{otherAddress}.kliveTechGadget");
            string Gadget(string name, string mac, string id) => JsonConvert.SerializeObject(new
            {
                name,
                IPAddress = mac,
                IPAddressLong = Convert.ToInt64(mac, 16),
                gadgetID = id
            });
            string id = Guid.NewGuid().ToString("N");
            string otherId = Guid.NewGuid().ToString("N");
            File.WriteAllText(oldFile, Gadget("KliveTechLightToggler", address, id));
            File.WriteAllText(newFile, Gadget("KliveTechLightToggler", address, id));
            File.WriteAllText(otherFile, Gadget("KliveTechOther", otherAddress, otherId));
            try
            {
                HubService hub = StartHub(withFiles: true);
                await hub.LoadRememberedDevicesAsync(CancellationToken.None);
                Assert.True(hub.IsKnownDevice(address));

                Assert.Equal("KliveTechLightToggler", await hub.ForgetGadgetAsync(id, "Klives"));

                Assert.False(hub.IsKnownDevice(address));
                Assert.False(File.Exists(oldFile));
                Assert.False(File.Exists(newFile));
                Assert.True(File.Exists(otherFile));

                HubService restarted = StartHub(withFiles: true);
                await restarted.LoadRememberedDevicesAsync(CancellationToken.None);
                Assert.False(restarted.IsKnownDevice(address));
                Assert.True(restarted.IsKnownDevice(otherAddress));
            }
            finally
            {
                File.Delete(oldFile);
                File.Delete(newFile);
                File.Delete(otherFile);
            }
        }

        [Fact]
        public void ABluetoothConnectThatFinishesLate_DoesNotReplaceAnOnlineGadget()
        {
            HubService hub = StartHub();
            HubService.KliveTechGadget relayed = new() { deviceName = "Lamp", IPAddress = LampAddress, isOnline = true };
            hub.AddLiveGadgetForTests(relayed);
            HubService.KliveTechGadget late = new() { deviceName = "Lamp", IPAddress = LampAddress, isOnline = true };

            Assert.False(hub.TryRegisterDirectGadget(LampAddress, late));
            Assert.Same(relayed, Assert.Single(hub.connectedGadgets));

            relayed.DisconnectDevice();
            Assert.True(hub.TryRegisterDirectGadget(LampAddress, late));
            Assert.Same(late, Assert.Single(hub.connectedGadgets));
        }

        /* --------------------------------------------------------------- streamables --- */

        [Fact]
        public void HistoryWithACursor_ContinuesFromIt_WithoutAHole()
        {
            (HubService hub, HubService.KliveTechGadget gadget) = StreamingHub();
            for (ulong sequence = 1; sequence <= 240; sequence++)
            {
                Assert.True(hub.AcceptStreamEventForTests(gadget, Sample("counter", sequence), out _));
            }

            IReadOnlyList<HubService.StreamableSample> first =
                hub.GetStreamableHistory(gadget.gadgetID, "counter", 200, afterSequence: 10, out bool hasMore);
            Assert.Equal((ulong)11, first[0].sequence);
            Assert.Equal((ulong)210, first[^1].sequence);
            Assert.True(hasMore);

            IReadOnlyList<HubService.StreamableSample> rest =
                hub.GetStreamableHistory(gadget.gadgetID, "counter", 200, first[^1].sequence, out hasMore);
            Assert.Equal(30, rest.Count);
            Assert.Equal((ulong)211, rest[0].sequence);
            Assert.False(hasMore);

            // Without a cursor it is still the newest.
            Assert.Equal((ulong)231, hub.GetStreamableHistory(gadget.gadgetID, "counter", 10)[0].sequence);
        }

        [Fact]
        public void AStreamDroppedWhileItWasConfigured_ReturnsWhatTheGadgetConfirmed()
        {
            (HubService hub, HubService.KliveTechGadget gadget) = StreamingHub();
            KliveTechParsedStreamDefinition confirmed = new()
            {
                StreamID = "gone",
                ValueType = "integer",
                MimeType = "application/json",
                Mode = "periodic",
                IntervalMs = 500,
                Enabled = true
            };

            HubService.StreamableCatalogEntry entry = hub.ApplyConfiguredStreamable(gadget, confirmed, revision: 7);

            Assert.Equal("gone", entry.streamID);
            Assert.Equal((uint)500, entry.intervalMs);
            Assert.True(entry.enabled);
            Assert.Equal((ulong)7, entry.manifestRevision);
            Assert.Single(hub.GetStreamableCatalog(gadget.gadgetID)); // and it is not put back
        }

        [Fact]
        public async Task ALiveViewer_IsPingedWhenSilent_AndClosedOnceAccessEnds_EvenOnABusyFeed()
        {
            TestSocket socket = new();
            Channel<string> messages = Channel.CreateUnbounded<string>();
            using CancellationTokenSource stop = new(TimeSpan.FromSeconds(20));
            bool allowed = true;
            Task sender = HubService.SendStreamLiveMessagesAsync(
                socket,
                messages.Reader,
                TimeSpan.FromMilliseconds(50),
                () => Volatile.Read(ref allowed),
                stop.Token);
            await Until(() => socket.Sent.Count(m => m.Contains("ping")) >= 2);

            Task feed = Task.Run(async () =>
            {
                while (!sender.IsCompleted)
                {
                    messages.Writer.TryWrite("{\"type\":\"sample\"}");
                    await Task.Yield();
                }
            });
            await Until(() => socket.Sent.Any(m => m.Contains("sample")));
            Volatile.Write(ref allowed, false);

            await sender.WaitAsync(TimeSpan.FromSeconds(5));
            await feed;
            Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.CloseStatus);
        }

        [Fact]
        public void ALiveViewersCredential_IsResolvedAgain_SoARevokedSessionStopsIt()
        {
            string directory = Path.Combine(Path.GetTempPath(), "klivetech-profiles-" + Guid.NewGuid().ToString("N"));
            try
            {
                HubService hub = StartHub();
                KMProfileManager profiles = new();
                KMProfile owner = new() { UserID = "o1", Name = "Owner", Rank = ProfileRank.Klives, CanLogin = true, LegacyPassword = "owner-password" };
                profiles.InitializeForTests(new[] { owner }, directory);
                hub.GetActiveServices().Add(profiles);
                (string token, var session) = profiles.Sessions.Issue("o1", null, null);

                Assert.True(hub.StreamViewerStillAllowed("Bearer " + token));
                profiles.Sessions.Revoke(session.SessionId, null, "test");
                Assert.False(hub.StreamViewerStillAllowed("Bearer " + token));
                Assert.False(hub.StreamViewerStillAllowed(null));
            }
            finally
            {
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
            }
        }

        /* ------------------------------------------------------------------- harness --- */

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;

        /// <summary>A hub with a logger that only collects, no other services, and its send loop running.</summary>
        private HubService StartHub(bool withFiles = false)
        {
            OmniServiceManager manager =
                (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService>();
            OmniLogging logger = new();
            Field(typeof(OmniService), "ServiceActive").SetValue(logger, true);
            Field(typeof(OmniServiceManager), "logger").SetValue(manager, logger);
            if (withFiles)
            {
                DataUtil files = new();
                files.ReplaceDataManager(manager);
                manager.fileHandlerService = files;
                files.ServiceStart();
            }

            HubService hub = new();
            hub.ReplaceDataManager(manager);
            typeof(HubService).GetMethod("ResetRuntimeState", Private)!.Invoke(hub, new object[] { false });
            Field(typeof(HubService), "relayAccessToken").SetValue(hub, Token);
            CancellationToken stop =
                ((CancellationTokenSource)Field(typeof(OmniService), "cancellationToken").GetValue(hub)!).Token;
            typeof(HubService).GetMethod("SendDataLoopAsync", Private)!.Invoke(hub, new object[] { stop });
            started.Add(hub);
            return hub;
        }

        /// <summary>What failed pings, a failed discovery and a failed receive loop do.</summary>
        private static void MarkOffline(HubService hub, HubService.KliveTechGadget gadget, Exception reason) =>
            typeof(HubService).GetMethod("MarkGadgetOffline", Private)!.Invoke(hub, new object[] { gadget, reason });

        private static async Task<int> RunActionRoute(HubService hub, HubService.KliveTechGadget gadget, string parameter)
        {
            ApiService.UserRequest request = new()
            {
                userParameters = new()
                {
                    ["gadgetID"] = gadget.gadgetID,
                    ["actionName"] = "Say",
                    ["actionParam"] = parameter
                },
                capture = new ApiService.CapturedResponse()
            };
            await (Task)typeof(KliveTechRoutes).GetMethod("ExecuteGadgetAction", Private)!
                .Invoke(new KliveTechRoutes(hub), new object[] { request })!;
            return request.capture!.StatusCode;
        }

        private static ConcurrentQueue<OmniLogging.LoggedMessage> Log(HubService hub) =>
            hub.GetLoggerService().messagesToLog;

        private static (TestSocket Socket, Task Connection) Connect(HubService hub, string hubId, string token = Token)
        {
            TestSocket socket = new();
            Task connection = hub.HandleRelayHubConnectionAsync(socket, PublicIp, "test");
            socket.HubSays(new { Type = "hello", Protocol = 2, HubId = hubId, HubName = "Kitchen Hub", Token = token });
            return (socket, connection);
        }

        private static object Response(string deviceId, int id) => new
        {
            Type = "response",
            HubId = HubAddress,
            DeviceId = deviceId,
            RequestId = id,
            Payload = new { ID = id, STATUS = 200, DATA = new { } }
        };

        private static async Task<HubService.KliveTechGadget> OnlineGadget(HubService hub, string address)
        {
            HubService.KliveTechGadget? found = null;
            await Until(() => (found = hub.connectedGadgets.FirstOrDefault(
                gadget => gadget.isOnline && gadget.IPAddress == address)) != null);
            return found!;
        }

        private static async Task Until(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "The expected state was not reached in time.");
                await Task.Delay(10);
            }
        }

        private static (HubService, HubService.KliveTechGadget) StreamingHub()
        {
            HubService hub = new();
            hub.ResetStreamablesForTests();
            HubService.KliveTechGadget gadget = new() { gadgetID = "stream-gadget", deviceName = "Lamp", isOnline = true };
            JObject manifest = new()
            {
                ["EVENT"] = "StreamManifest",
                ["VERSION"] = 1,
                ["SESSIONID"] = Session,
                ["REVISION"] = 1,
                ["STREAMABLES"] = new JArray(new JObject
                {
                    ["ID"] = "counter",
                    ["VALUETYPE"] = "integer",
                    ["MIMETYPE"] = "application/json",
                    ["MODE"] = "periodic",
                    ["INTERVALMS"] = 25,
                    ["ENABLED"] = true
                })
            };
            Assert.True(hub.AcceptStreamEventForTests(gadget, manifest, out string error), error);
            return (hub, gadget);
        }

        private static JObject Sample(string streamId, ulong sequence) => new()
        {
            ["EVENT"] = "StreamSample",
            ["VERSION"] = 1,
            ["SESSIONID"] = Session,
            ["STREAMID"] = streamId,
            ["SEQUENCE"] = sequence,
            ["TIMESTAMPMS"] = 1234,
            ["ENCODING"] = "base64-json",
            ["DATA"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(sequence.ToString()))
        };

        /// <summary>The server's end of a hub's socket; the test plays the hub.</summary>
        private sealed class TestSocket : WebSocket
        {
            private readonly Channel<(byte[] Data, WebSocketMessageType Type)> inbound =
                Channel.CreateUnbounded<(byte[], WebSocketMessageType)>();
            private readonly CancellationTokenSource aborted = new();
            private volatile WebSocketState state = WebSocketState.Open;
            private WebSocketCloseStatus? closeStatus;

            public ConcurrentQueue<string> Sent { get; } = new();
            public volatile bool NeverAnswersClose;
            public Action? OnAbort { get; set; }
            public Action<JObject>? OnCommand { get; set; }

            public override WebSocketCloseStatus? CloseStatus => closeStatus;
            public override string? CloseStatusDescription => null;
            public override WebSocketState State => state;
            public override string? SubProtocol => null;

            public void HubSays(object message) => inbound.Writer.TryWrite(
                (Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message)), WebSocketMessageType.Text));

            public void HubSaysBinary() => inbound.Writer.TryWrite((new byte[] { 1, 2 }, WebSocketMessageType.Binary));

            public void Hangup() => inbound.Writer.TryWrite((Array.Empty<byte>(), WebSocketMessageType.Close));

            public async Task<JObject> WaitForCommand(string containing)
            {
                string? found = null;
                await Until(() => (found = Sent.FirstOrDefault(m => m.Contains(containing))) != null);
                return JObject.Parse(found!);
            }

            public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            {
                using CancellationTokenSource either =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, aborted.Token);
                try
                {
                    (byte[] data, WebSocketMessageType type) = await inbound.Reader.ReadAsync(either.Token);
                    data.CopyTo(buffer.Array!, buffer.Offset);
                    if (type == WebSocketMessageType.Close) state = WebSocketState.CloseReceived;
                    return new WebSocketReceiveResult(data.Length, type, true);
                }
                catch (OperationCanceledException) when (aborted.IsCancellationRequested)
                {
                    throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
                }
            }

            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            {
                string text = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
                Sent.Enqueue(text);
                OnCommand?.Invoke(JObject.Parse(text));
                return Task.CompletedTask;
            }

            public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellationToken)
            {
                closeStatus = status;
                state = WebSocketState.CloseSent;
                return Task.CompletedTask;
            }

            public override async Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellationToken)
            {
                closeStatus = status;
                state = WebSocketState.CloseSent;
                if (NeverAnswersClose) await Task.Delay(Timeout.Infinite, CancellationToken.None);
                state = WebSocketState.Closed;
            }

            public override void Abort()
            {
                state = WebSocketState.Aborted;
                OnAbort?.Invoke();
                aborted.Cancel();
            }

            public override void Dispose() { }
        }
    }
}
