using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.AuditFixes.F3_Demiurge
{
    /// <summary>A service restart builds a second queue over the same journals while wakes of the first may still end.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class StimulusQueueHandOverTests : IDisposable
    {
        private readonly string pid = "test_" + Guid.NewGuid().ToString("N");
        private readonly List<string> claims = new();
        private readonly StimulusQueue old, next;

        public StimulusQueueHandOverTests()
        {
            old = NewQueue("old");
            next = NewQueue("new");
        }

        public void Dispose()
        {
            old.Stop();
            next.Stop();
            File.Delete(Journal);
        }

        private string Journal => Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), pid + "__h.queue.jsonl");

        private StimulusQueue NewQueue(string name)
        {
            var queue = new StimulusQueue(_ => { });
            queue.OnClaim = env =>
            {
                // Replay covers the whole folder; leave journals of tests running alongside alone.
                if (env.StewardID != pid) return Task.FromResult<string?>(null);
                lock (claims)
                {
                    claims.Add($"{name}:{env.Payload}");
                    return Task.FromResult<string?>($"{pid}-wake{claims.Count}");
                }
            };
            return queue;
        }

        private StimulusEnvelope Env(string payload) => new() { StewardID = pid, HookID = "h", SourceKind = "webhook", Payload = payload };

        private string[] Claims { get { lock (claims) return claims.ToArray(); } }

        private async Task Settled(int count)
        {
            Assert.True(SpinWait.SpinUntil(() => Claims.Length >= count, TimeSpan.FromSeconds(10)), string.Join(", ", Claims));
            await Task.Delay(400); // a second delivery would follow at once
            Assert.Equal(count, Claims.Length);
        }

        [Fact]
        public async Task AWakeCancelledByTheRestart_HasItsStimulusDeliveredOnce()
        {
            await old.EnqueueAsync(Env("a"), "commander");
            await Settled(1);
            old.Stop();
            old.AcknowledgeWake(pid + "-wake1", succeeded: false); // the stop cancelled the wake
            old.HandOverTo(next);
            next.ReplayUndelivered();
            await Settled(2);
            Assert.Equal(new[] { "old:a", "new:a" }, Claims);

            next.AcknowledgeWake(pid + "-wake2", succeeded: true);
            Assert.False(File.Exists(Journal));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AWakeThatOutlivesTheRestart_KeepsItsStimulusUntilItEnds(bool succeeds)
        {
            await old.EnqueueAsync(Env("a"), "commander");
            await Settled(1);
            old.HandOverTo(next);
            next.ReplayUndelivered();
            await Settled(1); // the replayed copy belongs to the wake still running

            next.AcknowledgeWake(pid + "-wake1", succeeds);
            await Settled(succeeds ? 1 : 2);
            Assert.Equal(succeeds, !File.Exists(Journal));
        }

        [Fact]
        public async Task ATriageThatEndsAfterTheRestart_IsStillDelivered()
        {
            old.Stop();
            await old.EnqueueAsync(Env("before"), "commander"); // no successor yet: only the journal has it
            old.HandOverTo(next);
            next.ReplayUndelivered();
            await Settled(1);
            await old.EnqueueAsync(Env("after"), "commander");
            await Settled(2);
            Assert.Equal(new[] { "new:before", "new:after" }, Claims);
        }

        [Fact]
        public async Task TwoQueuesReplayingOneJournal_DeliverEachEnvelopeOnce()
        {
            old.Stop();
            for (int i = 0; i < 20; i++) await old.EnqueueAsync(Env("e" + i), "commander");
            var other = NewQueue("other");
            try
            {
                await Task.WhenAll(Task.Run(next.ReplayUndelivered), Task.Run(other.ReplayUndelivered));
                await Settled(20);
                Assert.Equal(20, Claims.Select(c => c.Split(':')[1]).Distinct().Count());
            }
            finally { other.Stop(); }
        }
    }
}
