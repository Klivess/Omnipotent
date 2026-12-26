using System.Diagnostics;
using System.Drawing;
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
    ///
    /// A viewer that <see cref="Answers"/> also gets parts: <c>{"part":{"x":…,"y":…}}</c> before a picture says it
    /// is only what changed and where it goes. A moved pointer is then 1 KB, where the whole screen is a few hundred.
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

        /// <summary>So many pictures may be on their way to a viewer that answers. More would only queue up in the
        /// network, and he would see his own mouse later and later.</summary>
        private const int MostUnderway = 2;
        private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);
        /// <summary>Slower than this (about 20 Mbit/s) and large pictures are sent rougher first. Sharp ones follow in strips
        /// once that part of the screen is still, so what he does next never waits behind a large picture.</summary>
        private const double SlowBytesPerSecond = 2.4e6;
        private static readonly TimeSpan SharpAgainAfter = TimeSpan.FromMilliseconds(600), SharpAnywayAfter = TimeSpan.FromSeconds(2);

        /// <summary>The viewer sends a message for every live picture it has received, and can put one together from parts.</summary>
        public bool Answers { get; init; }
        private readonly System.Collections.Concurrent.ConcurrentQueue<(long At, int Bytes)> underway = new();
        private readonly SemaphoreSlim answered = new(0);
        private volatile bool slowLink;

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

        /// <summary>Reads the viewer's answers, and notices that it is gone. Without that a viewer that never got a picture
        /// was served for another 90 seconds, and each of its new tries queued behind the abandoned ones.</summary>
        private async Task NoticeLeavingAsync(WebSocket socket, CancellationTokenSource left)
        {
            var buffer = new byte[256];
            long before = 0;
            try
            {
                while (!left.IsCancellationRequested)
                {
                    if ((await socket.ReceiveAsync(new ArraySegment<byte>(buffer), left.Token)).MessageType == WebSocketMessageType.Close) break;
                    if (!underway.TryDequeue(out var picture)) continue;
                    // Its own time on the way: from when it was sent, or from when the one before it had arrived.
                    var took = Stopwatch.GetElapsedTime(Math.Max(before, picture.At));
                    before = Stopwatch.GetTimestamp();
                    if (picture.Bytes >= 32 * 1024) slowLink = took.TotalSeconds > 0.06 + picture.Bytes / SlowBytesPerSecond;
                    answered.Release();
                }
            }
            catch { }
            try { left.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task SendAsync(WebSocket socket, CancellationToken left)
        {
            var between = TimeSpan.FromMilliseconds(Math.Max(33, 1000 / fps));
            // Never more than half the time is spent on compressing pictures for one viewer.
            TimeSpan Rest(long since, TimeSpan worked)
            {
                var rest = between - Stopwatch.GetElapsedTime(since);
                return rest > worked ? rest : worked;
            }
            string? said = null;
            async Task SayAsync(object message)
            {
                string text = JsonSerializer.Serialize(message);
                if (text == said) return;
                said = text;
                await socket.SendAsync(new ArraySegment<byte>(System.Text.Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, left);
            }
            async Task ShowAsync(byte[] jpeg, Rectangle? part = null)
            {
                await SayAsync(new { live = true });
                if (part is { } p)
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { part = new { x = p.X, y = p.Y } }), WebSocketMessageType.Text, true, left);
                if (Answers) underway.Enqueue((Stopwatch.GetTimestamp(), jpeg.Length));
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
            long version = -1, vncAskedAt = 0;
            byte[]? encoded = null;
            // What an answering viewer has on its screen, and for each 16 rows of it when they were last sent roughly.
            (byte[] Bgra, int Width, int Height)? shown = null;
            var roughSince = Array.Empty<DateTime?>();

            // The whole screen when much of it changed, else only the parts that did.
            async Task ShowChangeAsync((byte[] Bgra, int Width, int Height, long Version) frame, DateTime at)
            {
                var (bgra, width, height, _) = frame;
                long pixels = (long)width * height;
                var areas = new List<Rectangle>();
                bool whole = shown is not { } old || old.Width != width || old.Height != height;
                if (!whole && frame.Version != version)
                {
                    areas = VncFrameEncoder.Changed(shown!.Value.Bgra, bgra, width, height);
                    whole = areas.Sum(a => (long)a.Width * a.Height) * 2 > pixels;
                }
                if (whole)
                {
                    areas = [new Rectangle(0, 0, width, height)];
                    roughSince = new DateTime?[(height + 15) / 16];
                }
                version = frame.Version;
                shown = (bgra, width, height);
                sentAt = at;
                foreach (var area in areas)
                {
                    bool rough = slowLink && (long)area.Width * area.Height * 16 >= pixels;
                    if (rough) Array.Fill(roughSince, at, area.Top / 16, (area.Height + 15) / 16);
                    byte[] jpeg = VncFrameEncoder.EncodePart(bgra, width, height, area, rough ? Math.Max(20, quality / 2) : quality);
                    if (whole) source.Keep(jpeg);
                    await ShowAsync(jpeg, whole ? null : area);
                }

                // Next to a film the rest gets sharp too, only later.
                var since = at - (areas.Count > 0 ? SharpAnywayAfter : SharpAgainAfter);
                int first = Array.FindIndex(roughSince, r => r <= since);
                if (first < 0) return;
                int end = first;
                while (end < roughSince.Length && end - first < Math.Max(1, roughSince.Length / 8) && roughSince[end] <= since) roughSince[end++] = null;
                var strip = Rectangle.FromLTRB(0, first * 16, width, Math.Min(height, end * 16));
                await ShowAsync(VncFrameEncoder.EncodePart(bgra, width, height, strip, quality), strip);
                if (Array.TrueForAll(roughSince, r => r == null)) source.Keep(VncFrameEncoder.EncodeJpeg(bgra, width, height, maxWidth, quality));
            }

            while (!left.IsCancellationRequested)
            {
                if (underway.Count >= MostUnderway)
                {
                    while (underway.Count >= MostUnderway)
                        if (!await answered.WaitAsync(AnswerLimit, left)) underway.Clear();
                    if (sentAt != default) sentAt = DateTime.UtcNow; // the viewer was slow, the screen was not silent
                }
                var state = source.State;
                if (state == ScreenState.Gone) return;
                if (state == ScreenState.Asleep)
                {
                    await SayStoredAsync(slept = true);
                    vnc = null; inside = null; encoded = null; shown = null; version = -1; sentAt = default;
                    await Task.Delay(TimeSpan.FromSeconds(1), left);
                    continue;
                }

                if (slept) await SayStoredAsync(slept = false);

                var now = DateTime.UtcNow;
                if (sentAt != default && now - sentAt > Silent) { sentAt = default; await SayStoredAsync(false); }
                if (vnc == null && now >= vncNext) { vnc = source.OverVncAsync(); vncAsked = now; vncAskedAt = Stopwatch.GetTimestamp(); }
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
                    var answer = vnc;
                    vnc = null;
                    if (answer.IsCompletedSuccessfully)
                    {
                        var frame = answer.Result;
                        long started = Stopwatch.GetTimestamp();
                        if (Answers && frame.Width <= maxWidth)
                        {
                            await ShowChangeAsync(frame, now);
                            inside = null;
                            insideNext = DateTime.UtcNow;
                            await Task.Delay(Rest(vncAskedAt, Stopwatch.GetElapsedTime(started)), left);
                            continue;
                        }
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
                        var error = answer.Exception?.GetBaseException();
                        log($"live view over VNC failed: {error?.GetType().Name ?? "cancelled"}: {error?.Message}");
                    }
                }
                if (inside is { IsCompleted: true })
                {
                    var answer = inside;
                    inside = null;
                    var took = now - insideAsked;
                    byte[]? jpeg = answer.IsCompletedSuccessfully ? answer.Result : null;
                    // A computer that is short of processor time spends at most half of it on being watched.
                    insideNext = now + (jpeg == null ? TimeSpan.FromSeconds(1) : took > between ? took : between);
                    if (jpeg == null) continue;
                    source.Keep(jpeg);
                    encoded = null; // the next one over VNC is newer than this
                    shown = null;
                    await ShowAsync(jpeg);
                    sentAt = now;
                }
            }
        }
    }
}
