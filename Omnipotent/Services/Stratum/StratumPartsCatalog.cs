using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;

namespace Omnipotent.Services.Stratum
{
    /// <summary>
    /// Live distributor lookup for module BOM enrichment. Uses the Mouser Search API
    /// (https://api.mouser.com/api/v1/search/keyword) — single API key, no OAuth, returns
    /// structured part data (MPN, description, price, datasheet, stock, image).
    ///
    /// Pinout data is intentionally NOT sourced from this API — distributors expose pinouts
    /// only inside PDF datasheets. The agent's curated <see cref="StratumModuleLibrary"/>
    /// remains the source of truth for wiring; this catalog only enriches the BOM with live
    /// pricing/datasheet/stock once the agent has finalised its module choices.
    ///
    /// API key resolution: read from the Stratum service's OmniSettings ("MouserAPIKey").
    /// If unset, lookups are skipped and BomLine.DistributorCandidates stays empty.
    /// </summary>
    public class StratumPartsCatalog
    {
        private const string MouserSearchUrl = "https://api.mouser.com/api/v1/search/keyword";
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        private readonly string? mouserApiKey;
        private readonly Action<string>? logger;
        // Successful lookups only (failures are retried next time); shared by concurrent enrich_bom calls.
        private readonly ConcurrentDictionary<string, (DateTime fetchedAt, List<DistributorPart> parts)> cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(12);

        public bool MouserEnabled => !string.IsNullOrWhiteSpace(mouserApiKey);

        public StratumPartsCatalog(string? mouserApiKey, Action<string>? logger = null)
        {
            this.mouserApiKey = string.IsNullOrWhiteSpace(mouserApiKey) ? null : mouserApiKey;
            this.logger = logger;
        }

        /// <summary>
        /// Lookup live distributor candidates for a curated module. Returns empty list if no
        /// API key is configured or the request fails (caller decides how to surface it). Successful
        /// answers are cached in memory for <see cref="CacheTtl"/>; cancellation is rethrown.
        /// </summary>
        public async Task<List<DistributorPart>> LookupAsync(ModuleSpec module, int maxResults = 3, CancellationToken ct = default)
        {
            if (!MouserEnabled) return new List<DistributorPart>();
            if (string.IsNullOrWhiteSpace(module.MouserKeyword)) return new List<DistributorPart>();

            string cacheKey = $"{module.Id}|{module.MouserKeyword}|{maxResults}";
            if (cache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.fetchedAt < CacheTtl) return cached.parts;

            try
            {
                string url = $"{MouserSearchUrl}?apiKey={Uri.EscapeDataString(mouserApiKey!)}";
                var body = new
                {
                    SearchByKeywordRequest = new
                    {
                        keyword = module.MouserKeyword,
                        records = maxResults,
                        startingRecord = 0,
                        searchOptions = "InStock",
                        searchWithYourSignUpLanguage = "false",
                    }
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json")
                };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var resp = await http.SendAsync(req, ct);
                string payload = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    logger?.Invoke($"Mouser lookup '{module.MouserKeyword}' failed: HTTP {(int)resp.StatusCode}: {Truncate(payload, 200)}");
                    return new List<DistributorPart>();
                }

                var (parsed, answered) = ParseMouserResponse(payload, maxResults);
                if (answered) cache[cacheKey] = (DateTime.UtcNow, parsed);
                else logger?.Invoke($"Mouser lookup '{module.MouserKeyword}' returned no search results: {Truncate(payload, 200)}");
                return parsed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.Invoke($"Mouser lookup '{module.MouserKeyword}' threw: {ex.Message}");
                return new List<DistributorPart>();
            }
        }

        // answered = Mouser returned search results without errors (an empty match counts); a
        // rate-limit or error body (HTTP 200 with Errors[]) is not an answer and is not cached.
        private static (List<DistributorPart> parts, bool answered) ParseMouserResponse(string payload, int maxResults)
        {
            var result = new List<DistributorPart>();
            JObject root;
            try { root = JObject.Parse(payload); }
            catch { return (result, false); }

            // Mouser shape: { Errors: [...], SearchResults: { NumberOfResult, Parts: [ {...}, ... ] } }
            if (root["Errors"] is JArray errs && errs.Count > 0) return (result, false);
            if (root["SearchResults"] is not JObject) return (result, false);
            var parts = root["SearchResults"]?["Parts"] as JArray;
            if (parts == null) return (result, true);

            foreach (var part in parts.Take(maxResults))
            {
                string mpn = (string?)part["ManufacturerPartNumber"] ?? "";
                if (string.IsNullOrWhiteSpace(mpn)) continue;

                // PriceBreaks: array of { Quantity, Price, Currency }. Use the qty-1 row when present.
                string priceQty1 = "";
                var pb = part["PriceBreaks"] as JArray;
                if (pb != null && pb.Count > 0)
                {
                    var first = pb[0];
                    string p = (string?)first["Price"] ?? "";
                    if (!string.IsNullOrWhiteSpace(p)) priceQty1 = p;
                }

                result.Add(new DistributorPart
                {
                    Distributor = "Mouser",
                    ManufacturerPartNumber = mpn,
                    Manufacturer = (string?)part["Manufacturer"] ?? "",
                    Description = (string?)part["Description"] ?? "",
                    ProductDetailUrl = (string?)part["ProductDetailUrl"] ?? "",
                    DataSheetUrl = (string?)part["DataSheetUrl"] ?? "",
                    ImageUrl = (string?)part["ImagePath"] ?? "",
                    PriceQty1 = priceQty1,
                    Availability = (string?)part["Availability"] ?? "",
                });
            }
            return (result, true);
        }

        private static string Truncate(string s, int n) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");
    }
}
