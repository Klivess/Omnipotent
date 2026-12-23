using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// What each agent's wakes were started with, so that a stimulus the queue still holds is recognised when a
    /// wake already carries it. A wake held back for capacity is resumed with the stimulus's text but without its
    /// envelope; the queue offers that envelope again, and used to get a second wake for it.
    /// </summary>
    internal sealed class StewardStimulusReceipts
    {
        private sealed record Carried(string AgentKey, string WakeID, string Trigger, DateTime? CompletedAt = null);

        // A completed wake is remembered well past the queue's 2 s retry, for a wake shorter than that.
        private static readonly TimeSpan KeepCompleted = TimeSpan.FromMinutes(1);
        private readonly List<Carried> wakes = new();

        public void Started(string agentKey, string wakeID, string trigger)
        {
            lock (wakes)
            {
                wakes.RemoveAll(w => w.AgentKey == agentKey
                    && (w.CompletedAt == null || DateTime.UtcNow - w.CompletedAt > KeepCompleted));
                wakes.Add(new Carried(agentKey, wakeID, trigger));
            }
        }

        /// <summary>A wake that did not complete has delivered nothing and is forgotten.</summary>
        public void Ended(string wakeID, bool completed)
        {
            lock (wakes)
            {
                int i = wakes.FindIndex(w => w.WakeID == wakeID && w.CompletedAt == null);
                if (i < 0) return;
                if (completed) wakes[i] = wakes[i] with { CompletedAt = DateTime.UtcNow };
                else wakes.RemoveAt(i);
            }
        }

        /// <summary>Whether <see cref="Take"/> may have a receipt for this stimulus. Takes nothing.</summary>
        public bool Holds(string agentKey, string stimulus)
        {
            lock (wakes)
                return wakes.Any(w => w.AgentKey == agentKey && StewardCommanderRunner.SameStimulus(w.Trigger, stimulus));
        }

        /// <summary>The queue's receipt for this stimulus if a wake was given it: the active wake's ID, or
        /// <see cref="StimulusQueue.DiscardReceipt"/> when that wake has already completed. Each wake answers for
        /// one stimulus, so a second one with the same words is still delivered.</summary>
        public string? Take(string agentKey, string stimulus, string? activeWakeID)
        {
            lock (wakes)
            {
                int i = wakes.FindIndex(w => w.AgentKey == agentKey
                    && (w.CompletedAt != null || w.WakeID == activeWakeID)
                    && StewardCommanderRunner.SameStimulus(w.Trigger, stimulus));
                if (i < 0) return null;
                var wake = wakes[i];
                wakes.RemoveAt(i);
                return wake.CompletedAt == null ? wake.WakeID : StimulusQueue.DiscardReceipt;
            }
        }
    }
}
