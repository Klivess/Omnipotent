using System.Collections.Concurrent;
using Newtonsoft.Json;

namespace Omnipotent.Services.Demiurge.Stimulus
{
    /// <summary>
    /// Events that reached a hook while its Steward could not run (paused, out of budget, or the whole
    /// fleet halted). No model may judge them then, so they wait here and are triaged together, as one
    /// digest per hook, once the Steward runs again. Bounded: the newest few are kept with their text,
    /// older ones only as a count. One file per Steward, read from disk each time: it is touched only
    /// around a pause, and an old and a new service instance may both write during a restart.
    /// </summary>
    internal sealed class StimulusMissedStore
    {
        internal const int MaxKeptPerHook = 10;
        internal const int MaxPayloadChars = 4000;
        internal const int MaxKeptCharsPerHook = 16_000;

        internal sealed class MissedEvent
        {
            public string ID { get; set; } = Guid.NewGuid().ToString("N");
            public DateTime AtUtc { get; set; }
            public string Payload { get; set; } = "";
            public List<string> ArtifactIDs { get; set; } = new();
        }

        internal sealed class MissedHook
        {
            public long Count { get; set; }
            public DateTime FirstAtUtc { get; set; }
            public DateTime LastAtUtc { get; set; }
            public string Reason { get; set; } = "";
            /// <summary>Some events were about a passing state (a screen change), which nobody can act on later.</summary>
            public bool ContentWentStale { get; set; }
            /// <summary>Some events carried text only triage may see (mail content), which is stored nowhere.</summary>
            public bool ContentWithheld { get; set; }
            /// <summary>Newest last.</summary>
            public List<MissedEvent> Kept { get; set; } = new();
        }

        private const string Suffix = ".missed.json";
        private static readonly object Gate = new();
        // Shared by every instance: after a restart the old bus may still be triaging what the new one finds.
        private static readonly ConcurrentDictionary<string, byte> Delivering = new(StringComparer.OrdinalIgnoreCase);
        private readonly string dir;
        private readonly Action<string> log;

        public StimulusMissedStore(string dir, Action<string> log)
        {
            this.dir = dir;
            this.log = log;
        }

        private string PathFor(string stewardID) => StimulusHookStore.IsSafeID(stewardID)
            ? Path.Combine(dir, stewardID + Suffix)
            : throw new ArgumentException("Steward ID is not a valid identifier.", nameof(stewardID));

        public void Record(string stewardID, string hookID, string payload, IEnumerable<string>? artifactIDs,
            string reason, bool goesStale, bool withheld)
        {
            string path = PathFor(stewardID);
            lock (Gate)
            {
                Directory.CreateDirectory(dir);
                var hooks = LoadLocked(path);
                if (!hooks.TryGetValue(hookID, out var missed))
                    hooks[hookID] = missed = new MissedHook { FirstAtUtc = DateTime.UtcNow };
                missed.Count++;
                missed.LastAtUtc = DateTime.UtcNow;
                missed.Reason = reason;
                missed.ContentWithheld |= withheld;
                if (goesStale) missed.ContentWentStale = true;
                else
                {
                    missed.Kept.Add(new MissedEvent
                    {
                        AtUtc = missed.LastAtUtc,
                        Payload = payload.Length <= MaxPayloadChars ? payload : payload[..MaxPayloadChars] + StimulusAdapterManager.CutMark,
                        ArtifactIDs = artifactIDs?.ToList() ?? new(),
                    });
                    while (missed.Kept.Count > MaxKeptPerHook || missed.Kept.Sum(e => e.Payload.Length) > MaxKeptCharsPerHook)
                        missed.Kept.RemoveAt(0);
                }
                SaveLocked(path, hooks);
            }
        }

        public bool TryBeginDelivery(string stewardID) => Delivering.TryAdd(PathFor(stewardID), 0);
        public void EndDelivery(string stewardID) => Delivering.TryRemove(PathFor(stewardID), out _);

        public List<string> StewardIDs() => !Directory.Exists(dir) ? new() :
            Directory.EnumerateFiles(dir, "*" + Suffix).Select(f => Path.GetFileName(f)[..^Suffix.Length])
                .Where(StimulusHookStore.IsSafeID).ToList();

        public Dictionary<string, MissedHook> Read(string stewardID)
        {
            lock (Gate) return LoadLocked(PathFor(stewardID));
        }

        /// <summary>Removes what <paramref name="handled"/> (from <see cref="Read"/>) covered; events recorded since stay.</summary>
        public void Settle(string stewardID, string hookID, MissedHook handled)
        {
            string path = PathFor(stewardID);
            lock (Gate)
            {
                var hooks = LoadLocked(path);
                if (!hooks.TryGetValue(hookID, out var missed)) return;
                var done = handled.Kept.Select(e => e.ID).ToHashSet(StringComparer.Ordinal);
                missed.Kept.RemoveAll(e => done.Contains(e.ID));
                missed.Count -= handled.Count;
                if (missed.Count <= 0) hooks.Remove(hookID);
                else missed.FirstAtUtc = missed.Kept.FirstOrDefault()?.AtUtc ?? missed.LastAtUtc;
                SaveLocked(path, hooks);
            }
        }

        public void Delete(string stewardID)
        {
            string path = PathFor(stewardID);
            lock (Gate) DeleteLocked(path);
        }

        private Dictionary<string, MissedHook> LoadLocked(string path) => !StewardDurableFile.Exists(path) ? new()
            : StewardDurableFile.LoadOrRecover(path, "StimulusMissedStore", log, out _,
                startOver: () => (new Dictionary<string, MissedHook>(), "it was started again empty"));

        private static void SaveLocked(string path, Dictionary<string, MissedHook> hooks)
        {
            if (hooks.Count == 0) DeleteLocked(path);
            else StewardDurableFile.WriteAllText(path, JsonConvert.SerializeObject(hooks, Formatting.Indented), keepBackup: true);
        }

        // The backup first: alone, it would bring the finished events back.
        private static void DeleteLocked(string path)
        {
            File.Delete(StewardDurableFile.BackupPath(path));
            File.Delete(path);
        }
    }
}
