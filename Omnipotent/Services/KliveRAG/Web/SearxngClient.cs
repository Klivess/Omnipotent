using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG.Web
{
    /// <summary>
    /// Thin client over SearXNG's JSON search API. Ensures the container is up, issues
    /// <c>GET /search?q=…&amp;format=json</c>, and maps the result rows. Surfaces the engine health
    /// SearXNG reports (<c>unresponsive_engines</c>) so a caller knows when recall was degraded.
    /// </summary>
    public sealed class SearxngClient
    {
        private static readonly Regex ShutOut = new("suspended|captcha|denied|too many requests", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly SearxngContainerManager container;
        private readonly HttpClient http;
        private readonly Action<string> log;

        public SearxngClient(SearxngContainerManager container, HttpClient http, Action<string> log)
        {
            this.container = container;
            this.http = http;
            this.log = log ?? (_ => { });
        }

        public sealed class SearchResponse
        {
            public List<WebSearchResult> Results { get; } = new();
            public List<string> UnresponsiveEngines { get; } = new();
            public string? Error { get; set; }
            /// <summary>Nothing was found because the search did not work: SearXNG gave an error, or engines failed and
            /// none of the others had a result. An empty answer from working engines is not a failure.</summary>
            public bool Failed => Results.Count == 0 && (Error != null || UnresponsiveEngines.Count > 0);
            /// <summary>The same search a moment later can work.</summary>
            internal bool Passing { get; set; }
        }

        internal static TimeSpan RetryPause { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>One search. When it failed in a way that passes (engines timed out), it is tried once more.</summary>
        public async Task<SearchResponse> SearchAsync(string query, int maxResults, string? timeRange, CancellationToken ct)
        {
            var first = await SearchOnceAsync(query, maxResults, timeRange, ct);
            if (!first.Failed || !first.Passing || ct.IsCancellationRequested) return first;
            log($"KliveRAG: web search failed ({first.Error ?? string.Join(", ", first.UnresponsiveEngines)}); trying once more.");
            await Task.Delay(RetryPause, ct);
            return await SearchOnceAsync(query, maxResults, timeRange, ct);
        }

        private async Task<SearchResponse> SearchOnceAsync(string query, int maxResults, string? timeRange, CancellationToken ct)
        {
            var resp = new SearchResponse();
            if (string.IsNullOrWhiteSpace(query)) { resp.Error = "Empty query."; return resp; }

            var (ok, message) = await container.EnsureRunningAsync(ct);
            if (!ok) { resp.Error = message; return resp; }

            string url = $"{container.BaseUrl}/search?q={Uri.EscapeDataString(query)}&format=json&safesearch=0";
            if (!string.IsNullOrWhiteSpace(timeRange)) url += $"&time_range={Uri.EscapeDataString(timeRange)}";

            string body;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var httpResp = await http.GetAsync(url, timeout.Token);
                if (!httpResp.IsSuccessStatusCode)
                {
                    resp.Passing = (int)httpResp.StatusCode >= 500;
                    resp.Error = $"SearXNG returned {(int)httpResp.StatusCode}. If this persists, verify search.formats includes 'json' in settings.yml.";
                    return resp;
                }
                body = await httpResp.Content.ReadAsStringAsync(timeout.Token);
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) container.MarkUnreachable();
                resp.Error = $"SearXNG request failed: {ex.Message} Its container is checked, and recreated if it is gone, on the next search, so search again.";
                return resp;
            }

            try
            {
                var root = JObject.Parse(body);
                if (root["unresponsive_engines"] is JArray ue)
                    foreach (var e in ue)
                        resp.UnresponsiveEngines.Add(e.Type == JTokenType.Array ? string.Join(": ", e) : e.ToString());
                // An engine that has shut us out (captcha, access denied, suspended for a while) does so for longer than a moment.
                resp.Passing = resp.UnresponsiveEngines.Any(e => !ShutOut.IsMatch(e));

                if (root["results"] is JArray results)
                {
                    foreach (var r in results)
                    {
                        string title = (string?)r["title"] ?? "";
                        string link = (string?)r["url"] ?? "";
                        if (string.IsNullOrWhiteSpace(link)) continue;
                        resp.Results.Add(new WebSearchResult
                        {
                            Title = title,
                            Url = link,
                            Content = (string?)r["content"] ?? "",
                            Engine = (string?)r["engine"],
                            Score = (double?)r["score"] ?? 0,
                        });
                        if (resp.Results.Count >= maxResults) break;
                    }
                }
            }
            catch (Exception ex) { resp.Error = $"Failed to parse SearXNG response: {ex.Message}"; }

            return resp;
        }
    }
}
