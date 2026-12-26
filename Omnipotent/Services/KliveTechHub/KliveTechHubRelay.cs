using Newtonsoft.Json.Linq;
using Omnipotent.Profiles;
using Omnipotent.Services.OmniDefence;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.OmniDefence.Fingerprint;

namespace Omnipotent.Services.KliveTechHub
{
    public sealed partial class KliveTechHub
    {
        private readonly ConcurrentDictionary<string, RelayHubConnection> relayHubConnections =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan RelayCloseTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaximumHubRecoveryDelay = TimeSpan.FromMinutes(10);
        internal TimeSpan MinimumHubRecoveryDelay { get; set; } = TimeSpan.FromSeconds(30);
        private readonly KliveTechRelayGate relayGate = new();
        private string relayAccessToken = string.Empty;

        internal sealed class RelayHubConnection
        {
            private readonly SemaphoreSlim sendLock = new(1, 1);

            internal RelayHubConnection(string hubId, string hubName, WebSocket socket)
            {
                HubId = hubId;
                HubName = hubName;
                Socket = socket;
                LastMessageReceived = DateTime.UtcNow;
                ConnectedUtc = DateTime.UtcNow;
            }

            internal DateTime ConnectedUtc { get; }
            internal string HubId { get; }
            internal string HubName { get; }
            internal WebSocket Socket { get; }
            internal DateTime LastMessageReceived { get; set; }
            /// <summary>Held while reading or changing the three recovery members below.</summary>
            internal object HubRecoveryLock { get; } = new();
            internal DateTime LastHubRecoveryUtc { get; set; } = DateTime.MinValue;
            internal TimeSpan HubRecoveryDelay { get; set; }
            internal bool HubRecoveryScheduled { get; set; }
            internal ConcurrentDictionary<string, byte> DeviceIds { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            internal bool IsOpen => Socket.State == WebSocketState.Open;

            internal async Task SendCommandAsync(
                string deviceId,
                object payload,
                CancellationToken cancellationToken)
            {
                if (!IsOpen)
                {
                    throw new IOException($"KliveTech hub '{HubName}' is offline.");
                }

                string serialized = KliveTechRelayProtocol.SerializeCommand(HubId, deviceId, payload);
                byte[] bytes = Encoding.UTF8.GetBytes(serialized);
                if (bytes.Length > KliveTechRelayProtocol.MaximumDeviceMessageBytes)
                {
                    throw new InvalidDataException("The relayed KliveTech command is too large.");
                }

                await sendLock.WaitAsync(cancellationToken);
                try
                {
                    if (!IsOpen)
                    {
                        throw new IOException($"KliveTech hub '{HubName}' disconnected.");
                    }
                    await Socket.SendAsync(
                        bytes.AsMemory(),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        cancellationToken);
                }
                finally
                {
                    sendLock.Release();
                }
            }

            internal Task CloseAsync(string reason) =>
                CloseRelaySocketAsync(Socket, WebSocketCloseStatus.NormalClosure, reason);
        }

        private async Task InitializeRelayAccessTokenAsync()
        {
            string generated = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            relayAccessToken = await GetStringOmniSetting(
                "KliveTechHubAccessToken",
                defaultValue: generated,
                sensitive: true,
                askKlivesForFulfillment: false);
            if (string.IsNullOrWhiteSpace(relayAccessToken))
            {
                throw new InvalidOperationException("KliveTechHubAccessToken could not be initialized.");
            }
        }

        internal async Task RegisterRelayRouteAsync()
        {
            await ExecuteServiceMethod<Omnipotent.Services.KliveAPI.KliveAPI>(
                "CreateWebSocketRoute",
                KliveTechRelayProtocol.WebSocketRoute,
                (Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfileManager.KMProfile?, Task>)
                    (async (context, socket, _, _) => await HandleRelayHubConnectionAsync(
                        socket,
                        Omnipotent.Services.OmniDefence.OmniDefence.ExtractClientIp(context.Request),
                        context.Request.UserAgent)),
                // Hubs authenticate with the relay token inside the socket, not with a profile.
                Perms.Public);
        }

