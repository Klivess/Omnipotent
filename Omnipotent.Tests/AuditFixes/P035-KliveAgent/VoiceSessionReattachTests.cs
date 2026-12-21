using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Talk;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Tests.KliveAgent;
using FakeBackend = Omnipotent.Tests.KliveAgent.KliveAgentVoiceSessionTests.FakeBackend;
using FakeSideband = Omnipotent.Tests.KliveAgent.KliveAgentVoiceSessionTests.FakeSideband;

namespace Omnipotent.Tests.AuditFixes.P035KliveAgent
{
    /// <summary>A talk call whose sideband drops, or is still attaching when the page hangs up: nothing Klives
    /// asked for once runs twice, and GPT-Live's own final usage is what gets booked.</summary>
    public class VoiceSessionReattachTests
    {
        [Fact]
        public async Task AReattachThatReplaysTheCall_DoesNotRunTheOldRequestAgain()
        {
            FakeSideband first = new(), second = new();
            await using var call = await Call.StartAsync((attempt, _) => Task.FromResult(attempt == 1 ? first : second));
            await UntilAsync(() => call.Voice.Attaches == 1);
            first.User("Place the order.", 0, 900);
            first.Delegate("del_1", 1100);
            await UntilAsync(() => call.Backend.Turns.Count == 1);

            // The new sideband repeats the same events (same ids), and the delegation once more under a new id.
            second.User("Place the order.", 0, 900);
            second.Delegate("del_1", 1100);
            second.User(" Place the order.", 0, 900);
            second.Delegate("del_1", 1100);
            await first.DisposeAsync();   // the connection drops
            await UntilAsync(() => call.Voice.Attaches == 2);
            await Task.Delay(1800);       // longer than a delegation waits for its words
            Assert.Equal(new[] { "Place the order." }, call.Backend.Turns);

            second.User(" Now check the trader.", 5000, 5900);
            second.Delegate("del_2", 6100);
            await UntilAsync(() => call.Backend.Turns.Count == 2);
            Assert.EndsWith("Now check the trader.", call.Backend.Turns[1]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task HangingUpDuringASlowAttach_StillBooksTheFinalUsage(bool hangUpFirst)
        {
            var live = new FakeSideband();
            var call = await Call.StartAsync(async (_, ct) => { await Task.Delay(700, ct); return live; });
            await UntilAsync(() => call.Voice.Attaches == 1);
            if (hangUpFirst) call.Browser.FromPage(new { t = "hangup" });
            await call.DisposeAsync();   // the page closes its socket right away

            Assert.Contains(live.Commands, c => c.Type == "session.close");
            var booked = Assert.Single(call.Voice.Recorded);
            Assert.True(booked.Final);
            Assert.Equal(30, booked.Usage!.Seconds);
        }

        [Fact]
        public async Task HangingUpDuringAReattach_StillBooksTheFinalUsage()
        {
            FakeSideband first = new(), second = new();
            var call = await Call.StartAsync(async (attempt, ct) =>
            {
                if (attempt == 1) return first;
                await Task.Delay(700, ct);
                return second;
            });
            await UntilAsync(() => call.Voice.Attaches == 1);
            first.User("Hello.", 0, 400);
            await first.DisposeAsync();
            await UntilAsync(() => call.Voice.Attaches == 2);
            call.Browser.FromPage(new { t = "hangup" });
            await call.DisposeAsync();

            Assert.Contains(second.Commands, c => c.Type == "session.close");
            var booked = Assert.Single(call.Voice.Recorded);
            Assert.True(booked.Final);
            Assert.Equal(30, booked.Usage!.Seconds);
        }

        [Fact]
        public async Task ASecondTabTakingOverDuringTheAttach_StillBooksTheFinalUsage()
        {
            var live = new FakeSideband();
            await using var call = await Call.StartAsync(async (_, ct) => { await Task.Delay(700, ct); return live; });
            await UntilAsync(() => call.Voice.Attaches == 1);
            await call.Session.CloseAsync(4001, "Talk mode moved to another tab.");
            Assert.True(Assert.Single(call.Voice.Recorded).Final);
        }

        [Fact]
        public async Task AnAttachThatNeverEnds_DoesNotHoldTheCloseForever()
        {
            var call = await Call.StartAsync(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new FakeSideband(); });
            await UntilAsync(() => call.Voice.Attaches == 1);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await call.DisposeAsync();
            Assert.True(clock.Elapsed < KliveAgentVoiceSession.CloseWaitsForAttach + TimeSpan.FromSeconds(4), clock.Elapsed.ToString());
            Assert.False(Assert.Single(call.Voice.Recorded).Final);
        }

        [Fact]
        public async Task ReattachedSidebandsThatDropAtOnce_EndTheCallAfterAFewTries()
        {
            // OpenAI accepts every attach and closes it at once, even after a replayed or new event.
            var first = new FakeSideband();
            await using var call = await Call.StartAsync(async (attempt, _) =>
            {
                if (attempt == 1) return first;
                var dead = new FakeSideband();
                dead.Push(new JObject { ["type"] = "session.started", ["event_id"] = "evt_started_" + attempt });
                await dead.DisposeAsync();
                return dead;
            });
            await UntilAsync(() => call.Voice.Attaches == 1);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await first.DisposeAsync();
            await UntilAsync(() => call.Browser.Closed.Count > 0);

            Assert.True(clock.ElapsedMilliseconds >= 1400, $"No growing wait between the attaches: {clock.ElapsedMilliseconds} ms.");
            await Task.Delay(500);        // nothing goes on attaching afterwards
            Assert.Equal(4, call.Voice.Attaches);
            Assert.Equal(new[] { "connection_lost" }, call.Browser.Closed);
            Assert.False(Assert.Single(call.Voice.Recorded).Final);
            await call.DisposeAsync();    // the page leaving does not book it again
            Assert.Single(call.Voice.Recorded);
        }

        [Fact]
        public async Task HangingUpBetweenQuickDrops_StillBooksTheFinalUsage()
        {
            FakeSideband first = new(), dead = new(), working = new();
            await dead.DisposeAsync();
            var call = await Call.StartAsync((attempt, _) => Task.FromResult(attempt switch { 1 => first, 2 => dead, _ => working }));
            await UntilAsync(() => call.Voice.Attaches == 1);
            await first.DisposeAsync();
            await UntilAsync(() => call.Voice.Attaches == 2);
            await Task.Delay(100);        // now waiting to attach a third time
            await call.DisposeAsync();

            Assert.Equal(3, call.Voice.Attaches);
            Assert.Contains(working.Commands, c => c.Type == "session.close");
            Assert.True(Assert.Single(call.Voice.Recorded).Final);
        }

        [Fact]
        public async Task ReattachedSidebandsThatStayUp_DoNotCountTowardsGivingUp()
        {
            var sidebands = Enumerable.Range(0, 7).Select(_ => new FakeSideband()).ToArray();
            await using var call = await Call.StartAsync((attempt, _) => Task.FromResult(sidebands[attempt - 1]),
                steadyAfter: TimeSpan.FromMilliseconds(100));
            for (int i = 0; i < 6; i++)
            {
                await UntilAsync(() => call.Voice.Attaches == i + 1);
                await Task.Delay(250);
                await sidebands[i].DisposeAsync();
            }
            await UntilAsync(() => call.Voice.Attaches == 7);
            Assert.Empty(call.Browser.Closed);
            Assert.Empty(call.Voice.Recorded);
        }

        private static async Task UntilAsync(Func<bool> condition, int timeoutMs = 8000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition never became true.");
                await Task.Delay(10);
            }
        }

