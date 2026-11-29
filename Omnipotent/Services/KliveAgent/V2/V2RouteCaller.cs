using System.Diagnostics;
using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>A route's answer, whole: status, body, and the body as JSON when it is JSON.</summary>
public sealed record RouteResponse(int Status, string Text, JToken? Json, long ElapsedMs)
{
    public bool Ok => Status is >= 200 and < 300;
}

/// <summary>
/// Calls Omnipotent's own routes as Klives, over loopback so the whole pipeline applies (the permission
/// ladder, OmniDefence, telemetry, the response cache), with an in-process owner token from the profile
/// manager. Unlike v1's omni_api the body comes back whole (the run's result store shapes it), and only
/// registered routes are called: a guessed path is answered with the nearest real ones instead of a 404,
/// and nothing can reach OmniDefence's honeypots, which are not routes.
/// </summary>
internal sealed class V2RouteCaller
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    private readonly Func<IEnumerable<object>> services;

    public V2RouteCaller(Func<IEnumerable<object>> services) => this.services = services;

    internal static string BuildUrl(int port, string path, JObject? query)
    {
        var sb = new StringBuilder("http://127.0.0.1:").Append(port).Append(path);
        if (query == null || query.Count == 0) return sb.ToString();
        sb.Append(path.Contains('?') ? '&' : '?');
        bool first = true;
        foreach (var property in query.Properties())
        {
            if (property.Value.Type is JTokenType.Null or JTokenType.Undefined) continue;
            if (!first) sb.Append('&');
            first = false;
            string value = property.Value.Type == JTokenType.String ? property.Value.Value<string>() ?? "" : property.Value.ToString(Newtonsoft.Json.Formatting.None);
            sb.Append(WebUtility.UrlEncode(property.Name)).Append('=').Append(WebUtility.UrlEncode(value));
        }
        return sb.ToString();
    }

    public async Task<RouteResponse> CallAsync(string method, string path, JObject? query, JToken? body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var profiles = services().OfType<KMProfileManager>().FirstOrDefault();
        string? token = profiles?.IssueInternalToken();
        if (token == null) return new RouteResponse(0, "The profile manager has not loaded yet, so routes cannot be called. Try again in a moment.", null, 0);

        string url = BuildUrl(Services.KliveAPI.KliveAPI.apiHTTPPORT, path, query);
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        request.Headers.TryAddWithoutValidation("Authorization", token);
        request.Headers.TryAddWithoutValidation("X-Klive-Client", "kliveagent-v2");
        if (body != null && body.Type is not (JTokenType.Null or JTokenType.Undefined) && method is not "GET" and not "DELETE")
        {
            string payload = body.Type == JTokenType.String ? body.Value<string>() ?? "" : body.ToString(Newtonsoft.Json.Formatting.None);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token);
            string text = await response.Content.ReadAsStringAsync(limit.Token);
            return new RouteResponse((int)response.StatusCode, text, AgentResultStore.TryParseJson(text), timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RouteResponse(0, $"No answer after {timeout.TotalSeconds:0} s. The route may still be working; try it again, or a narrower request.", null, timer.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return new RouteResponse(0, $"The request failed: {ex.Message}", null, timer.ElapsedMilliseconds);
        }
    }
}
