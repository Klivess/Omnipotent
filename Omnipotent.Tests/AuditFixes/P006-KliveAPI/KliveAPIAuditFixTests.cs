using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI.Caching;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.P006_KliveAPI;

/// <summary>Pins the KliveAPI fixes from the P006 audit package.</summary>
public sealed class KliveAPIAuditFixTests
{
    // ── I0891: a failed start retries with backoff ──

    [Fact]
    public void Start_Retries_Back_Off_To_Five_Minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), ApiService.StartRetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(30), ApiService.StartRetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(240), ApiService.StartRetryDelay(5));
        Assert.Equal(TimeSpan.FromSeconds(300), ApiService.StartRetryDelay(6));
        Assert.Equal(TimeSpan.FromSeconds(300), ApiService.StartRetryDelay(1000));
    }

    // ── I0889: CreateRoute has a default body limit ──

    [Fact]
    public async Task CreateRoute_Limits_Public_Bodies_To_One_MB_And_Signed_In_Bodies_To_One_GB()
    {
        var api = new ApiService();
        await api.CreateRoute("/open", _ => Task.CompletedTask, HttpMethod.Post, Perms.Public);
        await api.CreateRoute("/member", _ => Task.CompletedTask, HttpMethod.Post, Perms.SignedIn);

        Assert.Equal(ApiService.DefaultPublicMaxBodyBytes, api.ControllerLookup["/open"].maxBodyBytes);
        Assert.Equal(ApiService.DefaultMaxBodyBytes, api.ControllerLookup["/member"].maxBodyBytes);
    }

    [Fact]
    public async Task Anonymous_Body_Over_The_Public_Limit_Is_A_413_And_Never_Reaches_The_Handler()
    {
        var api = new ApiService();
        bool reached = false;
        await api.CreateRoute("/open", req => { reached = true; return req.ReturnResponse("{}", "application/json"); }, HttpMethod.Post, Perms.Public);

        // Only the headers are sent: the limit is enforced from Content-Length before a byte is read.
        var context = await RawPostAsync("/open", ApiService.DefaultPublicMaxBodyBytes + 1, 0);
        await ProcessAsync(api, context);

        Assert.Equal(413, context.Response.StatusCode);
        Assert.False(reached);
    }

    // ── I0888: a POST to no route reads at most a bounded prefix ──

    [Fact]
    public async Task Body_Prefix_Stops_At_The_Limit_And_Says_The_Body_Was_Longer()
    {
        using var longer = new MemoryStream(new byte[200_000]);
        var (prefix, complete) = await ApiService.ReadRequestBodyPrefixAsync(longer, 65536);
        Assert.Equal(65536, prefix.Length);
        Assert.False(complete);
        Assert.True(longer.Position <= 65536 + 16 * 1024);

        using var exact = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}"));
        var (whole, done) = await ApiService.ReadRequestBodyPrefixAsync(exact, 65536);
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(whole));
        Assert.True(done);
    }

    [Fact]
    public async Task Post_To_No_Route_Is_Still_A_404()
    {
        var api = new ApiService();
        // Declares 2 GB but sends 70 KB: only the stored prefix is read, nothing is sized from the declaration.
        var context = await RawPostAsync("/nowhere", 2_000_000_000, 70_000);
        await ProcessAsync(api, context);
        Assert.Equal(404, context.Response.StatusCode);
    }

    // ── I0890: secret request bodies are not kept by OmniDefence ──

    [Fact]
    public void Credential_Route_Bodies_Are_Dropped_Whole()
    {
        var (text, redacted) = ApiService.RedactRequestBodyForAudit("/KMProfiles/Login", "{\"value\":\"hunter2\"}", "application/json");
        Assert.Null(text);
        Assert.True(redacted);

        (text, redacted) = ApiService.RedactRequestBodyForAudit("/kmprofiles/attemptlogin/", "\"hunter2\"", "application/json");
        Assert.Null(text);
        Assert.True(redacted);
    }

    [Fact]
    public void Secret_Fields_Are_Masked_And_Everything_Else_Kept()
    {
        string body = "{\"name\":\"Ana\",\"password\":\"hunter2\",\"app\":{\"appSecret\":\"s3\",\"maxTokens\":500},\"access_token\":\"t\",\"nextPage\":2}";
        var (text, redacted) = ApiService.RedactRequestBodyForAudit("/KMProfiles/create", body, "application/json");

        Assert.True(redacted);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("s3", text);
        Assert.Contains("\"name\":\"Ana\"", text);
        Assert.Contains("\"maxTokens\":500", text);
        Assert.Contains("\"nextPage\":2", text);

        var (plain, untouched) = ApiService.RedactRequestBodyForAudit("/x", "{\"title\":\"hello\"}", "application/json");
        Assert.False(untouched);
        Assert.Equal("{\"title\":\"hello\"}", plain);
    }

    [Fact]
    public void Form_Bodies_And_Unparseable_Text_With_A_Secret_Are_Redacted()
    {
        var (form, formRedacted) = ApiService.RedactRequestBodyForAudit("/x", "user=ana&password=hunter2", "application/x-www-form-urlencoded");
        Assert.True(formRedacted);
        Assert.Equal("user=ana&password=" + ApiService.RedactedValue, form);

        var (truncated, truncatedRedacted) = ApiService.RedactRequestBodyForAudit("/x", "{\"password\":\"hunt", "application/json");
        Assert.Null(truncated);
        Assert.True(truncatedRedacted);
    }

    [Fact]
    public void Router_Key_Body_Is_Dropped_Whole()
    {
        var (text, redacted) = ApiService.RedactRequestBodyForAudit("/klivellm/routers/key", "{\"id\":\"groq\",\"key\":\"gsk_abc\"}", "application/json");
        Assert.Null(text);
        Assert.True(redacted);
    }

    // ── I0896: tokens in the query string and in headers are masked ──

    [Fact]
    public void Hook_Token_Headers_Are_Masked()
    {
        string? json = ApiService.CaptureHeadersJson(new System.Collections.Specialized.NameValueCollection
        {
            { "X-Steward-Hook-Token", "hook-one" },
            { "X-Project-Hook-Token", "hook-two" },
            { "X-Api-Key", "key-three" },
            { "Authorization", "kms_four" },
            { "User-Agent", "curl/8" },
        });

        foreach (string secret in new[] { "hook-one", "hook-two", "key-three", "kms_four" }) Assert.DoesNotContain(secret, json);
        Assert.Contains("X-Steward-Hook-Token", json);
        Assert.Contains("curl/8", json);
    }

    [Fact]
    public void Query_Secrets_Are_Masked()
    {
        Assert.Equal("?authorization=" + ApiService.RedactedValue + "&tab=2", ApiService.RedactQueryForAudit("?authorization=kms_abc&tab=2"));
        Assert.Equal("?stewardID=1&hookID=2&token=" + ApiService.RedactedValue, ApiService.RedactQueryForAudit("?stewardID=1&hookID=2&token=secret"));
        Assert.Equal("?q=hello&page=3", ApiService.RedactQueryForAudit("?q=hello&page=3"));
        Assert.Equal("https://klive.uk/shared/solve?token=" + ApiService.RedactedValue + "#x",
            ApiService.RedactUrlForAudit("https://klive.uk/shared/solve?token=abc#x"));
    }

    // ── I0894: /redirect only sends browsers to this site or the website, with a 302 ──

    [Theory]
    [InlineData("/omniscience", "/omniscience")]
    [InlineData("https://klive.uk/profile", "https://klive.uk/profile")]
    [InlineData("https://app.klive.dev/x", "https://app.klive.dev/x")]
    [InlineData("https://evil.example/", null)]
    [InlineData("//evil.example", null)]
    [InlineData("/\\evil.example", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("');alert(1);//", null)]
    [InlineData("https://klive.uk.evil.example/", null)]
    [InlineData("http://klive.uk/", null)]
    public void Redirect_Targets_Are_Limited_To_Own_Sites(string requested, string? expected)
    {
        Assert.Equal(expected, ApiService.SafeRedirectTarget(requested));
    }

    [Fact]
    public async Task Redirect_Route_Answers_A_302_Or_A_400()
    {
        var api = new ApiService();
        await api.CreateRoute("/redirect", ApiService.HandleRedirectRequest, HttpMethod.Get, Perms.Public);

        using var ok = await SendAsync(api, new HttpRequestMessage(HttpMethod.Get, "/redirect?redirectURL=%2Fhome"));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Equal("/home", ok.Headers.Location?.OriginalString);

        using var bad = await SendAsync(api, new HttpRequestMessage(HttpMethod.Get, "/redirect?redirectURL=%27)%3Balert(1)%3B%2F%2F"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.DoesNotContain("<script", await bad.Content.ReadAsStringAsync());
    }

    // ── I0897: only the website's own origins mark a request as website traffic ──

    [Theory]
    [InlineData("https://klive.uk", true)]
    [InlineData("https://klive.uk/omniscience?x=1", true)]
    [InlineData("https://www.klive.dev/", true)]
    [InlineData("http://localhost:3000/", true)]
    [InlineData("x", false)]
    [InlineData("https://evil.example/klive.uk", false)]
    [InlineData("https://notklive.uk/", false)]
    [InlineData(null, false)]
    public void Website_Origins_Are_Recognised_By_Host(string? url, bool expected)
    {
        Assert.Equal(expected, ApiService.IsKnownSiteUrl(url));
    }

    [Fact]
    public void Passwords_And_Session_Tokens_Are_Told_Apart()
    {
        Assert.True(ApiService.IsPasswordCredential("hunter2"));
        Assert.True(ApiService.IsPasswordCredential("Bearer hunter2"));
        Assert.False(ApiService.IsPasswordCredential("Bearer kms_abcdef"));
        Assert.False(ApiService.IsPasswordCredential(null));
        Assert.False(ApiService.IsPasswordCredential("  "));
    }

    // ── I0898: plain HTTP is for this machine and the local network ──

    [Fact]
    public void Plain_Http_Is_Refused_From_The_Internet_Except_Ping()
    {
        var publicIp = IPAddress.Parse("203.0.113.7");
        Assert.False(ApiService.IsPlainHttpAllowed(publicIp, "/KMProfiles/Login", allowFromInternet: false));
        Assert.True(ApiService.IsPlainHttpAllowed(publicIp, "/ping", allowFromInternet: false));
        Assert.True(ApiService.IsPlainHttpAllowed(publicIp, "/KMProfiles/Login", allowFromInternet: true));
        Assert.True(ApiService.IsPlainHttpAllowed(IPAddress.Loopback, "/x", false));
        Assert.True(ApiService.IsPlainHttpAllowed(IPAddress.Parse("192.168.1.20"), "/x", false));
        Assert.True(ApiService.IsPlainHttpAllowed(IPAddress.Parse("::ffff:10.0.0.5"), "/x", false));
        Assert.True(ApiService.IsPlainHttpAllowed(IPAddress.Parse("fd00::1"), "/x", false));
        Assert.False(ApiService.IsPlainHttpAllowed(IPAddress.Parse("2001:db8::1"), "/x", false));
        Assert.False(ApiService.IsPlainHttpAllowed(null, "/x", false));
    }

    // ── I0899: a cached answer built with a temporary grant ends when the grant does ──

    [Fact]
    public void A_Lapsing_Grant_Bounds_The_Cached_Answer_By_A_Clock_Bucket()
    {
        DateTime now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var profile = new KMProfileManager.KMProfile
        {
            UserID = "p1",
            CanLogin = true,
            Grants = new List<PermissionGrant>
            {
                new() { Key = "a", ExpiresUtc = now.AddMinutes(10) },
                new() { Key = "b" },
            },
        };

        var scope = CacheDeps.OpenScope();
        try { ApiService.NoteAccessExpiry(profile, now); }
        finally { CacheDeps.Seal(scope); }

        var clockKeys = scope.SnapshotReads().Keys.Where(k => k.StartsWith("clock:", StringComparison.Ordinal)).ToList();
        string clock = Assert.Single(clockKeys);
        long ticks = long.Parse(clock["clock:".Length..]);
        Assert.True(TimeSpan.FromTicks(ticks) <= TimeSpan.FromMinutes(10));
        Assert.Null(scope.UncacheableReason);

        var lapsing = CacheDeps.OpenScope();
        try
        {
            profile.Grants[0].ExpiresUtc = now.AddSeconds(2);
            ApiService.NoteAccessExpiry(profile, now);
        }
        finally { CacheDeps.Seal(lapsing); }
        Assert.NotNull(lapsing.UncacheableReason);

        var permanent = CacheDeps.OpenScope();
        try
        {
            profile.Grants.RemoveAt(0);
            ApiService.NoteAccessExpiry(profile, now);
        }
        finally { CacheDeps.Seal(permanent); }
        Assert.Equal(0, permanent.ReadCount);
        Assert.Null(permanent.UncacheableReason);
    }

    // ── I0908: HEAD never builds or writes a binary body ──

    [Fact]
    public async Task Head_On_A_Binary_Route_Is_Headers_Only_And_Never_Loads_The_Payload()
    {
        var api = new ApiService();
        int loads = 0;
        await api.CreateRoute("/render", req => req.ReturnValidatedBinaryResponse("W/\"v1\"",
            () => { loads++; return Task.FromResult(new byte[] { 1, 2, 3 }); }, "image/png", "private, no-cache"), HttpMethod.Get, Perms.Public);
        await api.CreateRoute("/bytes", req => req.ReturnBinaryResponse(new byte[5000], "application/octet-stream"), HttpMethod.Get, Perms.Public);

        using var head = await SendAsync(api, new HttpRequestMessage(HttpMethod.Head, "/render"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, loads);

        using var headBytes = await SendAsync(api, new HttpRequestMessage(HttpMethod.Head, "/bytes"));
        Assert.Equal(HttpStatusCode.OK, headBytes.StatusCode);
        Assert.Empty(await headBytes.Content.ReadAsByteArrayAsync());
    }

    // ── I0909: an unhandled exception's text stays in the log ──

    [Fact]
    public async Task Unhandled_Exception_Text_Is_Not_Returned_To_The_Caller()
    {
        var api = new ApiService();
        await api.CreateRoute("/boom", _ => throw new IOException(@"C:\Omnipotent\SavedData\secret.db is locked"), HttpMethod.Get, Perms.Public);

        using var response = await SendAsync(api, new HttpRequestMessage(HttpMethod.Get, "/boom?authorization=kms_secret"));
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("SavedData", body);
        Assert.DoesNotContain("kms_secret", body);
        Assert.Contains("ErrorId", body);
    }

    private static readonly List<IDisposable> RawConnections = new();

    /// <summary>A POST written straight to a socket, so a test controls Content-Length and how much body follows.</summary>
    private static async Task<HttpListenerContext> RawPostAsync(string path, long declaredLength, int bodyBytes)
    {
        int port = FreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var tcp = new TcpClient();
        lock (RawConnections) { RawConnections.Add(listener); RawConnections.Add(tcp); }
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        byte[] head = Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: application/octet-stream\r\nContent-Length: {declaredLength}\r\n\r\n");
        await tcp.GetStream().WriteAsync(head);
        if (bodyBytes > 0) await tcp.GetStream().WriteAsync(new byte[bodyBytes]);
        return await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task ProcessAsync(ApiService api, HttpListenerContext context)
    {
        var process = (Task)typeof(ApiService).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api, [context, 0L])!;
        await process.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task<HttpResponseMessage> SendAsync(ApiService api, HttpRequestMessage request)
    {
        int port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        Task<HttpResponseMessage> responseTask = client.SendAsync(request);
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var process = (Task)typeof(ApiService).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api, [context, 0L])!;
        await process.WaitAsync(TimeSpan.FromSeconds(20));
        return await responseTask.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
