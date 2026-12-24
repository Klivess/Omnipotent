using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// The timers each Commander has waiting, so that they take turns with its inbox. The stimulus queue holds
    /// them; this only remembers what it offered lately, and is rebuilt within one retry after a restart.
    /// </summary>
    internal sealed class StewardTimerTurns
    {
        // The queue offers everything it holds every 2 s. One not offered for this long is no longer waiting.
        private static readonly TimeSpan StillWaiting = TimeSpan.FromSeconds(30);
        private sealed record Waiting(string Trigger, DateTime FiredAt, DateTime OfferedAt);
        private readonly Dictionary<string, Dictionary<string, Waiting>> waiting = new(StringComparer.Ordinal);
        /// <summary>The timer the last wake was given, while no other wake has started since.</summary>
        private readonly Dictionary<string, string> timerWentLast = new(StringComparer.Ordinal);

        public void Waits(StimulusEnvelope timer, string trigger)
        {
            lock (waiting)
            {
                // Offered just before the wake that carries it started, and noted only now.
                if (timerWentLast.TryGetValue(timer.StewardID, out string? given) && StewardCommanderRunner.SameStimulus(given, trigger)) return;
                if (!waiting.TryGetValue(timer.StewardID, out var timers)) waiting[timer.StewardID] = timers = new(StringComparer.Ordinal);
                if (timers.TryGetValue(timer.HookID, out var known) && known.FiredAt > timer.CreatedAt) return;
                timers[timer.HookID] = new Waiting(trigger, timer.CreatedAt, DateTime.UtcNow);
            }
        }

        /// <summary>The timer that has waited longest, or null when the last wake was a timer's or none waits.</summary>
        public string? Next(string stewardID, DateTime now)
        {
            lock (waiting)
            {
                if (timerWentLast.ContainsKey(stewardID) || !waiting.TryGetValue(stewardID, out var timers)) return null;
                foreach (var gone in timers.Where(t => now - t.Value.OfferedAt > StillWaiting).Select(t => t.Key).ToList()) timers.Remove(gone);
                return timers.Count == 0 ? null : timers.Values.MinBy(t => t.FiredAt)!.Trigger;
            }
        }

        /// <summary>A wake started with this trigger, whatever it was.</summary>
        public void Started(string stewardID, string trigger)
        {
            lock (waiting)
            {
                timerWentLast.Remove(stewardID);
                if (!waiting.TryGetValue(stewardID, out var timers)) return;
                string? hookID = timers.FirstOrDefault(t => StewardCommanderRunner.SameStimulus(t.Value.Trigger, trigger)).Key;
                if (hookID == null) return;
                timers.Remove(hookID);
                timerWentLast[stewardID] = trigger;
            }
        }
    }
}
