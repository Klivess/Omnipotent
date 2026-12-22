using Newtonsoft.Json;

namespace Omnipotent.Services.KlivesWorkoutManager
{
    /// <summary>The highest one rep max known for an exercise, and when Hevy's full history was last read for it.</summary>
    public sealed class BestLift
    {
        public double OneRepMaxKg { get; set; }
        public DateTime ScannedUtc { get; set; }
    }

    public sealed class WorkoutLedgerState
    {
        /// <summary>Workouts whose notifications have gone out.</summary>
        public List<string> Seen { get; set; } = new();
        /// <summary>Workouts acknowledged to Hevy but not announced yet; picked up again after a restart.</summary>
        public List<string> Pending { get; set; } = new();
        public Dictionary<string, BestLift> Bests { get; set; } = new();
    }

    public enum WorkoutClaim { Claimed, BeingChecked, AlreadyAccepted }

    /// <summary>Which workouts have been handled, and the best lift per exercise. Survives restarts.</summary>
    public sealed class WorkoutLedger
    {
        // A lift corrected or deleted in Hevy only reaches the stored best through a new scan.
        public static readonly TimeSpan BestLifetime = TimeSpan.FromDays(30);

        private readonly object sync = new();
        private readonly SemaphoreSlim saveGate = new(1, 1);
        private readonly Func<string, Task> save;
        private readonly Func<DateTime> utcNow;
        private readonly HashSet<string> checking = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> seen;
        private readonly List<string> pending;
        private readonly Dictionary<string, BestLift> bests;

        public WorkoutLedger(WorkoutLedgerState? state, Func<string, Task> save, Func<DateTime>? utcNow = null)
        {
            this.save = save;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            seen = new(state?.Seen ?? new(), StringComparer.OrdinalIgnoreCase);
            pending = new(state?.Pending ?? new());
            bests = new(state?.Bests ?? new(), StringComparer.OrdinalIgnoreCase);
        }

        public List<string> PendingWorkouts()
        {
            lock (sync) return pending.ToList();
        }

        public bool IsPending(string workoutId)
        {
            lock (sync) return pending.Contains(workoutId, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Takes a workout for the caller alone. A claimed id must end in AcceptAsync or Release.</summary>
        public WorkoutClaim TryClaim(string workoutId)
        {
            lock (sync)
            {
                if (seen.Contains(workoutId) || IsPending(workoutId)) return WorkoutClaim.AlreadyAccepted;
                return checking.Add(workoutId) ? WorkoutClaim.Claimed : WorkoutClaim.BeingChecked;
            }
        }

        /// <summary>Gives a claimed or accepted workout up, so a later delivery can be handled.</summary>
        public async Task ReleaseAsync(string workoutId)
        {
            bool changed;
            lock (sync)
            {
                checking.Remove(workoutId);
                changed = pending.RemoveAll(id => id.Equals(workoutId, StringComparison.OrdinalIgnoreCase)) > 0;
            }
            if (changed) await SaveAsync();
        }

        public async Task AcceptAsync(string workoutId)
        {
            lock (sync)
            {
                if (!IsPending(workoutId)) pending.Add(workoutId);
                checking.Remove(workoutId);
            }
            await SaveAsync();
        }

        /// <summary>
        /// Marks a pending workout announced. True for one caller only, who may then post it; false, changing
        /// nothing, if it was not pending.
        /// </summary>
        public async Task<bool> CompleteAsync(string workoutId, IReadOnlyDictionary<string, BestLift> newBests)
        {
            lock (sync)
            {
                if (pending.RemoveAll(id => id.Equals(workoutId, StringComparison.OrdinalIgnoreCase)) == 0) return false;
                seen.Add(workoutId);
                foreach (var (templateId, best) in newBests) bests[templateId] = best;
            }
            await SaveAsync();
            return true;
        }

        /// <summary>
        /// The best lift before this one. The stored best answers unless this lift beats it or it is old; then
        /// Hevy's full history is read, so a PR is never announced from the stored value alone. The new best goes
        /// into <paramref name="newBests"/>, which is stored when the workout completes.
        /// </summary>
        public async Task<double> PreviousBestAsync(string templateId, double oneRepMaxKg,
            Dictionary<string, BestLift> newBests, Func<Task<double>> scanHistory)
        {
            if (!newBests.TryGetValue(templateId, out var known))
            {
                lock (sync) bests.TryGetValue(templateId, out known);
                if (known == null || oneRepMaxKg > known.OneRepMaxKg || utcNow() - known.ScannedUtc > BestLifetime)
                    known = new BestLift { OneRepMaxKg = await scanHistory(), ScannedUtc = utcNow() };
            }
            newBests[templateId] = new BestLift
            {
                OneRepMaxKg = Math.Max(known.OneRepMaxKg, oneRepMaxKg),
                ScannedUtc = known.ScannedUtc
            };
            return known.OneRepMaxKg;
        }

        private async Task SaveAsync()
        {
            await saveGate.WaitAsync();
            try
            {
                string json;
                lock (sync)
                {
                    json = JsonConvert.SerializeObject(new WorkoutLedgerState
                    {
                        Seen = seen.ToList(), Pending = pending.ToList(), Bests = new(bests)
                    });
                }
                await save(json);
            }
            finally { saveGate.Release(); }
        }
    }
}