        internal async Task HandleRelayHubConnectionAsync(WebSocket socket, string ip, string? userAgent)
        {
            // Anyone can open this socket, so until a hello is accepted it is held to the gate's limits.
            KliveTechRelayGate.Entry entry = relayGate.TryEnter(ip, DateTime.UtcNow);
            if (entry != KliveTechRelayGate.Entry.Allowed)
            {
                CountRelayRefusal();
                bool abusive = entry == KliveTechRelayGate.Entry.TooManyRefusals;
                ReportRefusedRelay(
                    ip,
                    userAgent,
                    abusive ? "RelayTooManyRefusals" : "RelayHandshakesBusy",
                    abusive ? RequestOutcome.UnauthRoute : RequestOutcome.ClientError);
                await CloseRelaySocketAsync(socket, WebSocketCloseStatus.PolicyViolation, "Try again later");
                return;
            }

            bool handshakePending = true;
            void EndHandshake()
            {
                if (handshakePending)
                {
                    handshakePending = false;
                    relayGate.Leave(ip);
                }
            }

            RelayHubConnection? connection = null;
            // Every attempt is recorded, including the ones turned away before the hub said who it
            // was: those used to close silently, so a hub that could not get in left no trace here.
            RelayAttempt attempt = BeginRelayAttempt(ip);
            string endOutcome = "closed";
            string endDetail = "The hub closed the connection.";
            try
            {
                using CancellationTokenSource handshakeDeadline =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken.Token);
                handshakeDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                string? firstMessage = await ReceiveWebSocketTextAsync(socket, handshakeDeadline.Token);
                string helloError = "The hub did not send a hello message.";
                if (firstMessage == null ||
                    !KliveTechRelayProtocol.TryParseHello(
                        firstMessage,
                        out KliveTechRelayProtocol.HelloMessage? hello,
                        out helloError) ||
                    hello == null)
                {
                    RefuseRelayAttempt(attempt, "bad-hello", helloError, userAgent, RequestOutcome.UnauthRoute);
                    await CloseRelaySocketAsync(socket, WebSocketCloseStatus.PolicyViolation, helloError);
                    return;
                }

                if (!KliveTechRelayProtocol.TokensEqual(relayAccessToken, hello.Token))
                {
                    RefuseRelayAttempt(
                        attempt,
                        "refused",
                        "Its access token does not match KliveTechHubAccessToken.",
                        userAgent,
                        RequestOutcome.InvalidPassword,
                        hello.HubId,
                        hello.HubName);
                    await CloseRelaySocketAsync(socket, WebSocketCloseStatus.PolicyViolation, "Unauthorized");
                    int refusals = TakeRelayRefusalsToLog(DateTime.UtcNow);
                    if (refusals > 0)
                    {
                        await ServiceLogError(
                            "Rejected an unauthorized KliveTech relay hub connection" +
                            (refusals > 1 ? $" ({refusals} since the last line)." : "."));
                    }
                    return;
                }

                EndHandshake();
                connection = new RelayHubConnection(hello.HubId, hello.HubName, socket)
                {
                    HubRecoveryDelay = MinimumHubRecoveryDelay
                };
                if (relayHubConnections.TryGetValue(hello.HubId, out RelayHubConnection? previous))
                {
                    relayHubConnections[hello.HubId] = connection;
                    // Not awaited: a hub reconnects because the old link died, so nothing may answer
                    // the close, and its gadgets must not wait for that.
                    _ = previous.CloseAsync("Replaced by a newer hub connection");
                }
                else if (!relayHubConnections.TryAdd(hello.HubId, connection))
                {
                    await CloseRelaySocketAsync(socket, WebSocketCloseStatus.InternalServerError, "Could not register hub");
                    return;
                }

                connection.DeviceIds[hello.HubId] = 0;
                await UpsertRelayedGadgetAsync(
                    connection,
                    hello.HubId,
                    hello.Hub?.Name ?? hello.HubName,
                    isHub: true);
                FinishRelayAttempt(attempt, "connected", string.Empty, hello.HubId, hello.HubName);
                await ServiceLog($"KliveTech relay hub connected: {hello.HubName} ({hello.HubId}).");

                while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                {
                    string? message = await ReceiveWebSocketTextAsync(socket, cancellationToken.Token);
                    if (message == null)
                    {
                        if (socket.CloseStatus.HasValue)
                        {
                            string reason = string.IsNullOrWhiteSpace(socket.CloseStatusDescription)
                                ? string.Empty
                                : $": {socket.CloseStatusDescription}";
                            endDetail = $"The hub closed the connection ({socket.CloseStatus}{reason}).";
                        }
                        break;
                    }
                    if (!IsCurrentRelayConnection(connection))
                    {
                        break;
                    }
                    connection.LastMessageReceived = DateTime.UtcNow;
                    await ProcessRelayHubMessageAsync(connection, message);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Normal service shutdown.
                endDetail = "The KliveTech service stopped.";
            }
            catch (OperationCanceledException)
            {
                if (attempt.outcome == "pending")
                {
                    // Recorded but not scored: a real hub on slow Wi-Fi does this too.
                    RefuseRelayAttempt(
                        attempt,
                        "handshake-timeout",
                        "It opened the socket but sent no hello within 10 s.",
                        userAgent,
                        RequestOutcome.ClientError);
                }
                await CloseRelaySocketAsync(socket, WebSocketCloseStatus.PolicyViolation, "Handshake timeout");
            }
            catch (WebSocketException)
            {
                // The hub disconnected without a close frame.
                endOutcome = "failed";
                endDetail = "The connection dropped without a close frame (Wi-Fi or power loss on the hub).";
            }
            catch (InvalidDataException ex) when (connection == null)
            {
                RefuseRelayAttempt(attempt, "bad-hello", ex.Message, userAgent, RequestOutcome.UnauthRoute);
                await CloseRelaySocketAsync(socket, WebSocketCloseStatus.PolicyViolation, ex.Message);
            }
            catch (Exception ex)
            {
                endOutcome = "failed";
                endDetail = ex.Message;
                await ServiceLogError(ex, "KliveTech relay hub connection failed.");
                await CloseRelaySocketAsync(socket, WebSocketCloseStatus.InternalServerError, "Relay failure");
            }
            finally
            {
                EndHandshake();
                bool replaced = connection != null && !IsCurrentRelayConnection(connection);
                if (attempt.outcome is "pending" or "connected")
                {
                    FinishRelayAttempt(
                        attempt,
                        attempt.outcome == "pending" ? "failed" : endOutcome,
                        replaced ? "Replaced by a newer connection from the same hub." : endDetail);
                }

                if (connection != null && !replaced)
                {
                    // Under the lock, so a recovery cannot put the hub online after it is marked offline.
                    lock (gadgetRegistrationLock)
                    {
                        relayHubConnections.TryRemove(KeyValuePair.Create(connection.HubId, connection));
                    }
                    MarkRelayConnectionOffline(
                        connection,
                        new IOException($"KliveTech relay hub '{connection.HubName}' disconnected."));
                    await ServiceLog($"KliveTech relay hub disconnected: {connection.HubName}.");
                }
            }
        }

