using Newtonsoft.Json.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Websocket.Client;

namespace Omnipotent.Services.OmniscienceCapture.Ingest.Discord
{
    /// <summary>
    /// Maintains a Discord Gateway websocket for a single user token. Sends IDENTIFY
    /// with the same super-properties the official client advertises, handles the
    /// heartbeat handshake, and emits raw event JSON via <see cref="OnDispatch"/>.
    /// </summary>
    public class DiscordGateway : IAsyncDisposable
    {
        private const string GatewayUrl = "wss://gateway.discord.gg/?v=9&encoding=json";
        private readonly string token;
        private readonly Uri gatewayUrl;
        private WebsocketClient? socket;
        private CancellationTokenSource? cts;
        // One per connection: a new HELLO cancels the previous connection's heartbeat loop.
        private CancellationTokenSource? heartbeatCts;
        private int heartbeatIntervalMs = 41250;
        private int? lastSequence;
        private string? sessionId;

        /// <summary>A connection that stays this long after READY is healthy: the next drop identifies again at once.</summary>
        private static readonly TimeSpan HealthyAfter = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan LongestIdentifyWait = TimeSpan.FromMinutes(5);
        // Sent since the last healthy connection. Discord closing each one must not become a loop as fast as the network allows.
        private int identifies;
        private DateTime nextIdentifyUtc;
        private DateTime? readyUtc;

        /// <summary>Wait after the first IDENTIFY that did not hold; doubles with each further one.</summary>
        internal TimeSpan FirstIdentifyWait { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Discord closed the connection with a code that says trying again is pointless (4004: it no longer accepts the
        /// token). The gateway has stopped reconnecting.
        /// </summary>
        public event Action<int, string>? OnFatalClose;
        public event Action<string, JObject>? OnDispatch;
        public event Action<Exception>? OnError;

        public DiscordGateway(string token) : this(token, new Uri(GatewayUrl)) { }

        internal DiscordGateway(string token, Uri gatewayUrl)
        {
            this.token = token;
            this.gatewayUrl = gatewayUrl;
        }

        public async Task StartAsync(CancellationToken ct)
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var client = socket = new WebsocketClient(gatewayUrl)
            {
                ReconnectTimeout = TimeSpan.FromMinutes(2),
                ErrorReconnectTimeout = TimeSpan.FromSeconds(5),
            };
            // A handler that throws ends an Rx subscription for good, so neither may throw.
            socket.MessageReceived.Subscribe(msg =>
            {
                try { OnSocketMessage(msg); }
                catch (Exception ex) { try { OnError?.Invoke(ex); } catch { } }
            });
            socket.DisconnectionHappened.Subscribe(d =>
            {
                try
                {
                    lastSequence = null;
                    sessionId = null;
                    // Its heartbeats, and an IDENTIFY still waiting, belong to the connection that just ended.
                    try { heartbeatCts?.Cancel(); } catch (ObjectDisposedException) { }
                    int code = (int)(d.CloseStatus ?? 0);
                    if (IsFatal(code))
                    {
                        // Setting CancelReconnection does nothing on a close from the server; the client only looks at this.
                        client.IsReconnectionEnabled = false;
                        OnFatalClose?.Invoke(code, d.CloseStatusDescription ?? "");
                        return;
                    }
                    if (d.Exception != null) OnError?.Invoke(d.Exception);
                }
                catch { }
            });
            await socket.Start();
        }

        public async Task StopAsync()
        {
            try { cts?.Cancel(); } catch { }
            try { heartbeatCts?.Cancel(); } catch { }
            if (socket != null)
            {
                // Bounded: a peer that never answers the close would otherwise hold up removing a source.
                try { await socket.Stop(WebSocketCloseStatus.NormalClosure, "shutdown").WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                socket.Dispose();
                socket = null;
            }
        }

        public ValueTask DisposeAsync() => new(StopAsync());

        /// <summary>Close codes Discord documents as "do not reconnect": 4004 authentication failed, 4010-4014 a refused shard, version or intents.</summary>
        private static bool IsFatal(int closeCode) => closeCode is 4004 or >= 4010 and <= 4014;

        private void OnSocketMessage(ResponseMessage msg)
        {
            if (msg.Text == null) return;
            JObject root;
            try { root = JObject.Parse(msg.Text); } catch { return; }

            int op = root.Value<int?>("op") ?? -1;
            int? s = root.Value<int?>("s");
            if (s.HasValue) lastSequence = s;

            switch (op)
            {
                case 10: // HELLO
                    heartbeatIntervalMs = root["d"]?.Value<int?>("heartbeat_interval") ?? 41250;
                    IdentifyWhenDue(StartHeartbeat());
                    break;
                case 11: // HEARTBEAT_ACK
                    break;
                case 0: // DISPATCH
                    string t = root.Value<string>("t") ?? "";
                    if (t == "READY")
                    {
                        sessionId = root["d"]?.Value<string>("session_id");
                        readyUtc = DateTime.UtcNow;
                    }
                    var d = root["d"] as JObject;
                    if (d != null) OnDispatch?.Invoke(t, d);
                    break;
                case 7: // RECONNECT
                case 9: // INVALID_SESSION
                    sessionId = null;
                    lastSequence = null;
                    break;
            }
        }

        /// <summary>Identifies on a connection that has just said HELLO: at once after a healthy one, later each time after ones that did not hold.</summary>
        private void IdentifyWhenDue(CancellationToken connection)
        {
            var now = DateTime.UtcNow;
            if (readyUtc is { } ready && now - ready >= HealthyAfter)
            {
                identifies = 0;
                nextIdentifyUtc = default;
            }
            readyUtc = null;
            TimeSpan wait = nextIdentifyUtc - now;
            if (wait <= TimeSpan.Zero)
            {
                Identify();
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(wait, connection);
                    Identify();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { try { OnError?.Invoke(ex); } catch { } }
            });

            void Identify()
            {
                double next = FirstIdentifyWait.TotalSeconds * Math.Pow(2, Math.Min(identifies++, 10));
                nextIdentifyUtc = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(next, LongestIdentifyWait.TotalSeconds));
                SendIdentify();
            }
        }

