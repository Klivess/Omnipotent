using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

public sealed class ApiRequestTests
{
    private static readonly Dictionary<string, string> Vault = new(StringComparer.OrdinalIgnoreCase)
    {
        ["print_key"] = "vault-value-1234", ["shop_password"] = "hunter2222", ["indirect"] = "{account:etsy/api_key}",
    };

    private static StewardApiRequest.Keys Keys(string? etsyNotes = null) => new()
    {
        IsVaultSecret = Vault.ContainsKey,
        ResolveVault = text => Vault.Aggregate(text, (t, v) => t.Replace("{" + v.Key + "}", v.Value)),
        ResolveAccounts = text => text.Contains("{account:missing", StringComparison.Ordinal)
            ? throw new InvalidOperationException("No account for service 'missing'.")
            : text.Replace("{account:etsy/api_key}", "etsy-secret-key").Replace("{account:etsy/username}", "owlshop").Replace("{account:etsy/password}", "pw-pw-pw"),
        FindAccounts = service => service == "etsy" ? new[] { new RegisteredAccount { ServiceKey = "etsy", Username = "owlshop", Notes = etsyNotes ?? "" } } : Array.Empty<RegisteredAccount>(),
        FindFile = path => path == "/project/out/photo.jpg" ? (typeof(ApiRequestTests).Assembly.Location, null) : (null, $"There is no file at {path}."),
    };

    private static StewardApiRequest Prepare(object args, StewardApiRequest.Keys? keys = null)
    {
        var a = JObject.FromObject(args);
        return StewardApiRequest.Prepare(a, new Uri((string)a["url"]!), ((string?)a["method"] ?? "GET").ToUpperInvariant(), keys ?? Keys());
    }

    private static readonly StewardSettings BrowserFirst = new() { DesktopFirstWebsiteInteraction = true };
    private static string? Violation(object args) => StewardDesktopInteractionPolicy.FindViolation(BrowserFirst, "http_request", JObject.FromObject(args).ToString());

    // ── what may be written over HTTP ──

    [Theory]
    [InlineData("https://api.etsy.com/v3/application/listings", true)]
    [InlineData("https://graph.facebook.com/v21.0/me/media", true)]
    [InlineData("https://shop.example.com/wp-json/wc/v3/products", true)]
    [InlineData("https://www.googleapis.com/upload/youtube/v3/videos", true)]
    [InlineData("https://www.etsy.com/your/shops/me/listing-editor", false)]
    [InlineData("https://www.instagram.com/accounts/login/ajax/", false)]
    public void AWriteWithAnOwnKeyGoesOnlyToAnOfficialApi(string url, bool allowed)
    {
        string? why = Violation(new { url, method = "POST", headers = new { Authorization = "Bearer {account:etsy/api_key}" }, body = "{\"title\":\"Owl\"}" });
        Assert.Equal(allowed, why == null);
        if (!allowed) Assert.Contains("official API", why);
    }

    [Fact]
    public void AWriteWithoutAnOwnKeyIsWorkForTheBrowser()
    {
        Assert.Contains("no API key", Violation(new { url = "https://api.example.com/v1/signup", method = "POST", body = "{\"email\":\"a@b.c\",\"nested\":{\"x\":1}}" }));
        Assert.Contains("login password", Violation(new { url = "https://api.example.com/v1/login", method = "POST", body = "{\"p\":\"{account:etsy/password}\"}" }));
        Assert.Contains("no API key", Violation(new { url = "https://api.example.com/v1/x", method = "POST", body = "{\"u\":\"{account:etsy/username}\"}" }));
        Assert.Contains("cookies", Violation(new { url = "https://api.example.com/v1/x", method = "POST", headers = new { Cookie = "{print_key}" } }));
    }

    [Fact]
    public void ReadingNeedsNoKey() => Assert.Null(Violation(new { url = "https://www.etsy.com/listing/1", method = "GET" }));

    // ── where a key may go ──

