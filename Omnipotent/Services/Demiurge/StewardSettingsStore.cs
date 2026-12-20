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
        public StewardSettings GetSystemDefaults()
        {
            CacheDeps.NoteRead(SystemCacheKey);
            lock (systemLock)
            {
                if (File.Exists(systemDefaultsPath))
                {
                    var s = ReadOrRestrict(systemDefaultsPath, "system default settings");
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

        public StewardSettings Get(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            lock (LockFor(stewardID))
            {
                string path = PathFor(stewardID);
                if (File.Exists(path))
                {
                    var s = ReadOrRestrict(path, $"settings for Steward {stewardID}");
                    s.StewardID = stewardID;
                    return s;
                }
            }
            // No per-Steward file yet — inherit the system defaults (stamped with this Steward's ID).
            var seeded = GetSystemDefaults();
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
        /// Reads a settings file that exists. When it cannot be read, the last good copy (.bak) is
        /// used; when that fails too, the defaults are returned with host shell, outbound mail and
        /// account creation switched off. Falling back to the permissive defaults would silently
        /// hand back everything Klives had restricted.
        /// </summary>
        private StewardSettings ReadOrRestrict(string path, string what)
        {
            if (TryRead(path, out var settings, out string? error)) return settings!;
            string? copy = StewardDurableFile.PreserveUnreadable(path, log, "StewardSettingsStore");
            string backup = path + ".bak";
            if (TryRead(backup, out settings, out _))
            {
                if (copy != null)
                    log($"StewardSettingsStore: {what} could not be read ({error}); using the last good copy {Path.GetFileName(backup)}. " +
                        $"The unreadable file was kept as {copy}.");
                return settings!;
            }
            if (copy != null)
                log($"StewardSettingsStore: {what} could not be read ({error}) and no good backup exists. Host shell, outbound " +
                    $"email and account creation are off until Klives saves these settings again; blocked sites could not be recovered. " +
                    $"The unreadable file was kept as {copy}.");
            var restricted = new StewardSettings
            {
                AllowHostShell = false,
                AllowOutboundEmail = false,
                AllowAccountCreation = false,
            };
            restricted.NormalizeRoutes();
            return restricted;
        }

        private static bool TryRead(string path, out StewardSettings? settings, out string? error)
        {
            settings = null;
            error = null;
            try
            {
                if (!File.Exists(path)) { error = "missing"; return false; }
                settings = JsonConvert.DeserializeObject<StewardSettings>(File.ReadAllText(path));
                if (settings == null) { error = "empty document"; return false; }
                settings.NormalizeRoutes();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                settings = null;
                return false;
            }
        }

        // The .bak is the last good copy ReadOrRestrict falls back to, so an unreadable current
        // file is never rotated into it.
        private static void Write(string path, StewardSettings settings) =>
            StewardDurableFile.WriteAllText(path, JsonConvert.SerializeObject(settings, Formatting.Indented),
                keepBackup: TryRead(path, out _, out _));

        /// <summary>Seeds a Steward's settings from the system defaults at creation (idempotent).</summary>
        public StewardSettings EnsureCreated(string stewardID)
        {
            var s = Get(stewardID); // inherits system defaults when no file exists yet
            Save(s);
            return s;
        }
    }
}
