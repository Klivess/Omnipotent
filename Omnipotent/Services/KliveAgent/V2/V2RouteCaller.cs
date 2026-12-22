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
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            string text = await ReadBodyAsync(response.Content, MaxBodyBytes, limit.Token);
            return new RouteResponse((int)response.StatusCode, text, AgentResultStore.TryParseJson(text), timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RouteResponse(0, $"No answer after {timeout.TotalSeconds:0} s. The route may still be working; try it again, or a narrower request.", null, timer.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new RouteResponse(0, $"The request failed: {ex.Message}", null, timer.ElapsedMilliseconds);
        }
    }

    /// <summary>The most of a body that is read. A file download or a video stream is GBs, and this runs in the
    /// process that hosts every service; a cut body still says how big it was.</summary>
    internal const int MaxBodyBytes = 5 * 1024 * 1024;

    /// <summary>A body as text, read only up to <paramref name="maxBytes"/>; a binary body is described, not decoded.</summary>
    internal static async Task<string> ReadBodyAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        string? mediaType = content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)) mediaType = null;   // any file at all: its bytes decide
        long? length = content.Headers.ContentLength;
        if (mediaType != null && !IsText(mediaType))
            return $"(A {mediaType} body{(length is { } n ? $" of {n:N0} bytes" : "")}, not read: it isn't text. Fetch the file another way if you need its contents.)";

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[81920];
        using var collected = new MemoryStream();
        int read;
        while (collected.Length <= maxBytes && (read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes + 1 - collected.Length)), cancellationToken)) > 0)
            collected.Write(buffer, 0, read);
        bool cut = collected.Length > maxBytes;
        byte[] bytes = collected.GetBuffer();
        int count = (int)Math.Min(collected.Length, maxBytes);
        if (mediaType == null && Array.IndexOf(bytes, (byte)0, 0, count) >= 0)
            return $"(A binary body{(length is { } n ? $" of {n:N0} bytes" : "")}, not read: it isn't text.)";
        Encoding encoding = Encoding.UTF8;
        try { if (content.Headers.ContentType?.CharSet is { Length: > 0 } charset) encoding = Encoding.GetEncoding(charset.Trim('"')); }
        catch (ArgumentException) { }
        string text = encoding.GetString(bytes, 0, count);
        if (cut) text += $"\n…(body cut at {maxBytes:N0} bytes, of {(length is { } total ? $"{total:N0}" : "more")}; ask the route for less, e.g. a page or a filter)";
        return text;
    }

    private static bool IsText(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || mediaType.EndsWith("json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("xml", StringComparison.OrdinalIgnoreCase)
        || mediaType.EndsWith("javascript", StringComparison.OrdinalIgnoreCase)
        || mediaType.EndsWith("yaml", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("csv", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
}