        private bool IsCurrentRelayConnection(RelayHubConnection connection) =>
            relayHubConnections.TryGetValue(connection.HubId, out RelayHubConnection? current) &&
            ReferenceEquals(current, connection);

        /// <summary>Ends an attempt that never proved it was a hub, and tells OmniDefence about it.</summary>
        private void RefuseRelayAttempt(
            RelayAttempt attempt,
            string outcome,
            string detail,
            string? userAgent,
            RequestOutcome defenceOutcome,
            string hubId = "",
            string hubName = "")
        {
            relayGate.NoteRefusal(attempt.Address, DateTime.UtcNow);
            FinishRelayAttempt(attempt, outcome, detail, hubId, hubName);
            ReportRefusedRelay(attempt.Address, userAgent, $"Relay {outcome}: {detail}", defenceOutcome);
        }

        /// <summary>
        /// KliveAPI does not record WebSocket upgrades, so a refused hello is reported here as the failed
        /// request it is. A caller on the home network is recorded but not scored: a hub there with an
        /// old token is a mistake, not an attack.
        /// </summary>
        private void ReportRefusedRelay(string ip, string? userAgent, string reason, RequestOutcome outcome)
        {
            try
            {
                Omnipotent.Services.OmniDefence.OmniDefence? defence = GetActiveServices()
                    .OfType<Omnipotent.Services.OmniDefence.OmniDefence>()
                    .FirstOrDefault();
                if (defence == null || string.IsNullOrEmpty(ip))
                {
                    return;
                }
                _ = defence.RecordRequestAsync(
                    BuildRefusedRelayRow(ip, userAgent, reason),
                    DefenceOutcomeFor(ip, outcome));
            }
            catch
            {
                // Refusing the socket must not depend on OmniDefence.
            }
        }

