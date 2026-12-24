using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// Sends one viewer a computer's screen: the last known picture at once, then the live one.
    ///
    /// The live picture is asked for over VNC and from the control program inside the computer, and the
    /// first to answer counts. VNC alone kept viewers waiting: it has to connect and move a full
    /// 8 MB picture first, and on a busy host x11vnc is not up for half a minute after a start.
    ///
    /// A text message goes before a picture whenever what it is changes: <c>{"live":false,"takenAt":…}</c>
    /// for a stored one, <c>{"live":true}</c> for the first live one, <c>"asleep":true</c> with it when the
    /// computer sleeps. Pictures are binary JPEG messages.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class ScreenStream(IScreenSource source, int fps, int quality, int maxWidth, Action<string> log)
    {
        /// <summary>How long an open VNC connection is waited for before the control program is asked too.</summary>
        internal static readonly TimeSpan VncHeadStart = TimeSpan.FromMilliseconds(400);
        private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(2);
        /// <summary>A screen that never changes is still sent every two seconds, so this long without one means it is not live.</summary>
        private static readonly TimeSpan Silent = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan VncRetryAfter = TimeSpan.FromSeconds(1);

        /// <summary>Called for every live picture that was sent.</summary>
        public Action? Sent { get; init; }

        /// <summary>Runs until the viewer leaves or the computer no longer exists.</summary>
        public async Task RunAsync(WebSocket socket)
        {
            using var left = new CancellationTokenSource();
            var watching = NoticeLeavingAsync(socket, left);
            try { await SendAsync(socket, left.Token); }
            catch (OperationCanceledException) when (left.IsCancellationRequested) { }
            catch (WebSocketException) { }
            finally
            {
                try
                {
                    if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", limit.Token);
                    }
                }
                catch { }
                // The answer to the close, or the end of a connection that no longer answers.
                await Task.WhenAny(watching, Task.Delay(TimeSpan.FromSeconds(2)));
                if (!watching.IsCompleted) { left.Cancel(); try { socket.Abort(); } catch { } }
            }
        }

        /// <summary>Reads only to notice that the viewer is gone. Without it a viewer that never got a picture
        /// was served for another 90 seconds, and each of its new tries queued behind the abandoned ones.</summary>
        private static async Task NoticeLeavingAsync(WebSocket socket, CancellationTokenSource left)
        {
            var buffer = new byte[256];
            try
            {
                while (!left.IsCancellationRequested)
                    if ((await socket.ReceiveAsync(new ArraySegment<byte>(buffer), left.Token)).MessageType == WebSocketMessageType.Close) break;
            }
            catch { }
            try { left.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task SendAsync(WebSocket socket, CancellationToken left)
        {
            var between = TimeSpan.FromMilliseconds(Math.Max(33, 1000 / fps));
            string? said = null;
            async Task SayAsync(object message)
            {
                string text = JsonSerializer.Serialize(message);
                if (text == said) return;
                said = text;
                await socket.SendAsync(new ArraySegment<byte>(System.Text.Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, left);
            }
            async Task ShowAsync(byte[] jpeg)
            {
                await SayAsync(new { live = true });
                await socket.SendAsync(new ArraySegment<byte>(jpeg), WebSocketMessageType.Binary, true, left);
                Sent?.Invoke();
            }

            Task SayStoredAsync(bool asleep) => SayAsync(new { live = false, takenAt = source.Last?.TakenAt, asleep });

            var last = source.Last;
            bool slept = source.State == ScreenState.Asleep;
            await SayStoredAsync(slept);
            if (last != null) await socket.SendAsync(new ArraySegment<byte>(last.Jpeg), WebSocketMessageType.Binary, true, left);

            Task<(byte[] Bgra, int Width, int Height, long Version)>? vnc = null;
            Task<byte[]?>? inside = null;
            DateTime vncAsked = default, vncNext = default, insideAsked = default, insideNext = default, sentAt = default, complained = default;
            long version = -1;
            byte[]? encoded = null;
            while (!left.IsCancellationRequested)
            {
                var state = source.State;
                if (state == ScreenState.Gone) return;
                if (state == ScreenState.Asleep)
                {
                    await SayStoredAsync(slept = true);
                    vnc = null; inside = null; encoded = null; version = -1; sentAt = default;
                    await Task.Delay(TimeSpan.FromSeconds(1), left);
                    continue;
                }

                if (slept) await SayStoredAsync(slept = false);

                var now = DateTime.UtcNow;
                if (sentAt != default && now - sentAt > Silent) { sentAt = default; await SayStoredAsync(false); }
                if (vnc == null && now >= vncNext) { vnc = source.OverVncAsync(); vncAsked = now; }
                var headStart = source.VncConnected ? VncHeadStart : TimeSpan.Zero;
                if (inside == null && now >= insideNext && (vnc == null || now - vncAsked >= headStart) && vnc is not { IsCompleted: true })
                {
                    inside = source.FromInsideAsync(quality, maxWidth, left);
                    insideAsked = now;
                }
                await Task.WhenAny(new Task?[] { vnc, inside, Task.Delay(100, left) }.OfType<Task>());
                left.ThrowIfCancellationRequested();
                now = DateTime.UtcNow;

                if (vnc is { IsCompleted: true })
                {
                    var answered = vnc;
                    vnc = null;
                    if (answered.IsCompletedSuccessfully)
                    {
                        var frame = answered.Result;
                        if (frame.Version != version || encoded == null || now - sentAt >= Heartbeat)
                        {
                            if (frame.Version != version || encoded == null)
                                source.Keep(encoded = VncFrameEncoder.EncodeJpeg(frame.Bgra, frame.Width, frame.Height, maxWidth, quality));
                            version = frame.Version;
                            await ShowAsync(encoded);
                            sentAt = now;
                        }
                        // Asked for before this picture was there, so older than it.
                        inside = null;
                        insideNext = DateTime.UtcNow;
                        await Task.Delay(between, left);
                        continue;
                    }
                    vncNext = now + VncRetryAfter;
                    if (now - complained >= TimeSpan.FromSeconds(10))
                    {
                        complained = now;
                        var error = answered.Exception?.GetBaseException();
                        log($"live view over VNC failed: {error?.GetType().Name ?? "cancelled"}: {error?.Message}");
                    }
                }
                if (inside is { IsCompleted: true })
                {
                    var answered = inside;
                    inside = null;
                    var took = now - insideAsked;
                    byte[]? jpeg = answered.IsCompletedSuccessfully ? answered.Result : null;
                    // A computer that is short of processor time spends at most half of it on being watched.
                    insideNext = now + (jpeg == null ? TimeSpan.FromSeconds(1) : took > between ? took : between);
                    if (jpeg == null) continue;
                    source.Keep(jpeg);
                    encoded = null; // the next one over VNC is newer than this
                    await ShowAsync(jpeg);
                    sentAt = now;
                }
            }
        }
    }
}
