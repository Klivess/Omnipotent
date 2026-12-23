using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>
/// A Steward page's event socket, from connecting to its first live event. Where the server knows since=latest it is
/// asked for (through reflection, so this also builds against the code before it); before, the page sent no since and
/// got the 500 oldest events first. Cold is the first connection after a start. Each call appends one event to disk.
/// </summary>
public sealed class EventSocketConnectBenchmark : EventLogBenchmark
{
    private static readonly MethodInfo Handle = typeof(StewardEventBroadcaster).GetMethod("HandleAsync")!;
    private StewardEventBroadcaster? broadcaster;

    public override string Name => "requests/demiurge/event-socket-connect";

    public override async Task RunAsync(int iteration)
    {
        broadcaster ??= new StewardEventBroadcaster(Store, _ => { });
        using var socket = new CountingSocket();
        Func<string, long, IEnumerable<StewardEvent>> replay = (id, since) => Store.ReadSince(id, since);
        Func<string, long> newest = Store.GetLastSequence;
        object?[] arguments = Handle.GetParameters().Length == 5
            ? new object?[] { socket, Steward, 0L, replay, newest }
            : new object?[] { socket, Steward, 0L, replay };
        var handler = (Task)Handle.Invoke(broadcaster, arguments)!;
        Store.Append(new StewardEvent { StewardID = Steward, Type = StewardEventTypes.Status, Author = "bench", Text = CountingSocket.Live });
        await socket.Seen.WaitAsync(TimeSpan.FromSeconds(30));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await handler;
        Output = "live event received";
    }

    private sealed class CountingSocket : WebSocket
    {
        public const string Live = "the first live event";
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile WebSocketState state = WebSocketState.Open;
        public Task Seen => seen.Task;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;
        public override void Abort() { state = WebSocketState.Aborted; closed.TrySetResult(); }
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) { state = WebSocketState.Closed; closed.TrySetResult(); return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => CloseAsync(status, description, ct);
        public override void Dispose() { }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            await closed.Task;
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            if (Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count).Contains(Live)) seen.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