        private sealed class Call : IAsyncDisposable
        {
            internal FakeBackend Backend { get; } = new();
            internal ScriptedVoice Voice { get; private init; } = null!;
            internal PageSocket Browser { get; } = new();
            internal KliveAgentVoiceSession Session { get; private set; } = null!;
            private Task run = Task.CompletedTask;

            internal static Task<Call> StartAsync(Func<int, CancellationToken, Task<FakeSideband>> attach, TimeSpan? steadyAfter = null)
            {
                var call = new Call { Voice = new ScriptedVoice(attach) };
                call.Session = new KliveAgentVoiceSession(call.Backend, call.Voice, call.Browser, "conv-" + Guid.NewGuid().ToString("N"),
                    KliveAgentVoiceSessionTests.Settings()) { SteadyAfter = steadyAfter ?? TimeSpan.FromSeconds(10) };
                call.run = Task.Run(call.Session.RunAsync);
                call.Browser.FromPage(new { t = "offer", sdp = "v=0\r\no=- 1 2 IN IP4 127.0.0.1\r\n" });
                return Task.FromResult(call);
            }

            public async ValueTask DisposeAsync()
            {
                Browser.Leave();
                await run.WaitAsync(TimeSpan.FromSeconds(20));
            }
        }

        private sealed class ScriptedVoice : ITalkVoice
        {
            private readonly Func<int, CancellationToken, Task<FakeSideband>> attach;
            private readonly List<(OpenAILiveUsage? Usage, bool Final)> recorded = new();
            private int attaches;

