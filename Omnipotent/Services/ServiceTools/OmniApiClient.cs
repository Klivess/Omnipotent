using System.Diagnostics;
using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.V2;

namespace Omnipotent.Services.ServiceTools;

/// <summary>
/// Calls Omnipotent's own HTTP routes over the loopback interface, authenticated as Klives.
///
/// Why HTTP to ourselves rather than an in-process call: a route handler is a
/// Func&lt;UserRequest, Task&gt; where UserRequest is a struct wrapping a live HttpListenerContext and
/// writes its own response into it. There is no way to invoke one without a real request, short of
/// refactoring the response sink out of UserRequest — which every one of the ~425 routes depends on.
/// A loopback request costs one localhost round trip and reaches all of them today, and it inherits
/// the whole pipeline for free: the permission ladder, the OmniDefence gate, and the response cache.
///
/// This is the only place in the process that calls its own API, and it is deliberate. The typed
/// registry stays the preferred path; this is the escape hatch for capability that exists only as a
/// route. Public-internet fetches are NOT this tool's job — that is web_fetch.
/// </summary>
public sealed class OmniApiClient
{
    // One shared client: the loopback listener is the same endpoint every time, and a per-call client
    // would burn ports. Generous timeout — some routes rebuild a cold cache entry.
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        // Never route a loopback call through a corporate/system proxy.
        UseProxy = false,
        AllowAutoRedirect = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    private static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "POST", "PUT", "DELETE", "PATCH"
    };

    private readonly Func<List<OmniService>> resolveServices;
    private readonly OmniToolAudit audit;
    private readonly Action<string>? log;

    public OmniApiClient(Func<List<OmniService>> resolveServices, OmniToolAudit audit, Action<string>? log = null)
    {
        this.resolveServices = resolveServices;
        this.audit = audit;
        this.log = log;
    }

    /// <summary>Response body budget, in tokens.</summary>
    public int ResultTokenBudget { get; set; } = 1200;

    /// <param name="goal">What the run was asked to do. When given, a route that deletes, spends or messages
    /// is called only if the goal asks for that; it is refused, never held for approval.</param>
    public async Task<OmniToolInvocation> ExecuteAsync(string? argumentsJson, CancellationToken ct, string? goal = null)
    {
        var stopwatch = Stopwatch.StartNew();

        JObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(argumentsJson) ? new JObject() : ParseArguments(argumentsJson);
        }
        catch (Exception ex)
        {
            return new OmniToolInvocation(false, new ToolArgumentError(ToolArgumentContract.InvalidJson, "$",
                $"Arguments were not valid JSON: {ex.Message}").ToToolResult());
        }

        var method = (args["method"]?.Value<string>() ?? "GET").Trim().ToUpperInvariant();
        if (!AllowedMethods.Contains(method))
            return new OmniToolInvocation(false, new ToolArgumentError(ToolArgumentContract.EnumMismatch, "$.method",
                $"'{method}' is not a supported HTTP method.",
                "Use one of: GET | POST | PUT | DELETE | PATCH.").ToToolResult());

        var path = args["path"]?.Value<string>()?.Trim() ?? "";
        var pathError = ValidatePath(path);
        if (pathError != null)
            return new OmniToolInvocation(false, pathError);

        bool mutating = method != "GET";
        var redacted = OmniToolResultFormatter.RedactArguments(args);

        var api = resolveServices()?.OfType<Services.KliveAPI.KliveAPI>().FirstOrDefault();
        if (api?.ControllerLookup == null)
            return new OmniToolInvocation(false, "KliveAPI is not running yet, so omni_api has no routes to call. Try again shortly.");
        var refusal = RouteRefusal(api.DescribeRoutes(), method, path, goal);
        if (refusal != null)
        {
            audit.Record(new OmniToolAuditEntry(DateTime.UtcNow, OmniToolCatalog.UniversalApiTool,
                $"{method} {path}", "KliveAPI", mutating, false, stopwatch.ElapsedMilliseconds, redacted, refusal));
            return new OmniToolInvocation(false, refusal, false, stopwatch.ElapsedMilliseconds);
        }

        var url = BuildUrl(path, args["query"] as JObject);

        var (password, authError) = ResolveKlivesCredential();
        if (authError != null)
            return new OmniToolInvocation(false, authError);

        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        request.Headers.TryAddWithoutValidation("Authorization", password);

        var body = args["body"];
        if (body != null && body.Type is not (JTokenType.Null or JTokenType.Undefined)
            && method is not "GET" and not "DELETE")
        {
            var payload = body.Type == JTokenType.String ? body.Value<string>() ?? "" : body.ToString(Newtonsoft.Json.Formatting.None);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            stopwatch.Stop();

            bool ok = response.IsSuccessStatusCode;
            var rendered = Render(response.StatusCode, text, response);

            audit.Record(new OmniToolAuditEntry(DateTime.UtcNow, OmniToolCatalog.UniversalApiTool,
                $"{method} {path}", "KliveAPI", mutating, ok, stopwatch.ElapsedMilliseconds, redacted,
                ok ? null : $"HTTP {(int)response.StatusCode}"));

            return new OmniToolInvocation(ok, rendered, false, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            var message = $"{method} {path} failed: {ex.GetType().Name}: {ex.Message}";
            log?.Invoke($"[ServiceTools] omni_api {message}");
            audit.Record(new OmniToolAuditEntry(DateTime.UtcNow, OmniToolCatalog.UniversalApiTool,
                $"{method} {path}", "KliveAPI", mutating, false, stopwatch.ElapsedMilliseconds, redacted, ex.Message));
            return new OmniToolInvocation(false, message, false, stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>Server-relative paths only. An absolute URL here would turn an internal, Klives-
    /// authenticated tool into an arbitrary outbound request that leaks the credential header.</summary>
    private static string? ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new ToolArgumentError(ToolArgumentContract.MissingRequired, "$.path",
                "'path' is required.", "A server-relative route path, e.g. \"/omniscience/stats/overview\".").ToToolResult();

        if (path.Contains("://", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return "omni_api only calls this server's own routes. Give a server-relative path starting with '/' "
                 + "(e.g. \"/omniscience/persons\"). To fetch a page from the internet, use web_fetch.";

        if (!path.StartsWith('/'))
            return $"Path must start with '/' — got \"{path}\".";

        return null;
    }

    private static JObject ParseArguments(string argumentsJson)
        => ToolArgumentContract.ParseJson(argumentsJson) as JObject
           ?? throw new Newtonsoft.Json.JsonException("expected a JSON object.");

    /// <summary>
    /// Why this call is not made, or null to make it. The calls carry an owner token and there is no approval
    /// step, so what an agent steered by a page or a mail must never reach is refused here: answering
    /// approvals, reading stored secrets in plaintext, starting its own runs and changing its own controls.
    /// Only a path registered exactly as given is called, so no other spelling of a route gets past this.
    /// </summary>
    internal static string? RouteRefusal(IReadOnlyList<Services.KliveAPI.KliveAPI.RouteDescriptor> routes,
        string method, string path, string? goal = null)
    {
        var asked = path.Split('?')[0];
        if (asked.Length > 1) asked = asked.TrimEnd('/');

        var onPath = routes.Where(r => string.Equals(r.Path, asked, StringComparison.OrdinalIgnoreCase)).ToList();
        // A guessed path: name the routes that do exist near it, so the next call is not another guess
        // (three 404s in a row for /omnitrader/… when the routes live under /api/omnitrader/…).
        if (onPath.Count == 0) return SuggestRoutes(asked, routes);

        var sameMethod = onPath.Where(r => string.Equals(r.Method, method, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var route in RouteCatalog.Build(sameMethod.Count > 0 ? sameMethod : onPath, source: null))
        {
            string? reason = null;
            var words = RouteCatalog.Words(route.Path).ToHashSet(StringComparer.Ordinal);
            if (route.Path.Equals("/batch", StringComparison.OrdinalIgnoreCase))
                reason = "it wraps other routes. Call each route directly instead";
            else if (words.Contains("approve") || (words.Contains("resolve") && (words.Contains("gates") || words.Contains("handoff"))))
                reason = "it answers an approval that only Klives may answer. Carry on with work that does not depend on it, and tell him it is waiting";
            else if (route.PermissionKey == AccountsPerms.SecretsReveal.Key)
                reason = "it returns a stored secret in plaintext. Use the reference {account:service/field} where the secret is needed; it is filled in without you seeing it";
            else
            {
                // With no goal given, only the lines no goal unlocks (Refuse) apply.
                var decision = ActionPolicy.ForRoute(route, goal ?? string.Empty);
                if (decision.Verdict == PolicyVerdict.Refuse || (decision.Verdict == PolicyVerdict.Hold && goal != null))
                    reason = decision.Reason;
            }
            if (reason != null) return $"{method} {asked} was not called: {reason}.";
        }
        return null;
    }

    internal static string BuildUrl(string path, JObject? query)
    {
        var sb = new StringBuilder();
        sb.Append("http://127.0.0.1:").Append(Services.KliveAPI.KliveAPI.apiHTTPPORT).Append(path);

        if (query == null || query.Count == 0) return sb.ToString();

        sb.Append(path.Contains('?', StringComparison.Ordinal) ? '&' : '?');
        bool first = true;
        foreach (var prop in query.Properties())
        {
            if (prop.Value.Type is JTokenType.Null or JTokenType.Undefined) continue;
            if (!first) sb.Append('&');
            first = false;
            var value = prop.Value.Type == JTokenType.String
                ? prop.Value.Value<string>() ?? ""
                : prop.Value.ToString(Newtonsoft.Json.Formatting.None);
            sb.Append(WebUtility.UrlEncode(prop.Name)).Append('=').Append(WebUtility.UrlEncode(value));
        }
        return sb.ToString();
    }

    /// <summary>Gets an in-process owner session token from the live profile manager. The agent
    /// already runs with Klives' authority, so this grants no new access — it just presents the
    /// credential the pipeline expects, without ever touching the owner's password.</summary>
    private (string? password, string? error) ResolveKlivesCredential()
    {
        KMProfileManager? profiles;
        try
        {
            profiles = resolveServices()?.OfType<KMProfileManager>().FirstOrDefault();
        }
        catch (Exception ex)
        {
            return (null, $"Could not reach the profile manager: {ex.Message}");
        }

        if (profiles?.Profiles == null)
            return (null, "The profile manager has not loaded yet, so omni_api cannot authenticate. Try again shortly.");

        // An in-process owner session: the owner's password is no longer stored in plaintext.
        string? token = profiles.IssueInternalToken();
        return token == null
            ? (null, "No owner profile is loaded yet, so omni_api cannot authenticate.")
            : (token, null);
    }

    /// <summary>The answer for a path no route is registered at, naming the closest that are.</summary>
    private static string SuggestRoutes(string path, IReadOnlyList<Services.KliveAPI.KliveAPI.RouteDescriptor> routes)
    {
        var methods = routes.ToLookup(r => r.Path, r => r.Method, StringComparer.OrdinalIgnoreCase);
        var close = ClosestRoutes(path, routes.Select(r => r.Path));
        return $"No route is registered at {path}."
             + (close.Count == 0 ? "" : " Closest registered routes: "
                + string.Join(", ", close.Select(route => $"{string.Join("|", methods[route])} {route}")));
    }

    /// <summary>Routes that contain the asked-for path (a missing prefix such as /api), then routes that
    /// share its last segment, then the nearest by spelling.</summary>
    internal static List<string> ClosestRoutes(string path, IEnumerable<string> registered, int max = 5)
    {
        string asked = path.Split('?')[0].TrimEnd('/');
        if (asked.Length < 2) return new List<string>();
        var all = registered.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string last = asked[(asked.LastIndexOf('/') + 1)..];
        var segments = asked.Split('/', StringSplitOptions.RemoveEmptyEntries);

        var ranked = new List<(int Rank, double Score, string Route)>();
        foreach (var route in all)
        {
            if (route.EndsWith(asked, StringComparison.OrdinalIgnoreCase)) ranked.Add((0, 1, route));
            else if (route.Contains(asked, StringComparison.OrdinalIgnoreCase)) ranked.Add((1, 1, route));
            else
            {
                var routeSegments = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
                int shared = segments.Count(s => routeSegments.Contains(s, StringComparer.OrdinalIgnoreCase));
                bool sameLeaf = last.Length > 0 && routeSegments.Length > 0
                    && string.Equals(routeSegments[^1], last, StringComparison.OrdinalIgnoreCase);
                if (sameLeaf && shared >= 2) ranked.Add((2, shared, route));
                else if (shared >= 2) ranked.Add((3, shared, route));
                else
                {
                    double similarity = Services.KliveAgent.KliveAgentNames.Similarity(asked.ToLowerInvariant(), route.ToLowerInvariant());
                    if (similarity >= 0.7) ranked.Add((4, similarity, route));
                }
            }
        }
        return ranked.OrderBy(r => r.Rank).ThenByDescending(r => r.Score).ThenBy(r => r.Route.Length)
            .Take(max).Select(r => r.Route).ToList();
    }

    private string Render(HttpStatusCode status, string body, HttpResponseMessage response)
    {
        var header = new StringBuilder();
        header.Append("HTTP ").Append((int)status).Append(' ').Append(status);

        // The cache header is worth surfacing: a HIT explains an instant response, and a BYPASS
        // explains a slow one.
        if (response.Headers.TryGetValues("X-KliveAPI-Cache", out var cacheValues))
            header.Append("  [cache: ").Append(string.Join(",", cacheValues)).Append(']');

        if (string.IsNullOrWhiteSpace(body))
            return header.Append("  (empty response body)").ToString();

        string rendered;
        try
        {
            // Compact and prune through the same formatter the typed path uses, so a big list is cut
            // with an explicit marker instead of a silent truncation mid-token.
            rendered = OmniToolResultFormatter.Format(JToken.Parse(body), ResultTokenBudget);
        }
        catch
        {
            rendered = KliveAgentContextBudget.TruncateToTokens(body, ResultTokenBudget);
        }

        return header.Append('\n').Append(rendered).ToString();
    }
}
