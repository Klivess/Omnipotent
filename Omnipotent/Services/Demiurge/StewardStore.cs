using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Storage for Steward records themselves (goal, budget, status). One JSON index file,
    /// atomic-write (.tmp + move) on every mutation — the same pattern OmniGlobalSettingsManager
    /// and Stratum's meta files use. Steward records are few and small; the high-volume data
    /// (events) lives in <see cref="StewardEventLogStore"/>.
    /// </summary>
    public class StewardStore
    {
        private const string CacheKey = "demiurge:index";
        private readonly string indexPath;
        private readonly Action<string> log;
        private readonly object gate = new();
        private List<Steward> stewards = new();
        /// <summary>
        /// What readers see, so that nobody asking for a Steward waits while another one's record is flushed to
        /// the disk. Source of truth: <see cref="stewards"/>, loaded from the index file. Writers: only
        /// <see cref="Publish"/>, called under the lock after a load or a successful save. Never older than the
        /// last successful save, and the objects in it are the live ones, so field changes show at once.
        /// </summary>
        private volatile Steward[] published = [];
        private string? loadError;

        public StewardStore(Action<string> log, string? indexFilePath = null)
        {
            this.log = log ?? (_ => { });
            indexPath = indexFilePath ?? OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeIndexFile);
            Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
            Load();
        }

        private void Load()
        {
            lock (gate) LoadLocked();
        }

        private void LoadLocked()
        {
            if (!StewardDurableFile.Exists(indexPath)) { stewards = new List<Steward>(); loadError = null; Publish(); return; }
            try
            {
                stewards = StewardDurableFile.LoadOrRecover<List<Steward>>(indexPath, "StewardStore", log, out string? recovered);
                loadError = null;
                Publish();
                if (recovered != null) CacheDeps.Bump(CacheKey);
            }
            catch (Exception ex)
            {
                // Neither the index nor its backup reads. Fail closed: saving anything now would replace
                // every Steward record with this empty list. Writes are refused until the index loads again.
                loadError = ex.Message;
                stewards = new List<Steward>();
                Publish();
                string? kept = StewardDurableFile.PreserveUnreadable(indexPath, log, "StewardStore");
                log($"StewardStore: failed to load index ({ex.Message}). No Stewards are loaded and Steward changes are " +
                    $"refused until {Path.GetFileName(indexPath)} reads again" +
                    (kept == null ? "." : $"; {kept}."));
            }
        }

        /// <summary>Set while the index file exists but cannot be read; every mutation is refused.</summary>
        public string? LoadError { get { lock (gate) return loadError; } }

        private void EnsureWritableLocked()
        {
            if (loadError == null) return;
            // The file may have been repaired since; retry before refusing.
            LoadLocked();
            if (loadError != null)
                throw new InvalidOperationException(
                    $"The Steward index could not be read ({loadError}); it was preserved and no Steward was changed.");
        }

        private void SaveLocked()
        {
            StewardDurableFile.WriteAllText(indexPath, JsonConvert.SerializeObject(stewards, Formatting.Indented), keepBackup: true);
            // Before the callers bump the cache key: an answer built under the new version must not use the old list.
            // After a save that throws, readers keep the last list that was saved.
            Publish();
        }

        private void Publish() => published = stewards.ToArray();

        public Steward CreateSteward(string name, string goal, double tokenBudgetUsd, double moneyBudgetUsd,
            double moneyAutonomousThresholdUsd, int subAgentCap, string? stewardID = null)
        {
            var p = new Steward
            {
                StewardID = string.IsNullOrWhiteSpace(stewardID) ? Guid.NewGuid().ToString("N") : stewardID,
                Name = name,
                Goal = goal,
                TokenBudgetUsd = tokenBudgetUsd,
                MoneyBudgetUsd = moneyBudgetUsd,
                MoneyAutonomousThresholdUsd = moneyAutonomousThresholdUsd,
                SubAgentCap = subAgentCap,
            };
            lock (gate)
            {
                EnsureWritableLocked();
                stewards.Add(p);
                SaveLocked();
                CacheDeps.Bump(CacheKey);
            }
            return p;
        }

        /// <summary>Removes a just-created Steward during transactional initialisation rollback.
        /// Normal lifecycle uses Completed/Archived and never calls this.</summary>
        public bool RemoveSteward(string stewardID)
        {
            lock (gate)
            {
                EnsureWritableLocked();
                int removed = stewards.RemoveAll(p => p.StewardID == stewardID);
                if (removed > 0)
                {
                    SaveLocked();
                    CacheDeps.Bump(CacheKey);
                }
                return removed > 0;
            }
        }

        public Steward? GetSteward(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey);
            return published.FirstOrDefault(p => p.StewardID == stewardID);
        }

        public List<Steward> ListStewards()
        {
            CacheDeps.NoteRead(CacheKey);
            return published.ToList();
        }

        /// <summary>Persists a mutation to an existing Steward (status flips, budget increases, channel ID).</summary>
        public void SaveSteward(Steward steward)
        {
            lock (gate)
            {
                EnsureWritableLocked();
                int idx = stewards.FindIndex(p => p.StewardID == steward.StewardID);
                if (idx < 0) throw new InvalidOperationException($"Unknown Steward {steward.StewardID}");
                stewards[idx] = steward;
                SaveLocked();
                CacheDeps.Bump(CacheKey);
            }
        }

        public void SetResultSelection(string stewardID, StewardResultSelection? selection, bool userPin)
        {
            lock (gate)
            {
                EnsureWritableLocked();
                var steward = stewards.FirstOrDefault(p => p.StewardID == stewardID)
                    ?? throw new ArgumentException("Unknown Steward.");
                if (userPin) steward.PinnedResult = selection;
                else steward.CommanderResult = selection;
                SaveLocked();
                CacheDeps.Bump(CacheKey);
            }
        }
    }
}
