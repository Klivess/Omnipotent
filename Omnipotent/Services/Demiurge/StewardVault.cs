using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Per-Steward credential vault (design doc §3/§8). Deliberately NOT an OmniSetting and NOT
    /// HostControl's EncryptedMemoryStore: that store is DPAPI-CurrentUser scoped (ciphertext
    /// dies if the Windows account changes), single flat namespace, and Windows-only — none of
    /// which suits an unattended 24/7 server with N isolated Stewards.
    ///
    /// Design:
    ///   * AES-GCM (BCL, no new package). Authenticated encryption; tamper is detected.
    ///   * One root key held by Omnipotent, portable (a key file with restrictive ACLs, created
    ///     on first use), independent of Windows user identity — survives account changes and
    ///     works cross-platform.
    ///   * Per-Steward data key derived via HKDF-SHA256 with the stewardID as the context, so
    ///     every Steward is cryptographically isolated and rotating the root rotates all of them.
    ///   * Values never leave the host: the vault decrypts host-side only, at input-injection
    ///     time (ContainerToolAdapter's resolveSecrets delegate), the same boundary
    ///     SecretSubstituter enforces. Containers never hold plaintext at rest.
    ///   * A names-only index per Steward lets an agent enumerate what exists without ever
    ///     seeing a value — the "write/reference by name, never read back" contract.
    ///
    /// Layout: Demiurge/Vaults/&lt;stewardID&gt;.vault.json (name → ciphertext) and root.key.
    /// </summary>
    public class StewardVault
    {
        private readonly string vaultsDir;
        private readonly string rootKeyPath;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> quarantined = new(StringComparer.Ordinal);
        private byte[]? rootKey;
        private readonly object rootKeyGate = new();

        private const int NonceBytes = 12;   // AES-GCM standard nonce
        private const int TagBytes = 16;      // AES-GCM tag
        private const int RootKeyBytes = 32;  // AES-256

        private sealed class VaultEntry
        {
            public string Name { get; set; } = "";
            public string CipherB64 { get; set; } = ""; // nonce | tag | ciphertext
            /// <summary>The site whose API it may be sent to; null until it is sent for the first time.</summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public string? Site { get; set; }
        }

        private sealed class VaultFile
        {
            public List<VaultEntry> Entries { get; set; } = new();
        }

        public StewardVault(Action<string> log)
        {
            this.log = log ?? (_ => { });
            vaultsDir = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeVaultsDirectory);
            Directory.CreateDirectory(vaultsDir);
            rootKeyPath = Path.Combine(vaultsDir, "root.key");
        }

        internal StewardVault(Action<string> log, string vaultsDir)
        {
            this.log = log ?? (_ => { });
            this.vaultsDir = Path.GetFullPath(vaultsDir);
            Directory.CreateDirectory(this.vaultsDir);
            rootKeyPath = Path.Combine(this.vaultsDir, "root.key");
        }

        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        private string VaultPath(string stewardID) => Path.Combine(vaultsDir, stewardID + ".vault.json");

        // ── root key ──

        private byte[] RootKey()
        {
            if (rootKey != null) return rootKey;
            lock (rootKeyGate)
            {
                if (rootKey != null) return rootKey;
                rootKey = AtomicSecretRootKey.LoadOrCreate(rootKeyPath, RootKeyBytes,
                    HasEncryptedSecretsOnDisk, RestrictKeyFilePermissions, log, "StewardVault");
                return rootKey;
            }
        }

        private bool HasEncryptedSecretsOnDisk()
        {
            // A .bak counts only where it stands in for a missing vault (see MissingLocked).
            foreach (string path in Directory.EnumerateFiles(vaultsDir, "*.vault.json", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(vaultsDir, "*.vault.json.bak", SearchOption.TopDirectoryOnly)
                    .Where(backup => !File.Exists(backup[..^".bak".Length]))))
            {
                var file = JsonConvert.DeserializeObject<VaultFile>(File.ReadAllText(path))
                    ?? new VaultFile();
                if (file.Entries.Any(e => !string.IsNullOrWhiteSpace(e.CipherB64))) return true;
            }
            return false;
        }

        /// <summary>HKDF-SHA256(rootKey, info = "projectvault:" + stewardID) → a 32-byte per-Steward key.</summary>
        private byte[] DeriveStewardKey(string stewardID)
        {
            return HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                ikm: RootKey(),
                outputLength: 32,
                salt: null,
                info: Encoding.UTF8.GetBytes("projectvault:" + stewardID));
        }

        private static void RestrictKeyFilePermissions(string path)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var info = new FileInfo(path);
                    var sec = info.GetAccessControl();
                    sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    var current = System.Security.Principal.WindowsIdentity.GetCurrent().User;
                    if (current != null)
                        sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                            current,
                            System.Security.AccessControl.FileSystemRights.FullControl,
                            System.Security.AccessControl.AccessControlType.Allow));
                    info.SetAccessControl(sec);
                }
                else
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch { /* best-effort hardening; the key file still lives under the app's private data dir */ }
        }

        // ── crypto ──

        private string Encrypt(string stewardID, string plaintext)
        {
            byte[] key = DeriveStewardKey(stewardID);
            byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            byte[] plain = Encoding.UTF8.GetBytes(plaintext);
            byte[] cipher = new byte[plain.Length];
            byte[] tag = new byte[TagBytes];
            using (var gcm = new AesGcm(key, TagBytes))
                gcm.Encrypt(nonce, plain, cipher, tag);
            CryptographicOperations.ZeroMemory(key);

            byte[] blob = new byte[NonceBytes + TagBytes + cipher.Length];
            Buffer.BlockCopy(nonce, 0, blob, 0, NonceBytes);
            Buffer.BlockCopy(tag, 0, blob, NonceBytes, TagBytes);
            Buffer.BlockCopy(cipher, 0, blob, NonceBytes + TagBytes, cipher.Length);
            return Convert.ToBase64String(blob);
        }

        private string? Decrypt(string stewardID, string cipherB64)
        {
            try
            {
                byte[] blob = Convert.FromBase64String(cipherB64);
                if (blob.Length < NonceBytes + TagBytes) return null;
                byte[] nonce = blob[..NonceBytes];
                byte[] tag = blob[NonceBytes..(NonceBytes + TagBytes)];
                byte[] cipher = blob[(NonceBytes + TagBytes)..];
                byte[] plain = new byte[cipher.Length];
                byte[] key = DeriveStewardKey(stewardID);
                using (var gcm = new AesGcm(key, TagBytes))
                    gcm.Decrypt(nonce, cipher, tag, plain);
                CryptographicOperations.ZeroMemory(key);
                return Encoding.UTF8.GetString(plain);
            }
            catch { return null; } // authentication failure or corrupt entry
        }

        // ── public API (mirrors EncryptedMemoryStore's contract, Steward-scoped) ──

        /// <param name="site">The site its API calls go to. Without one it belongs to the first it is sent to.</param>
        public void Save(string stewardID, string name, string value, string? site = null)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Vault entry name is required.", nameof(name));
            lock (LockFor(stewardID))
            {
                var file = LoadLocked(stewardID, forWrite: true);
                file.Entries.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
                file.Entries.Add(new VaultEntry { Name = name, CipherB64 = Encrypt(stewardID, value ?? ""), Site = site });
                SaveLocked(stewardID, file);
            }
        }

        /// <summary>Decrypts a secret. ONLY called host-side at input-injection time; never returned to a model.</summary>
        public string? GetDecrypted(string stewardID, string name)
        {
            lock (LockFor(stewardID))
            {
                var file = LoadLocked(stewardID);
                var entry = file.Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
                return entry == null ? null : Decrypt(stewardID, entry.CipherB64);
            }
        }

        /// <summary>The site a secret belongs to, or null.</summary>
        public string? SiteOf(string stewardID, string name)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))?.Site;
        }

        /// <summary>Ties a secret that belongs to no site yet to this one. Returns the site it belongs to now, which is
        /// another when a call at the same moment was first.</summary>
        public string? Bind(string stewardID, string name, string site)
        {
            lock (LockFor(stewardID))
            {
                var entry = LoadLocked(stewardID).Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
                if (entry == null || !string.IsNullOrEmpty(entry.Site)) return entry?.Site;
                var file = LoadLocked(stewardID, forWrite: true);
                file.Entries.First(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)).Site = site;
                SaveLocked(stewardID, file);
                return site;
            }
        }

        /// <summary>What there is, with the site each belongs to.</summary>
        public List<(string Name, string? Site)> List(string stewardID)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Entries.Select(e => (e.Name, e.Site)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public List<string> ListNames(string stewardID)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Entries.Select(e => e.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool Exists(string stewardID, string name)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Entries.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        public bool Delete(string stewardID, string name)
        {
            lock (LockFor(stewardID))
            {
                var file = LoadLocked(stewardID, forWrite: true);
                int removed = file.Entries.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
                if (removed > 0) SaveLocked(stewardID, file);
                return removed > 0;
            }
        }

        /// <summary>
        /// Resolves {Name} tokens in text to their plaintext values for this Steward — the
        /// container tool adapter's secret-substitution delegate. Unknown tokens are left intact
        /// so ordinary braces survive.
        /// </summary>
        public string ResolveSecrets(string stewardID, string input)
        {
            if (string.IsNullOrEmpty(input) || !input.Contains('{')) return input ?? "";
            return System.Text.RegularExpressions.Regex.Replace(input, @"\{([A-Za-z0-9_\-\.]+)\}", m =>
            {
                var value = GetDecrypted(stewardID, m.Groups[1].Value);
                return value ?? m.Value;
            });
        }

        /// <summary>
        /// Reads a Steward's vault. A vault that exists but cannot be read is never taken for an empty
        /// one when it is about to be written: the save would replace every other secret with just the
        /// new one. Transient IO errors (an antivirus or backup lock) are retried; a torn or unparseable
        /// file falls back to the .bak kept by the previous save, after the bad copy is set aside. With
        /// neither readable, reads see no secrets and writes are refused until the file is repaired.
        /// A missing vault beside a .bak is an interrupted File.Replace, not an empty vault.
        /// </summary>
        private VaultFile LoadLocked(string stewardID, bool forWrite = false)
        {
            string path = VaultPath(stewardID);
            if (!File.Exists(path)) return MissingLocked(stewardID, forWrite);
            string failure;
            try
            {
                var loaded = TryParse(ReadWithRetry(path));
                if (loaded != null) return loaded;
                failure = "the file is empty or not a vault";
            }
            catch (FileNotFoundException) { return MissingLocked(stewardID, forWrite); }
            catch (IOException ex) { return Unreadable(stewardID, $"it could not be read ({ex.Message})", forWrite); }
            catch (UnauthorizedAccessException ex) { return Unreadable(stewardID, $"it could not be read ({ex.Message})", forWrite); }
            catch (JsonException ex) { failure = $"it is corrupt ({ex.Message})"; }

            // Corrupt, not locked: keep the bad bytes aside and recover from the previous save.
            string quarantine = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
            try
            {
                // Once per version of the bad file, not once per read.
                if (quarantined.TryAdd(path + "|" + File.GetLastWriteTimeUtc(path).Ticks, 0) && !File.Exists(quarantine))
                    File.Copy(path, quarantine);
            }
            catch { }
            try
            {
                string backup = path + ".bak";
                var restored = File.Exists(backup) ? TryParse(ReadWithRetry(backup)) : null;
                if (restored != null)
                {
                    log($"StewardVault: vault for {stewardID} is unreadable — {failure}; using the previous save (.bak). The bad copy is at {Path.GetFileName(quarantine)}.");
                    return restored;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            return Unreadable(stewardID, failure + "; no readable backup", forWrite);
        }

        private VaultFile MissingLocked(string stewardID, bool forWrite)
        {
            string backup = VaultPath(stewardID) + ".bak";
            if (!File.Exists(backup)) return new VaultFile();
            string why = "it is empty or not a vault";
            try
            {
                var restored = TryParse(ReadWithRetry(backup));
                if (restored != null)
                {
                    if (quarantined.TryAdd(backup + "|" + File.GetLastWriteTimeUtc(backup).Ticks, 0))
                        log($"StewardVault: vault for {stewardID} is missing; using the previous save (.bak).");
                    return restored;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { why = ex.Message; }
            return Unreadable(stewardID, $"the file is missing and its backup could not be read ({why})", forWrite);
        }

        private VaultFile Unreadable(string stewardID, string why, bool forWrite)
        {
            log($"StewardVault: vault for {stewardID} is unreadable — {why}.");
            if (forWrite)
                throw new InvalidOperationException(
                    "The Steward vault could not be read, so it was not changed (saving now would erase the other stored secrets). Try again shortly; if it persists, Klives must repair the vault file.");
            return new VaultFile();
        }

        private static VaultFile? TryParse(string json) =>
            string.IsNullOrWhiteSpace(json) ? null : JsonConvert.DeserializeObject<VaultFile>(json);

        private static string ReadWithRetry(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { return File.ReadAllText(path); }
                catch (IOException) when (attempt < 4 && File.Exists(path)) { Thread.Sleep(100 * attempt); }
            }
        }

        private void SaveLocked(string stewardID, VaultFile file)
        {
            string path = VaultPath(stewardID);
            string tmp = path + ".tmp";
            // Flushed to disk before the swap, and the previous file kept as .bak, so a crash can leave
            // neither a torn vault nor no way back to the last good one.
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(JsonConvert.SerializeObject(file, Formatting.Indented));
                writer.Flush();
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
    }
}
