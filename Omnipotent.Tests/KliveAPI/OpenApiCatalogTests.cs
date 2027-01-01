using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAPI;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.KliveAPI;

/// <summary>
/// GET /openapi.json and GET /api-catalog are rendered from the live route table by the pure
/// renderer <c>Omnipotent.Services.KliveAPI.OpenApiCatalog</c>. These pin its contract without a
/// host: valid OpenAPI 3.1, one operation per HTTP route, lowercased methods, unique/stable
/// operationIds, WebSocket routes kept out of `paths` (and listed in x-kliveapi-websockets), the
/// permission extension on every operation, no invented schemas, and byte-identical output for
/// the same route list whatever order the table hands it over in.
/// </summary>
public sealed class OpenApiCatalogTests
{
    private static ApiService.RouteDescriptor Route(string path, string method, PermissionDef permission,
        string kind = "route") => new(path, method, kind, permission);

    private static List<ApiService.RouteDescriptor> Sample() => new()
    {
        Route("/allRoutes", "GET", SystemPerms.ApiRoutesRead),
        Route("/ping", "GET", Perms.Public),
        Route("/KliveAPI/cache/clear", "POST", SystemPerms.ApiCacheManage),
        Route("/klivellm/settings", "GET", SystemPerms.ApiRoutesRead),
        Route("/klivellm/settings", "POST", SystemPerms.ApiCacheManage),
        Route("/", "GET", Perms.Public),
        Route("/api/omnitrader/terminal/chart", "GET", SystemPerms.ApiRoutesRead),
        Route("/klivechat/ws", "WS", SystemPerms.ApiRoutesRead, "websocket"),
        Route("/demiurge/events/stream", "GET", Perms.SignedIn, "streaming"),
    };

    private static JObject Doc(IEnumerable<ApiService.RouteDescriptor>? routes = null)
        => JObject.Parse(OpenApiCatalog.BuildOpenApi((routes ?? Sample()).ToList()));

    // ── document shape ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Output_Is_Valid_Json_OpenApi_31_With_Servers_And_Auth_Scheme()
    {
        var doc = Doc();

        Assert.Equal("3.1.0", (string?)doc["openapi"]);
        Assert.Equal("KliveAPI", (string?)doc["info"]?["title"]);
        Assert.Equal("1.0.0", (string?)doc["info"]?["version"]);
        Assert.Equal("https://klive.dev", (string?)doc["servers"]?[0]?["url"]);

        var scheme = doc["components"]?["securitySchemes"]?["kliveAuth"];
        Assert.NotNull(scheme);
        Assert.Equal("apiKey", (string?)scheme!["type"]);
        Assert.Equal("header", (string?)scheme["in"]);
        Assert.Equal("Authorization", (string?)scheme["name"]);
    }

    [Fact]
    public void One_Operation_Per_Http_Route_And_Lowercased_Method_Keys()
    {
        var sample = Sample();
        var doc = Doc(sample);

        int expectedOperations = sample.Count(r => r.Method != "WS");
        var paths = (JObject)doc["paths"]!;
        Assert.Equal(expectedOperations, paths.Properties().Sum(p => ((JObject)p.Value).Count));

        // every operation key is a lowercased HTTP method
        var allowed = new HashSet<string> { "get", "post", "put", "patch", "delete", "options", "head" };
        foreach (var p in paths.Properties())
            foreach (var op in ((JObject)p.Value).Properties())
                Assert.Contains(op.Name, allowed);

        // the two-method path holds both operations on ONE path object
        var settings = (JObject)paths["/klivellm/settings"]!;
        Assert.NotNull(settings["get"]);
        Assert.NotNull(settings["post"]);
    }

    [Fact]
    public void OperationId_Is_Present_Unique_And_Follows_The_Documented_Formula()
    {
        var doc = Doc();
        var ids = new List<string>();
        foreach (var p in ((JObject)doc["paths"]!).Properties())
            foreach (var op in ((JObject)p.Value).Properties())
                ids.Add((string)op.Value["operationId"]!);

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("get_allRoutes", ids);
        Assert.Contains("post_KliveAPI_cache_clear", ids);
        Assert.Contains("get_root", ids);

        Assert.Equal("get_api_x_id", OpenApiCatalog.OperationId("GET", "/api/x/{id}"));
        Assert.Equal("get_root", OpenApiCatalog.OperationId("GET", "/"));
        Assert.Equal("post_a_b", OpenApiCatalog.OperationId("post", "/a//b/"));
        // deterministic (no Guid, no counter that leaks across calls)
        Assert.Equal(OpenApiCatalog.OperationId("GET", "/a/b"), OpenApiCatalog.OperationId("GET", "/a/b"));
    }

    [Fact]
    public void Permission_Extension_And_Security_Are_On_Every_Operation()
    {
        var doc = Doc();
        var paths = (JObject)doc["paths"]!;

        var allRoutes = (JObject)paths["/allRoutes"]!["get"]!;
        Assert.Equal("system.api.routes.read", (string?)allRoutes["x-kliveapi-permission"]?["key"]);
        Assert.Equal("List API routes", (string?)allRoutes["x-kliveapi-permission"]?["title"]);
        Assert.Equal("Read", (string?)allRoutes["x-kliveapi-permission"]?["tier"]);
        Assert.Equal("Standard", (string?)allRoutes["x-kliveapi-permission"]?["kind"]);
        Assert.NotNull(allRoutes["security"]?[0]?["kliveAuth"]);

        // a Public route needs no credential
        var ping = (JObject)paths["/ping"]!["get"]!;
        Assert.Equal("public", (string?)ping["x-kliveapi-permission"]?["key"]);
        Assert.Empty((JArray)ping["security"]!);

        // SignedIn keeps the credential requirement
        var stream = (JObject)paths["/demiurge/events/stream"]!["get"]!;
        Assert.NotNull(stream["security"]?[0]?["kliveAuth"]);
        Assert.Equal("streaming", (string?)stream["x-kliveapi-kind"]);
    }

