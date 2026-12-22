using System.Collections.Concurrent;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Storage for per-Steward settings (Demiurge's own setting system, not OmniSettings). One
    /// small JSON doc per Steward, atomic rewrite — same durability shape as the ledger/vault.
    ///
    /// SYSTEM DEFAULTS: a single `_system-defaults.json` holds the values NEW Stewards inherit,
    /// editable by Klives. It layers over the hardcoded <see cref="StewardSettings.Defaults"/>
    /// (which remain the ultimate fallback). A Steward's settings are seeded from the system
    /// defaults at creation and are independent thereafter — editing the system defaults never
    /// retroactively changes an existing Steward.
    ///
    /// Layout: Demiurge/Settings/&lt;stewardID&gt;.settings.json  +  Demiurge/Settings/_system-defaults.json
    ///
    /// Reads note a <see cref="CacheDeps"/> version and writes bump it, so the KliveAPI response
    /// cache cannot serve a settings GET that a save has superseded. This is not optional: every
    /// /demiurge/* GET resolves its Steward through StewardStore, which notes `demiurge:index` —
    /// that lone dependency makes the response cacheable, so an uninstrumented settings read would
    /// be pinned to a version no settings save ever bumps and served stale indefinitely.
    /// </summary>
    public class StewardSettingsStore
    {
        private readonly string dir;
        private readonly string systemDefaultsPath;
        private readonly object systemLock = new();
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);
        private readonly Action<string> log;

        public StewardSettingsStore(Action<string>? log = null)
        {
            this.log = log ?? (message => OmniLogging.LogStatusStatic("Demiurge", message));
            dir = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Settings");
            Directory.CreateDirectory(dir);
            systemDefaultsPath = Path.Combine(dir, "_system-defaults.json");
        }

        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        private string PathFor(string stewardID) => Path.Combine(dir, stewardID + ".settings.json");

        // A Steward with no file yet still has a version (0) — noting it unconditionally is what
        // lets the first Save of a previously-inherited Steward invalidate the inherited response.
        private static string CacheKey(string stewardID) => "demiurge:settings:" + stewardID;
        private const string SystemCacheKey = "demiurge:settings:_system-defaults";

        // ── system defaults (what new Stewards inherit) ──

        /// <summary>The system-wide default settings new Stewards inherit. Falls back to the
        /// hardcoded <see cref="StewardSettings.Defaults"/> when no override file exists.</summary>
        public StewardSettings GetSystemDefaults() => GetSystemDefaults(forUpdate: false);

        /// <summary>Applies one change to the saved system defaults. Reading, changing and saving are one
        /// step, so changes sent together both land. Throws, saving nothing, while the file cannot be read.</summary>
        public StewardSettings UpdateSystemDefaults(Action<StewardSettings> change)
        {
            lock (systemLock)
            {
                var defaults = GetSystemDefaults(forUpdate: true);
                change(defaults);
                SaveSystemDefaults(defaults);
                return defaults;
            }
        }

        private StewardSettings GetSystemDefaults(bool forUpdate)
        {
            CacheDeps.NoteRead(SystemCacheKey);
            lock (systemLock)
            {
                if (StewardDurableFile.Exists(systemDefaultsPath))
                {
                    var s = ReadOrRestrict(systemDefaultsPath, "system default settings", forUpdate);
                    s.StewardID = "";
                    return s;
                }
                return new StewardSettings { StewardID = "" }; // hardcoded StewardSettings.Defaults
            }
        }

        public void SaveSystemDefaults(StewardSettings defaults)
        {
            lock (systemLock)
            {
                defaults.StewardID = "";
                defaults.NormalizeRoutes();
                defaults.UpdatedAt = DateTime.UtcNow;
                Write(systemDefaultsPath, defaults);
                CacheDeps.Bump(SystemCacheKey);
            }
        }

        // ── per-Steward settings ──

        public StewardSettings Get(string stewardID) => Get(stewardID, forUpdate: false);

        /// <summary>Applies one change to a Steward's saved settings. Reading, changing and saving are one
        /// step, so changes sent together both land. Throws, saving nothing, while the file cannot be read:
        /// the stand-in values <see cref="Get(string)"/> uses then must not replace what Klives saved.</summary>
        public StewardSettings Update(string stewardID, Action<StewardSettings> change)
        {
            lock (LockFor(stewardID))
            {
                var settings = Get(stewardID, forUpdate: true);
                change(settings);
                Save(settings);
                return settings;
            }
        }

        /// <summary>Whether Klives lets this Steward run host code; null when its settings file is only
        /// locked or refused just now, which says nothing about the switch.</summary>
        public bool? HostShellAllowed(string stewardID)
        {
            try { return Get(stewardID, forUpdate: true).AllowHostShell; }
            catch (IOException) { return null; }
        }

        private StewardSettings Get(string stewardID, bool forUpdate)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            lock (LockFor(stewardID))
            {
                string path = PathFor(stewardID);
                if (StewardDurableFile.Exists(path))
                {
                    var s = ReadOrRestrict(path, $"settings for Steward {stewardID}", forUpdate);
                    s.StewardID = stewardID;
                    return s;
                }
            }
            // No per-Steward file yet — inherit the system defaults (stamped with this Steward's ID).
            var seeded = GetSystemDefaults(forUpdate);
            seeded.StewardID = stewardID;
            return seeded;
        }

        public void Save(StewardSettings settings)
        {
            lock (LockFor(settings.StewardID))
            {
                settings.NormalizeRoutes();
                settings.UpdatedAt = DateTime.UtcNow;
                Write(PathFor(settings.StewardID), settings);
                CacheDeps.Bump(CacheKey(settings.StewardID));
            }
        }

        /// <summary>
        /// Reads settings that have been saved before. A healthy live file without a .bak (last saved by a
        /// build that kept none) gets one, so it can be restored although Klives never saves it again.
        /// When the live file cannot be read, its .bak is used, which holds the same content as the last completed save. If the live file is the newer
        /// of the two, a save may have committed without reaching the .bak, so host shell, outbound mail
        /// and account creation are switched off on what the .bak says; they are off too when neither
        /// file can be read. Older or default values would silently hand back what Klives had restricted.
        /// With <paramref name="forUpdate"/>, a file that is only locked or refused is tried again and then
        /// throws: its content is intact, and saving the stand-in values would lose it.
        /// </summary>
        private StewardSettings ReadOrRestrict(string path, string what, bool forUpdate)
        {
            StewardSettings? settings;
            Exception? failure;
            for (int attempt = 0; ; attempt++)
            {
                if (TryRead(path, live: true, out settings, out failure)) return settings!;
                if (!forUpdate || failure is not (IOException or UnauthorizedAccessException)
                    || failure is FileNotFoundException or DirectoryNotFoundException) break;
                if (attempt >= 4)
                    throw new IOException($"The {what} could not be read just now, so nothing was changed. Try again. ({failure.Message})", failure);
                Thread.Sleep(100);
            }
            string error = failure!.Message;
            string? kept = StewardDurableFile.PreserveUnreadable(path, log, "StewardSettingsStore");
            string backup = StewardDurableFile.BackupPath(path);
            if (TryRead(backup, live: false, out settings, out _))
            {
                // A missing live file reports 1601 here, so it never counts as newer.
                bool mayBeStale = File.GetLastWriteTimeUtc(path) > File.GetLastWriteTimeUtc(backup);
                if (mayBeStale)
                {
                    settings!.AllowHostShell = false;
                    settings.AllowOutboundEmail = false;
                    settings.AllowAccountCreation = false;
                }
                if (kept != null)
                    log($"StewardSettingsStore: {what} could not be read ({error}); using the last good copy {Path.GetFileName(backup)}" +
                        (mayBeStale ? ", with host shell, outbound email and account creation off until Klives saves these settings again" : "") +
                        $". For the live file, {kept}.");
                return settings!;
            }
            if (kept != null)
                log($"StewardSettingsStore: {what} could not be read ({error}) and no good backup exists. Host shell, outbound " +
                    $"email and account creation are off until Klives saves these settings again; blocked sites could not be recovered. " +
                    $"For the live file, {kept}.");
            var restricted = new StewardSettings
            {
                AllowHostShell = false,
                AllowOutboundEmail = false,
                AllowAccountCreation = false,
            };
            restricted.NormalizeRoutes();
            return restricted;
        }

        private static bool TryRead(string path, bool live, out StewardSettings? settings, out Exception? error)
        {
            settings = null;
            error = null;
            try
            {
                settings = StewardDurableFile.ReadJson<StewardSettings>(path, ensureBackup: live);
                settings.NormalizeRoutes();
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                settings = null;
                return false;
            }
        }

        // The .bak repeats the content just saved, not the version before it: ReadOrRestrict falls back
        // to it, and the previous version may be the one Klives has just restricted.
        private void Write(string path, StewardSettings settings)
        {
            string json = JsonConvert.SerializeObject(settings, Formatting.Indented);
            StewardDurableFile.WriteAllText(path, json);
            try { StewardDurableFile.WriteAllText(StewardDurableFile.BackupPath(path), json); }
            catch (Exception ex)
            {
                // The save itself is committed; ReadOrRestrict treats the older .bak as stale.
                log($"StewardSettingsStore: {Path.GetFileName(path)} was saved but its backup was not ({ex.Message}).");
            }
        }

        /// <summary>Seeds a Steward's settings from the system defaults at creation (idempotent). While those
        /// cannot be read nothing is saved: the Steward has no file yet, so it inherits them on every read.</summary>
        public StewardSettings EnsureCreated(string stewardID)
        {
            try { return Update(stewardID, _ => { }); } // inherits system defaults when no file exists yet
            catch (IOException ex)
            {
                log($"StewardSettingsStore: settings for Steward {stewardID} were not saved ({ex.Message}).");
                return Get(stewardID);
            }
        }
    }
}
