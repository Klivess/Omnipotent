using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Server-push backbone (Phase 3): fans out the append-only event log to connected WebSocket
    /// clients so the website no longer has to poll. Two subscription modes:
    ///   * per-Steward — receives every <see cref="StewardEvent"/> for one Steward (replaces the
    ///     ConversationPanel 3s poll and the workspace 5s poll);
    ///   * fleet firehose (no stewardID) — receives a lightweight signal on any Steward's event so
    ///     the otherwise-frozen fleet page refreshes live.
    /// Each subscriber has its own outbound Channel + writer loop, so a single WebSocket is never
    /// written from two threads (SendAsync is not concurrency-safe). Reuses the existing
    /// KliveAPI.CreateWebSocketRoute auth (same mechanism the video streams use).
    /// </summary>
    public class StewardEventBroadcaster
    {
        // Same serialization the Demiurge REST routes use — camelCase + enums-as-strings — so the
        // Vue client reads e.type / p.stewardID identically to the poll responses (load-bearing).
        private static readonly JsonSerializerSettings CamelCase = new()
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() },
        };

        private sealed class Subscriber
        {
            public Guid Id { get; } = Guid.NewGuid();
            public WebSocket Socket { get; init; } = null!;
            /// <summary>null = fleet firehose; otherwise the single Steward this client follows.</summary>
            public string? StewardID { get; init; }
            public Channel<string> Outbox { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(512)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            public int NeedsResync;
        }

        /// <summary>The <c>since</c> of a client that wants only what happens from now on.</summary>
        internal const string SinceLatest = "latest";

        private readonly ConcurrentDictionary<Guid, Subscriber> subscribers = new();
        private readonly ConcurrentDictionary<string, string> fleetActivityPhases = new();

        private void SignalFleetActivity(string stewardID)
        {
            var msg = JsonConvert.SerializeObject(new { kind = "steward-event", stewardID, type = "activity-changed" });
            foreach (var s in subscribers.Values.Where(s => s.StewardID == null))
                if (!s.Outbox.Writer.TryWrite(msg)) Interlocked.Exchange(ref s.NeedsResync, 1);
        }
        private readonly Action<string> log;
        private readonly StewardAgentActivityTracker? activity;
        /// <summary>Idle keepalive period; shortened by tests.</summary>
        internal TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(25);

        public StewardEventBroadcaster(StewardEventLogStore eventLog, Action<string> log,
            StewardAgentActivityTracker? activity = null)
        {
            this.log = log ?? (_ => { });
            this.activity = activity;
            eventLog.EventAppended += OnEventAppended;
            if (activity != null)
            {
                activity.Changed += OnActivityChanged;
                activity.Ended += OnActivityEnded;
            }
        }

        private void OnEventAppended(StewardEvent e)
        {
            if (subscribers.IsEmpty) return;
            string? perStewardMsg = null;
            string? fleetMsg = null;
            foreach (var s in subscribers.Values)
            {
                if (s.StewardID == null)
                {
                    fleetMsg ??= JsonConvert.SerializeObject(new { kind = "steward-event", stewardID = e.StewardID, type = e.Type });
                    if (!s.Outbox.Writer.TryWrite(fleetMsg)) Interlocked.Exchange(ref s.NeedsResync, 1);
                }
                else if (string.Equals(s.StewardID, e.StewardID, StringComparison.Ordinal))
                {
                    perStewardMsg ??= JsonConvert.SerializeObject(new { kind = "event", @event = e }, CamelCase);
                    if (!s.Outbox.Writer.TryWrite(perStewardMsg)) Interlocked.Exchange(ref s.NeedsResync, 1);
                }
            }
        }

        /// <summary>
        /// Live agent activity (who is generating tokens, and what) rides the SAME socket as the
        /// event log, but is ephemeral: dropped rather than queued when a client falls behind, and
        /// never flagged for resync. A missed frame is superseded by the next one milliseconds later.
        /// </summary>
        private void OnActivityChanged(StewardAgentActivity a)
        {
            string key = a.StewardID + "/" + a.AgentID;
            string phase = a.StartedAt.Ticks + "/" + a.Phase;
            if (!fleetActivityPhases.TryGetValue(key, out var previous) || previous != phase)
            {
                fleetActivityPhases[key] = phase;
                SignalFleetActivity(a.StewardID);
            }
            if (subscribers.IsEmpty) return;
            string? msg = null;
            foreach (var s in subscribers.Values)
            {
                if (s.StewardID == null || !string.Equals(s.StewardID, a.StewardID, StringComparison.Ordinal)) continue;
                msg ??= JsonConvert.SerializeObject(new { kind = "activity", activity = a }, CamelCase);
                s.Outbox.Writer.TryWrite(msg);
            }
        }

        private void OnActivityEnded(string stewardID, string agentID)
        {
            fleetActivityPhases.TryRemove(stewardID + "/" + agentID, out _);
            SignalFleetActivity(stewardID);
            if (subscribers.IsEmpty) return;
            string? msg = null;
            foreach (var s in subscribers.Values)
            {
                if (s.StewardID == null || !string.Equals(s.StewardID, stewardID, StringComparison.Ordinal)) continue;
                msg ??= JsonConvert.SerializeObject(new { kind = "activity-ended", stewardID, agentID }, CamelCase);
                s.Outbox.Writer.TryWrite(msg);
            }
        }

        /// <summary>
        /// Serves /demiurge/events/stream for its <c>since</c> as it came: "latest", or a sequence to replay from.
        /// Anything else, or none, is 0: from the start.
        /// </summary>
        internal Task HandleRequestAsync(WebSocket socket, string? stewardID, string? since, StewardEventLogStore eventLog) =>
            HandleAsync(socket, stewardID, long.TryParse(since, out long sequence) ? sequence : 0,
                (pid, sinceExclusive) => eventLog.ReadSince(pid, sinceExclusive),
                since == SinceLatest ? eventLog.GetLastSequence : null);

        /// <summary>
        /// Handles one WebSocket connection to /demiurge/events/stream. For a per-Steward subscriber
        /// it first replays events after <paramref name="since"/> (so a reconnect resumes without a
        /// gap), then streams live. Returns when the socket closes.
        /// With <paramref name="newest"/> (since=latest) nothing is replayed: the client is told the newest
        /// sequence in the log, {"kind":"cursor","sequence":N}, and gets every event after it. A live event can
        /// arrive before that message, so it keeps the highest sequence it was told or sent and reconnects with that as since=.
        /// The client must compare the cursor with the newest event it had already loaded: when the cursor is higher,
        /// the events between were logged after that load and before this connection. They are never sent here, so it
        /// fetches them (GET, or a reconnect with since= the newest it loaded).
        /// </summary>
        public async Task HandleAsync(WebSocket socket, string? stewardID, long since,
            Func<string, long, IEnumerable<StewardEvent>> replay, Func<string, long>? newest = null)
        {
            var sub = new Subscriber
            {
                Socket = socket,
                StewardID = string.IsNullOrEmpty(stewardID) || stewardID == "*" ? null : stewardID,
            };
            // Register BEFORE replaying (or reading the newest sequence) so no live event slips through the
            // gap before registration; the client dedupes by sequence, so a duplicate at the boundary is fine.
            subscribers[sub.Id] = sub;
            try
            {
                var send = SendLoopAsync(sub);
                if (sub.StewardID != null)
                {
                    if (newest != null)
                        await sub.Outbox.Writer.WriteAsync(JsonConvert.SerializeObject(new { kind = "cursor", sequence = newest(sub.StewardID) }));
                    else
                        foreach (var e in replay(sub.StewardID, since))
                            await sub.Outbox.Writer.WriteAsync(JsonConvert.SerializeObject(new { kind = "event", @event = e }, CamelCase));
                    // Whoever is mid-turn right now: without this, a client that connects between
                    // two activity frames shows nothing until the next model turn starts.
                    var live = activity?.ListForSteward(sub.StewardID);
                    if (live is { Count: > 0 })
                        await sub.Outbox.Writer.WriteAsync(
                            JsonConvert.SerializeObject(new { kind = "activity-snapshot", activities = live }, CamelCase));
                }

                var recv = ReceiveUntilCloseAsync(socket);
                await Task.WhenAny(send, recv);
            }
            catch (Exception ex) { log($"Event stream handler error: {ex.Message}"); }
            finally
            {
                subscribers.TryRemove(sub.Id, out _);
                sub.Outbox.Writer.TryComplete();
                try { if (socket.State == WebSocketState.Open) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            }
        }

        private async Task SendLoopAsync(Subscriber sub)
        {
            var heartbeat = Task.Delay(HeartbeatInterval);
            Task<string>? read = null;
            while (sub.Socket.State == WebSocketState.Open)
            {
                string msg;
                // The pending read is kept across heartbeats: an abandoned ReadAsync stays queued in
                // the channel and would take (and lose) the next event written to it.
                read ??= sub.Outbox.Reader.ReadAsync().AsTask();
                var done = await Task.WhenAny(read, heartbeat);
                if (done == heartbeat)
                {
                    // Keepalive so idle connections (and proxies) don't drop the socket.
                    await SendTextAsync(sub.Socket, "{\"kind\":\"ping\"}");
                    heartbeat = Task.Delay(HeartbeatInterval);
                    continue;
                }
                var completed = read;
                read = null;
                try { msg = await completed; }
                catch (ChannelClosedException) { break; }
                await SendTextAsync(sub.Socket, msg);
                if (Interlocked.Exchange(ref sub.NeedsResync, 0) == 1)
                    await SendTextAsync(sub.Socket, "{\"kind\":\"resync\",\"reason\":\"client-fell-behind\"}");
            }
        }

        private static async Task SendTextAsync(WebSocket socket, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        // The client never sends; ReceiveAsync completes when it closes, which lets us tear down.
        private static async Task ReceiveUntilCloseAsync(WebSocket socket)
        {
            var buf = new byte[1024];
            try
            {
                while (socket.State == WebSocketState.Open)
                {
                    var r = await socket.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch { /* socket gone */ }
        }
    }
}
