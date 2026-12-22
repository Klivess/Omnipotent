using System.Collections.Concurrent;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge.Stimulus
{
    /// <summary>
    /// CRUD store for stimulus hooks (§5.1), per Steward. Every mutation appends a HookChanged
    /// event to the log so hook changes are themselves part of the timeline. One JSON file per
    /// Steward, atomic rewrite.
    /// </summary>
    public class StimulusHookStore
    {
        private readonly StewardEventLogStore eventLog;
        private readonly string dir;
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);

        public StimulusHookStore(StewardEventLogStore eventLog)
        {
            this.eventLog = eventLog;
            dir = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), "Hooks");
            Directory.CreateDirectory(dir);
        }

        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        private string HooksPath(string stewardID) =>
            IsSafeID(stewardID)
                ? Path.Combine(dir, stewardID + ".hooks.json")
                : throw new ArgumentException("Steward ID is not a valid identifier.", nameof(stewardID));

        /// <summary>
        /// Steward and hook IDs become file names here and in the stimulus queue, and the public
        /// webhook route hands in a raw query value: a rooted, UNC or "..\" value would make
        /// Path.Combine open a file anywhere (or reach out over SMB). IDs are GUIDs in practice.
        /// </summary>
        public static bool IsSafeID(string? id) =>
            !string.IsNullOrEmpty(id) && id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

        public StimulusHookRecord Create(StimulusHookRecord hook)
        {
            Validate(hook);
            if (string.IsNullOrWhiteSpace(hook.HookID)) hook.HookID = Guid.NewGuid().ToString("N");
            else if (!IsSafeID(hook.HookID))
                throw new InvalidOperationException("hookID may contain only letters, digits, '-' and '_' (at most 128 characters).");
            EnsureIngressToken(hook);
            lock (LockFor(hook.StewardID))
            {
                var hooks = LoadLocked(hook.StewardID, mustRead: true);
                hooks.Add(hook);
                SaveLocked(hook.StewardID, hooks);
            }
            LogChange(hook.StewardID, $"Hook created: {hook.SourceKind} → {hook.DestinationAgentID} ({hook.HookID}).");
            return hook;
        }

        public bool Update(StimulusHookRecord hook)
        {
            Validate(hook);
            lock (LockFor(hook.StewardID))
            {
                var hooks = LoadLocked(hook.StewardID, mustRead: true);
                int i = hooks.FindIndex(h => h.HookID == hook.HookID);
                if (i < 0) return false;
                hooks[i] = hook;
                SaveLocked(hook.StewardID, hooks);
            }
            LogChange(hook.StewardID, $"Hook updated: {hook.HookID}.");
            return true;
        }

        private static void Validate(StimulusHookRecord hook)
        {
            if (!IsSafeID(hook.StewardID))
                throw new InvalidOperationException("Steward ID is not a valid identifier.");
            if (!hook.SourceKind.Equals("timer", StringComparison.OrdinalIgnoreCase)) return;

            JObject spec;
            try
            {
                // DateParseHandling.None: the default turns an ISO string into a Date token, which the
                // String check below then rejected, so no wall-clock-anchored timer could be created.
                using var reader = new JsonTextReader(new StringReader(
                    string.IsNullOrWhiteSpace(hook.SourceSpecJson) ? "{}" : hook.SourceSpecJson))
                { DateParseHandling = DateParseHandling.None };
                spec = JObject.Load(reader);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("Timer source spec must be a valid JSON object.", ex);
            }

            if (spec["firstRunUtc"] is not JToken first) return;
            if (first.Type != JTokenType.String
                || !DateTimeOffset.TryParse(first.Value<string>(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _))
                throw new InvalidOperationException(
                    "Timer firstRunUtc must be an ISO-8601 timestamp, e.g. 2026-07-14T09:00:00Z.");
        }

        public bool Delete(string stewardID, string hookID)
        {
            if (!HasHooksFile(stewardID)) return false;
            bool removed;
            lock (LockFor(stewardID))
            {
                var hooks = LoadLocked(stewardID, mustRead: true);
                removed = hooks.RemoveAll(h => h.HookID == hookID) > 0;
                if (removed) SaveLocked(stewardID, hooks);
            }
            if (removed) LogChange(stewardID, $"Hook deleted: {hookID}.");
            return removed;
        }

        public List<StimulusHookRecord> List(string stewardID)
        {
            if (!HasHooksFile(stewardID)) return new();
            lock (LockFor(stewardID)) return LoadLocked(stewardID);
        }

        /// <summary>As <see cref="Get"/>, but throws when the hooks file cannot be read, so null always means the hook is gone.</summary>
        internal StimulusHookRecord? GetReadable(string stewardID, string hookID)
        {
            if (!HasHooksFile(stewardID)) return null;
            lock (LockFor(stewardID)) return LoadLocked(stewardID, mustRead: true).FirstOrDefault(h => h.HookID == hookID);
        }

        public StimulusHookRecord? Get(string stewardID, string hookID)
        {
            if (!HasHooksFile(stewardID)) return null;
            lock (LockFor(stewardID)) return LoadLocked(stewardID).FirstOrDefault(h => h.HookID == hookID);
        }

        // Read paths take a raw ID (the webhook route is public): refuse an unsafe ID before it
        // touches the disk, and don't add a lock for a Steward that has no hooks file.
        private bool HasHooksFile(string stewardID) => IsSafeID(stewardID) && StewardDurableFile.Exists(HooksPath(stewardID));

        /// <summary>All hooks across all Stewards (for the adapters to arm on boot).</summary>
        public List<StimulusHookRecord> AllHooks()
        {
            var all = new List<StimulusHookRecord>();
            if (!Directory.Exists(dir)) return all;
            // A Steward whose live file is gone still has its hooks in the backup.
            var stewardIDs = new[] { ".hooks.json", StewardDurableFile.BackupPath(".hooks.json") }
                .SelectMany(suffix => Directory.EnumerateFiles(dir, "*" + suffix).Select(f => Path.GetFileName(f)[..^suffix.Length]))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (string stewardID in stewardIDs) all.AddRange(List(stewardID));
            return all;
        }

        private void LogChange(string stewardID, string text) =>
            eventLog.Append(new StewardEvent { StewardID = stewardID, Type = StewardEventTypes.HookChanged, Author = "commander", Text = text });

        /// <summary>A damaged file is restored from its backup, or started again when there is none. One that is
        /// only locked reads as empty, but with <paramref name="mustRead"/> it throws: a change saved over
        /// that empty list would drop every other hook of the Steward.</summary>
        private List<StimulusHookRecord> LoadLocked(string stewardID, bool mustRead = false)
        {
            string path = HooksPath(stewardID);
            if (!StewardDurableFile.Exists(path)) return new();
            try
            {
                var hooks = StewardDurableFile.LoadOrRecover(path, "StimulusHookStore", _ => { }, out string? recovered,
                    startOver: () => (new List<StimulusHookRecord>(), "it was started again empty: create the stimulus hooks you still need again"));
                if (recovered != null)
                    StewardDurableFile.ReportRecovery(eventLog, stewardID, "This Steward's stimulus hooks file " + recovered, _ => { });
                bool changed = false;
                foreach (var hook in hooks)
                    if (hook.SourceKind == "webhook" && string.IsNullOrWhiteSpace(hook.IngressToken))
                    {
                        EnsureIngressToken(hook);
                        changed = true;
                    }
                if (changed) SaveLocked(stewardID, hooks);
                return hooks;
            }
            catch (Exception ex)
            {
                if (mustRead)
                    throw new InvalidOperationException(
                        $"This Steward's stimulus hooks could not be read just now ({ex.Message}); nothing was changed. Try again shortly.", ex);
                return new();
            }
        }

        public string RotateIngressToken(string stewardID, string hookID)
        {
            lock (LockFor(stewardID))
            {
                var hooks = LoadLocked(stewardID, mustRead: true);
                var hook = hooks.FirstOrDefault(h => h.HookID == hookID && h.SourceKind == "webhook")
                    ?? throw new InvalidOperationException("webhook hook not found");
                hook.IngressToken = NewIngressToken();
                SaveLocked(stewardID, hooks);
                return hook.IngressToken;
            }
        }

        private static void EnsureIngressToken(StimulusHookRecord hook)
        {
            if (hook.SourceKind == "webhook" && string.IsNullOrWhiteSpace(hook.IngressToken))
                hook.IngressToken = NewIngressToken();
        }

        private static string NewIngressToken() =>
            Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        private void SaveLocked(string stewardID, List<StimulusHookRecord> hooks) =>
            StewardDurableFile.WriteAllText(HooksPath(stewardID), JsonConvert.SerializeObject(hooks, Formatting.Indented), keepBackup: true);
    }
}