        internal static RequestRow BuildRefusedRelayRow(string ip, string? userAgent, string reason) => new()
        {
            UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Ip = ip,
            Method = "GET",
            Route = KliveTechRelayProtocol.WebSocketRoute,
            StatusCode = (int)HttpStatusCode.Unauthorized,
            PermKey = Perms.Public.Key,
            MatchedRoute = true,
            UserAgent = userAgent,
            DenyReason = reason,
            RequestOrigin = "DirectApi"
        };

        internal static RequestOutcome DefenceOutcomeFor(string ip, RequestOutcome outcome) =>
            IPAddress.TryParse(ip, out IPAddress? address) && IpIntelService.IsPrivate(address)
                ? RequestOutcome.ClientError
                : outcome;

        /// <summary>
        /// Brings the hub's own gadget back while its socket is open. Presence and inventory only ever
        /// name the gadgets behind the hub, so after a Wi-Fi stall failed its pings it used to stay
        /// offline until the hub reconnected. Any message proves the hub is there again, and a hub with
        /// no gadgets behind it may never send another one, so a retry is also scheduled. A hub that
        /// never answers its pings is tried less and less often.
        /// </summary>
        private async Task RecoverHubGadgetAsync(RelayHubConnection connection)
        {
            if (!HubNeedsRecovery(connection, out KliveTechGadget? hub))
            {
                return;
            }

            bool tooSoon;
            lock (connection.HubRecoveryLock)
            {
                DateTime now = DateTime.UtcNow;
                TimeSpan sinceLast = now - connection.LastHubRecoveryUtc;
                if (sinceLast > MaximumHubRecoveryDelay * 2)
                {
                    connection.HubRecoveryDelay = MinimumHubRecoveryDelay;
                }
                tooSoon = sinceLast < connection.HubRecoveryDelay;
                if (!tooSoon)
                {
                    connection.LastHubRecoveryUtc = now;
                    TimeSpan next = connection.HubRecoveryDelay * 2;
                    connection.HubRecoveryDelay = next < MaximumHubRecoveryDelay ? next : MaximumHubRecoveryDelay;
                }
            }
            if (tooSoon)
            {
                ScheduleHubRecovery(connection);
                return;
            }
            await UpsertRelayedGadgetAsync(
                connection,
                connection.HubId,
                hub?.deviceName ?? connection.HubName,
                isHub: true,
                announce: false);
        }

        private bool HubNeedsRecovery(RelayHubConnection connection, out KliveTechGadget? hub)
        {
            gadgetsByAddress.TryGetValue(connection.HubId, out hub);
            return connection.IsOpen &&
                IsCurrentRelayConnection(connection) &&
                !cancellationToken.IsCancellationRequested &&
                (hub == null ? rememberedDevices.ContainsKey(connection.HubId) : !hub.isOnline);
        }

