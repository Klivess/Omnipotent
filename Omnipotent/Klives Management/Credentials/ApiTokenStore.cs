using System.Collections.Concurrent;
using Newtonsoft.Json;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Profiles.Credentials
{
    /// <summary>
    /// One scoped API token ("kma_"). The value itself is never stored - only its SHA-256 - so a
    /// leaked api_tokens.json cannot be replayed. <see cref="Scopes"/> empty means "every permission
    /// the owning profile holds" (evaluated live); a non-empty list is a ceiling that is still
    /// intersected with the profile's current grants on every use.
    /// </summary>
    public sealed class KMApiToken
    {
        public string TokenId { get; set; } = "";
        public string ProfileId { get; set; } = "";
        public string Name { get; set; } = "";
        public string TokenHash { get; set; } = "";
        public List<string> Scopes { get; set; } = new();
        public DateTime CreatedUtc { get; set; }
        public string? CreatedById { get; set; }
        public DateTime? LastSeenUtc { get; set; }
        public DateTime ExpiresUtc { get; set; }
        public DateTime? RevokedUtc { get; set; }
        public string? RevokedById { get; set; }
        public string? RevokeReason { get; set; }

        [JsonIgnore] public bool IsRevoked => RevokedUtc != null;
        [JsonIgnore] public bool IsScoped => Scopes != null && Scopes.Count > 0;
        public bool IsActive(DateTime nowUtc) => RevokedUtc == null && ExpiresUtc > nowUtc;
    }

    public readonly record struct ApiTokenValidation(KMApiToken? Token, AccessDenyReason Failure);

    /// <summary>
    /// Every scoped API token, persisted atomically (temp file, flush, rename) beside sessions.json.
    /// Validation is an in-memory hash lookup, so a token costs the same as a session token.
    /// </summary>
    public sealed class ApiTokenStore
    {
        private static readonly TimeSpan TouchGranularity = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan KeepEndedTokensFor = TimeSpan.FromDays(30);

        private readonly string path;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<string, KMApiToken> byTokenHash = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, KMApiToken> byId = new(StringComparer.Ordinal);
        private readonly object saveGate = new();
        private int dirty;

        /// <summary>Raised after a token is revoked (by anyone, for any reason).</summary>
        public event Action<KMApiToken>? Revoked;

        public ApiTokenStore(string path, Action<string> log)
        {
            this.path = path;
            this.log = log;
        }

        public void Load()
        {
            try
            {
                if (!File.Exists(path)) return;
                var tokens = JsonConvert.DeserializeObject<List<KMApiToken>>(File.ReadAllText(path)) ?? new List<KMApiToken>();
                DateTime now = DateTime.UtcNow;
                foreach (var t in tokens)
                {
                    if (string.IsNullOrWhiteSpace(t.TokenId) || string.IsNullOrWhiteSpace(t.TokenHash)) continue;
                    t.Scopes ??= new();
                    if (!t.IsActive(now) && (t.RevokedUtc ?? t.ExpiresUtc) < now - KeepEndedTokensFor) continue;
                    byId[t.TokenId] = t;
                    byTokenHash[t.TokenHash] = t;
                }
            }
            catch (Exception ex)
            {
                // A corrupt token file only invalidates tokens; it must never block startup.
                log("KMProfiles: could not read API tokens (existing tokens will need to be re-issued): " + ex.Message);
                try { File.Move(path, path + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}", overwrite: false); } catch { }
            }
        }

        public (string Token, KMApiToken Record) Issue(string profileId, string name, IEnumerable<string>? scopes,
            DateTime expiresUtc, string? createdById, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            string token = ApiTokenRules.NewToken();
            var record = new KMApiToken
            {
                TokenId = ApiTokenRules.NewTokenId(),
                ProfileId = profileId,
                Name = name,
                TokenHash = ApiTokenRules.HashToken(token),
                Scopes = (scopes ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.Ordinal).ToList(),
                CreatedUtc = now,
                CreatedById = createdById,
                ExpiresUtc = expiresUtc,
            };
            byId[record.TokenId] = record;
            byTokenHash[record.TokenHash] = record;
            SaveNow();
            return (token, record);
        }

        /// <summary>Resolves a kma_ token value to its record. Only the hash is ever compared.</summary>
        public ApiTokenValidation Validate(string token, DateTime nowUtc)
        {
            if (!byTokenHash.TryGetValue(ApiTokenRules.HashToken(token), out var record))
                return new ApiTokenValidation(null, AccessDenyReason.InvalidCredential);
            if (record.RevokedUtc != null) return new ApiTokenValidation(null, AccessDenyReason.SessionRevoked);
            if (record.ExpiresUtc <= nowUtc) return new ApiTokenValidation(null, AccessDenyReason.SessionExpired);
            return new ApiTokenValidation(record, AccessDenyReason.None);
        }

        /// <summary>Records when the token was last used, batched so a busy token does not rewrite the file per call.</summary>
        public void Touch(KMApiToken record, DateTime nowUtc)
        {
            if (record.LastSeenUtc is DateTime last && nowUtc - last < TouchGranularity) return;
            record.LastSeenUtc = nowUtc;
            Interlocked.Exchange(ref dirty, 1);
        }

        public KMApiToken? Get(string tokenId) => byId.TryGetValue(tokenId ?? "", out var t) ? t : null;

        /// <summary>May <paramref name="callerProfileId"/> see or control this token (its owner or the owner profile)?</summary>
        public IReadOnlyList<KMApiToken> ForProfile(string profileId, bool includeEnded = false)
        {
            DateTime now = DateTime.UtcNow;
            return byId.Values
                .Where(t => t.ProfileId == profileId && (includeEnded || t.IsActive(now)))
                .OrderByDescending(t => t.CreatedUtc)
                .ToList();
        }

        public int ActiveCount(string profileId)
        {
            DateTime now = DateTime.UtcNow;
            return byId.Values.Count(t => t.ProfileId == profileId && t.IsActive(now));
        }

        /// <summary>All tokens, newest first (for the owner / access-control view).</summary>
        public IReadOnlyList<KMApiToken> All(bool includeEnded = false)
        {
            DateTime now = DateTime.UtcNow;
            return byId.Values.Where(t => includeEnded || t.IsActive(now)).OrderByDescending(t => t.CreatedUtc).ToList();
        }

        public bool Revoke(string tokenId, string? revokedById, string reason)
        {
            var record = Get(tokenId);
            if (record == null || record.RevokedUtc != null) return false;
            record.RevokedUtc = DateTime.UtcNow;
            record.RevokedById = revokedById;
            record.RevokeReason = reason;
            SaveNow();
            try { Revoked?.Invoke(record); } catch { }
            return true;
        }

        /// <summary>Revokes every live token of a profile (a password reset or a lockdown does this).</summary>
        public int RevokeAll(string profileId, string? revokedById, string reason)
        {
            DateTime now = DateTime.UtcNow;
            var targets = byId.Values.Where(t => t.ProfileId == profileId && t.RevokedUtc == null).ToList();
            foreach (var t in targets)
            {
                t.RevokedUtc = now;
                t.RevokedById = revokedById;
                t.RevokeReason = reason;
            }
            if (targets.Count > 0) SaveNow();
            foreach (var t in targets) { try { Revoked?.Invoke(t); } catch { } }
            return targets.Count;
        }

        /// <summary>
        /// Revokes the old token and mints a successor with the same name, scopes and remaining
        /// lifetime; returns the new plaintext value (shown once) and the new record.
        /// </summary>
        public (string Token, KMApiToken Record)? Rotate(string tokenId, string? rotatedById, DateTime nowUtc)
        {
            var old = Get(tokenId);
            if (old == null || old.RevokedUtc != null) return null;
            if (old.ExpiresUtc <= nowUtc) return null;
            old.RevokedUtc = nowUtc;
            old.RevokedById = rotatedById;
            old.RevokeReason = "Rotated";
            return Issue(old.ProfileId, old.Name, old.Scopes, old.ExpiresUtc, rotatedById, nowUtc);
        }

        public void FlushIfDirty()
        {
            if (Interlocked.Exchange(ref dirty, 0) == 1) SaveNow();
        }

        public void SaveNow()
        {
            lock (saveGate)
            {
                try
                {
                    DateTime now = DateTime.UtcNow;
                    var keep = byId.Values
                        .Where(t => t.IsActive(now) || (t.RevokedUtc ?? t.ExpiresUtc) >= now - KeepEndedTokensFor)
                        .OrderBy(t => t.CreatedUtc)
                        .ToList();
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                    string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    using (var writer = new StreamWriter(fs))
                    {
                        writer.Write(JsonConvert.SerializeObject(keep, Formatting.Indented));
                        writer.Flush();
                        fs.Flush(flushToDisk: true);
                    }
                    File.Move(temp, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref dirty, 1);
                    log("KMProfiles: could not save API tokens: " + ex.Message);
                }
            }
        }
    }
}
