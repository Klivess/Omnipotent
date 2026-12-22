using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Persistence;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.OmniTrader.Execution
{
    /// <summary>
    /// Kraken REST order router. Signs requests with HMAC-SHA512 per Kraken's docs.
    /// </summary>
    public sealed class KrakenOrderRouter : IOrderRouter
    {
        private const string ApiBase = "https://api.kraken.com";
        private readonly HttpClient httpClient;
        private readonly string apiKey;
        private readonly byte[] apiSecret;
        private readonly KrakenNonceStore nonceStore;

        public KrakenOrderRouter(string apiKey, string apiSecretBase64, KrakenNonceStore nonceStore)
            : this(apiKey, apiSecretBase64, nonceStore, new HttpClientHandler()) { }

        internal KrakenOrderRouter(string apiKey, string apiSecretBase64, KrakenNonceStore nonceStore, HttpMessageHandler handler)
        {
            httpClient = new HttpClient(handler);
            this.apiKey = apiKey;
            this.apiSecret = Convert.FromBase64String(apiSecretBase64);
            this.nonceStore = nonceStore;
        }

        public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
        {
            string krakenPair = KrakenSymbolMap.ToKrakenPair(request.Symbol);
            string type = request.Side == OrderSide.Buy ? "buy" : "sell";
            string orderType = request.Type switch
            {
                OrderType.Market => "market",
                OrderType.Limit => "limit",
                OrderType.StopLoss => "stop-loss",
                OrderType.TakeProfit => "take-profit",
                _ => "market"
            };

            var parameters = new Dictionary<string, string>
            {
                { "pair", krakenPair },
                { "type", type },
                { "ordertype", orderType },
                { "volume", request.Qty.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                { "cl_ord_id", request.IntentId }
            };
            // Margin order: Kraken takes integer leverage (absent = spot). The exchange rejects
            // leverage above what the pair supports, surfaced back as a rejected intent.
            if (request.Leverage > 1m)
            {
                parameters["leverage"] = ((int)Math.Round(request.Leverage)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (request.ReduceOnly) parameters["reduce_only"] = "true";
            }
            if (request.LimitPrice.HasValue)
                parameters["price"] = request.LimitPrice.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (request.StopPrice.HasValue && (request.Type == OrderType.StopLoss))
                parameters["price"] = request.StopPrice.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Attached conditional close (bracket). Kraken supports one close order per entry; prefer the
            // stop-loss for downside protection, else the take-profit. (The second leg, if both are set,
            // is placed separately by the session as an OCO partner.)
            if (request.StopLossPrice.HasValue)
            {
                parameters["close[ordertype]"] = "stop-loss";
                parameters["close[price]"] = request.StopLossPrice.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (request.TakeProfitPrice.HasValue)
            {
                parameters["close[ordertype]"] = "take-profit";
                parameters["close[price]"] = request.TakeProfitPrice.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            var intent = new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"),
                IntentId = request.IntentId,
                DeploymentId = deploymentId,
                Request = request,
                Status = OrderStatus.Pending,
                PlacedUtc = DateTime.UtcNow
            };

            bool sent = false;
            string cause;
            try
            {
                JObject response = await SendPrivateAsync("/0/private/AddOrder", parameters, ct, () => sent = true);
                var errors = response["error"] as JArray;
                if (errors != null && errors.Count > 0)
                {
                    cause = string.Join(", ", errors);
                    if (errors.All(e => IsRefusal((string?)e)))
                    {
                        intent.Status = OrderStatus.Rejected;
                        intent.Error = cause;
                        return intent;
                    }
                }
                else
                {
                    var result = response["result"];
                    var txids = result?["txid"] as JArray;
                    if (txids != null && txids.Count > 0)
                        intent.ExchangeOrderId = (string?)txids[0];
                    intent.Status = OrderStatus.Open;
                    return intent;
                }
            }
            catch (KrakenHttpException ex) when (IsRefusal(ex.StatusCode))
            {
                // Refused before the matching engine saw it (auth, rate limit at the edge).
                intent.Status = OrderStatus.Rejected;
                intent.Error = ex.Message;
                return intent;
            }
            catch (Exception ex)
            {
                if (!sent)
                {
                    intent.Status = OrderStatus.Rejected;
                    intent.Error = ex.Message;
                    return intent;
                }
                cause = ex.Message;
            }

            // Timeout, dropped connection, 408, 5xx or an error like EService:Unavailable: Kraken may have placed the
            // order. Never call that a rejection; look it up by cl_ord_id instead.
            return await ResolveAmbiguousSubmitAsync(intent, cause);
        }

        /// <summary>Error categories Kraken puts in the <c>error</c> array of an answer it actually gave.</summary>
        private static readonly System.Text.RegularExpressions.Regex KrakenError =
            new(@"^E(General|API|Query|Order|Trade|Funding|Service|Session|Database|Auth):", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>Answers where Kraken itself does not know whether the order was placed.</summary>
        private static readonly string[] AmbiguousErrors =
            { "EGeneral:Internal", "EService:Timeout", "EService:Unavailable", "EService:Busy", "EDatabase:" };

        /// <summary>Whether one error of an AddOrder answer proves that nothing was placed. The firm's venue
        /// adapter judges by this too, so both treat the same answer alike.</summary>
        internal static bool IsRefusal(string? error)
            => error?.Trim() is { } e && KrakenError.IsMatch(e) && !AmbiguousErrors.Any(a => e.StartsWith(a, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether an HTTP status proves the same: a 4xx, except 408, which may follow an order that was taken.</summary>
        internal static bool IsRefusal(System.Net.HttpStatusCode status) => (int)status is >= 400 and < 500 and not 408;

        internal TimeSpan[] AmbiguousLookupDelays { get; set; } = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) };

        private async Task<OrderIntent> ResolveAmbiguousSubmitAsync(OrderIntent intent, string cause)
        {
            // Own deadline: the caller's token may be the one that cut the submit short.
            using var lookupCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string? lookupError = null;
            foreach (var delay in AmbiguousLookupDelays)
            {
                try
                {
                    await Task.Delay(delay, lookupCts.Token);
                    var found = await FindByClientOrderIdAsync(intent.IntentId, lookupCts.Token);
                    lookupError = null;
                    if (found is JProperty order && order.Value is JObject o)
                    {
                        string status = (string?)o["status"] ?? "";
                        bool unfilled = ParseDecimal(o["vol_exec"]) <= 0m;
                        intent.ExchangeOrderId = order.Name;
                        intent.Status = status is "canceled" or "expired" && unfilled ? OrderStatus.Cancelled : OrderStatus.Open;
                        intent.Error = $"Kraken reply lost ({cause}); order found by cl_ord_id";
                        return intent;
                    }
                }
                catch (Exception ex)
                {
                    lookupError = ex.Message;
                    if (lookupCts.IsCancellationRequested) break;
                }
            }

            // Still not seen, or Kraken could not be asked: the order may yet exist, so it stays
            // Pending with no txid (the venue adapter reports that as Unknown), never Rejected.
            intent.Status = OrderStatus.Pending;
            intent.Error = lookupError == null
                ? $"Kraken outcome unknown ({cause}); not found by cl_ord_id"
                : $"Kraken outcome unknown ({cause}); lookup failed: {lookupError}";
            return intent;
        }

        // Searches open, then closed orders for the client order id. Throws when Kraken cannot be asked.
        private async Task<JProperty?> FindByClientOrderIdAsync(string clOrdId, CancellationToken ct)
        {
            foreach (var (path, key) in new[] { ("/0/private/OpenOrders", "open"), ("/0/private/ClosedOrders", "closed") })
            {
                var response = await SendPrivateAsync(path, new Dictionary<string, string> { ["cl_ord_id"] = clOrdId }, ct);
                if (response["error"] is JArray errors && errors.Count > 0)
                    throw new Exception($"Kraken {path}: {string.Join(", ", errors)}");
                if (response["result"]?[key] is not JObject orders) continue;
                foreach (var prop in orders.Properties())
                    if (prop.Value is JObject o && string.Equals((string?)o["cl_ord_id"], clOrdId, StringComparison.Ordinal))
                        return prop;
            }
            return null;
        }

        /// <summary>
        /// Cancels on Kraken. Returns only once Kraken confirms the order is no longer working
        /// (Status Cancelled, or Filled if it completed first); throws when that cannot be confirmed,
        /// so the caller does not record a cancel that did not happen.
        /// </summary>
        public async Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(intent.ExchangeOrderId))
            {
                // No txid means the submit's outcome was unknown, not that nothing was placed.
                string why = "not found by cl_ord_id";
                try { intent.ExchangeOrderId = (await FindByClientOrderIdAsync(intent.IntentId, ct))?.Name; }
                catch (Exception ex) { why = "lookup failed: " + ex.Message; }
                if (string.IsNullOrEmpty(intent.ExchangeOrderId))
                {
                    intent.Error = why;
                    throw new InvalidOperationException($"Kraken cancel of {intent.IntentId} not confirmed ({why}); the order may still be working");
                }
            }
            string failure;
            try
            {
                var parameters = new Dictionary<string, string>
                {
                    { "txid", intent.ExchangeOrderId }
                };
                JObject response = await SendPrivateAsync("/0/private/CancelOrder", parameters, ct);
                var errors = response["error"] as JArray;
                if (errors == null || errors.Count == 0)
                {
                    intent.Status = OrderStatus.Cancelled;
                    return;
                }
                failure = string.Join(", ", errors);
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }

            // The cancel was refused or its reply lost: the order may already be gone, or may still rest.
            string? state = null;
            try
            {
                var response = await QueryOrdersAsync(new[] { intent.ExchangeOrderId! }, ct);
                if (response?["error"] is JArray qErrors && qErrors.Count > 0)
                    failure += "; status lookup: " + string.Join(", ", qErrors);
                else
                    state = (string?)response?["result"]?[intent.ExchangeOrderId!]?["status"];
            }
            catch (Exception ex)
            {
                failure += "; status lookup failed: " + ex.Message;
            }

            intent.Error = failure;
            if (state is "canceled" or "expired") { intent.Status = OrderStatus.Cancelled; return; }
            if (state == "closed") { intent.Status = OrderStatus.Filled; return; }
            throw new InvalidOperationException($"Kraken cancel of {intent.ExchangeOrderId} not confirmed ({failure}); the order may still be working");
        }

        /// <summary>
        /// Signed call to any Kraken private endpoint. Exposed so the venue adapter can read account
        /// state (Balance, OpenOrders, TradeBalance) without duplicating the HMAC signing scheme.
        /// </summary>
        public Task<JObject> QueryPrivateAsync(string path, Dictionary<string, string>? parameters = null, CancellationToken ct = default)
            => SendPrivateAsync(path, parameters == null ? new Dictionary<string, string>() : new Dictionary<string, string>(parameters), ct);

        public async Task<JObject?> QueryOrdersAsync(IEnumerable<string> exchangeOrderIds, CancellationToken ct = default)
        {
            var parameters = new Dictionary<string, string>
            {
                { "txid", string.Join(",", exchangeOrderIds) }
            };
            return await SendPrivateAsync("/0/private/QueryOrders", parameters, ct);
        }

        public async Task<IReadOnlyList<ExchangeFill>> QueryFillsAsync(IEnumerable<string> exchangeOrderIds, CancellationToken ct = default)
        {
            var ids = exchangeOrderIds.ToList();
            if (ids.Count == 0) return Array.Empty<ExchangeFill>();
            var response = await QueryOrdersAsync(ids, ct);
            return response == null ? Array.Empty<ExchangeFill>() : ParseFills(response);
        }

        /// <summary>
        /// Map a Kraken QueryOrders response into cumulative <see cref="ExchangeFill"/>s. Pure so it
        /// can be unit-tested against canned responses. Average price is cost/vol_exec (the true
        /// executed average); an order counts as Closed once it is closed/canceled/expired.
        /// </summary>
        public static IReadOnlyList<ExchangeFill> ParseFills(JObject response)
        {
            var list = new List<ExchangeFill>();
            if (response["result"] is not JObject result) return list;

            foreach (var prop in result.Properties())
            {
                if (prop.Value is not JObject o) continue;
                decimal volExec = ParseDecimal(o["vol_exec"]);
                decimal cost = ParseDecimal(o["cost"]);
                decimal fee = ParseDecimal(o["fee"]);
                string status = (string?)o["status"] ?? "";
                var descr = o["descr"] as JObject;
                string type = (string?)descr?["type"] ?? "buy";
                string pair = (string?)descr?["pair"] ?? "";
                decimal avg = volExec > 0m ? cost / volExec : ParseDecimal(o["price"]);
                bool closed = status is "closed" or "canceled" or "expired";

                list.Add(new ExchangeFill
                {
                    ExchangeOrderId = prop.Name,
                    Side = string.Equals(type, "sell", StringComparison.OrdinalIgnoreCase) ? OrderSide.Sell : OrderSide.Buy,
                    CumulativeQty = volExec,
                    AvgPrice = avg,
                    CumulativeFee = fee,
                    Closed = closed,
                    Symbol = pair
                });
            }
            return list;
        }

        private static decimal ParseDecimal(JToken? token)
        {
            if (token == null) return 0m;
            return decimal.TryParse((string?)token, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0m;
        }

        private sealed class KrakenHttpException : Exception
        {
            public System.Net.HttpStatusCode StatusCode { get; }
            public KrakenHttpException(System.Net.HttpStatusCode status, string message) : base(message) { StatusCode = status; }
        }

        private async Task<JObject> SendPrivateAsync(string path, Dictionary<string, string> parameters, CancellationToken ct, Action? onSending = null)
        {
            long nonce = await nonceStore.NextAsync(ct);
            parameters["nonce"] = nonce.ToString();
            string postData = string.Join("&", parameters.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

            using var sha = SHA256.Create();
            byte[] noncePost = sha.ComputeHash(Encoding.UTF8.GetBytes(nonce + postData));
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            byte[] signatureInput = new byte[pathBytes.Length + noncePost.Length];
            Buffer.BlockCopy(pathBytes, 0, signatureInput, 0, pathBytes.Length);
            Buffer.BlockCopy(noncePost, 0, signatureInput, pathBytes.Length, noncePost.Length);

            using var hmac = new HMACSHA512(apiSecret);
            string signature = Convert.ToBase64String(hmac.ComputeHash(signatureInput));

            using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + path);
            req.Headers.Add("API-Key", apiKey);
            req.Headers.Add("API-Sign", signature);
            req.Content = new StringContent(postData, Encoding.UTF8, "application/x-www-form-urlencoded");

            onSending?.Invoke();
            var resp = await httpClient.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new KrakenHttpException(resp.StatusCode, $"Kraken {path} {resp.StatusCode}: {body}");
            return JObject.Parse(body);
        }
    }
}