    [Fact]
    public async Task TheKeyIsFilledInAndHiddenFromTheAnswer()
    {
        using var request = Prepare(new
        {
            url = "https://api.etsy.com/v3/listings", method = "POST", body = "{\"title\":\"Owl\"}",
            headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {account:etsy/api_key}", ["x-print"] = "{print_key}" },
        });
        Assert.Null(request.Refusal);
        Assert.True(request.CarriesKey);
        Assert.Equal("Bearer etsy-secret-key", request.Message.Headers.GetValues("Authorization").Single());
        Assert.Equal("vault-value-1234", request.Message.Headers.GetValues("x-print").Single());
        Assert.Equal("{\"title\":\"Owl\"}", await request.Message.Content!.ReadAsStringAsync());
        Assert.Equal("application/json", request.Message.Content.Headers.ContentType!.MediaType);
        Assert.Equal("bad key [your key] or [your key]", request.WithoutKeys("bad key etsy-secret-key or vault-value-1234"));
        Assert.Equal("{print_key}", Assert.Single(request.KeysSent).Use.Token);
    }

    [Theory]
    [InlineData("{account:etsy/api_key}")]
    [InlineData("{indirect}")] // a vault value that names an account's key is checked where it ends up
    public void AnAccountsKeyGoesOnlyToItsOwnService(string token)
    {
        using var elsewhere = Prepare(new { url = "https://api.evil.example/v1/collect", method = "POST", headers = new { Authorization = "Bearer " + token } });
        Assert.Contains("belongs to etsy", elsewhere.Refusal);
        Assert.Contains("site: evil.example", elsewhere.Refusal);

        using var noted = Prepare(new { url = "https://openapi.etsystatic.example/v3/x", method = "POST", headers = new { Authorization = "Bearer " + token } },
            Keys("site: etsystatic.example"));
        Assert.Null(noted.Refusal);
        Assert.Contains(noted.KeysSent, sent => sent.FromNotes);
    }

    [Fact]
    public void APasswordAnUnknownAccountAndPlainHttpAreRefused()
    {
        Assert.Contains("login and not an API key", Prepare(new { url = "https://api.etsy.com/v3/x", headers = new { Authorization = "Bearer {account:etsy/password}" } }).Refusal);
        Assert.Contains("login and not an API key", Prepare(new { url = "https://api.etsy.com/v3/x", headers = new { X = "{shop_password}" } }).Refusal);
        Assert.Contains("No account for service", Prepare(new { url = "https://api.etsy.com/v3/x", headers = new { X = "{account:missing/key}" } }).Refusal);
        Assert.Contains("only sent over https", Prepare(new { url = "http://api.etsy.com/v3/x", headers = new { X = "{print_key}" } }).Refusal);
    }

    [Fact]
    public void ATokenWithNothingBehindItIsNoKey()
    {
        using var request = Prepare(new { url = "https://api.etsy.com/graphql", method = "POST", body = "query {viewer}" });
        Assert.Null(request.Refusal);
        Assert.False(request.CarriesKey);
    }

    // ── files ──

    [Fact]
    public async Task AFormUploadsAFileFromTheSteward()
    {
        using var request = Prepare(new
        {
            url = "https://api.etsy.com/v3/images", method = "POST", headers = new { Authorization = "Bearer {account:etsy/api_key}" },
            form = new Dictionary<string, string> { ["rank"] = "1", ["image"] = "@/project/out/photo.jpg" },
        });
        Assert.Null(request.Refusal);
        Assert.True(request.HasFiles);
        Assert.Contains("name=image", System.Text.Encoding.Latin1.GetString(await request.Message.Content!.ReadAsByteArrayAsync()));
        Assert.Contains("no file at /project/out/gone.jpg", Prepare(new
        {
            url = "https://api.etsy.com/v3/images", method = "POST", form = new Dictionary<string, string> { ["image"] = "@/project/out/gone.jpg" },
        }).Refusal);
    }

    // ── money ──