    [Fact]
    public void No_Operation_Invents_A_Schema()
    {
        var doc = Doc();
        foreach (var p in ((JObject)doc["paths"]!).Properties())
            foreach (var op in ((JObject)p.Value).Properties())
            {
                Assert.Equal("undeclared", (string?)op.Value["x-kliveapi-schema-status"]);
                Assert.Null(op.Value["requestBody"]);
                Assert.Null(op.Value["parameters"]);
                Assert.NotNull(op.Value["responses"]?["default"]);
            }
    }

    [Fact]
    public void WebSocket_Routes_Are_Not_Operations_But_Are_Listed_With_Their_Permission()
    {
        var doc = Doc();

        Assert.Null(doc["paths"]?["/klivechat/ws"]);
        var sockets = (JArray)doc["x-kliveapi-websockets"]!;
        Assert.Single(sockets);
        Assert.Equal("/klivechat/ws", (string?)sockets[0]?["path"]);
        Assert.Equal("system.api.routes.read", (string?)sockets[0]?["x-kliveapi-permission"]?["key"]);
    }

    // ── determinism ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Two_Calls_On_The_Same_List_Are_Byte_Identical()
    {
        Assert.Equal(
            OpenApiCatalog.BuildOpenApi(Sample().ToList()),
            OpenApiCatalog.BuildOpenApi(Sample().ToList()),
            StringComparer.Ordinal);
        Assert.Equal(
            OpenApiCatalog.BuildManifest(Sample().ToList()),
            OpenApiCatalog.BuildManifest(Sample().ToList()),
            StringComparer.Ordinal);
    }

    [Fact]
    public void A_Shuffled_Or_Reversed_Input_Produces_The_Same_Document()
    {
        var expected = OpenApiCatalog.BuildOpenApi(Sample().ToList());

        var shuffled = Sample();
        var random = new Random(1337);
        for (int i = shuffled.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }

        Assert.Equal(expected, OpenApiCatalog.BuildOpenApi(shuffled), StringComparer.Ordinal);
        Assert.Equal(expected, OpenApiCatalog.BuildOpenApi(Sample().AsEnumerable().Reverse().ToList()), StringComparer.Ordinal);
    }

    [Fact]
    public void No_Timestamp_Appears_In_The_Document()
    {
        string json = OpenApiCatalog.BuildOpenApi(Sample().ToList());
        Assert.DoesNotContain(DateTime.UtcNow.ToString("yyyy-MM-dd"), json);
        Assert.DoesNotContain("generatedAt", json);
        Assert.DoesNotContain("timestamp", json);
    }

    [Fact]
    public void Empty_Route_List_Is_A_Valid_Empty_Document()
    {
        var doc = Doc(new List<ApiService.RouteDescriptor>());

        Assert.Equal("3.1.0", (string?)doc["openapi"]);
        Assert.Equal(0, ((JObject)doc["paths"]!).Count);
        Assert.Empty((JArray)doc["x-kliveapi-websockets"]!);
        Assert.Equal("[]", OpenApiCatalog.BuildManifest(new List<ApiService.RouteDescriptor>()));
    }

    // ── the compact manifest ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Manifest_Has_One_Sorted_Row_Per_Route_Including_WebSocket()
    {
        var sample = Sample();
        var rows = JArray.Parse(OpenApiCatalog.BuildManifest(sample));

        Assert.Equal(sample.Count, rows.Count);
        var paths = rows.Select(r => (string)r["path"]!).ToList();
        Assert.Equal(paths.OrderBy(p => p, StringComparer.Ordinal).ToList(), paths);

        var allRoutes = rows.First(r => (string?)r["path"] == "/allRoutes");
        Assert.Equal("GET", (string?)allRoutes["method"]);
        Assert.Equal("route", (string?)allRoutes["kind"]);
        Assert.Equal("system.api.routes.read", (string?)allRoutes["permission"]);
        Assert.Equal("List API routes", (string?)allRoutes["permissionTitle"]);
        Assert.Equal("Read", (string?)allRoutes["tier"]);
        Assert.False((bool)allRoutes["sensitive"]!);

        var socket = rows.First(r => (string?)r["path"] == "/klivechat/ws");
        Assert.Equal("WS", (string?)socket["method"]);
        Assert.Equal("websocket", (string?)socket["kind"]);
    }

    // ── a parameter-ish path ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_Path_With_A_Brace_Segment_Still_Yields_A_Valid_Operation()
    {
        var routes = new List<ApiService.RouteDescriptor>
        {
            Route("/api/things/{id}", "GET", SystemPerms.ApiRoutesRead),
        };
        var doc = Doc(routes);

        var op = (JObject)((JObject)doc["paths"]!)["/api/things/{id}"]!["get"]!;
        Assert.Equal("get_api_things_id", (string?)op["operationId"]);
        Assert.Equal("system.api.routes.read", (string?)op["x-kliveapi-permission"]?["key"]);
    }
}
