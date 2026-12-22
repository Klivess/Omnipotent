using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// On-disk map of steward/agent → desktop container. Atomic-write JSON (same .tmp+move
    /// pattern as OmniGlobalSettingsManager) so the record of which containers exist survives
    /// restarts; <see cref="ContainerOrchestrator.ReconcileAsync"/> trues it up against real
    /// Docker state on every boot.
    /// </summary>
    public class ContainerRegistry
    {
        private readonly string path;
        private readonly Action<string> log;
        private readonly object gate = new();
        private List<DesktopContainerRecord> records = new();

        public ContainerRegistry(Action<string> log) : this(log, OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeContainersFile)) { }

        internal ContainerRegistry(Action<string> log, string registryPath)
        {
            this.log = log ?? (_ => { });
            path = registryPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Load();
        }

        private void Load()
        {
            lock (gate)
            {
                if (!File.Exists(path)) { records = new(); return; }
                try { records = JsonConvert.DeserializeObject<List<DesktopContainerRecord>>(File.ReadAllText(path)) ?? new(); }
                catch (Exception ex)
                {
                    records = new();
                    // Reconcile rebuilds the map from Docker, and its first write replaces this file,
                    // so the unreadable original is copied aside first. If even that fails, nothing
                    // is written this run rather than overwrite the only copy.
                    string preserved = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
                    try
                    {
                        File.Copy(path, preserved, overwrite: false);
                        log($"ContainerRegistry: failed to load ({ex.Message}) — starting empty, original kept as {Path.GetFileName(preserved)}.");
                    }
                    catch (Exception copyEx)
                    {
                        saveBlocked = true;
                        log($"ContainerRegistry: failed to load ({ex.Message}) and could not copy it aside ({copyEx.Message}) — starting empty and not saving over it this run.");
                    }
                }
            }
        }

        private bool saveBlocked;

        private void SaveLocked()
        {
            if (saveBlocked) return;
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(records, Formatting.Indented));
            File.Move(tmp, path, overwrite: true);
        }

        public void Add(DesktopContainerRecord record)
        {
            lock (gate)
            {
                // Reconciliation can discover a just-started Docker container in the small window
                // before its provisioning path persists the record. Treat Add as an idempotent
                // upsert so that race cannot leave two menu entries for the same desktop.
                records.RemoveAll(r => r.ContainerID == record.ContainerID);
                records.Add(record);
                SaveLocked();
            }
        }

        public void Remove(string containerID)
        {
            lock (gate)
            {
                records.RemoveAll(r => r.ContainerID == containerID);
                SaveLocked();
            }
        }

        public void Update(DesktopContainerRecord record)
        {
            lock (gate)
            {
                records.RemoveAll(r => r.ContainerID == record.ContainerID);
                records.Add(record);
                SaveLocked();
            }
        }

        /// <summary>Puts <paramref name="replacement"/> in the place of a known desktop in one saved
        /// step. False, with nothing changed, when that desktop is no longer known.</summary>
        public bool Replace(string containerID, DesktopContainerRecord replacement)
        {
            lock (gate)
            {
                if (!records.Any(r => r.ContainerID == containerID && !r.Lost)) return false;
                var previous = records;
                records = records.Where(r => r.ContainerID != containerID && r.ContainerID != replacement.ContainerID)
                    .Append(replacement).ToList();
                try { SaveLocked(); }
                catch { records = previous; throw; }
                return true;
            }
        }

        public List<DesktopContainerRecord> All()
        {
            lock (gate) return records.ToList();
        }

        public List<DesktopContainerRecord> ForSteward(string stewardID)
        {
            lock (gate) return records.Where(r => r.StewardID == stewardID && !r.Lost).ToList();
        }

        /// <summary>The desktop an agent should use: its own container if one exists, else the Steward's shared desktop.</summary>
        public DesktopContainerRecord? ResolveForAgent(string stewardID, string agentID)
        {
            lock (gate)
            {
                return records.FirstOrDefault(r => r.StewardID == stewardID && r.AgentID == agentID && !r.Lost)
                    ?? records.FirstOrDefault(r => r.StewardID == stewardID && r.AgentID == null && !r.Lost);
            }
        }
    }
}