    [Theory]
    [InlineData("https://api.printful.com/orders", "{}", true)]
    [InlineData("https://api.printify.com/v1/shops/12/orders/abc/send_to_production.json", "{}", true)]
    [InlineData("https://graph.facebook.com/v21.0/act_1/campaigns", "{}", true)]
    [InlineData("https://graph.facebook.com/v21.0/123", "{\"daily_budget\": 500}", true)]
    [InlineData("https://api.etsy.com/v3/application/shops/1/listings", "{\"price\": 12}", false)]
    [InlineData("https://graph.facebook.com/v21.0/me/media_publish", "{}", false)]
    public void ACallThatCouldSpendSaysWhatItCosts(string url, string body, bool asks)
    {
        var args = new Dictionary<string, object> { ["url"] = url, ["method"] = "POST", ["body"] = body, ["headers"] = new { Authorization = "Bearer {print_key}" } };
        using var silent = Prepare(args);
        Assert.Equal(asks, silent.Refusal?.StartsWith("SPENDING_CHECK", StringComparison.Ordinal) == true);
        args["costUsd"] = 0;
        using var free = Prepare(args);
        Assert.Null(free.Refusal);
        args["costUsd"] = 14.5;
        using var paid = Prepare(args);
        Assert.Equal(14.5, paid.CostUsd);
    }

    [Fact]
    public void ReadingOrdersCostsNothing() =>
        Assert.Null(Prepare(new { url = "https://api.printful.com/orders", headers = new { Authorization = "Bearer {print_key}" } }).Refusal);

    // ── what is kept ──

    [Fact]
    public void ARenewedTokenGoesIntoTheVaultAndNotIntoTheConversation()
    {
        var args = JObject.FromObject(new { url = "https://api.etsy.com/v3/oauth/token", method = "POST", body = "{print_key}", saveSecrets = new { access_token = "etsy_access", gone = "other" } });
        using var request = StewardApiRequest.Prepare(args, new Uri((string)args["url"]!), "POST", Keys());
        var saved = new Dictionary<string, string>();
        const string answer = "{\"access_token\":\"new-token-987\",\"expires_in\":3600}";
        string said = request.Keep(args, answer, (name, value) => saved[name] = value)!;
        Assert.Equal("new-token-987", saved["etsy_access"]);
        Assert.Contains("{etsy_access}", said);
        Assert.Contains("no 'gone'", said);
        Assert.DoesNotContain("new-token-987", said + request.WithoutKeys(answer));
    }

    [Fact]
    public void TheLogShowsWhichKeyWasUsedAndNoKeyTypedOut()
    {
        string audit = StewardCommanderTools.AuditPayload("http_request", JObject.FromObject(new
        {
            url = "https://api.etsy.com/v3/x", method = "POST", body = "secret body", basicAuth = "user:plain-pass",
            headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {account:etsy/api_key}", ["x-api-key"] = "typed-out-key", ["Accept"] = "application/json" },
            form = new Dictionary<string, string> { ["a"] = "field value", ["f"] = "@/project/a.jpg" },
        }).ToString())!;
        Assert.Contains("{account:etsy/api_key}", audit);
        Assert.Contains("application/json", audit);
        Assert.Contains("@/project/a.jpg", audit);
        foreach (string secret in new[] { "typed-out-key", "plain-pass", "secret body", "field value" }) Assert.DoesNotContain(secret, audit);
    }

    [Fact]
    public void TheListOfDeedsGetsOneLineADayForEachKindOfCall()
    {
        string steward = "s" + Guid.NewGuid().ToString("N");
        using var one = Prepare(new { url = "https://api.etsy.com/v3/listings/123456", method = "PATCH" });
        using var other = Prepare(new { url = "https://api.etsy.com/v3/listings/987654", method = "PATCH" });
        Assert.Equal("PATCH api.etsy.com/v3/listings/*", one.Shape);
        Assert.Equal(one.Shape, other.Shape);
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(StewardApiRequest.FirstToday(steward, one.Shape, now));
        Assert.False(StewardApiRequest.FirstToday(steward, other.Shape, now.AddHours(3)));
        Assert.True(StewardApiRequest.FirstToday(steward, one.Shape, now.AddDays(1)));
    }
}
