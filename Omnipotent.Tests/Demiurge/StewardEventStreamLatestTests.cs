using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>The event socket with since=latest: nothing old is sent, and nothing new is missed.</summary>
    [Collection("DemiurgeSerial")]
    public class StewardEventStreamLatestTests
    {
        private sealed class FakeSocket : WebSocket
        {
            private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private WebSocketState state = WebSocketState.Open;
            private readonly List<string> sent = new();
            public override WebSocketCloseStatus? CloseStatus => null;
            public override string? CloseStatusDescription => null;
            public override WebSocketState State => state;
            public override string? SubProtocol => null;
            public override void Abort() { state = WebSocketState.Aborted; closed.TrySetResult(); }
            public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { state = WebSocketState.Closed; closed.TrySetResult(); return Task.CompletedTask; }
            public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => CloseAsync(s, d, ct);
            public override void Dispose() { }
            public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
            {
                await closed.Task;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }
            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType t, bool end, CancellationToken ct)
            {
                lock (sent) sent.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
                return Task.CompletedTask;
            }
            public void Close() { state = WebSocketState.Closed; closed.TrySetResult(); }
            public List<JObject> Messages { get { lock (sent) return sent.Select(JObject.Parse).ToList(); } }
            public List<long> Events => Messages.Where(m => (string?)m["kind"] == "event").Select(m => (long)m["event"]!["sequence"]!).ToList();
            public long? Cursor => (long?)Messages.FirstOrDefault(m => (string?)m["kind"] == "cursor")?["sequence"];
        }

        private static string NewStewardId() => "test_" + Guid.NewGuid().ToString("N");

        private static void Append(StewardEventLogStore log, string pid, int count)
        {
            for (int i = 0; i < count; i++) log.Append(new StewardEvent { StewardID = pid, Type = StewardEventTypes.Status, Text = "e" });
        }

        private static async Task Until(Func<bool> done)
        {
            for (int i = 0; i < 250 && !done(); i++) await Task.Delay(20);
            Assert.True(done());
        }

        [Fact]
        public async Task Latest_SendsNoOldEvents_SaysWhereItStarts_AndReadsNoHistory()
        {
            string pid = NewStewardId();
            Append(new StewardEventLogStore(_ => { }), pid, 600);

            var log = new StewardEventLogStore(_ => { }); // cold, as after a restart
            var broadcaster = new StewardEventBroadcaster(log, _ => { });
            var socket = new FakeSocket();
            var handler = broadcaster.HandleAsync(socket, pid, 0, (p, s) => log.ReadSince(p, s), log.GetLastSequence);
            await Until(() => socket.Cursor != null);
            Assert.Equal(600, socket.Cursor);
            Assert.Equal(0, log.FullIndexBuilds);

            Append(log, pid, 2);
            await Until(() => socket.Events.Count >= 2);
            Assert.Equal(new long[] { 601, 602 }, socket.Events);
            socket.Close();
            await handler.WaitAsync(TimeSpan.FromSeconds(5));

            // What came while the client was away is replayed from the cursor it kept.
            Append(log, pid, 3);
            var again = new FakeSocket();
            handler = broadcaster.HandleAsync(again, pid, 602, (p, s) => log.ReadSince(p, s));
            await Until(() => again.Events.Count >= 3);
            Assert.Equal(new long[] { 603, 604, 605 }, again.Events);
            Assert.Null(again.Cursor);
            again.Close();
            await handler.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task AnEventAppendedAroundTheMomentTheNewestIsRead_IsNotLost()
        {
            string pid = NewStewardId();
            var log = new StewardEventLogStore(_ => { });
            Append(log, pid, 5);
            var broadcaster = new StewardEventBroadcaster(log, _ => { });
            var socket = new FakeSocket();
            var handler = broadcaster.HandleAsync(socket, pid, 0, (p, s) => log.ReadSince(p, s), p =>
            {
                Append(log, p, 1); // before the read
                long newest = log.GetLastSequence(p);
                Append(log, p, 1); // after it, before the client is told
                return newest;
            });
            await Until(() => socket.Cursor != null && socket.Events.Count >= 2);
            Assert.Equal(6, socket.Cursor);
            Assert.Contains(7L, socket.Events);
            socket.Close();
            await handler.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Latest_OnAStewardWithNoEvents_StartsAtZero()
        {
            string pid = NewStewardId();
            var log = new StewardEventLogStore(_ => { });
            var broadcaster = new StewardEventBroadcaster(log, _ => { });
            var socket = new FakeSocket();
            var handler = broadcaster.HandleAsync(socket, pid, 0, (p, s) => log.ReadSince(p, s), log.GetLastSequence);
            await Until(() => socket.Cursor != null);
            Assert.Equal(0, socket.Cursor);
            Append(log, pid, 1);
            await Until(() => socket.Events.Count == 1);
            socket.Close();
            await handler.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task AnOldClient_StillGetsTheOldestEvents_AndNoCursor()
        {
            string pid = NewStewardId();
            var log = new StewardEventLogStore(_ => { });
            Append(log, pid, 510);
            var broadcaster = new StewardEventBroadcaster(log, _ => { });
            var socket = new FakeSocket();
            var handler = broadcaster.HandleAsync(socket, pid, 0, (p, s) => log.ReadSince(p, s));
            await Until(() => socket.Events.Count >= 500);
            Assert.Equal(Enumerable.Range(1, 500).Select(i => (long)i), socket.Events);
            Assert.Null(socket.Cursor);
            socket.Close();
            await handler.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
