using System.Net;
using System.Text;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.P070KliveLLM
{
    /// <summary>The shared AIRouter queue: who may hold a slot, for how long, and what a state change costs.</summary>
    public class AIRouterQueueTests
    {
        private static readonly DateTime T0 = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

        private sealed class Clock
        {
            public DateTime Now = T0;
            public int Waits;
            /// <summary>A timer that never fires, so only a state change can move the queue.</summary>
            public Task Never(TimeSpan _, CancellationToken ct) { Interlocked.Increment(ref Waits); return Task.Delay(Timeout.InfiniteTimeSpan, ct); }
        }

        private static AIRouterWorkTicket Ticket(string key, AIRouterWorkClass cls = AIRouterWorkClass.Agent) => new(key, cls, AIRouterSlotIntent.Turn);

        private static AIRouterFairUseLimiter Limiter(Clock clock, int slots, PrefixSurvivalMeter? meter = null)
        {
            var limiter = new AIRouterFairUseLimiter(slots, 100_000, 1_000_000_000, () => clock.Now, clock.Never, meter ?? new PrefixSurvivalMeter());
            limiter.SetMode(AIRouterSchedulerMode.Enforce);
            return limiter;
        }

        /// <summary>Runs one tool loop against a waiting agent and returns how many turns it got before the other one was let in.</summary>
        private static async Task<int> TurnsBeforeTheOtherAgentGetsIn(TimeSpan turnLength)
        {
            var clock = new Clock();
            var limiter = Limiter(clock, 3);
            using var other1 = await limiter.AcquireAsync(1, Ticket("agent-held-1"));
            using var other2 = await limiter.AcquireAsync(1, Ticket("agent-held-2"));
            var turn = await limiter.AcquireAsync(1, Ticket("agent-loop"));
            var waiting = limiter.AcquireAsync(1, Ticket("agent-waiting"));

            for (int turns = 1; turns <= 40; turns++)
            {
                clock.Now += turnLength;
                turn.Dispose();
                await Task.WhenAny(waiting, Task.Delay(20));
                if (waiting.IsCompleted) { (await waiting).Dispose(); return turns; }
                clock.Now += TimeSpan.FromMilliseconds(200);
                // On a busy machine the other agent can be let in after the look above: it then holds the slot this turn waits for.
                var next = limiter.AcquireAsync(1, Ticket("agent-loop"));
                if (await Task.WhenAny(next, waiting).WaitAsync(TimeSpan.FromSeconds(30)) == waiting)
                {
                    // The turn stays queued: the slot is now kept for the other agent's return, and this clock stands still.
                    (await waiting).Dispose();
                    return turns;
                }
                turn = await next;
            }
            return int.MaxValue;
        }

        [Fact]
        public async Task AToolLoop_YieldsItsSlotAfterEightHeldTurns_WhileSomeoneWaits()
            => Assert.Equal(9, await TurnsBeforeTheOtherAgentGetsIn(TimeSpan.FromSeconds(1)));

        [Fact]
        public async Task AToolLoop_YieldsItsSlotAfterAMinute_WhileSomeoneWaits()
            => Assert.InRange(await TurnsBeforeTheOtherAgentGetsIn(TimeSpan.FromSeconds(20)), 2, 5);

        [Fact]
        public async Task AStateChange_WakesOnlyTheCallersItAdmits()
        {
            var clock = new Clock();
            var limiter = Limiter(clock, 1);
            limiter.SetMode(AIRouterSchedulerMode.Fifo);
            var held = await limiter.AcquireAsync(1, Ticket("agent-first"));
            const int queued = 200;
            var waiting = Enumerable.Range(0, queued).Select(i => limiter.AcquireAsync(1, Ticket($"agent-{i}"))).ToList();

            held.Dispose();
            foreach (var next in waiting) (await next.WaitAsync(TimeSpan.FromSeconds(10))).Dispose(); // arrival order

            Assert.Equal(queued, clock.Waits); // each caller slept once and was woken once, by its own admission
            Assert.Equal(0, limiter.Describe().InFlight);
            Assert.Equal(0, limiter.Describe().Waiting);
        }

        [Fact]
        public async Task CallersThatGiveUpAsTheyAreAdmitted_LeaveNoSlotBehind()
        {
            var limiter = new AIRouterFairUseLimiter(2, 1_000_000, 1_000_000_000);
            await Task.WhenAll(Enumerable.Range(0, 400).Select(async i =>
            {
                using var give = new CancellationTokenSource(TimeSpan.FromMilliseconds(i % 15));
                try { using var lease = await limiter.AcquireAsync(1, Ticket($"agent-{i}"), give.Token); await Task.Yield(); }
                catch (OperationCanceledException) { }
            })).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, limiter.Describe().InFlight);
            Assert.Equal(0, limiter.Describe().Waiting);
        }

        [Fact]
        public async Task HasQueuedWork_CoversARequestInFlight_ButNotOneSilentPastTheClientsOwnLimit()
        {
            var clock = new Clock();
            var limiter = Limiter(clock, 1);
            var lease = await limiter.AcquireAsync(1, Ticket("demiurge-commander-s1#epoch|model"));
            Assert.True(limiter.HasQueuedWork("demiurge-commander-s1"));
            Assert.False(limiter.HasQueuedWork("demiurge-commander-s2"));

            clock.Now += AIRouterFairUseLimiter.InFlightPatience;
            Assert.False(limiter.HasQueuedWork("demiurge-commander-s1"));

            clock.Now = T0;
            lease.Dispose();
            Assert.False(limiter.HasQueuedWork("demiurge-commander-s1"));
        }

        // ── speech ──

        private const string MediaTextFile = @"C:\src\Omnipotent\Services\OmniscienceV3\Ingest\Media\MediaText.cs";
        private const string TalkFile = @"C:\src\Omnipotent\Services\KliveAgent\Talk\TalkPorts.cs";

        private sealed class Transcripts : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"text\":\"hello\"}", Encoding.UTF8, "application/json") });
        }

        private static AIRouterAudioClient Audio(AIRouterFairUseLimiter limiter, List<AIRouterAudioCall> calls) =>
            new("https://speech.test/v1", _ => Task.FromResult<string?>("test-key"), limiter, () => Task.FromResult(true),
                httpClient: new HttpClient(new Transcripts())) { Recorder = calls.Add };

        [Fact]
        public async Task OmniscienceTranscription_StaysOutOfTheSlotKeptForKlives_AndIsBookedAsItsOwn()
        {
            var clock = new Clock();
            var limiter = Limiter(clock, 3);
            limiter.EngageInteractiveReserve("talk", TimeSpan.FromHours(1));
            var agent = await limiter.AcquireAsync(1, Ticket("agent-a"));
            using var second = await limiter.AcquireAsync(1, Ticket("agent-b"));
            var calls = new List<AIRouterAudioCall>();
            var client = Audio(limiter, calls);

            var piece = client.TranscribeAsync(new byte[] { 1 }, "piece.mp3", "audio/mpeg", callerFile: MediaTextFile);
            await Task.Delay(50);
            Assert.False(piece.IsCompleted);

            // Klives' own speech still goes straight through.
            await client.TranscribeAsync(new byte[] { 1 }, "talk.wav", "audio/wav", callerFile: TalkFile).WaitAsync(TimeSpan.FromSeconds(5));

            clock.Now += TimeSpan.FromSeconds(4);
            limiter.SetMode(AIRouterSchedulerMode.Fifo);
            agent.Dispose();
            Assert.Equal("hello", (await piece.WaitAsync(TimeSpan.FromSeconds(5))).Text);

            Assert.Equal(new[] { "KliveAgent/speech", "OmniscienceV3/background" }, calls.Select(c => c.Caller.Key));
            Assert.Equal(new[] { AIRouterWorkClass.Audio, AIRouterWorkClass.Background }, calls.Select(c => c.WorkClass));
            Assert.Equal(4000, calls[1].QueueMs);
            // It has no prompt prefix, so it took no residency and is not a conversation.
            Assert.Equal(2, limiter.Describe().TrackedConversations);
        }

        [Theory]
        [InlineData(30, "agent")]  // still yielding to the fleet
        [InlineData(100, "speech")] // overdue: in line with the agents, and it has waited longest
        public async Task BackgroundSpeech_YieldsToAgents_UntilItIsOverdue(int waitedSeconds, string first)
        {
            var clock = new Clock();
            var meter = new PrefixSurvivalMeter();
            for (int i = 0; i < 200; i++)
                meter.RecordOutcome("warm", TimeSpan.FromSeconds(10), 1000, 1000, true, false, TimeSpan.FromSeconds(5), T0.AddSeconds(-2000 + i * 10));
            Assert.True(meter.HasEnoughEvidence);
            var limiter = Limiter(clock, 1, meter);
            var gate = await limiter.AcquireAsync(1, Ticket("audio:tts", AIRouterWorkClass.Audio));
            var speech = limiter.AcquireAsync(1, Ticket("audio:stt", AIRouterWorkClass.Background) with { NoPrefix = true, ParkCeiling = TimeSpan.FromSeconds(90) });
            clock.Now += TimeSpan.FromSeconds(waitedSeconds);
            var agent = limiter.AcquireAsync(1, Ticket("agent-b"));
            gate.Dispose();
            var winner = await Task.WhenAny(speech, agent).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(first == "agent" ? agent : speech, winner);
        }

        // ── the survival meter ──

        [Fact]
        public void OneShots_AndABurstOfNewConversations_DoNotWipeWhatTheMeterRemembers()
        {
            var meter = new PrefixSurvivalMeter();
            void Sent(string key, int second, TimeSpan? gap, bool oneShot = false) =>
                meter.RecordOutcome(key, gap, 1000, 1000, true, oneShot, TimeSpan.FromSeconds(5), T0.AddMilliseconds(second * 100));

            Sent("conversation", 0, null);
            for (int i = 1; i <= 1000; i++) Sent($"anon:{i}", i, null, oneShot: true);
            Sent("conversation", 1001, TimeSpan.FromSeconds(100));
            Assert.Equal(1, meter.Describe().ReusableSamples);

            // More conversations than fit: only the least recently sent ones are forgotten.
            for (int i = 0; i < 520; i++) Sent($"other-{i}", 1100 + i, null);
            Sent("other-400", 1700, TimeSpan.FromSeconds(20));
            Sent("other-0", 1701, TimeSpan.FromSeconds(60));
            Assert.Equal(2, meter.Describe().ReusableSamples);
        }
    }
}
