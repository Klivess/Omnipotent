using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using InputEvent = Omnipotent.Services.Demiurge.Containers.ContainerRemoteInput.InputEvent;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// Klives at the mouse and keyboard of one computer: every WebSocket text message is one event
    /// (see <see cref="ContainerRemoteInput"/>), played on the computer in order.
    ///
    /// It takes the computer's action gate once and keeps it while he is at work, so an agent's next action waits for
    /// him. It used to queue for the gate again for every event: with an agent at work he got one mouse
    /// movement in between two of its actions, and whatever waited longer than 15 seconds was thrown away.
    ///
    /// The viewer is told when it has to wait: <c>{"waiting":true}</c>, and <c>{"waiting":false}</c> after it.
    /// </summary>
    internal sealed class RemoteControlSession(string containerID, SemaphoreSlim actionGate,
        Func<CancellationToken, Task<IDesktopInput>> route, Action<string> log)
    {
        /// <summary>How long the computer stays his after his last event. Agents go on after that.</summary>
        internal TimeSpan Keeps { get; init; } = TimeSpan.FromSeconds(8);
        /// <summary>The same while he holds a button down: some checks want it held for a while.</summary>
        internal TimeSpan KeepsWhileHeld { get; init; } = TimeSpan.FromSeconds(60);
        /// <summary>What he did while he waited longer than this was meant for a screen that has changed since, so it is dropped.</summary>
        internal TimeSpan Outdated { get; init; } = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan EventLimit = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan SaysWaitingAfter = TimeSpan.FromMilliseconds(400);

        /// <summary>Called after every event that was played.</summary>
        public Action? Played { get; init; }
        public int PlayedCount { get; private set; }

        private readonly LinkedList<InputEvent> waiting = new();
        private readonly Channel<bool> arrived = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        /// <summary>Runs until the viewer leaves. What is still held down then is the caller's to release.</summary>
        public async Task RunAsync(WebSocket socket)
        {
            using var over = new CancellationTokenSource();
            var playing = PlayAsync(socket, over.Token);
            try { await ReceiveAsync(socket, playing); }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException) { }
            finally
            {
                arrived.Writer.TryComplete();
                await Task.WhenAny(playing, Task.Delay(TimeSpan.FromSeconds(2))); // his last key still counts
                over.Cancel();
                try { await playing; } catch (OperationCanceledException) { }
            }
        }

        private async Task ReceiveAsync(WebSocket socket, Task playing)
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open && !playing.IsCompleted)
            {
                var got = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                if (got.MessageType == WebSocketMessageType.Close) return;
                if (got.MessageType == WebSocketMessageType.Text) message.Write(buffer, 0, got.Count);
                if (!got.EndOfMessage) continue;
                if (ContainerRemoteInput.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)) is { } ev) Add(ev);
                message.SetLength(0);
            }
        }

        private void Add(InputEvent ev)
        {
            lock (waiting)
            {
                if (waiting.Last?.Value is { } last && ContainerRemoteInput.Join(last, ev) is { } joined) waiting.Last.Value = joined;
                else waiting.AddLast(ev);
            }
            arrived.Writer.TryWrite(true);
        }

        private bool HasNext { get { lock (waiting) return waiting.Count > 0; } }

        private async Task PlayAsync(WebSocket socket, CancellationToken over)
        {
            bool mine = false, saidWaiting = false;
            Task? taking = null;
            long asked = 0;
            int held = 0;
            var complained = DateTime.MinValue;

            async Task SayWaitingAsync(bool now)
            {
                if (saidWaiting == now) return;
                saidWaiting = now;
                try { await socket.SendAsync(Encoding.UTF8.GetBytes(now ? """{"waiting":true}""" : """{"waiting":false}"""), WebSocketMessageType.Text, true, over); }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException) { }
            }

            bool counted = false; // watching is not controlling
            try
            {
                while (true)
                {
                    if (taking is { IsCompleted: true })
                    {
                        await taking;
                        taking = null;
                        mine = true;
                        if (saidWaiting && Stopwatch.GetElapsedTime(asked) > Outdated) lock (waiting) waiting.Clear();
                        await SayWaitingAsync(false);
                    }
                    if (!HasNext)
                    {
                        var next = arrived.Reader.WaitToReadAsync(over).AsTask();
                        if (taking != null) { if (await Task.WhenAny(next, taking) == taking) continue; }
                        else if (mine && await Task.WhenAny(next, Task.Delay(held > 0 ? KeepsWhileHeld : Keeps, over)) != next)
                        {
                            over.ThrowIfCancellationRequested();
                            // He has stopped for now: the agents go on, and his next event takes the computer again.
                            mine = false;
                            actionGate.Release();
                            DesktopTurns.KlivesLeaves(containerID);
                            counted = false;
                        }
                        if (!await next) return; // the viewer has left, and everything was played
                        arrived.Reader.TryRead(out _);
                        continue;
                    }
                    if (!counted) { DesktopTurns.KlivesTakes(containerID); counted = true; }
                    if (!mine)
                    {
                        if (taking == null)
                        {
                            asked = Stopwatch.GetTimestamp();
                            taking = actionGate.WaitAsync(over);
                            if (taking.IsCompleted) continue;
                        }
                        var waited = Stopwatch.GetElapsedTime(asked);
                        DesktopTurns.Ask(containerID, waited);
                        if (!DesktopTurns.AgentOnlyLooks(containerID))
                        {
                            if (waited >= SaysWaitingAfter) await SayWaitingAsync(true);
                            await Task.WhenAny(taking, Task.Delay(50, over));
                            over.ThrowIfCancellationRequested();
                            continue;
                        }
                    }

                    InputEvent ev;
                    lock (waiting)
                    {
                        if (waiting.First is not { } first) continue;
                        ev = first.Value;
                        waiting.RemoveFirst();
                    }
                    try
                    {
                        // A computer that hangs costs one event this long, never the session.
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(over);
                        limit.CancelAfter(EventLimit);
                        if (!await ContainerRemoteInput.ApplyAsync(await route(limit.Token), ev, limit.Token)) continue;
                        held = ev.Type switch { "down" => held + 1, "up" => 0, _ => held };
                        PlayedCount++;
                        try { Played?.Invoke(); } catch { }
                    }
                    catch (Exception ex) when (!over.IsCancellationRequested)
                    {
                        // One failed event (an unknown key, a connection that is being made again) must not end his session.
                        if (DateTime.UtcNow - complained < TimeSpan.FromSeconds(10)) continue;
                        complained = DateTime.UtcNow;
                        log($"a remote-control event failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            catch (ObjectDisposedException) { log("remote control ended: the computer was removed"); }
            finally
            {
                // A turn that is still queued would hold the gate for ever once it came.
                if (taking != null) _ = taking.ContinueWith(_ => ReleaseGate(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                if (mine) ReleaseGate();
                if (counted) DesktopTurns.KlivesLeaves(containerID);
            }
        }

        private void ReleaseGate() { try { actionGate.Release(); } catch (ObjectDisposedException) { } }
    }
}
