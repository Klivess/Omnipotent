using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.CS2ArbitrageBot.Steam
{
    /// <summary>Signs Steam's mobile confirmation requests. Whoever holds one can have a request signed, not read what signs it.</summary>
    internal interface IConfirmationSigner
    {
        /// <summary>Which secret is kept: another value after every change, null while there is none.</summary>
        string? KeptSecret { get; }

        /// <summary>Steam's signature for a confirmation request at this Steam time (<see cref="SteamTradeDesk.ConfirmationTag"/>, the only kind there is).</summary>
        /// <exception cref="SecretUnusableException">There is no secret, it can't be opened, or this caller may not use it.</exception>
        string Sign(long steamTime);
    }

    /// <summary>Why the identity secret couldn't be used. <see cref="Definite"/>: trying again changes nothing.</summary>
    internal sealed class SecretUnusableException(string message, bool definite, Exception? inner = null) : Exception(message, inner)
    {
        public bool Definite { get; } = definite;
    }

    /// <summary>
    /// Keeps the Steam authenticator's identity secret, with which trades are confirmed. Klives (30 Dec 2026): "make sure
    /// the identity secret is VERY PROTECTED."
    /// <para>
    /// It is not an OmniSetting on purpose: every service and every agent script can read those. Nothing here returns the
    /// secret; the only thing it does is sign a confirmation request for about now. It is sealed with AES-GCM in the bot's
    /// data folder; the key is a file in the Windows profile of the account the server runs under, itself encrypted for
    /// that account, so neither a copy of the data folder nor a backup of it can be opened. Each secret gets a new key and
    /// removing it destroys the key, which also ends every old copy of the sealed file. It is opened only for the moment
    /// of a signature.
    /// </para>
    /// <para>
    /// What this can't stop is someone, or an agent set on it, with full control of the server: whatever the bot can open
    /// by itself, they can. That is why every change and every confirmed trade is also told to Klives on Discord.
    /// </para>
    /// </summary>
    internal sealed class SteamIdentityVault : IConfirmationSigner
    {
        internal const string SealedFileName = "steam-identity.sealed";
        private const string KeySuffix = ".steamkey";
        internal const int SecretBytes = 20;
        private const int KeyBytes = 32, IdBytes = 16, NonceBytes = 12, TagBytes = 16;
        private static readonly byte[] Header = Encoding.ASCII.GetBytes("OMNISTEAM1");
        private static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("Omnipotent.CS2.SteamIdentity.v1");
        private static readonly int SealedLength = Header.Length + IdBytes + NonceBytes + TagBytes + SecretBytes;
        /// <summary>A signature is good at its own time only, so none is made to be kept for later.</summary>
        private static readonly TimeSpan SignsWithin = TimeSpan.FromDays(1);

        private readonly string sealedPath;
        /// <summary>Empty when Windows gives this account no private folder; then nothing can be kept.</summary>
        private readonly string keyDirectory;
        private readonly object gate = new();
        private string? kept;

        /// <param name="dataDirectory">Where the sealed secret goes.</param>
        /// <param name="keyDirectory">Where its key goes; by default a private folder in the Windows profile, away from the data and its backups.</param>
        public SteamIdentityVault(string dataDirectory, string? keyDirectory = null)
        {
            sealedPath = Path.Combine(Path.GetFullPath(dataDirectory), SealedFileName);
            this.keyDirectory = keyDirectory != null ? Path.GetFullPath(keyDirectory)
                : DefaultKeyDirectory(Path.GetFullPath(dataDirectory), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            kept = ReadKeptId();
            // What a crash in the middle of a change left behind: an unfinished file, or a key that would still open an old copy.
            lock (gate) DeleteLeftovers();
        }

        /// <summary>Its own folder for each data folder: another copy of the server under the same account must not delete this one's key.</summary>
        internal static string DefaultKeyDirectory(string dataDirectory, string? localData) => string.IsNullOrWhiteSpace(localData) ? "" :
            Path.Combine(localData, "Omnipotent", "Security", "SteamIdentity", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.TrimEnd('\\', '/').ToUpperInvariant())))[..16]);

        public string? KeptSecret { get { lock (gate) return kept; } }

        public string Sign(long steamTime)
        {
            if (Math.Abs((double)steamTime - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) > SignsWithin.TotalSeconds)
                throw new SecretUnusableException("the time to sign for isn't now; check the server's clock", false);
            byte[] secret = Open();
            try { return SteamTradeDesk.Sign(secret, steamTime, SteamTradeDesk.ConfirmationTag); }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }

        /// <summary>Keeps this secret in place of any other. When it throws, whatever was there before still is.</summary>
        public void Store(ReadOnlySpan<byte> secret)
        {
            RefuseAgents();
            if (secret.Length != SecretBytes) throw new ArgumentException("An identity secret is 20 bytes long.", nameof(secret));
            if (keyDirectory.Length == 0) throw new InvalidOperationException("Windows gives the server's account no private folder, so there is nowhere safe for the key.");
            lock (gate)
            {
                byte[] id = RandomNumberGenerator.GetBytes(IdBytes), key = RandomNumberGenerator.GetBytes(KeyBytes);
                string name = Convert.ToHexString(id), keyPath = KeyPath(name), newPath = sealedPath + "." + name + ".tmp";
                bool done = false;
                try
                {
                    OmniSettingsProtector.HardenDirectory(keyDirectory);
                    WritePrivate(keyPath, ProtectedData.Protect(key, KeyEntropy, DataProtectionScope.CurrentUser));
                    Directory.CreateDirectory(Path.GetDirectoryName(sealedPath)!);
                    WritePrivate(newPath, Seal(secret, id, key));
                    // Read back before anything is replaced: a secret that can't be opened again is worse than an error now.
                    byte[] check = OpenFile(newPath);
                    bool same = CryptographicOperations.FixedTimeEquals(check, secret);
                    CryptographicOperations.ZeroMemory(check);
                    if (!same) throw new CryptographicException("The sealed secret did not open again.");
                    File.Move(newPath, sealedPath, overwrite: true);
                    done = true;
                    kept = name;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                    if (!done) { Deleted(newPath); Deleted(keyPath); }
                }
                DeleteLeftovers();
            }
        }

        /// <summary>
        /// Destroys the secret and its key. Every file is tried, whatever happens to the others.
        /// </summary>
        /// <returns>Whether there was anything, and what couldn't be deleted (null when all of it is gone).</returns>
        public (bool Had, string? Left) Remove()
        {
            RefuseAgents();
            lock (gate)
            {
                // The keys first: without its key the sealed file is worth nothing.
                string[] keys = KeyFiles(), files = [.. keys, .. SealedFiles()];
                var left = files.Where(file => !Deleted(file)).ToList();
                kept = ReadKeptId();
                return (files.Length > 0, left.Count == 0 ? null
                    : left.Any(keys.Contains) ? "a key is still there, so the secret may still open" : "its key is gone, so nothing opens it any more, but the sealed file is still there");
            }
        }

        private byte[] Open()
        {
            RefuseAgents();
            lock (gate)
            {
                if (!File.Exists(sealedPath)) { kept = null; throw new SecretUnusableException("no Steam identity secret has been entered", true); }
                try { return OpenFile(sealedPath); }
                catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
                {
                    // A busy disk passes; a key that is gone or belongs to another Windows account doesn't.
                    bool definite = ex is CryptographicException or FileNotFoundException or DirectoryNotFoundException;
                    throw new SecretUnusableException("the saved identity secret can't be opened on this server" + (definite ? "; enter it again" : ""), definite, ex);
                }
            }
        }

        private static byte[] Seal(ReadOnlySpan<byte> secret, byte[] id, byte[] key)
        {
            byte[] file = new byte[SealedLength];
            Header.CopyTo(file, 0);
            id.CopyTo(file, Header.Length);
            int at = Header.Length + IdBytes;
            RandomNumberGenerator.Fill(file.AsSpan(at, NonceBytes));
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(file.AsSpan(at, NonceBytes), secret, file.AsSpan(at + NonceBytes + TagBytes), file.AsSpan(at + NonceBytes, TagBytes), file.AsSpan(0, at));
            return file;
        }

        private byte[] OpenFile(string path)
        {
            byte[] file = File.ReadAllBytes(path);
            if (IdOf(file) is not { } name) throw new CryptographicException("The sealed secret is damaged.");
            byte[] key = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath(name)), KeyEntropy, DataProtectionScope.CurrentUser);
            byte[] secret = new byte[SecretBytes];
            try
            {
                int at = Header.Length + IdBytes;
                using var aes = new AesGcm(key, TagBytes);
                aes.Decrypt(file.AsSpan(at, NonceBytes), file.AsSpan(at + NonceBytes + TagBytes), file.AsSpan(at + NonceBytes, TagBytes), secret, file.AsSpan(0, at));
                return secret;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        private static string? IdOf(byte[] file) =>
            file.Length == SealedLength && file.AsSpan(0, Header.Length).SequenceEqual(Header) ? Convert.ToHexString(file, Header.Length, IdBytes) : null;

        private const string Damaged = "damaged", Unread = "unread";

        /// <summary>A file that is there but damaged still counts as a secret that is kept: Klives has to hear that it is broken.</summary>
        private string? ReadKeptId()
        {
            if (!File.Exists(sealedPath)) return null;
            try { return IdOf(File.ReadAllBytes(sealedPath)) ?? Damaged; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Unread; }
        }

        private string KeyPath(string name) => Path.Combine(keyDirectory, name + KeySuffix);

        private string[] KeyFiles() => keyDirectory.Length > 0 && Directory.Exists(keyDirectory) ? Directory.GetFiles(keyDirectory, "*" + KeySuffix) : [];

        /// <summary>The sealed secret, and unfinished ones.</summary>
        private string[] SealedFiles() => Path.GetDirectoryName(sealedPath) is { } folder && Directory.Exists(folder) ? Directory.GetFiles(folder, SealedFileName + "*") : [];

        /// <summary>
        /// Deletes unfinished files and every key but the kept secret's. What can't be deleted now is tried again at the next
        /// change and the next start. While it can't be told which secret is kept, no key is touched.
        /// </summary>
        private void DeleteLeftovers()
        {
            try
            {
                foreach (string file in SealedFiles()) if (file != sealedPath) Deleted(file);
                if (kept is Damaged or Unread) return;
                string? current = kept == null ? null : KeyPath(kept);
                foreach (string key in KeyFiles()) if (key != current) Deleted(key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void WritePrivate(string path, byte[] content)
        {
            OmniSettingsProtector.ValidatePath(path);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            OmniSettingsProtector.HardenFile(path);
        }

        private static bool Deleted(string path)
        {
            try { File.Delete(path); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        // ───────────────────────────── Agents ─────────────────────────────

        private static void RefuseAgents()
        {
            if (AgentCode.Running) throw new SecretUnusableException(Refusal, false);
        }

        internal const string Refusal = "the Steam identity secret is Klives's own: no agent may read, use, replace or remove it";

        // Names of types and fields are matched as they are written, so that a variable called agentCode is nobody's business.
        private static readonly Regex Named = new(
            @"(?i:steam[ _\-./]{0,2}identity|(?<![a-z])identity[ _\-./]{0,2}(?:vault|secret)|\.steamkey\b)|\bIConfirmationSigner\b|\b[sS]aleSender\b|\bSteamTradeDesk\b|\bAgentCode\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// Why a script or command an agent wrote isn't run: it names the secret, where it is kept, or what confirms trades
        /// with it. Null when it does none of that. It says which words, so that work that has nothing to do with it can go on.
        /// </summary>
        internal static string? RefusalFor(string? text) =>
            !string.IsNullOrEmpty(text) && Named.Match(text) is { Success: true } named ? $"{Refusal} (this names it: \"{named.Value}\")" : null;

        /// <summary>The same for a shell command, which can also carry the words as base64 (PowerShell's -EncodedCommand).</summary>
        internal static string? RefusalForCommand(string? text)
        {
            if (RefusalFor(text) is { } plain) return plain;
            foreach (Match token in Encoded.Matches(text ?? "").Take(32))
            {
                byte[] bytes = new byte[token.Length];
                if (!Convert.TryFromBase64String(token.Value.PadRight((token.Length + 3) / 4 * 4, '='), bytes, out int count)) continue;
                if ((RefusalFor(Encoding.Unicode.GetString(bytes, 0, count)) ?? RefusalFor(Encoding.UTF8.GetString(bytes, 0, count))) is { } hidden) return hidden;
            }
            return null;
        }

        private static readonly Regex Encoded = new(@"[A-Za-z0-9+/]{16,}={0,2}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }
}