        private CancellationToken StartHeartbeat()
        {
            if (cts == null) return new CancellationToken(canceled: true);
            var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var previous = Interlocked.Exchange(ref heartbeatCts, connectionCts);
            if (previous != null)
            {
                try { previous.Cancel(); } catch { }
                previous.Dispose();
            }
            CancellationToken token = connectionCts.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested && socket != null && socket.IsRunning)
                {
                    try
                    {
                        var hb = new JObject(
                            new JProperty("op", 1),
                            new JProperty("d", lastSequence.HasValue ? (JToken)lastSequence.Value : JValue.CreateNull()));
                        socket.Send(hb.ToString(Newtonsoft.Json.Formatting.None));
                    }
                    catch (Exception ex) { OnError?.Invoke(ex); }
                    try { await Task.Delay(heartbeatIntervalMs, token); } catch { return; }
                }
            });
            return token;
        }

        private void SendIdentify()
        {
            // Decode super-properties so we can attach them as a JSON object inside IDENTIFY.
            byte[] propsBytes = Convert.FromBase64String(DiscordRestClient.SuperProperties);
            JObject props = JObject.Parse(Encoding.UTF8.GetString(propsBytes));

            var identify = new JObject(
                new JProperty("op", 2),
                new JProperty("d", new JObject(
                    new JProperty("token", token),
                    new JProperty("capabilities", 16381),
                    new JProperty("properties", props),
                    new JProperty("presence", new JObject(
                        new JProperty("status", "online"),
                        new JProperty("since", 0),
                        new JProperty("activities", new JArray()),
                        new JProperty("afk", false))),
                    new JProperty("compress", false),
                    new JProperty("client_state", new JObject(
                        new JProperty("guild_versions", new JObject()),
                        new JProperty("highest_last_message_id", "0"),
                        new JProperty("read_state_version", 0),
                        new JProperty("user_guild_settings_version", -1),
                        new JProperty("private_channels_version", "0"),
                        new JProperty("api_code_version", 0)))
                )));
            socket?.Send(identify.ToString(Newtonsoft.Json.Formatting.None));
        }
    }
}
