using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;

namespace Omnipotent.Services.KliveAPI
{
    /// <summary>
    /// The one owner of KliveAPI's PFX files and of the password that protects them. The password is random,
    /// made on first use and kept DPAPI-protected for this machine, so a copy of the certificate folder no
    /// longer opens with a password published in the repository.
    ///
    /// A PFX an older build wrote (KliveAPI.pfx) stays as it is, so that build still starts after a rollback;
    /// the copy under the generated password goes beside it (KliveAPI.machine.pfx). Callers name only the
    /// first path. When both files open, the certificate that expires later is the one used.
    /// </summary>
    internal sealed class PfxStore
    {
        // The password every PFX had before it was generated per machine. It is in the public source, so it
        // only opens such an older file; nothing is written under it.
        private const string LegacyPassword = "klives";
        private static readonly byte[] PasswordEntropy = Encoding.UTF8.GetBytes("KliveAPI PFX password");

        private readonly string passwordPath;
        private readonly Action<string> log;
        private readonly Action<Exception?, string> logError;
        private readonly object gate = new();
        private string? cachedPassword;

        internal PfxStore(string directory, Action<string> log, Action<Exception?, string> logError)
        {
            passwordPath = Path.Combine(directory, "KliveAPI.pfx.key");
            this.log = log;
            this.logError = logError;
        }

        /// <summary>Where the copy under the generated password is kept: KliveAPI.pfx → KliveAPI.machine.pfx.</summary>
        internal static string MachinePath(string pfxPath) => Path.ChangeExtension(pfxPath, ".machine.pfx");

        internal static bool Exists(string pfxPath) => File.Exists(pfxPath) || File.Exists(MachinePath(pfxPath));

        /// <summary>The generated password. Throws when it is stored but cannot be read; it is never replaced here.</summary>
        internal string GetPassword()
        {
            lock (gate)
            {
                if (cachedPassword != null) return cachedPassword;
                if (File.Exists(passwordPath))
                {
                    byte[] stored = ProtectedData.Unprotect(File.ReadAllBytes(passwordPath), PasswordEntropy, DataProtectionScope.LocalMachine);
                    return cachedPassword = Encoding.UTF8.GetString(stored);
                }
                string fresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                WriteDurably(passwordPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(fresh), PasswordEntropy, DataProtectionScope.LocalMachine));
                return cachedPassword = fresh;
            }
        }

        /// <summary>
        /// The certificate's expiry in UTC, or null when no file opens. <paramref name="fault"/> is set when
        /// the answer may be wrong because a file or the password could not be read right now (locked, no
        /// access): that is not the same as having no certificate.
        /// </summary>
        internal DateTime? NotAfterUtc(string pfxPath, out Exception? fault)
        {
            lock (gate) return Find(pfxPath, out fault)?.NotAfterUtc;
        }

        /// <summary>
        /// Opens the PFX, first writing the copy under the generated password when only the old password opens
        /// it. That copy is best effort: when it fails the old file is used, so a full disk or a locked file
        /// never keeps the API from starting. Throws when nothing opens.
        /// </summary>
        internal X509Certificate2 Open(string pfxPath, X509KeyStorageFlags flags)
            => TryOpen(pfxPath, flags, out Exception? fault)
                ?? throw new CryptographicException($"{Path.GetFileName(pfxPath)} is missing, or opens with neither the generated password nor the old one.", fault);

        /// <summary>As <see cref="Open"/>, but null when nothing opens; <paramref name="fault"/> is as for <see cref="NotAfterUtc"/>.</summary>
        internal X509Certificate2? TryOpen(string pfxPath, X509KeyStorageFlags flags, out Exception? fault)
        {
            lock (gate)
            {
                Found? found = Find(pfxPath, out fault);
                if (found == null) return null;
                if (found.Password == LegacyPassword && fault == null)
                {
                    try
                    {
                        found = CopyUnderGeneratedPassword(pfxPath, found);
                    }
                    catch (Exception ex)
                    {
                        logError(ex, $"{Path.GetFileName(pfxPath)} could not be copied under the generated password; it is used under the old one for now.");
                    }
                }
                return new X509Certificate2(found.Pfx, found.Password, flags);
            }
        }

        /// <summary>Saves a newly issued certificate, built with the generated password. The previous one is kept as .bak.</summary>
        internal void Save(string pfxPath, Func<string, byte[]> build)
        {
            lock (gate)
            {
                WriteDurably(MachinePath(pfxPath), build(GetPassword()), keepPrevious: true);
            }
        }