        /// <summary>
        /// Tries the hub's own gadget again when its back-off ends, without waiting for a message. At
        /// most one retry is pending per connection; whether it is still needed is decided when it is due.
        /// </summary>
        private void ScheduleHubRecovery(RelayHubConnection connection)
        {
            if (!HubNeedsRecovery(connection, out _))
            {
                return;
            }

            TimeSpan wait;
            lock (connection.HubRecoveryLock)
            {
                if (connection.HubRecoveryScheduled)
                {
                    return;
                }
                connection.HubRecoveryScheduled = true;
                wait = connection.LastHubRecoveryUtc + connection.HubRecoveryDelay - DateTime.UtcNow;
                if (wait < MinimumHubRecoveryDelay)
                {
                    wait = MinimumHubRecoveryDelay;
                }
            }

            CancellationToken serviceToken = cancellationToken.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(wait, serviceToken);
                    lock (connection.HubRecoveryLock)
                    {
                        connection.HubRecoveryScheduled = false;
                    }
                    await RecoverHubGadgetAsync(connection);
                }
                catch (OperationCanceledException) when (serviceToken.IsCancellationRequested)
                {
                    // Normal service shutdown.
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex, $"Could not bring back KliveTech hub gadget {connection.HubName}.");
                }
            });
        }

        internal async Task ProcessRelayHubMessageAsync(RelayHubConnection connection, string message)
        {
            if (!KliveTechRelayProtocol.TryParseEnvelope(message, out JObject? envelope) || envelope == null)
            {
                await ServiceLogError($"Ignored invalid relay message from hub {connection.HubName}.");
                return;
            }

            string? suppliedHubId = envelope.Value<string>("HubId");
            if (!string.IsNullOrWhiteSpace(suppliedHubId) &&
                (!KliveTechRelayProtocol.TryNormalizeDeviceId(suppliedHubId, out string normalizedHubId) ||
                 !string.Equals(normalizedHubId, connection.HubId, StringComparison.OrdinalIgnoreCase)))
            {
                await ServiceLogError($"Ignored a relay message with the wrong hub ID from {connection.HubName}.");
                return;
            }

            await RecoverHubGadgetAsync(connection);

            switch (envelope.Value<string>("Type"))
            {
                case "inventory":
                    await ApplyRelayInventoryAsync(connection, envelope["Gadgets"] as JArray);
                    break;
                case "presence":
                    await ApplyRelayPresenceAsync(connection, envelope);
                    break;
                case "response":
                    await ApplyRelayResponseAsync(connection, envelope);
                    break;
                case "stream":
                    await ApplyRelayStreamAsync(connection, envelope);
                    break;
            }
        }

        private async Task ApplyRelayInventoryAsync(RelayHubConnection connection, JArray? inventory)
        {
            if (inventory == null || inventory.Count > 64)
            {
                return;
            }

            HashSet<string> reported = new(StringComparer.OrdinalIgnoreCase)
            {
                connection.HubId
            };
            foreach (JToken entry in inventory)
            {
                if (!KliveTechRelayProtocol.TryNormalizeDeviceId(
                        entry.Value<string>("DeviceId"),
                        out string deviceId) ||
                    string.Equals(deviceId, connection.HubId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                reported.Add(deviceId);
                connection.DeviceIds[deviceId] = 0;
                await UpsertRelayedGadgetAsync(
                    connection,
                    deviceId,
                    KliveTechRelayProtocol.NormalizeName(
                        entry.Value<string>("Name"),
                        $"KliveTech-{deviceId}"),
                    isHub: false);
            }

            foreach (string previousId in connection.DeviceIds.Keys.ToArray())
            {
                if (reported.Contains(previousId))
                {
                    continue;
                }
                connection.DeviceIds.TryRemove(previousId, out _);
                MarkRelayedGadgetOffline(connection, previousId, "The gadget left its KliveTech hub.");
            }
            UpdateRelayHubCount(connection);
        }

        private async Task ApplyRelayPresenceAsync(RelayHubConnection connection, JObject envelope)
        {
            if (!KliveTechRelayProtocol.TryNormalizeDeviceId(
                    envelope.Value<string>("DeviceId"),
                    out string deviceId) ||
                string.Equals(deviceId, connection.HubId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bool isConnected = envelope.Value<bool?>("Connected") ?? false;
            if (!isConnected)
            {
                connection.DeviceIds.TryRemove(deviceId, out _);
                MarkRelayedGadgetOffline(connection, deviceId, "The gadget left its KliveTech hub.");
                UpdateRelayHubCount(connection);
                return;
            }

            connection.DeviceIds[deviceId] = 0;
            await UpsertRelayedGadgetAsync(
                connection,
                deviceId,
                KliveTechRelayProtocol.NormalizeName(
                    envelope.Value<string>("Name"),
                    $"KliveTech-{deviceId}"),
                isHub: false);
            UpdateRelayHubCount(connection);
        }

        private async Task ApplyRelayResponseAsync(RelayHubConnection connection, JObject envelope)
        {
            if (!KliveTechRelayProtocol.TryNormalizeDeviceId(
                    envelope.Value<string>("DeviceId"),
                    out string deviceId) ||
                envelope["Payload"] is not JObject payload ||
                payload.Value<int?>("ID") is not int responseId || responseId <= 0 ||
                (envelope.Value<int?>("RequestId") is int envelopeId && envelopeId != responseId))
            {
                return;
            }

            if (!gadgetsByAddress.TryGetValue(deviceId, out KliveTechGadget? gadget) ||
                !ReferenceEquals(gadget.RelayConnection, connection))
            {
                return;
            }
            await ProcessReceivedFrame(gadget, payload.ToString(Newtonsoft.Json.Formatting.None));
        }

        private async Task ApplyRelayStreamAsync(RelayHubConnection connection, JObject envelope)
        {
            if (!KliveTechRelayProtocol.TryGetStreamPayload(
                    envelope,
                    out string deviceId,
                    out JObject? payload) || payload == null)
            {
                return;
            }

            if (!connection.DeviceIds.ContainsKey(deviceId) ||
                !gadgetsByAddress.TryGetValue(deviceId, out KliveTechGadget? gadget) ||
                !ReferenceEquals(gadget.RelayConnection, connection))
            {
                return;
            }
            await ProcessReceivedFrame(gadget, payload.ToString(Newtonsoft.Json.Formatting.None));
        }

        private async Task UpsertRelayedGadgetAsync(
            RelayHubConnection connection,
            string deviceId,
            string gadgetName,
            bool isHub,
            bool announce = true)
        {
            KliveTechGadget gadget;
            bool firstConnection;
            lock (gadgetRegistrationLock)
            {
                if (!IsCurrentRelayConnection(connection))
                {
                    // Replaced or closed meanwhile: it must not take gadgets from its successor.
                    return;
                }

                if (gadgetsByAddress.TryGetValue(deviceId, out KliveTechGadget? current) &&
                    current.isOnline && ReferenceEquals(current.RelayConnection, connection))
                {
                    current.deviceName = KliveTechRelayProtocol.NormalizeName(
                        gadgetName,
                        $"KliveTech-{deviceId}");
                    if (isHub)
                    {
                        current.connectedGadgetCount = Math.Max(0, connection.DeviceIds.Count - 1);
                    }
                    return;
                }

                if (gadgetsByAddress.TryGetValue(deviceId, out KliveTechGadget? existing) &&
                    existing.isOnline && existing.RelayConnection == null)
                {
                    // A local Bluetooth path is already active and has lower latency. The relay
                    // remains inventoried and will take over if that direct path disappears.
                    return;
                }

                existing?.DisconnectDevice();
                firstConnection = !IsKnownDevice(deviceId);
                rememberedDevices.TryGetValue(deviceId, out RememberedGadget? remembered);
                gadget = existing ?? new KliveTechGadget();
                gadget.deviceName = KliveTechRelayProtocol.NormalizeName(gadgetName, $"KliveTech-{deviceId}");
                gadget.IPAddress = deviceId;
                gadget.IPAddressLong = Convert.ToInt64(deviceId, 16);
                gadget.gadgetID = string.IsNullOrWhiteSpace(existing?.gadgetID)
                    ? string.IsNullOrWhiteSpace(remembered?.gadgetID)
                        ? Guid.NewGuid().ToString("N")
                        : remembered.gadgetID
                    : existing.gadgetID;
                gadget.isOnline = true;
                gadget.timeConnected = DateTime.UtcNow;
                gadget.lastMessageReceived = DateTime.MinValue;
                gadget.connectionType = isHub ? "Hub" : "Relayed";
                gadget.isHub = isHub;
                gadget.hubID = isHub ? connection.HubId : string.Empty;
                gadget.connectedViaHubID = isHub ? string.Empty : connection.HubId;
                gadget.connectedGadgetCount = isHub
                    ? Math.Max(0, connection.DeviceIds.Count - 1)
                    : 0;
                RestoreBattery(gadget, remembered);
                RestoreNickname(deviceId, gadget);
                gadget.RelayDeviceID = deviceId;
                gadget.RelayConnection = connection;
                gadget.ConnectionCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken.Token);
                gadgetsByAddress[deviceId] = gadget;
            }

            // Not awaited. This runs in the hub's receive loop, and its pings are only answered while that
            // loop reads: waiting for a busy disk here made the hub drop the link and connect again, which
            // saved the same files again.
            _ = RememberRelayedGadgetAsync(gadget);

            CancellationToken connectionToken = gadget.ConnectionCancellation.Token;
            gadget.ActionDiscoveryTask = Task.Run(
                () => GetGadgetActions(gadget, connectionToken),
                connectionToken);
            gadget.StreamDiscoveryTask = Task.Run(
                () => RefreshStreamablesAsync(gadget, connectionToken),
                connectionToken);
            gadget.MonitorTask = Task.Run(async () =>
            {
                try
                {
                    if (await gadget.ActionDiscoveryTask && gadget.isOnline)
                    {
                        await CheckConnectionStatusOfGadget(gadget, connectionToken);
                    }
                }
                catch (OperationCanceledException) when (connectionToken.IsCancellationRequested)
                {
                    // Normal disconnect.
                }
                catch (Exception ex)
                {
                    MarkGadgetOffline(gadget, ex);
                    await ServiceLogError(ex, $"Relay monitor failed for {gadget.name}.");
                }
            }, connectionToken);

            RecordConnectionAttempt(deviceId, gadget.name, error: null, attempt: 0, maximumAttempts: 1, gadget);
            await ServiceLog(
                isHub
                    ? $"Registered KliveTech hub gadget: {gadget.name}."
                    : $"Connected to KliveTech gadget {gadget.name} through {RelayHubName(connection)}.");
            if (announce && firstConnection)
            {
                _ = NotifyGadgetFound(gadget.name);
            }
        }

        private async Task RememberRelayedGadgetAsync(KliveTechGadget gadget)
        {
            try
            {
                await RememberKliveTechDevice(gadget);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Could not remember relayed gadget {gadget.name}.");
            }
        }

        private void UpdateRelayHubCount(RelayHubConnection connection)
        {
            if (gadgetsByAddress.TryGetValue(connection.HubId, out KliveTechGadget? hub) &&
                ReferenceEquals(hub.RelayConnection, connection))
            {
                hub.connectedGadgetCount = Math.Max(0, connection.DeviceIds.Count - 1);
                hub.lastMessageReceived = DateTime.UtcNow;
            }
        }

        private void MarkRelayedGadgetOffline(
            RelayHubConnection connection,
            string deviceId,
            string reason)
        {
            if (gadgetsByAddress.TryGetValue(deviceId, out KliveTechGadget? gadget) &&
                ReferenceEquals(gadget.RelayConnection, connection))
            {
                MarkGadgetOffline(gadget, new IOException(reason));
            }
        }

        private void MarkRelayConnectionOffline(RelayHubConnection connection, Exception reason)
        {
            foreach (KliveTechGadget gadget in gadgetsByAddress.Values)
            {
                if (ReferenceEquals(gadget.RelayConnection, connection))
                {
                    MarkGadgetOffline(gadget, reason);
                }
            }
        }

        private void StopRelayConnections()
        {
            foreach ((string _, RelayHubConnection connection) in relayHubConnections.ToArray())
            {
                _ = connection.CloseAsync("KliveTech service stopping");
                MarkRelayConnectionOffline(connection, new OperationCanceledException("KliveTech service stopping."));
            }
            relayHubConnections.Clear();
        }

        private static async Task<string?> ReceiveWebSocketTextAsync(
            WebSocket socket,
            CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[4096];
            using MemoryStream message = new();
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer),
                    cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    throw new InvalidDataException("KliveTech hubs must send text messages.");
                }
                if (message.Length + result.Count > KliveTechRelayProtocol.MaximumMessageBytes)
                {
                    throw new InvalidDataException("KliveTech hub message exceeded the size limit.");
                }
                message.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, checked((int)message.Length));
                }
            }
        }

        private static async Task CloseRelaySocketAsync(
            WebSocket socket,
            WebSocketCloseStatus status,
            string? reason)
        {
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    string safeReason = string.IsNullOrWhiteSpace(reason) ? "Invalid relay connection" : reason;
                    // Bounded: a dead or unwilling peer never answers the close handshake.
                    using CancellationTokenSource deadline = new(RelayCloseTimeout);
                    await socket.CloseAsync(status, safeReason[..Math.Min(safeReason.Length, 120)], deadline.Token)
                        .WaitAsync(deadline.Token);
                }
            }
            catch
            {
                // The peer may already be gone.
                try { socket.Abort(); } catch { }
            }
        }
    }
}
