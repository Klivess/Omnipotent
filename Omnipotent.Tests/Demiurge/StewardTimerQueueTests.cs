using System.Collections.Concurrent;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>A timer is never judged, and of its waiting firings only the newest is delivered.</summary>
    // A replay takes up the waiting files of every queue, so tests that use queues must take turns.
    [Collection("DemiurgeSerial")]
    public sealed class StewardTimerQueueTests
    {
        private readonly string steward = "test_" + Guid.NewGuid().ToString("N");
        private readonly ConcurrentQueue<string> had = new();
        private volatile bool available;

        private StimulusQueue Queue() => new(_ => { })
        {
            OnClaim = e =>
            {
                if (!available) return Task.FromResult<string?>(null);
                had.Enqueue(e.Payload);
                return Task.FromResult<string?>(StimulusQueue.DiscardReceipt);
            },
        };

        private StimulusEnvelope Env(string kind, string payload, int minutesAgo = 0) => new()
        {
            StewardID = steward, HookID = kind + "-hook", SourceKind = kind, Payload = payload,
            CreatedAt = DateTime.UtcNow.AddMinutes(-minutesAgo),
        };

        private string Journal(string kind) => Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory),
            $"{steward}__{kind}-hook.queue.jsonl");

        private async Task<string[]> Everything()
        {
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(Journal("timer")) && !File.Exists(Journal("webhook")), TimeSpan.FromSeconds(60)));
            await Task.Delay(TimeSpan.FromSeconds(3)); // a retry's worth
            return had.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        [Fact]
        public async Task ANewerFiring_ReplacesTheWaitingOne_AndNothingElse()
        {
            var queue = Queue();
            for (int i = 1; i <= 5; i++)
            {
                await queue.EnqueueAsync(Env("timer", "timer " + i), "commander");
                await queue.EnqueueAsync(Env("webhook", "mail " + i), "commander");
            }
            Assert.Single(File.ReadAllLines(Journal("timer")));

            available = true;

            Assert.Equal(new[] { "mail 1", "mail 2", "mail 3", "mail 4", "mail 5", "timer 5" }, await Everything());
            queue.Stop();
        }

        [Fact]
        public async Task OldWaitingFirings_AreDroppedAtTheStart_AndNothingElse()
        {
            available = true;
            Directory.CreateDirectory(Path.GetDirectoryName(Journal("timer"))!);
            string Line(StimulusEnvelope env, bool delivered = false) =>
                JsonConvert.SerializeObject(new { Envelope = env, DestinationAgentID = "commander", Delivered = delivered });
            var handled = Env("timer", "already delivered", 0);
            File.WriteAllLines(Journal("timer"), new[] { Line(Env("timer", "old", 30)), Line(Env("timer", "newest", 10)),
                Line(Env("timer", "older", 20)), Line(handled), Line(handled, delivered: true) });
            File.WriteAllLines(Journal("webhook"), new[] { Line(Env("webhook", "mail 1", 30)), Line(Env("webhook", "mail 2", 20)) });
            var queue = Queue();

            queue.ReplayUndelivered();

            Assert.Equal(new[] { "mail 1", "mail 2", "newest" }, await Everything());
            queue.Stop();
        }

        [Fact]
        public async Task ATimer_IsNotJudged_AndTellsWhatItIsFor()
        {
            int asked = 0;
            var triage = new StimulusAgent((_, _) => { asked++; return Task.FromResult<string?>("REJECT: no"); }, _ => { });

            var result = await triage.EvaluateAsync(Env("timer", "Timer fired."), "check the shop's mail");
            Assert.True(result.Confirmed);
            Assert.Contains("check the shop's mail", result.Verdict);
            Assert.Equal(0, asked);

            Assert.False((await triage.EvaluateAsync(Env("webhook", "x"), "check the shop's mail")).Confirmed);
            Assert.Equal(1, asked);
        }
    }
}
