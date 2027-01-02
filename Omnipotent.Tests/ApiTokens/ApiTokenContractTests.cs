using Omnipotent.Profiles.Credentials;
using Omnipotent.Profiles.Permissions;
using Xunit;

namespace Omnipotent.Tests.ApiTokensContract;

/// <summary>
/// Contract tests for the scoped API token ("kma_") rules and store. Pure: no service, no HTTP,
/// no host - the same file compiles against a shim PermissionCatalog (container dry run) and
/// against the real catalog in Omnipotent.Tests.
/// </summary>
public sealed class ApiTokenContractTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "km-apitokens-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    private ApiTokenStore NewStore(string name = "api_tokens.json")
    {
        Directory.CreateDirectory(dir);
        return new ApiTokenStore(Path.Combine(dir, name), _ => { });
    }

    private static readonly HashSet<string> Held = new(StringComparer.Ordinal)
    {
        "profiles.directory.view", "profiles.access.control", "kliveapi.routes.read",
    };

    // ───────────────────────────── token value / format ─────────────────────────────

    [Fact]
    public void NewToken_IsPrefixedRandomAndRecognised()
    {
        string a = ApiTokenRules.NewToken();
        string b = ApiTokenRules.NewToken();
        Assert.StartsWith("kma_", a);
        Assert.True(a.Length > 40);            // 32 random bytes, base64url
        Assert.NotEqual(a, b);
        Assert.True(ApiTokenRules.IsApiToken(a));
        Assert.False(ApiTokenRules.IsApiToken("kms_" + a[4..]));   // a browser session is NOT an API token
        Assert.False(ApiTokenRules.IsApiToken(null));
        Assert.False(ApiTokenRules.IsApiToken("some-password"));
        Assert.DoesNotContain('+', a);
        Assert.DoesNotContain('/', a);
        Assert.DoesNotContain('=', a);
    }

    [Fact]
    public void HashToken_IsStableLowercaseHex_AndNotTheToken()
    {
        string t = ApiTokenRules.NewToken();
        Assert.Equal(ApiTokenRules.HashToken(t), ApiTokenRules.HashToken(t));
        Assert.NotEqual(t, ApiTokenRules.HashToken(t));
        Assert.Equal(64, ApiTokenRules.HashToken(t).Length);
        Assert.Equal(ApiTokenRules.HashToken(t).ToLowerInvariant(), ApiTokenRules.HashToken(t));
    }

    [Fact]
    public void NewTokenId_IsShortUniqueHex()
    {
        string a = ApiTokenRules.NewTokenId();
        Assert.Equal(16, a.Length);
        Assert.NotEqual(a, ApiTokenRules.NewTokenId());
    }

    // ───────────────────────────── name rules ─────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Name_IsRequired(string? raw) => Assert.NotNull(ApiTokenRules.NameProblem(raw));

    [Fact]
    public void Name_TrimsAndRejectsOverlongAndControlCharacters()
    {
        Assert.Null(ApiTokenRules.NameProblem("  CI deploy  "));
        Assert.Equal("CI deploy", ApiTokenRules.NormalizeName("  CI deploy  "));
        Assert.NotNull(ApiTokenRules.NameProblem(new string('x', ApiTokenRules.MaxNameLength + 1)));
        Assert.Null(ApiTokenRules.NameProblem(new string('x', ApiTokenRules.MaxNameLength)));
        Assert.NotNull(ApiTokenRules.NameProblem("line\nbreak"));
        Assert.Null(ApiTokenRules.NormalizeName("   "));
    }

    // ───────────────────────────── expiry rules ─────────────────────────────

    [Fact]
    public void Expiry_BoundsAndDefault()
    {
        Assert.Null(ApiTokenRules.ExpiryProblem(null));
        Assert.Null(ApiTokenRules.ExpiryProblem(ApiTokenRules.MinExpiresInDays));
        Assert.Null(ApiTokenRules.ExpiryProblem(ApiTokenRules.MaxExpiresInDays));
        Assert.NotNull(ApiTokenRules.ExpiryProblem(0));
        Assert.NotNull(ApiTokenRules.ExpiryProblem(-5));
        Assert.NotNull(ApiTokenRules.ExpiryProblem(ApiTokenRules.MaxExpiresInDays + 1));

        DateTime now = new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(now.AddDays(ApiTokenRules.DefaultExpiresInDays), ApiTokenRules.ResolveExpiry(null, now));
        Assert.Equal(now.AddDays(7), ApiTokenRules.ResolveExpiry(7, now));
    }

    // ───────────────────────────── scope rules ─────────────────────────────

    [Fact]
    public void Scopes_AbsentMeansWholeProfile()
    {
        var (keys, problem) = ApiTokenRules.ResolveScopes(null, Held);
        Assert.Null(problem);
        Assert.Empty(keys);
        var (empty, problem2) = ApiTokenRules.ResolveScopes(Array.Empty<string>(), Held);
        Assert.Null(problem2);
        Assert.Empty(empty);
    }

    [Fact]
    public void Scopes_UnknownOrNonGrantableOrNotHeld_AreRefused()
    {
        Assert.NotNull(ApiTokenRules.ResolveScopes(new[] { "not.a.real.key" }, Held).Problem);
        Assert.NotNull(ApiTokenRules.ResolveScopes(new[] { "signed-in" }, Held).Problem);       // signed-in is a pseudo key
        Assert.NotNull(ApiTokenRules.ResolveScopes(new[] { "kliveagent.chat.send" }, Held).Problem); // a key the profile does not hold
        var (_, problem) = ApiTokenRules.ResolveScopes(new[] { "profiles.directory.view" }, Held);
        Assert.Null(problem);
    }

    [Fact]
    public void Scopes_AreFoldedWithImplications_AndCappedAtWhatTheProfileHolds()
    {
        // profiles.access.control implies profiles.directory.view (CorePerms.cs:60-62).
        var (keys, problem) = ApiTokenRules.ResolveScopes(new[] { "profiles.access.control" }, Held);
        Assert.Null(problem);
        Assert.Contains("profiles.access.control", keys);
        Assert.Contains("profiles.directory.view", keys);
        Assert.DoesNotContain("kliveapi.routes.read", keys);   // never wider than asked

        // A scope narrowed to what the profile still holds: the NOT-held key is refused outright.
        var narrow = new HashSet<string>(StringComparer.Ordinal) { "profiles.directory.view" };
        Assert.NotNull(ApiTokenRules.ResolveScopes(new[] { "profiles.access.control" }, narrow).Problem);
    }

    [Fact]
    public void Scopes_OverTheCap_AreRefused()
    {
        var asked = Enumerable.Range(0, ApiTokenRules.MaxScopes + 1).Select(i => "k" + i).ToArray();
        Assert.NotNull(ApiTokenRules.ResolveScopes(asked, Held).Problem);
    }

    // ───────────────────────────── store: issue / validate ─────────────────────────────

    [Fact]
    public void Store_IssueThenValidate_AndOnlyTheHashIsStored()
    {
        var store = NewStore();
        DateTime now = DateTime.UtcNow;
        var (token, record) = store.Issue("p1", "CI deploy", new[] { "profiles.directory.view" }, now.AddDays(30), "p1", now);

        Assert.StartsWith("kma_", token);
        Assert.Equal(record.TokenHash, ApiTokenRules.HashToken(token));
        string onDisk = File.ReadAllText(Path.Combine(dir, "api_tokens.json"));
        Assert.DoesNotContain(token, onDisk);
        Assert.Contains(record.TokenHash, onDisk);

        var ok = store.Validate(token, now);
        Assert.Same(record, ok.Token);
        Assert.Equal(AccessDenyReason.None, ok.Failure);

        Assert.Equal(AccessDenyReason.InvalidCredential, store.Validate("kma_nope", now).Failure);
        Assert.Equal(AccessDenyReason.InvalidCredential, store.Validate(token + "x", now).Failure);
    }

    [Fact]
    public void Store_RevokedAndExpired_FailWithTheSessionReasonsThePipelineExpects()
    {
        var store = NewStore();
        DateTime now = DateTime.UtcNow;
        var (token, record) = store.Issue("p1", "laptop", null, now.AddDays(1), "p1", now);

        Assert.Equal(AccessDenyReason.SessionExpired, store.Validate(token, now.AddDays(2)).Failure);
        Assert.NotNull(store.Validate(token, now.AddMinutes(5)).Token);

        Assert.True(store.Revoke(record.TokenId, "p1", "test"));
        Assert.Equal(AccessDenyReason.SessionRevoked, store.Validate(token, now).Failure);
        Assert.False(store.Revoke(record.TokenId, "p1", "again"));   // idempotent
        Assert.False(record.IsActive(now));
    }

    [Fact]
    public void Store_Rotate_RevokesOldAndKeepsNameScopesAndExpiry()
    {
        var store = NewStore();
        DateTime now = DateTime.UtcNow;
        DateTime expires = now.AddDays(10);
        var (token, record) = store.Issue("p1", "deploy", new[] { "profiles.directory.view" }, expires, "p1", now);

        var rotated = store.Rotate(record.TokenId, "p1", now.AddMinutes(1));
        Assert.NotNull(rotated);
        Assert.NotEqual(token, rotated!.Value.Token);
        Assert.Equal("deploy", rotated.Value.Record.Name);
        Assert.Equal(record.Scopes, rotated.Value.Record.Scopes);
        Assert.Equal(expires, rotated.Value.Record.ExpiresUtc);
        Assert.Equal("Rotated", record.RevokeReason);

        Assert.Equal(AccessDenyReason.SessionRevoked, store.Validate(token, now.AddMinutes(2)).Failure);
        Assert.NotNull(store.Validate(rotated.Value.Token, now.AddMinutes(2)).Token);
        Assert.Null(store.Rotate(record.TokenId, "p1", now.AddMinutes(3)));   // old one is gone
    }

    [Fact]
    public void Store_RevokeAll_EndsEveryTokenOfOneProfileOnly()
    {
        var store = NewStore();
        DateTime now = DateTime.UtcNow;
        var (a1, _) = store.Issue("p1", "a", null, now.AddDays(5), "p1", now);
        var (a2, _) = store.Issue("p1", "b", null, now.AddDays(5), "p1", now);
        var (b1, _) = store.Issue("p2", "c", null, now.AddDays(5), "p2", now);

        Assert.Equal(2, store.RevokeAll("p1", "admin", "lockdown"));
        Assert.Null(store.Validate(a1, now).Token);
        Assert.Null(store.Validate(a2, now).Token);
        Assert.NotNull(store.Validate(b1, now).Token);
    }

    [Fact]
    public void Store_SurvivesRestart_AndKeepsEndedTokensLongEnoughToBeListed()
    {
        string path = Path.Combine(dir, "api_tokens.json");
        Directory.CreateDirectory(dir);
        var store = new ApiTokenStore(path, _ => { });
        DateTime now = DateTime.UtcNow;
        var (live, liveRec) = store.Issue("p1", "live", null, now.AddDays(5), "p1", now);
        var (dead, deadRec) = store.Issue("p1", "dead", null, now.AddDays(5), "p1", now);
        store.Revoke(deadRec.TokenId, "p1", "test");

        var reloaded = new ApiTokenStore(path, _ => { });
        reloaded.Load();
        Assert.NotNull(reloaded.Validate(live, now).Token);
        Assert.Equal(AccessDenyReason.SessionRevoked, reloaded.Validate(dead, now).Failure);
        Assert.NotNull(reloaded.Get(deadRec.TokenId));
        Assert.Single(reloaded.ForProfile("p1"));
        Assert.Equal(2, reloaded.ForProfile("p1", includeEnded: true).Count);
        Assert.Equal(1, reloaded.ActiveCount("p1"));
    }

    [Fact]
    public void Store_Touch_IsBatchedWithinAMinute()
    {
        var store = NewStore();
        DateTime now = new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var (_, record) = store.Issue("p1", "t", null, now.AddDays(5), "p1", now);
        Assert.Null(record.LastSeenUtc);

        store.Touch(record, now.AddSeconds(1));
        Assert.Equal(now.AddSeconds(1), record.LastSeenUtc);
        store.Touch(record, now.AddSeconds(30));           // same minute: no rewrite
        Assert.Equal(now.AddSeconds(1), record.LastSeenUtc);
        store.Touch(record, now.AddSeconds(90));           // later: recorded
        Assert.Equal(now.AddSeconds(90), record.LastSeenUtc);
    }

    [Fact]
    public void Store_Listings_ExposeNoTokenValue()
    {
        var store = NewStore();
        DateTime now = DateTime.UtcNow;
        var (token, _) = store.Issue("p1", "x", new[] { "profiles.directory.view" }, now.AddDays(5), "p1", now);
        Assert.DoesNotContain(store.All(), t => t.TokenHash == token);
        Assert.All(store.All(), t => Assert.NotEqual(token, t.TokenHash));
    }
}
