using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.AccountRegistry
{
    /// <summary>
    /// The single GLOBAL registry of accounts agents create on external services, shared by
    /// KliveAgent and every Steward so nobody re-creates a duplicate. One JSON index behind one
    /// lock, atomic tmp+move writes (same shape as StewardStore/StewardObservableStore).
    ///
    /// Secrets at rest use AES-256-GCM with a portable root key + per-account HKDF derivation —
    /// the exact scheme StewardVault uses (authenticated, tamper-detected, survives Windows
    /// account changes, cross-platform), but with its OWN root key so this standalone service
    /// never depends on the Demiurge subsystem's key file. Plaintext is only ever produced
    /// host-side at input-injection time (<see cref="ResolveAccountPlaceholders"/>) or the
    /// Klives-only reveal route — never returned to a model.
    ///
    /// Layout: SavedData/AccountRegistry/accounts.json and root.key
    /// </summary>
    public class AccountRegistryStore
    {
        public const int MaxDescriptionLength = 300;
        public const int MaxNotesLength = 2000;

        private const int NonceBytes = 12;   // AES-GCM standard nonce
        private const int TagBytes = 16;     // AES-GCM tag
        private const int RootKeyBytes = 32; // AES-256

        private readonly Action<string> log;
        private readonly string indexPath;
        private readonly string rootKeyPath;
        private readonly object gate = new();
        private byte[]? rootKey;
        private readonly object rootKeyGate = new();
        private readonly string cacheKey;
        private string? lastLoadFailure;

        // {account:<service>/<field>} or {account:<service>/<username>/<field>}. The ':' and '/'
        // are absent from the vault/EncryptedMemory {name} regex, so the two can never collide.
        private static readonly Regex PlaceholderRegex =
            new(@"\{account:([^{}]+)\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public AccountRegistryStore(Action<string> log)
        {
            this.log = log ?? (_ => { });
            string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.AccountRegistryDirectory);
            Directory.CreateDirectory(dir);
            indexPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.AccountRegistryIndexFile);
            rootKeyPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.AccountRegistryRootKeyFile);
            cacheKey = CacheKeyFor(indexPath);
        }

        internal AccountRegistryStore(Action<string> log, string indexPath, string rootKeyPath)
        {
            this.log = log ?? (_ => { });
            this.indexPath = Path.GetFullPath(indexPath);
            this.rootKeyPath = Path.GetFullPath(rootKeyPath);
            Directory.CreateDirectory(Path.GetDirectoryName(this.indexPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(this.rootKeyPath)!);
            cacheKey = CacheKeyFor(this.indexPath);
        }

        // Response-cache dependency for everything read from this index (see CacheDeps).
        private static string CacheKeyFor(string path) => "accountregistry:" + Path.GetFullPath(path).ToLowerInvariant();

        // ── service normalization / dedup key ──

        /// <summary>
        /// Normalizes a service name into the dedup key: URL → host, strip leading "www.",
        /// lowercase, trim. "https://www.GitHub.com/login" → "github.com"; "GitHub" → "github".
        /// </summary>
        public static string NormalizeService(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            // Pull the host out of anything URL-shaped (with or without scheme).
            if (s.Contains("://") && Uri.TryCreate(s, UriKind.Absolute, out var abs))
                s = abs.Host;
            else if (Uri.TryCreate("https://" + s, UriKind.Absolute, out var rel) && s.Contains('.') && (s.Contains('/') || s.Contains('.')))
                s = rel.Host;
            s = s.Trim().ToLowerInvariant();
            if (s.StartsWith("www.")) s = s[4..];
            return s.TrimEnd('/');
        }

        // ── secret generation ──

        /// <summary>
        /// The sentinel an agent writes instead of authoring a credential itself. The model never
        /// sees, transmits, or has to remember the value: it is minted here, encrypted immediately,
        /// and thereafter only ever referenced as {account:service/field}.
        /// </summary>
        public const string GenerateSentinel = "{generate}";

        /// <summary>
        /// A strong credential that satisfies the usual signup complexity rules on the first try
        /// (upper, lower, digit, symbol; no ambiguous glyphs that break OCR verification or manual
        /// re-entry). Uniform selection from the alphabet via <see cref="RandomNumberGenerator"/>.
        /// </summary>
        public static string GeneratePassword(int length = 20)
        {
            const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";   // no I/O
            const string lower = "abcdefghijkmnopqrstuvwxyz";  // no l
            const string digit = "23456789";                   // no 0/1
            const string symbol = "!@#$%^&*-_=+";              // widely accepted by signup validators
            string all = upper + lower + digit + symbol;
            length = Math.Clamp(length, 12, 64);

            // One guaranteed character per class, then fill, then shuffle — so complexity rules are
            // met deterministically without biasing the remaining positions.
            var chars = new List<char>(length)
            {
                upper[RandomNumberGenerator.GetInt32(upper.Length)],
                lower[RandomNumberGenerator.GetInt32(lower.Length)],
                digit[RandomNumberGenerator.GetInt32(digit.Length)],
                symbol[RandomNumberGenerator.GetInt32(symbol.Length)],
            };
            while (chars.Count < length) chars.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);
            for (int i = chars.Count - 1; i > 0; i--)
            {
                int j = RandomNumberGenerator.GetInt32(i + 1);
                (chars[i], chars[j]) = (chars[j], chars[i]);
            }
            return new string(chars.ToArray());
        }

        /// <summary>Expands the {generate} sentinel; every other value is stored verbatim.</summary>
        internal static string MaterializeSecret(string? supplied) =>
            string.Equals(supplied?.Trim(), GenerateSentinel, StringComparison.OrdinalIgnoreCase)
                ? GeneratePassword()
                : supplied ?? "";

        // ── public API (all lock-guarded; readers return deep clones) ──

        public record RegisterResult(bool Created, RegisteredAccount? Account, List<RegisteredAccount> Existing);

        /// <summary>
        /// Registers a new account. Warn-but-allow dedup: if the service already has an account and
        /// <paramref name="allowDuplicate"/> is false, returns Created=false with the existing
        /// accounts and creates nothing. The caller (tool/facade) formats the refusal.
        /// </summary>
        public RegisterResult Register(string service, string username, string? email,
            Dictionary<string, string>? secrets, string? description, string createdBy, string? owner,
            bool allowDuplicate, string? duplicateReason)
        {
            string serviceKey = NormalizeService(service);
            if (string.IsNullOrWhiteSpace(serviceKey))
                throw new InvalidOperationException("A service name is required.");
            if (string.IsNullOrWhiteSpace(username))
                throw new InvalidOperationException("A username is required.");

            lock (gate)
            {
                var all = LoadLocked();
                var existing = all.Where(a => a.ServiceKey == serviceKey).ToList();
                if (existing.Count > 0 && !allowDuplicate)
                    return new RegisterResult(false, null, existing.Select(Clone).ToList());

                var account = new RegisteredAccount
                {
                    AccountID = Guid.NewGuid().ToString("N"),
                    ServiceKey = serviceKey,
                    ServiceDisplay = string.IsNullOrWhiteSpace(service) ? serviceKey : service.Trim(),
                    Username = username.Trim(),
                    Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
                    Description = TrimOrNull(description, MaxDescriptionLength),
                    CreatedBy = createdBy,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                };
                if (!string.IsNullOrWhiteSpace(owner)) account.Owners.Add(owner);
                if (existing.Count > 0 && !string.IsNullOrWhiteSpace(duplicateReason))
                    account.Notes = TrimOrNull($"Intentional duplicate ({existing.Count} existing): {duplicateReason}", MaxNotesLength);
                if (secrets != null)
                    foreach (var kv in secrets)
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                            account.Secrets.Add(new AccountSecret
                            {
                                Name = kv.Key.Trim(),
                                CipherB64 = Encrypt(account.AccountID, MaterializeSecret(kv.Value)),
                            });

                all.Add(account);
                SaveLocked(all);
                return new RegisterResult(true, Clone(account), new());
            }
        }

        public List<RegisteredAccount> List(string? serviceKey = null)
        {
            lock (gate)
            {
                var all = LoadLocked();
                if (!string.IsNullOrWhiteSpace(serviceKey))
                {
                    string key = NormalizeService(serviceKey);
                    all = all.Where(a => a.ServiceKey == key).ToList();
                }
                return all.Select(Clone).ToList();
            }
        }

        public List<RegisteredAccount> FindByService(string service)
        {
            string key = NormalizeService(service);
            lock (gate) return LoadLocked().Where(a => a.ServiceKey == key).Select(Clone).ToList();
        }

        public RegisteredAccount? Get(string accountID)
        {
            lock (gate)
            {
                var a = LoadLocked().FirstOrDefault(x => x.AccountID == accountID);
                return a == null ? null : Clone(a);
            }
        }

        public bool AddOwner(string accountID, string owner)
        {
            if (string.IsNullOrWhiteSpace(owner)) return false;
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null || a.Owners.Contains(owner, StringComparer.OrdinalIgnoreCase)) return false;
                a.Owners.Add(owner);
                a.UpdatedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        public bool TouchUsed(string accountID)
        {
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return false;
                a.LastUsedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        public bool UpdateStatus(string accountID, AccountStatus status)
        {
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return false;
                a.Status = status;
                a.UpdatedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        public bool UpdateNotes(string accountID, string? notes)
        {
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return false;
                a.Notes = TrimOrNull(notes, MaxNotesLength);
                a.UpdatedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        public bool UpdateDescription(string accountID, string? description)
        {
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return false;
                a.Description = TrimOrNull(description, MaxDescriptionLength);
                a.UpdatedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        /// <summary>Corrects the login name (e.g. the site rejected the one chosen before signup).</summary>
        public bool UpdateUsername(string accountID, string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return false;
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return false;
                a.Username = username.Trim();
                a.UpdatedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        public bool UpdateEmail(string accountID, string? email)
        {
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return false;
                a.Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
                a.UpdatedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        /// <summary>What an agent wants changed on one account. A null field stays as it is.</summary>
        public sealed record AccountChanges
        {
            public string? Username { get; init; }
            public string? Email { get; init; }
            public string? Description { get; init; }
            public string? Notes { get; init; }
            public AccountStatus? Status { get; init; }
            /// <summary>Secrets to add or replace. A value may also be <see cref="GenerateSentinel"/>, or an
            /// {account:…} reference to another secret of the SAME account, which is copied without being shown.</summary>
            public IReadOnlyDictionary<string, string>? SetSecrets { get; init; }
            /// <summary>A secret to remove, after <see cref="SetSecrets"/> has been applied.</summary>
            public string? RemoveSecret { get; init; }
            /// <summary>An owner to add.</summary>
            public string? ClaimFor { get; init; }
        }

        /// <summary><paramref name="Changed"/> says what is different now, never with a secret value.</summary>
        public sealed record UpdateResult(RegisteredAccount? Account, List<string> Changed, string? Error);

        /// <summary>
        /// Applies every change in one write, or none of them: a refused part (an unusable reference, a
        /// username another account has) leaves the account exactly as it was, so a half-done password
        /// change can never cost the password that still works.
        /// </summary>
        public UpdateResult Update(string accountID, AccountChanges changes)
        {
            static UpdateResult Refused(string why) => new(null, new(), why);
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return Refused($"No account with id '{accountID}'.");
                var changed = new List<string>();

                // Copies are read before anything is replaced, so the order of the changes cannot matter.
                var values = new List<(string Name, string Value)>();
                foreach (var (rawName, rawValue) in changes.SetSecrets ?? new Dictionary<string, string>())
                {
                    string name = rawName.Trim();
                    if (name.Length == 0) return Refused("A secret name is required.");
                    if (string.IsNullOrWhiteSpace(rawValue)) return Refused($"The value given for '{name}' is empty.");
                    var reference = PlaceholderRegex.Match(rawValue.Trim());
                    if (reference.Success)
                    {
                        // Only from the same account: a login may be typed on its own site alone, and a copy
                        // stored under another service would be typed on that service's site.
                        var (serviceKey, username, field, error) = ParseRef(reference.Groups[1].Value);
                        if (error != null) return Refused(error);
                        var source = a.Secrets.FirstOrDefault(s => string.Equals(s.Name, field, StringComparison.OrdinalIgnoreCase));
                        if (reference.Value.Length != rawValue.Trim().Length || serviceKey != a.ServiceKey
                            || username != null && !string.Equals(username, a.Username, StringComparison.OrdinalIgnoreCase)
                            || source == null)
                            return Refused($"'{name}' can only be copied from a secret this account already has, written as "
                                + $"{{account:{a.ServiceKey}/{a.Username}/<field>}} and nothing else. It has: "
                                + (a.Secrets.Count == 0 ? "none" : string.Join(", ", a.Secrets.Select(s => s.Name))) + ".");
                        if (Decrypt(a.AccountID, source.CipherB64) is not { } copied)
                            return Refused($"Secret '{source.Name}' could not be decrypted, so it cannot be copied.");
                        values.Add((name, copied));
                    }
                    else values.Add((name, MaterializeSecret(rawValue)));
                }

                if (changes.Username?.Trim() is { Length: > 0 } newUsername && newUsername != a.Username)
                {
                    if (all.Any(x => x != a && x.ServiceKey == a.ServiceKey && string.Equals(x.Username, newUsername, StringComparison.OrdinalIgnoreCase)))
                        return Refused($"'{a.ServiceKey}' already has another account named '{newUsername}'.");
                    changed.Add($"username {a.Username} → {newUsername}");
                    a.Username = newUsername;
                }
                if (changes.Email?.Trim() is { Length: > 0 } newEmail && newEmail != a.Email)
                {
                    if (!newEmail.Contains('@')) return Refused($"'{newEmail}' is not an email address.");
                    changed.Add($"email {a.Email ?? "none"} → {newEmail}");
                    a.Email = newEmail;
                }
                if (TrimOrNull(changes.Description, MaxDescriptionLength) is { } description && description != a.Description)
                {
                    changed.Add("description");
                    a.Description = description;
                }
                if (TrimOrNull(changes.Notes, MaxNotesLength) is { } notes && notes != a.Notes)
                {
                    changed.Add("notes");
                    a.Notes = notes;
                }
                if (changes.Status is { } status && status != a.Status)
                {
                    changed.Add($"status {a.Status} → {status}");
                    a.Status = status;
                }
                foreach (var (name, value) in values)
                {
                    var secret = a.Secrets.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                    changed.Add(secret == null ? $"{name} added" : $"{secret.Name} replaced");
                    if (secret == null) a.Secrets.Add(secret = new AccountSecret { Name = name });
                    secret.CipherB64 = Encrypt(a.AccountID, value);
                    secret.UpdatedAt = DateTime.UtcNow;
                }
                if (changes.RemoveSecret?.Trim() is { Length: > 0 } unwanted)
                {
                    if (a.Secrets.RemoveAll(s => string.Equals(s.Name, unwanted, StringComparison.OrdinalIgnoreCase)) == 0)
                        return Refused($"This account has no secret '{unwanted}' to remove. It has: "
                            + (a.Secrets.Count == 0 ? "none" : string.Join(", ", a.Secrets.Select(s => s.Name))) + ".");
                    changed.Add($"{unwanted} removed");
                }
                if (!string.IsNullOrWhiteSpace(changes.ClaimFor) && !a.Owners.Contains(changes.ClaimFor, StringComparer.OrdinalIgnoreCase))
                {
                    changed.Add("claimed");
                    a.Owners.Add(changes.ClaimFor);
                }

                if (changed.Count > 0)
                {
                    a.UpdatedAt = DateTime.UtcNow;
                    SaveLocked(all);
                }
                return new UpdateResult(Clone(a), changed, null);
            }
        }

        /// <summary>Add-or-replace a named secret (case-insensitive on name). Value is encrypted.</summary>
        public bool SetSecret(string accountID, string name, string plaintext)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("A secret name is required.");
            lock (gate)
            {
                var all = LoadLocked();
                var a = all.FirstOrDefault(x => x.AccountID == accountID);
                if (a == null) return false;
                a.Secrets.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                a.Secrets.Add(new AccountSecret { Name = name.Trim(), CipherB64 = Encrypt(accountID, MaterializeSecret(plaintext)) });
                a.UpdatedAt = DateTime.UtcNow;
                SaveLocked(all);
                return true;
            }
        }

        /// <summary>An account with each of its secrets decrypted, in the order of <c>Account.Secrets</c>
        /// (null where a secret cannot be decrypted).</summary>
        public record RevealedAccount(RegisteredAccount Account, List<string?> SecretValues);

        /// <summary>
        /// Every account with its secrets decrypted, from one read of the index. ONLY for the
        /// Klives-only reveal listing; never returned to a model.
        /// </summary>
        public List<RevealedAccount> ListWithDecryptedSecrets()
        {
            List<RegisteredAccount> all;
            lock (gate) all = LoadLocked();
            return all.Select(a => new RevealedAccount(Clone(a),
                a.Secrets.Select(s => Decrypt(a.AccountID, s.CipherB64)).ToList())).ToList();
        }

        /// <summary>Decrypts a secret. ONLY called host-side (typing/reveal); never returned to a model.</summary>
        public string? GetDecryptedSecret(string accountID, string secretName)
        {
            lock (gate)
            {
                var a = LoadLocked().FirstOrDefault(x => x.AccountID == accountID);
                var s = a?.Secrets.FirstOrDefault(x => string.Equals(x.Name, secretName, StringComparison.OrdinalIgnoreCase));
                return s == null ? null : Decrypt(accountID, s.CipherB64);
            }
        }

        public bool Delete(string accountID)
        {
            lock (gate)
            {
                var all = LoadLocked();
                int removed = all.RemoveAll(x => x.AccountID == accountID);
                if (removed > 0) SaveLocked(all);
                return removed > 0;
            }
        }

        // ── placeholder resolution (Phase 7) ──

        /// <summary>The outcome of a typing-time substitution attempt.</summary>
        public record ResolveResult(string Text, List<string> Used, string? Error);

        /// <summary>
        /// Substitutes {account:&lt;service&gt;/&lt;field&gt;} and
        /// {account:&lt;service&gt;/&lt;username&gt;/&lt;field&gt;} tokens with decrypted values.
        /// On a unique match: substitutes, marks the account used, and auto-claims
        /// <paramref name="usingOwner"/> as an owner. Ambiguous (multiple accounts, no username) or
        /// unknown references THROW an actionable InvalidOperationException — an explicit
        /// account: prefix is unambiguous intent, so we fail loudly rather than type a literal token
        /// into a login form. Non-account braces are untouched.
        /// </summary>
        public string ResolveAccountPlaceholders(string text, string? usingOwner)
            => ResolveCore(text, usingOwner, null);

        /// <summary>Non-throwing wrapper for HostControl: returns resolved text, the account names used, or an error.</summary>
        public ResolveResult TryResolveForTyping(string text, string? usingOwner)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("{account:", StringComparison.OrdinalIgnoreCase))
                return new ResolveResult(text ?? "", new(), null);
            var used = new List<string>();
            try { return new ResolveResult(ResolveCore(text, usingOwner, used), used, null); }
            catch (Exception ex) { return new ResolveResult(text, new(), ex.Message); }
        }

        /// <summary>
        /// Core substitution. <paramref name="usedSink"/>, when non-null, collects a "service/field"
        /// entry per resolved token for the HostControl audit trail (which also keeps typo-simulation
        /// hard-off). Throws an actionable message on any ambiguous/unknown/undecryptable reference.
        /// </summary>
        private string ResolveCore(string text, string? usingOwner, List<string>? usedSink)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("{account:", StringComparison.OrdinalIgnoreCase))
                return text ?? "";

            return PlaceholderRegex.Replace(text, m =>
            {
                var (serviceKey, username, field, error) = ParseRef(m.Groups[1].Value);
                if (error != null) throw new InvalidOperationException(error);

                lock (gate)
                {
                    var all = LoadLocked();
                    var candidates = all.Where(a => a.ServiceKey == serviceKey).ToList();
                    if (username != null)
                        candidates = candidates.Where(a => string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase)).ToList();

                    if (candidates.Count == 0)
                        throw new InvalidOperationException(
                            $"No registered account for '{serviceKey}'{(username != null ? $" / '{username}'" : "")}. " +
                            "account_list to see what exists; account_register to add one.");
                    if (candidates.Count > 1)
                    {
                        var names = string.Join(", ", candidates.Select(c => c.Username));
                        throw new InvalidOperationException(
                            $"Ambiguous {m.Value}: {candidates.Count} accounts exist ({names}). " +
                            $"Use {{account:{serviceKey}/<username>/{field}}}.");
                    }

                    var account = candidates[0];
                    var secret = account.Secrets.FirstOrDefault(s => string.Equals(s.Name, field, StringComparison.OrdinalIgnoreCase));
                    if (secret == null)
                    {
                        var have = account.Secrets.Count == 0 ? "none" : string.Join(", ", account.Secrets.Select(s => s.Name));
                        throw new InvalidOperationException(
                            $"Account '{serviceKey}' ({account.Username}) has no secret '{field}'. Available: {have}.");
                    }

                    string? value = Decrypt(account.AccountID, secret.CipherB64);
                    if (value == null)
                        throw new InvalidOperationException($"Secret '{field}' for '{serviceKey}' could not be decrypted (corrupt or wrong key).");

                    // Mark used + auto-claim ownership, inside the same lock (direct list mutation).
                    account.LastUsedAt = DateTime.UtcNow;
                    if (!string.IsNullOrWhiteSpace(usingOwner) && !account.Owners.Contains(usingOwner, StringComparer.OrdinalIgnoreCase))
                    {
                        account.Owners.Add(usingOwner);
                        account.UpdatedAt = DateTime.UtcNow;
                    }
                    SaveLocked(all);
                    usedSink?.Add($"{serviceKey}/{field}");
                    return value;
                }
            });
        }

        /// <summary>
        /// Display-time substitution for Klives' own authenticated views: every {account:...} reference
        /// that resolves to exactly one stored secret is replaced by its value; anything unknown,
        /// ambiguous or malformed is left exactly as written. Unlike typing-time resolution this never
        /// throws, never marks an account used and never claims ownership — it only reads.
        ///
        /// This is how an agent hands Klives the credentials he asked for without the value ever
        /// passing through a model, the persisted conversation, or a notification: the reply keeps
        /// the reference, and only the dashboard response that renders it carries the value.
        /// </summary>
        public string RevealPlaceholders(string? text)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("{account:", StringComparison.OrdinalIgnoreCase))
                return text ?? "";
            List<RegisteredAccount> all;
            try { lock (gate) all = LoadLocked(); }
            catch { return text; }
            return PlaceholderRegex.Replace(text, m =>
            {
                try
                {
                    var (serviceKey, username, field, error) = ParseRef(m.Groups[1].Value);
                    if (error != null) return m.Value;
                    var candidates = all.Where(a => a.ServiceKey == serviceKey
                        && (username == null || string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (candidates.Count != 1) return m.Value;
                    var secret = candidates[0].Secrets.FirstOrDefault(s => string.Equals(s.Name, field, StringComparison.OrdinalIgnoreCase));
                    if (secret == null) return m.Value;
                    return Decrypt(candidates[0].AccountID, secret.CipherB64) ?? m.Value;
                }
                catch { return m.Value; }
            });
        }

        private static (string serviceKey, string? username, string field, string? error) ParseRef(string body)
        {
            var parts = body.Split('/', StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
                return (NormalizeService(parts[0]), null, parts[1], null);
            if (parts.Length == 3)
                return (NormalizeService(parts[0]), parts[1], parts[2], null);
            return ("", null, "",
                $"Malformed account reference '{{account:{body}}}'. Use {{account:service/field}} or {{account:service/username/field}}.");
        }

        // ── crypto (copied from StewardVault: AES-256-GCM + HKDF-SHA256) ──

        private byte[] RootKey()
        {
            if (rootKey != null) return rootKey;
            lock (rootKeyGate)
            {
                if (rootKey != null) return rootKey;
                rootKey = AtomicSecretRootKey.LoadOrCreate(rootKeyPath, RootKeyBytes,
                    HasEncryptedSecretsOnDisk, RestrictKeyFilePermissions, log, "AccountRegistry",
                    QuarantineUndecryptableSecrets);
                return rootKey;
            }
        }

        private bool HasEncryptedSecretsOnDisk()
        {
            if (!File.Exists(indexPath)) return false;
            var accounts = ParseIndex(File.ReadAllText(indexPath));
            return accounts.Any(a => a.Secrets.Any(s => !string.IsNullOrWhiteSpace(s.CipherB64)));
        }

        /// <summary>
        /// Recovery path for a lost/corrupt root key. The ciphertext is already unrecoverable at
        /// this point — the key that produced it is gone — so refusing to continue would brick every
        /// future registration too (an agent that successfully creates an account could never store
        /// it). Instead: snapshot the whole index for offline forensics, then strip the dead
        /// ciphertext while KEEPING the plaintext account metadata. Agents keep the far more
        /// valuable knowledge that "an account already exists on this service with this username and
        /// email" and can recover it through the site's own password-reset flow into KliveMail,
        /// instead of blindly creating duplicates.
        /// </summary>
        private string QuarantineUndecryptableSecrets()
        {
            if (!File.Exists(indexPath)) return "no account index";

            string snapshot = indexPath + $".unreadable-{DateTime.UtcNow:yyyyMMddHHmmss}.json";
            File.Copy(indexPath, snapshot, overwrite: false);

            var accounts = ParseIndex(File.ReadAllText(indexPath));
            int clearedSecrets = 0, touchedAccounts = 0;
            foreach (var account in accounts)
            {
                var dead = account.Secrets.Where(s => !string.IsNullOrWhiteSpace(s.CipherB64)).ToList();
                if (dead.Count == 0) continue;
                clearedSecrets += dead.Count;
                touchedAccounts++;
                account.Secrets.RemoveAll(s => !string.IsNullOrWhiteSpace(s.CipherB64));
                account.Notes = Append(account.Notes,
                    $"[{DateTime.UtcNow:yyyy-MM-dd}] Stored secret(s) ({string.Join(", ", dead.Select(s => s.Name))}) " +
                    "became unreadable when the registry root key was lost. The account itself may still exist — " +
                    "recover it with the site's password-reset flow to this account's email, then account_update the new secret.");
                account.UpdatedAt = DateTime.UtcNow;
            }

            // Written directly rather than through SaveLocked: the caller is inside RootKey() and
            // any re-entrant encryption here would deadlock on the root-key gate.
            string tmp = indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            WriteFlushed(tmp, JsonConvert.SerializeObject(accounts, Formatting.Indented));
            File.Move(tmp, indexPath, overwrite: true);
            CacheDeps.Bump(cacheKey);

            return $"{clearedSecrets} unreadable secret(s) across {touchedAccounts} account(s); " +
                   $"full snapshot at {Path.GetFileName(snapshot)}";
        }

        private static string Append(string? existing, string line) =>
            string.IsNullOrWhiteSpace(existing) ? line : existing.TrimEnd() + "\n" + line;

        private byte[] DeriveAccountKey(string accountID)
        {
            return HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                ikm: RootKey(),
                outputLength: 32,
                salt: null,
                info: Encoding.UTF8.GetBytes("accountregistry:" + accountID));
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
            catch { /* best-effort; the key still lives under the app's private data dir */ }
        }

        private string Encrypt(string accountID, string plaintext)
        {
            byte[] key = DeriveAccountKey(accountID);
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

        private string? Decrypt(string accountID, string cipherB64)
        {
            try
            {
                byte[] blob = Convert.FromBase64String(cipherB64);
                if (blob.Length < NonceBytes + TagBytes) return null;
                byte[] nonce = blob[..NonceBytes];
                byte[] tag = blob[NonceBytes..(NonceBytes + TagBytes)];
                byte[] cipher = blob[(NonceBytes + TagBytes)..];
                byte[] plain = new byte[cipher.Length];
                byte[] key = DeriveAccountKey(accountID);
                using (var gcm = new AesGcm(key, TagBytes))
                    gcm.Decrypt(nonce, cipher, tag, plain);
                CryptographicOperations.ZeroMemory(key);
                return Encoding.UTF8.GetString(plain);
            }
            catch { return null; } // authentication failure or corrupt entry
        }

        // ── persistence (single global index; atomic tmp+move; deep-clone on read) ──

        private static string? TrimOrNull(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            return s.Length <= max ? s : s[..max];
        }

        private static RegisteredAccount Clone(RegisteredAccount a)
            => JsonConvert.DeserializeObject<RegisteredAccount>(JsonConvert.SerializeObject(a))!;

        /// <summary>Newtonsoft returns null, without throwing, for an empty, blank or NUL-filled file
        /// (what a power loss can leave). An empty registry is saved as "[]", so null means damage.</summary>
        private static List<RegisteredAccount> ParseIndex(string json) =>
            JsonConvert.DeserializeObject<List<RegisteredAccount>>(json)
            ?? throw new InvalidDataException("accounts.json is empty or holds no account list");

        /// <summary>
        /// Reads the index. Only a missing file reads as empty: every writer saves the list it loaded
        /// over the whole file, so a file that exists but cannot be read or parsed (held by a scanner,
        /// damaged, or holding a value this build does not know) throws instead, the file is left
        /// exactly as it is, and nothing is written until it reads again.
        /// </summary>
        private List<RegisteredAccount> LoadLocked()
        {
            // Resolve the root key BEFORE reading the index. Key recovery can rewrite the index
            // (parking ciphertext that can never be decrypted again), and a caller holding a list
            // read beforehand would save that stale copy straight back over the repair.
            RootKey();
            CacheDeps.NoteRead(cacheKey);
            if (!File.Exists(indexPath)) return new();
            try
            {
                string json;
                for (int attempt = 0; ; attempt++)
                {
                    // Same transient locks SaveLocked retries through.
                    try { json = File.ReadAllText(indexPath); break; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5) { Thread.Sleep(15); }
                }
                var accounts = WithCurrentOwners(ParseIndex(json));
                lastLoadFailure = null;
                return accounts;
            }
            catch (Exception ex)
            {
                string message = $"The account registry at {indexPath} could not be read ({ex.Message}). " +
                                 "The file was left untouched and nothing was saved; try again, or repair or restore it.";
                if (message != lastLoadFailure) log("AccountRegistryStore: " + message);
                lastLoadFailure = message;
                throw new InvalidOperationException(message, ex);
            }
        }

        /// <summary>A Steward owns accounts as "steward:&lt;id&gt;"; records written before Projects
        /// became Demiurge say "project:&lt;id&gt;" and read as the same owner (saved in the new form
        /// with the next write).</summary>
        internal static string CurrentOwner(string? owner) =>
            owner != null && owner.StartsWith("project:", StringComparison.OrdinalIgnoreCase)
                ? "steward:" + owner["project:".Length..]
                : owner ?? "";

        private static List<RegisteredAccount> WithCurrentOwners(List<RegisteredAccount> accounts)
        {
            foreach (var account in accounts)
            {
                if (account == null) continue;
                account.CreatedBy = CurrentOwner(account.CreatedBy);
                account.Owners = (account.Owners ?? new()).Select(CurrentOwner)
                    .Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            return accounts;
        }

        /// <summary>On disk before the move, so a power loss cannot leave an empty file in the index's place.</summary>
        private static void WriteFlushed(string path, string text)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }

        private void SaveLocked(List<RegisteredAccount> all)
        {
            string tmp = indexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            WriteFlushed(tmp, JsonConvert.SerializeObject(all, Formatting.Indented));
            for (int attempt = 0; ; attempt++)
            {
                // UnauthorizedAccessException included: on Windows a virus scanner / search indexer
                // briefly holding the freshly-written tmp (or the destination) surfaces as that, not
                // IOException — same transient cause, same retry.
                try { File.Move(tmp, indexPath, overwrite: true); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5) { Thread.Sleep(15); }
            }
            CacheDeps.Bump(cacheKey);
        }
    }
}
