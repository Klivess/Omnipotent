using System.Net.WebSockets;
using Omnipotent.Tests.KliveChat;

namespace Omnipotent.Tests.AuditFixes.P068KliveChat;

/// <summary>A <see cref="FakeWebSocket"/> whose browser can stop reading, and that knows how many frames the server has dealt with.</summary>
internal sealed class SlowWebSocket : WebSocket
{
    private volatile TaskCompletionSource? stalled;
    private int receives;

    public FakeWebSocket Browser { get; } = new();

    /// <summary>The browser stops reading: whatever the server sends next never completes until <see cref="Resume"/>.</summary>
    public void Stall() => stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Resume()
    {
        var was = stalled;
        stalled = null;
        was?.TrySetResult();
    }

    /// <summary>Waits until the server has handled <paramref name="frames"/> (short) frames and asks for the next.</summary>
    public async Task HandledAsync(int frames)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref receives) <= frames)
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"The server never handled {frames} frames.");
            await Task.Yield();
        }
    }

    public override WebSocketCloseStatus? CloseStatus => Browser.CloseStatus;
    public override string? CloseStatusDescription => Browser.CloseStatusDescription;
    public override WebSocketState State => Browser.State;
    public override string? SubProtocol => Browser.SubProtocol;

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref receives);
        return Browser.ReceiveAsync(buffer, cancellationToken);
    }

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        if (stalled is { } wait) await wait.Task.WaitAsync(cancellationToken);
        await Browser.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        Browser.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        Browser.CloseAsync(closeStatus, statusDescription, cancellationToken);

    public override void Abort() => Browser.Abort();
    public override void Dispose() => Browser.Dispose();
}
