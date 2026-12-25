using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>Klives at the mouse of a computer whose agent is at work.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public class RemoteControlSessionTests
    {
        /// <summary>A computer that writes down what reached it.</summary>
        private sealed class Hands : IDesktopInput
        {
            public readonly ConcurrentQueue<string> Done = new();
            public int Width => 1001;
            public int Height => 1001;
            public int PointerX => 0;
            public int PointerY => 0;
            public string Route => "test";
            private Task Note(string what) { Done.Enqueue(what); return Task.CompletedTask; }
            public Task MoveMouseAsync(int x, int y, CancellationToken ct = default) => Note($"move {x}");
            public Task MovePathAsync(IReadOnlyList<MotionStep> path, CancellationToken ct = default) => Note("path");
            public Task MoveMouseRelativeAsync(int dx, int dy, int steps = 1, CancellationToken ct = default) => Note("relative");
            public Task MouseDownAsync(int x, int y, int button = 1, CancellationToken ct = default) => Note($"down {x}");
            public Task MouseUpAsync(int x, int y, int button = 1, CancellationToken ct = default) => Note($"up {x}");
            public Task ClickAsync(int x, int y, int button = 1, int clicks = 1, CancellationToken ct = default) => Note($"click {x}");
            public Task DragAsync(int fromX, int fromY, int toX, int toY, int button = 1, CancellationToken ct = default) => Note("drag");
            public Task ScrollAsync(int x, int y, int dy, int dx, CancellationToken ct = default, int notchDelayMs = 25) => Note($"scroll {dy}");
            public Task TypeTextAsync(string text, int charDelayMs = 18, CancellationToken ct = default) => Note($"text {text}");
            public Task TypeCharAsync(char c, int holdMs = 45, CancellationToken ct = default) => Note($"char {c}");
            public Task KeyChordAsync(string chord, int holdMs = 55, int repeats = 1, CancellationToken ct = default) =>
                chord == "bad" ? throw new ArgumentException("Unknown key 'bad'.") : Note($"key {chord}");
            public Task KeyDownAsync(string key, CancellationToken ct = default) => Note($"keydown {key}");
            public Task KeyUpAsync(string key, CancellationToken ct = default) => Note($"keyup {key}");
            public Task ReleaseAllAsync(CancellationToken ct = default) => Note("release");
        }

        /// <summary>The server's end of a viewer's connection.</summary>
        private sealed class Line : WebSocket
        {
            private readonly Channel<byte[]?> toServer = Channel.CreateUnbounded<byte[]?>();
            public readonly ConcurrentQueue<string> Said = new();
            public void Send(object message) => toServer.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(message));
            public void Leave() => toServer.Writer.TryWrite(null);
            public override WebSocketState State => WebSocketState.Open;
            public override WebSocketCloseStatus? CloseStatus => null;
            public override string? CloseStatusDescription => null;
            public override string? SubProtocol => null;
            public override void Abort() { }
            public override Task CloseAsync(WebSocketCloseStatus status, string? why, CancellationToken ct) => Task.CompletedTask;
            public override Task CloseOutputAsync(WebSocketCloseStatus status, string? why, CancellationToken ct) => Task.CompletedTask;
            public override void Dispose() { }
            public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
            {
                if (await toServer.Reader.ReadAsync(ct) is not { } message) return new(0, WebSocketMessageType.Close, true);
                message.CopyTo(buffer.AsSpan());
                return new(message.Length, WebSocketMessageType.Text, true);
            }
            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
            {
                Said.Enqueue(Encoding.UTF8.GetString(buffer));
                return Task.CompletedTask;
            }
        }

        private readonly string id = Guid.NewGuid().ToString("N");
        private readonly SemaphoreSlim gate = new(1, 1);
        private readonly Hands hands = new();
        private readonly Line line = new();

        private RemoteControlSession Session(int keepsMs = 8000, int outdatedMs = 5000) =>
            new(id, gate, _ => Task.FromResult<IDesktopInput>(hands), _ => { })
            { Keeps = TimeSpan.FromMilliseconds(keepsMs), Outdated = TimeSpan.FromMilliseconds(outdatedMs) };

        private static async Task Until(Func<bool> so, int withinMs = 3000)
        {
            var clock = Stopwatch.StartNew();
            while (!so())
            {
                Assert.True(clock.ElapsedMilliseconds < withinMs, $"not within {withinMs} ms");
                await Task.Delay(5);
            }
        }

        [Fact]
        public async Task TheComputerIsHisWhileHeIsAtWork_AndTheAgentsAfterwards()
        {
            var running = Session(keepsMs: 300).RunAsync(line);
            line.Send(new { t = "move", x = 0.1 });
            await Until(() => hands.Done.Count == 1);

            var agent = gate.WaitAsync();
            for (int i = 2; i <= 5; i++)
            {
                await Task.Delay(60);
                line.Send(new { t = "move", x = i / 10.0 });
                await Until(() => hands.Done.Count == i, 200); // none of them waits for the agent in the queue
                Assert.False(agent.IsCompleted);
            }
            Assert.True(DesktopTurns.KlivesControls(id));

            await agent.WaitAsync(TimeSpan.FromSeconds(2)); // he has stopped
            Assert.False(DesktopTurns.KlivesControls(id));
            gate.Release();
            line.Leave();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, gate.CurrentCount);
        }

        [Fact]
        public async Task WatchingWithoutTouchingAnything_TakesNothingFromTheAgent()
        {
            var running = Session().RunAsync(line);
            await Task.Delay(100);
            Assert.Equal(1, gate.CurrentCount);
            Assert.False(DesktopTurns.KlivesControls(id));
            line.Leave();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task AnActionThatOnlyLooks_DoesNotHoldHimUp()
        {
            await gate.WaitAsync();
            using var turn = DesktopTurns.Begin(id, "computer_navigate");
            var running = Session().RunAsync(line);
            line.Send(new { t = "down", x = 0.5 });
            line.Send(new { t = "up", x = 0.5 });
            await Until(() => hands.Done.Count == 2, 500);
            Assert.Empty(line.Said);
            Assert.False(turn.Stop.IsCancellationRequested);

            gate.Release(); // the agent's next action finds him before it
            await Until(() => gate.CurrentCount == 0);
            line.Leave();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, gate.CurrentCount);
        }

        [Fact]
        public async Task AnActionThatTypesOrClicksIsFinishedFirst_AndHeIsTold()
        {
            await gate.WaitAsync();
            using var turn = DesktopTurns.Begin(id, "computer_click");
            var running = Session().RunAsync(line);
            for (int i = 1; i <= 9; i++) line.Send(new { t = "move", x = i / 10.0 });
            line.Send(new { t = "down", x = 0.9 });
            line.Send(new { t = "up", x = 0.9 });
            line.Send(new { t = "text", text = "a" });
            line.Send(new { t = "text", text = "b" });
            for (int i = 0; i < 6; i++) line.Send(new { t = "scroll", dy = -1 });
            await Until(() => line.Said.Contains("""{"waiting":true}"""));
            Assert.Empty(hands.Done);
            Assert.False(turn.Stop.IsCancellationRequested);

            gate.Release();
            // Where the mouse ended up, the click, and the rest in one go: not a replay of every step.
            await Until(() => hands.Done.Count == 5);
            Assert.Equal(new[] { "move 900", "down 900", "up 900", "text ab", "scroll -6" }, hands.Done);
            Assert.Equal("""{"waiting":false}""", line.Said.Last());
            line.Leave();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task WhatHeClickedLongAgo_IsNotClickedOnAScreenThatHasChanged()
        {
            await gate.WaitAsync();
            using var turn = DesktopTurns.Begin(id, "computer_click");
            var running = Session(outdatedMs: 600).RunAsync(line);
            line.Send(new { t = "down", x = 0.2 });
            await Task.Delay(900);
            gate.Release();
            await Until(() => line.Said.Contains("""{"waiting":false}"""));
            line.Send(new { t = "down", x = 0.7 });
            await Until(() => !hands.Done.IsEmpty);
            Assert.Equal(new[] { "down 700" }, hands.Done);
            line.Leave();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task AFailedEventDoesNotEndHisSession_AndHisLastKeyCounts()
        {
            var session = Session();
            var running = session.RunAsync(line);
            line.Send(new { t = "key", keys = new[] { "bad" } });
            line.Send(new { t = "key", keys = new[] { "ctrl", "a" } });
            line.Leave();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { "key ctrl+a" }, hands.Done);
            Assert.Equal(1, session.PlayedCount);
            Assert.Equal(1, gate.CurrentCount);
        }

        [Fact]
        public async Task AViewerThatLeavesWhileItWaits_LeavesTheComputerToTheAgent()
        {
            await gate.WaitAsync();
            var running = Session().RunAsync(line); // held by something that is no agent's action, like a restart
            line.Send(new { t = "down", x = 0.5 });
            await Until(() => line.Said.Contains("""{"waiting":true}"""));
            line.Leave();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(hands.Done);
            gate.Release();
            Assert.True(await gate.WaitAsync(500));
            Assert.False(DesktopTurns.KlivesControls(id));
        }

        [Fact]
        public async Task AnAgentsWaitEndsWhenHeComes_AndItsTypingSoonAfter()
        {
            using (var wait = DesktopTurns.Begin(id, "computer_wait"))
            {
                DesktopTurns.Ask(id, TimeSpan.Zero);
                Assert.True(wait.Stop.IsCancellationRequested);
            }
            using (var typing = DesktopTurns.Begin(id, "computer_type"))
            {
                DesktopTurns.Ask(id, TimeSpan.FromSeconds(1));
                Assert.False(typing.Stop.IsCancellationRequested);
                DesktopTurns.Ask(id, DesktopTurns.TypingMayGoOn);
                Assert.True(typing.Stop.IsCancellationRequested);
            }
            Assert.False(DesktopTurns.AgentOnlyLooks(id));

            // Through the agent's own tool: a ten-minute wait is over at once, and says why.
            using var transport = new VncTransport("127.0.0.1", 1, _ => { });
            var adapter = new ContainerToolAdapter(transport, id, "a0", gate);
            var clock = Stopwatch.StartNew();
            var waiting = adapter.ExecuteAsync("computer_wait", """{"ms":600000}""");
            await Until(() => DesktopTurns.AgentOnlyLooks(id));
            DesktopTurns.Ask(id, TimeSpan.Zero);
            await waiting.WaitAsync(TimeSpan.FromSeconds(60)); // the picture after it fails here: there is no computer
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60));
            Assert.Equal(1, gate.CurrentCount);
        }
    }
}
