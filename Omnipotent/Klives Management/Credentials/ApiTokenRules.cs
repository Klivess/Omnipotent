using System.Security.Cryptography;
using System.Text;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Profiles.Credentials
{
    /// <summary>
    /// Pure rules for scoped API tokens ("kma_" personal access tokens): what a token value looks
    /// like, what a token name may be, how an expiry is chosen, and how requested scopes are
    /// narrowed to what the profile actually holds. No state, no I/O - so every rule is testable on
    /// its own and the store and the routes only have to apply them.
    /// </summary>
    public static class ApiTokenRules
    {
        /// <summary>Every scoped API token starts with this, so it can never be mistaken for the profile password or a browser session ("kms_").</summary>
        public const string TokenPrefix = "kma_";

        public const int MaxNameLength = 60;
        public const int DefaultExpiresInDays = 90;
        public const int MinExpiresInDays = 1;
        public const int MaxExpiresInDays = 730;
        public const int MaxScopes = 64;

        /// <summary>A fresh token value: 32 random bytes, base64url, prefixed kma_ (~256 bits).</summary>
        public static string NewToken()
            => TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));

        /// <summary>A short public identifier for a token (it is shown in listings; the value is not).</summary>
        public static string NewTokenId()
            => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

        /// <summary>Only the SHA-256 of a token value is stored; a leaked api_tokens.json cannot be replayed.</summary>
        public static string HashToken(string token)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty))).ToLowerInvariant();

        /// <summary>True when the credential is shaped like a scoped API token.</summary>
        public static bool IsApiToken(string? credential)
            => credential != null && credential.StartsWith(TokenPrefix, StringComparison.Ordinal);

        /// <summary>
        /// Why <paramref name="raw"/> is not an acceptable token name, or null when it is one.
        /// Names are required, trimmed, single-line and at most <see cref="MaxNameLength"/> chars.
        /// </summary>
        public static string? NameProblem(string? raw)
        {
            string name = (raw ?? string.Empty).Trim();
            if (name.Length == 0) return "A token needs a name, e.g. 'CI deploy' or 'laptop CLI'.";
            if (name.Length > MaxNameLength) return $"A token name may be at most {MaxNameLength} characters.";
            foreach (char c in name)
                if (char.IsControl(c)) return "A token name must be a single line of plain text.";
            return null;
        }

        /// <summary>The token name, trimmed, or null when <see cref="NameProblem"/> rejects it.</summary>
        public static string? NormalizeName(string? raw)
            => NameProblem(raw) == null ? raw!.Trim() : null;

        /// <summary>Why <paramref name="expiresInDays"/> is not acceptable, or null when it is.</summary>
        public static string? ExpiryProblem(int? expiresInDays)
        {
            if (expiresInDays == null) return null;
            if (expiresInDays < MinExpiresInDays || expiresInDays > MaxExpiresInDays)
                return $"expiresInDays must be between {MinExpiresInDays} and {MaxExpiresInDays}.";
            return null;
        }

        /// <summary>
        /// When a new token stops working. No expiry asked for means <see cref="DefaultExpiresInDays"/>
        /// (never "forever" by accident); the caller passes an already validated value.
        /// </summary>
        public static DateTime ResolveExpiry(int? expiresInDays, DateTime nowUtc)
            => nowUtc.AddDays(expiresInDays ?? DefaultExpiresInDays);

        /// <summary>
        /// Narrows requested permission keys to what the owning profile holds at this moment.
        /// Empty or absent means "whatever the profile holds" (still checked at every use).
        /// A key that is unknown, not a grantable Standard permission, or not held by the profile
        /// is REFUSED rather than silently dropped - a token must never be minted wider than asked.
        /// </summary>
        public static (HashSet<string> Keys, string? Problem) ResolveScopes(IEnumerable<string>? requested, IReadOnlySet<string> held)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (requested == null) return (result, null);
            var asked = requested
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (asked.Count == 0) return (result, null);
            if (asked.Count > MaxScopes) return (result, $"A token may hold at most {MaxScopes} scopes.");
            foreach (string key in asked)
            {
                PermissionDef? def = PermissionCatalog.Get(key);
                if (def == null || def.Kind != PermissionKind.Standard)
                    return (result, $"'{key}' is not a grantable permission key.");
                if (!held.Contains(key))
                    return (result, $"The profile does not hold '{key}', so a token cannot be given it.");
                result.Add(key);
            }
            // A scope implies what it implies (and nothing more than the profile already has).
            var expanded = PermissionCatalog.Expand(result);
            expanded.IntersectWith(held);
            return (new HashSet<string>(expanded, StringComparer.Ordinal), null);
        }

        private static string Base64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