        /// <summary>
        /// Clears the way when the stored password is lost: DPAPI data cannot be read after a Windows reinstall
        /// or on another machine, and every start would fail on it for good. The key file is renamed, and so is
        /// each PFX that only opened with it; an original under the old password stays and is used again.
        /// Nothing is deleted. A file that is only locked right now is left for a later start.
        /// </summary>
        internal async Task SetAsideUnusableFilesAsync(string pfxPath, TimeSpan retryDelay, CancellationToken stopping = default)
        {
            if (cachedPassword != null) return;
            Exception? keyFault = null;
            if (File.Exists(passwordPath))
            {
                // Read three times, so a passing DPAPI fault does not cost a working certificate.
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        GetPassword();
                        return;
                    }
                    catch (CryptographicException ex) { keyFault = ex; }
                    catch (Exception ex)
                    {
                        logError(ex, "The stored PFX password could not be read; trying again at the next start.");
                        return;
                    }
                    if (attempt >= 3) break;
                    await Task.Delay(retryDelay, stopping);
                }
            }

            string suffix = ".unusable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            foreach (string file in new[] { MachinePath(pfxPath), pfxPath })
            {
                if (!File.Exists(file)) continue;
                byte[] pfx;
                try { pfx = File.ReadAllBytes(file); }
                catch (Exception ex)
                {
                    logError(ex, $"{Path.GetFileName(file)} could not be read; trying again at the next start.");
                    return;
                }
                if (ExpiryWith(pfx, LegacyPassword) != null) continue;
                File.Move(file, file + suffix);
                logError(null, $"{Path.GetFileName(file)} cannot be opened because its password is lost (key file missing, or from another Windows installation). " +
                    $"It was renamed to {Path.GetFileName(file)}{suffix}.");
            }
            if (keyFault != null)
            {
                File.Move(passwordPath, passwordPath + suffix);
                logError(keyFault, $"{Path.GetFileName(passwordPath)} cannot be decrypted on this machine. It was renamed to {Path.GetFileName(passwordPath)}{suffix} and a new password will be generated.");
            }
        }

        private sealed record Found(string File, byte[] Pfx, string Password, DateTime NotAfterUtc);

        private Found? Find(string pfxPath, out Exception? fault)
        {
            fault = null;
            if (!Exists(pfxPath)) return null;
            string machinePath = MachinePath(pfxPath);
            string? password = null;
            try { password = GetPassword(); }
            catch (Exception ex)
            {
                fault = ex;
                logError(ex, "The generated PFX password is unavailable; trying the old one.");
            }

            Found? best = null;
            foreach (string file in new[] { machinePath, pfxPath })
            {
                if (!File.Exists(file)) continue;
                byte[] pfx;
                try { pfx = File.ReadAllBytes(file); }
                catch (Exception ex)
                {
                    fault ??= ex;
                    continue;
                }
                foreach (string? candidate in new[] { password, LegacyPassword })
                {
                    if (candidate == null || ExpiryWith(pfx, candidate) is not DateTime notAfter) continue;
                    if (best == null || notAfter > best.NotAfterUtc) best = new Found(file, pfx, candidate, notAfter);
                    break;
                }
            }
            // An original that is locked right now does not matter while the machine copy opens.
            if (best?.File == machinePath) fault = null;
            return best;
        }

        private static DateTime? ExpiryWith(byte[] pfx, string password)
        {
            if (pfx.Length == 0) return null;
            foreach (var flags in new[] { X509KeyStorageFlags.EphemeralKeySet, X509KeyStorageFlags.UserKeySet })
            {
                try
                {
                    using var certificate = new X509Certificate2(pfx, password, flags);
                    return certificate.NotAfter.ToUniversalTime();
                }
                catch (CryptographicException) { }
            }
            return null;
        }

        private Found CopyUnderGeneratedPassword(string pfxPath, Found original)
        {
            string password = GetPassword();
            string machinePath = MachinePath(pfxPath);
            var certificates = new X509Certificate2Collection();
            certificates.Import(original.Pfx, original.Password, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
            byte[] pfx;
            try
            {
                pfx = certificates.Export(X509ContentType.Pfx, password)
                    ?? throw new CryptographicException("The PFX could not be exported.");
            }
            finally
            {
                foreach (X509Certificate2 certificate in certificates) certificate.Dispose();
            }
            if (ExpiryWith(pfx, password) == null) throw new CryptographicException("The exported PFX does not open.");
            WriteDurably(machinePath, pfx, keepPrevious: true);
            log($"Copied {Path.GetFileName(pfxPath)} to {Path.GetFileName(machinePath)} under this machine's generated password. " +
                $"{Path.GetFileName(pfxPath)} is kept unchanged for a rollback to an older build.");

            // The original still opens with a public password, so at least keep other accounts out of it.
            try { RestrictAccess(pfxPath); }
            catch (Exception ex) { logError(ex, $"Access to {Path.GetFileName(pfxPath)} could not be restricted."); }
            return original with { File = machinePath, Pfx = pfx, Password = password };
        }

        private static void RestrictAccess(string path)
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            using WindowsIdentity self = WindowsIdentity.GetCurrent();
            foreach (SecurityIdentifier? account in new[]
            {
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                self.User
            })
            {
                if (account != null) security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, AccessControlType.Allow));
            }
            new FileInfo(path).SetAccessControl(security);
        }

        /// <summary>Writes a temp file beside <paramref name="path"/>, flushes it to disk, then swaps it in.</summary>
        private static void WriteDurably(string path, byte[] bytes, bool keepPrevious = false)
        {
            string temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (keepPrevious && File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path, overwrite: true);
        }
    }
}
