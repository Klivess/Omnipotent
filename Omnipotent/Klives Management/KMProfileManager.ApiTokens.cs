using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Credentials;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Profiles
{
    /// <summary>
    /// Scoped API tokens ("kma_") for headless and third-party callers: a named, revocable,
    /// expiry-bearing credential that carries only a SUBSET of its owner's permissions.
    /// <para>The token is enforced without touching the HTTP pipeline: <see cref="Authenticate"/>
    /// hands the pipeline a restricted view of the profile (never the owner flag, grants cut down to
    /// the token's scopes intersected with the profile's CURRENT grants), so the one
    /// <see cref="AccessEvaluator"/> answers 403 MissingPermission for anything outside the scope and
    /// keeps suspension, read-only and CanLogin semantics.</para>
    /// </summary>
    public partial class KMProfileManager
    {
        /// <summary>The scoped API tokens. Null until the service has loaded (or a test has set it).</summary>
        public ApiTokenStore? ApiTokens { get; internal set; }

        /// <summary>
        /// The view of <paramref name="profile"/> that a token holder gets: a fresh copy that is
        /// never the owner and holds only the token's scopes, intersected with the profile's current
        /// effective keys, so revoking a grant on the profile narrows every token at once.
        /// </summary>
        internal KMProfile RestrictedForToken(KMProfile profile, KMApiToken token, DateTime nowUtc)
        {
            var held = profile.EffectiveKeys(nowUtc);
            var view = profile.Clone();
            view.IsOwner = false;
            view.Grants = (token.Scopes ?? new List<string>())
                .Where(k => held.Contains(k))
                .Distinct(StringComparer.Ordinal)
                .Select(k => new PermissionGrant
                {
                    Key = k,
                    GrantedUtc = token.CreatedUtc,
                    GrantedById = "apitoken:" + token.TokenId,
                    Note = "Scope of API token '" + token.Name + "'",
                })
                .ToList();
            view.InvalidateAccessSnapshot();
            return view;
        }

        private static List<string>? TokenScopes(JObject body)
        {
            if (!body.TryGetValue("scopes", StringComparison.OrdinalIgnoreCase, out var v) || v.Type == JTokenType.Null) return null;
            if (v.Type != JTokenType.Array) throw Bad("scopes must be an array of permission keys.");
            var list = new List<string>();
            foreach (var item in (JArray)v)
            {
                if (item.Type != JTokenType.String) throw Bad("scopes must be an array of permission keys.");
                list.Add(item.Value<string>() ?? "");
            }
            return list;
        }

        private static int? TokenExpiryDays(JObject body)
        {
            if (!body.TryGetValue("expiresInDays", StringComparison.OrdinalIgnoreCase, out var v) || v.Type == JTokenType.Null) return null;
            if (v.Type != JTokenType.Integer) throw Bad("expiresInDays must be a whole number of days.");
            int days = v.Value<int>();
            string? problem = ApiTokenRules.ExpiryProblem(days);
            if (problem != null) throw Bad(problem);
            return days;
        }

        private static object TokenRow(KMApiToken t) => new
        {
            tokenId = t.TokenId,
            profileId = t.ProfileId,
            name = t.Name,
            scopes = t.Scopes,
            scoped = t.IsScoped,
            createdUtc = t.CreatedUtc,
            createdById = t.CreatedById,
            lastSeenUtc = t.LastSeenUtc,
            expiresUtc = t.ExpiresUtc,
            active = t.IsActive(DateTime.UtcNow),
            revokedUtc = t.RevokedUtc,
            revokeReason = t.RevokeReason,
        };

        private async Task CreateApiTokenRoutes()
        {
            // Mint a token for yourself. The value is returned ONCE; only its SHA-256 is stored.
            await Route("/KMProfiles/tokens/create", Perms.SignedIn, HttpMethod.Post, async req =>
            {
                if (!loaded || ApiTokens == null) throw StartingUp();
                var actor = Actor(req);
                var body = Body(req);
                DateTime now = DateTime.UtcNow;

                string? rawName = Str(body, "name");
                string? nameProblem = ApiTokenRules.NameProblem(rawName);
                if (nameProblem != null) throw Bad(nameProblem);
                string name = ApiTokenRules.NormalizeName(rawName)!;
                int? days = TokenExpiryDays(body);

                // Own or scoped: the view handed to a token holder holds only that token's scopes, so
                // a token can never mint a wider token than itself.
                var (scopes, scopeProblem) = ApiTokenRules.ResolveScopes(TokenScopes(body), actor.EffectiveKeys(now));
                if (scopeProblem != null) throw Bad(scopeProblem);

                var (token, record) = ApiTokens.Issue(actor.UserID, name, scopes,
                    ApiTokenRules.ResolveExpiry(days, now), actor.UserID, now);
                RecordEvent(actor.UserID, "token.created", actor, new { token = record.TokenId, name, scopes = record.Scopes, expiresUtc = record.ExpiresUtc }, ClientIp(req));
                Audit(actor, "Credentials", "CreateApiToken", new { token = record.TokenId, name, scopes = record.Scopes }, ClientIp(req));
                // The plaintext value is in this response only; it is never logged or stored.
                await Ok(req, new
                {
                    token,
                    tokenId = record.TokenId,
                    name = record.Name,
                    scopes = record.Scopes,
                    expiresUtc = record.ExpiresUtc,
                    warning = "Copy this token now: it is shown once and cannot be recovered.",
                });
            });

            // Your own tokens (no value, only metadata).
            await Route("/KMProfiles/tokens/mine", Perms.SignedIn, HttpMethod.Get, async req =>
            {
                if (!loaded || ApiTokens == null) throw StartingUp();
                var me = Actor(req);
                await Ok(req, ApiTokens.ForProfile(me.UserID).Select(t => TokenRow(t)).ToList());
            });

            // Revoke one of your own tokens.
            await Route("/KMProfiles/tokens/revoke", Perms.SignedIn, HttpMethod.Post, async req =>
            {
                if (!loaded || ApiTokens == null) throw StartingUp();
                var me = Actor(req);
                var body = Body(req);
                string? tokenId = Str(body, "tokenId") ?? Str(body, "id");
                if (string.IsNullOrWhiteSpace(tokenId)) throw Bad("Say which token to revoke.");
                var record = ApiTokens.Get(tokenId);
                if (record == null || record.ProfileId != me.UserID) throw NotFound("Token not found.");
                bool revoked = ApiTokens.Revoke(tokenId, me.UserID, "Revoked by owner");
                RecordEvent(me.UserID, "token.revoked", me, new { token = tokenId }, ClientIp(req));
                Audit(me, "Credentials", "RevokeApiToken", new { token = tokenId }, ClientIp(req));
                await Ok(req, new { revoked });
            });

            // Rotate: the old value stops working at once and a new one is shown once.
            await Route("/KMProfiles/tokens/rotate", Perms.SignedIn, HttpMethod.Post, async req =>
            {
                if (!loaded || ApiTokens == null) throw StartingUp();
                var me = Actor(req);
                var body = Body(req);
                string? tokenId = Str(body, "tokenId") ?? Str(body, "id");
                if (string.IsNullOrWhiteSpace(tokenId)) throw Bad("Say which token to rotate.");
                var record = ApiTokens.Get(tokenId);
                if (record == null || record.ProfileId != me.UserID) throw NotFound("Token not found.");
                var rotated = ApiTokens.Rotate(tokenId, me.UserID, DateTime.UtcNow);
                if (rotated == null) throw Conflict("That token is already revoked or expired.");
                RecordEvent(me.UserID, "token.rotated", me, new { from = tokenId, to = rotated.Value.Record.TokenId }, ClientIp(req));
                Audit(me, "Credentials", "RotateApiToken", new { from = tokenId, to = rotated.Value.Record.TokenId }, ClientIp(req));
                await Ok(req, new
                {
                    token = rotated.Value.Token,
                    tokenId = rotated.Value.Record.TokenId,
                    name = rotated.Value.Record.Name,
                    scopes = rotated.Value.Record.Scopes,
                    expiresUtc = rotated.Value.Record.ExpiresUtc,
                    warning = "Copy this token now: it is shown once and cannot be recovered.",
                });
            });

            // Who has tokens (access control): ?id=<profileId>, defaults to yourself.
            await Route("/KMProfiles/tokens", ProfilesPerms.AccessControl, HttpMethod.Get, async req =>
            {
                if (!loaded || ApiTokens == null) throw StartingUp();
                var actor = Actor(req);
                string? id = req.userParameters.Get("id");
                var target = string.IsNullOrWhiteSpace(id) ? actor : RequireProfile(id);
                if (actor.UserID != target.UserID) EnsureCanManage(actor, target);
                bool includeEnded = req.userParameters.Get("ended") == "1";
                await Ok(req, ApiTokens.ForProfile(target.UserID, includeEnded).Select(t => TokenRow(t)).ToList());
            });

            // Revoke anyone's token (access control) - the same authority that ends their sessions.
            await Route("/KMProfiles/tokens/admin/revoke", ProfilesPerms.AccessControl, HttpMethod.Post, async req =>
            {
                if (!loaded || ApiTokens == null) throw StartingUp();
                var actor = Actor(req);
                var body = Body(req);
                string? tokenId = Str(body, "tokenId") ?? Str(body, "id");
                if (string.IsNullOrWhiteSpace(tokenId)) throw Bad("Say which token to revoke.");
                var record = ApiTokens.Get(tokenId);
                if (record == null) throw NotFound("Token not found.");
                var target = RequireProfile(record.ProfileId);
                if (actor.UserID != target.UserID) EnsureCanManage(actor, target);
                bool revoked = ApiTokens.Revoke(tokenId, actor.UserID, $"Revoked by {actor.Name}");
                RecordEvent(target.UserID, "token.revoked", actor, new { token = tokenId }, ClientIp(req));
                Audit(actor, "Access", "RevokeApiToken", new { target.UserID, target.Name, token = tokenId }, ClientIp(req));
                await Ok(req, new { revoked });
            });
        }
    }
}