            internal ScriptedVoice(Func<int, CancellationToken, Task<FakeSideband>> attach) => this.attach = attach;

            internal int Attaches => Volatile.Read(ref attaches);
            internal List<(OpenAILiveUsage? Usage, bool Final)> Recorded { get { lock (recorded) return recorded.ToList(); } }

            public string? Unavailable => null;
            public Task<OpenAILiveCreated> CreateSessionAsync(JObject session, string offerSdp, CancellationToken cancellationToken)
                => Task.FromResult(new OpenAILiveCreated("live_test", "v=0\r\nanswer"));
            public async Task<IOpenAILiveSideband> AttachAsync(string sessionId, CancellationToken cancellationToken)
                => await attach(Interlocked.Increment(ref attaches), cancellationToken);
            public Task WarmAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public void EngageReserve(string ownerId, TimeSpan ttl) { }
            public void ReleaseReserve(string ownerId) { }
            public void RecordSession(string sessionId, string model, DateTimeOffset started, DateTimeOffset ended,
                OpenAILiveUsage? usage, bool usageFinal, double activePerMinute, double standbyPerMinute, string outcome, string? error)
            {
                lock (recorded) recorded.Add((usage, usageFinal));
            }
        }

        /// <summary>The page's end of the control socket, in memory.</summary>
        private sealed class PageSocket : WebSocket
        {
            private readonly Channel<byte[]?> incoming = Channel.CreateUnbounded<byte[]?>();
            private readonly List<string> closed = new();
            private WebSocketState state = WebSocketState.Open;

            /// <summary>The reasons of the "closed" messages the page was sent.</summary>
            internal IReadOnlyList<string> Closed { get { lock (closed) return closed.ToList(); } }

            internal void FromPage(object message) => incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message)));
            internal void Leave() => incoming.Writer.TryWrite(null);

            public override WebSocketCloseStatus? CloseStatus => null;
            public override string? CloseStatusDescription => null;
            public override WebSocketState State => state;
            public override string? SubProtocol => null;
            public override void Abort() => state = WebSocketState.Aborted;
            public override void Dispose() => state = WebSocketState.Closed;
            public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellationToken)
            {
                state = WebSocketState.Closed;
                return Task.CompletedTask;
            }
            public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken cancellationToken)
                => CloseAsync(status, description, cancellationToken);
            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken cancellationToken)
            {
                var message = JObject.Parse(Encoding.UTF8.GetString(buffer));
                if ((string?)message["t"] == "closed") lock (closed) closed.Add((string?)message["reason"] ?? "");
                return Task.CompletedTask;
            }
            public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            {
                var message = await incoming.Reader.ReadAsync(cancellationToken);
                if (message == null) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
                message.CopyTo(buffer.AsSpan());
                return new WebSocketReceiveResult(message.Length, WebSocketMessageType.Text, true);
            }
        }
    }
}
