using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;

namespace Omnipotent.Services.OmniTrader.Venues
{
    /// <summary>
    /// Kraken **spot** venue adapter. Spot balances are owned inventory, not leveraged positions, so
    /// this adapter never reports margin/liquidation/short fields — the common model would otherwise
    /// invent them. Withdrawal permission is deliberately outside the trading key's scope.
    /// </summary>
    public sealed class KrakenVenueAdapter : IVenueAdapter
    {
        private readonly KrakenOrderRouter router;
        private readonly MarketDataRouter marketData;
        private readonly KrakenCallPacer pacer;
        private readonly ChannelHealth restHealth = new() { Channel = "kraken-rest" };
        private readonly ChannelHealth privateHealth = new() { Channel = "kraken-private-rest" };
        private readonly ChannelHealth publicStreamHealth = new() { Channel = "kraken-public-stream" };
        private readonly SemaphoreSlim instrumentLock = new(1, 1);
        private List<VenueInstrumentDescriptor>? instrumentCache;
        private DateTime instrumentCacheUtc = DateTime.MinValue;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (decimal UsdPerUnit, DateTime AtUtc)> usdRates = new(StringComparer.OrdinalIgnoreCase);

        public VenueId Venue => VenueId.Kraken;
        public TradingEnvironment Environment => TradingEnvironment.Live;
        public bool IsConfigured { get; private set; }

        public VenueCapabilities Capabilities { get; } = new()
        {
            Venue = VenueId.Kraken,
            DisplayName = "Kraken (Spot)",
            Exposure = ExposureKind.Inventory,
            AssetClasses = new[] { AssetClass.Crypto },
            SupportsShort = false,
            SupportsLeverage = false,
            MaxLeverage = 1m,
            SupportsAttachedProtection = true,
            SupportsStreamingPrices = true,
            SupportsStreamingAccount = false,
            SupportsHistoricalData = true,
            SupportsDemoEnvironment = false,
            OrderTypes = new[] { OrderType.Market, OrderType.Limit, OrderType.StopLoss, OrderType.TakeProfit },
            Limitations =
            {
                ["SupportsShort"] = "UK spot baseline — a sell cannot exceed free inventory. Short exposure is not available through spot.",
                ["SupportsLeverage"] = "Kraken margin/derivatives are out of scope for the UK baseline.",
                ["SupportsDemoEnvironment"] = "Kraken has no demo account; simulation runs on the internal paper venue instead.",
                ["SupportsStreamingAccount"] = "Private account streaming is not wired; account state is reconciled over REST on a schedule."
            }
        };

        public KrakenVenueAdapter(KrakenOrderRouter router, MarketDataRouter marketData) : this(router, marketData, new KrakenCallPacer()) { }

        internal KrakenVenueAdapter(KrakenOrderRouter router, MarketDataRouter marketData, KrakenCallPacer pacer)
        {
            this.pacer = pacer;
            this.router = router;
            this.marketData = marketData;
            IsConfigured = true;
        }

        public VenueHealthSnapshot Health => new()
        {
            Venue = VenueId.Kraken,
            Environment = TradingEnvironment.Live,
            Configured = IsConfigured,
            Channels = new List<ChannelHealth> { restHealth, privateHealth, publicStreamHealth }
        };

        public async Task<bool> ConnectAsync(CancellationToken ct = default)
        {
            try
            {
                var resp = await ReadAsync("/0/private/Balance", null, ct);
                bool ok = (resp["error"] as JArray)?.Count is null or 0;
                MarkChannel(privateHealth, ok, ok ? null : string.Join(", ", (JArray?)resp["error"] ?? new JArray()));
                IsConfigured = ok;
                return ok;
            }
            catch (Exception ex)
            {
                MarkChannel(privateHealth, false, ex.Message);
                return false;
            }
        }

        public async Task<IReadOnlyList<VenueInstrumentDescriptor>> GetInstrumentsAsync(string? search = null, CancellationToken ct = default)
        {
            var all = await LoadInstrumentsAsync(ct);
            if (string.IsNullOrWhiteSpace(search)) return all;
            return all.Where(i => i.VenueSymbol.Contains(search, StringComparison.OrdinalIgnoreCase)
                               || i.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private async Task<List<VenueInstrumentDescriptor>> LoadInstrumentsAsync(CancellationToken ct)
        {
            if (instrumentCache != null && DateTime.UtcNow - instrumentCacheUtc < TimeSpan.FromHours(6))
                return instrumentCache;

            await instrumentLock.WaitAsync(ct);
            try
            {
                if (instrumentCache != null && DateTime.UtcNow - instrumentCacheUtc < TimeSpan.FromHours(6))
                    return instrumentCache;

                var list = new List<VenueInstrumentDescriptor>();
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                    string body = await http.GetStringAsync("https://api.kraken.com/0/public/AssetPairs", ct);
                    var parsed = JObject.Parse(body);
                    if (parsed["result"] is JObject result)
                    {
                        foreach (var prop in result.Properties())
                        {
                            if (prop.Value is not JObject o) continue;
                            string wsname = (string?)o["wsname"] ?? prop.Name;
                            string baseAsset = (string?)o["base"] ?? "";
                            string quote = (string?)o["quote"] ?? "";
                            int pairDecimals = (int?)o["pair_decimals"] ?? 5;
                            int lotDecimals = (int?)o["lot_decimals"] ?? 8;
                            decimal ordermin = ParseDec(o["ordermin"]);
                            string status = (string?)o["status"] ?? "online";

                            list.Add(new VenueInstrumentDescriptor
                            {
                                Venue = VenueId.Kraken,
                                VenueSymbol = prop.Name,
                                DisplayName = wsname,
                                AssetClass = AssetClass.Crypto,
                                BaseAsset = NormalizeAsset(baseAsset),
                                QuoteCurrency = NormalizeAsset(quote),
                                TickSize = Pow10Neg(pairDecimals),
                                QuantityStep = Pow10Neg(lotDecimals),
                                MinQuantity = ordermin,
                                ContractMultiplier = 1m,
                                Tradeable = string.Equals(status, "online", StringComparison.OrdinalIgnoreCase),
                                TradingStatus = status,
                                TradingHours = "24/7"
                            });
                        }
                    }
                    MarkChannel(restHealth, true, null);
                }
                catch (Exception ex)
                {
                    MarkChannel(restHealth, false, ex.Message);
                    return instrumentCache ?? new List<VenueInstrumentDescriptor>();
                }

                instrumentCache = list;
                instrumentCacheUtc = DateTime.UtcNow;
                return list;
            }
            finally { instrumentLock.Release(); }
        }

        public async Task<VenueAccountSnapshot> GetAccountAsync(CancellationToken ct = default)
        {
            var inventory = await ReadBalancesAsync(ct);
            var reserved = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

            // What resting orders have already committed is not free to spend again: the base asset
            // of a sell, and the quote currency of a buy at its limit price. A failure here must not hide the
            // balance read, but it is said: "nothing reserved" would pass committed funds off as free.
            bool reservedUnknown = false;
            try
            {
                var open = await ReadAsync("/0/private/OpenOrders", null, ct);
                if (open["error"] is JArray { Count: > 0 } || open["result"]?["open"] is not JObject orders) reservedUnknown = true;
                else
                {
                    foreach (var p in orders.Properties())
                    {
                        if (p.Value is not JObject o) continue;
                        var descr = o["descr"] as JObject;
                        string type = (string?)descr?["type"] ?? "buy";
                        string pair = (string?)descr?["pair"] ?? "";
                        decimal remaining = ParseDec(o["vol"]) - ParseDec(o["vol_exec"]);
                        if (remaining <= 0m) continue;

                        string asset;
                        decimal amount;
                        if (string.Equals(type, "sell", StringComparison.OrdinalIgnoreCase))
                        {
                            asset = NormalizeAsset(GuessBaseAsset(pair));
                            amount = remaining;
                        }
                        else
                        {
                            decimal price = ParseDec(descr?["price"]);
                            string? quote = GuessQuoteAsset(pair);
                            if (price <= 0m || quote == null) { reservedUnknown = true; continue; }
                            asset = NormalizeAsset(quote);
                            amount = remaining * price;
                        }
                        reserved[asset] = reserved.TryGetValue(asset, out var r) ? r + amount : amount;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { reservedUnknown = true; }

            // Cash is held in several currencies. Each is converted to USD, the currency this account
            // reports in, instead of being added up as though a pound, a euro and a tether were each
            // a dollar. A currency with no rate is left out, which understates funds rather than
            // inventing them; every amount stays in Inventory in its own currency.
            decimal? cash = null, available = null;
            foreach (var (asset, amount) in inventory)
            {
                if (!IsCashAsset(asset)) continue;
                decimal rate = await UsdPerUnitAsync(asset, ct);
                if (rate <= 0m) continue;
                decimal free = Math.Max(0m, amount - (reserved.TryGetValue(asset, out var r) ? r : 0m));
                cash = (cash ?? 0m) + amount * rate;
                available = (available ?? 0m) + free * rate;
            }

            return new VenueAccountSnapshot
            {
                Venue = VenueId.Kraken,
                AccountId = "kraken-spot",
                Environment = TradingEnvironment.Live,
                AsOfUtc = DateTime.UtcNow,
                BaseCurrency = "USD",
                Balance = cash,
                AvailableFunds = available,
                // Deliberately null: spot has no equity/margin concept in this baseline.
                Equity = null,
                MarginUsed = null,
                Inventory = inventory,
                Reserved = reserved,
                ReservedUnknown = reservedUnknown
            };
        }

        private Task<JObject> ReadAsync(string path, Dictionary<string, string>? parameters, CancellationToken ct)
            => pacer.ReadAsync(() => router.QueryPrivateAsync(path, parameters, ct), ct);

        /// <summary>What the account holds of each asset, cash included.</summary>
        private async Task<Dictionary<string, decimal>> ReadBalancesAsync(CancellationToken ct)
        {
            var inventory = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var balances = await ReadAsync("/0/private/Balance", null, ct);
                // An error answer carries no balances. Reporting it as an empty account would tell
                // reconciliation every holding had vanished.
                if (balances["error"] is JArray { Count: > 0 } errors)
                    throw new InvalidOperationException("Kraken Balance: " + string.Join(", ", errors));
                if (balances["result"] is JObject result)
                {
                    foreach (var p in result.Properties())
                    {
                        decimal amount = ParseDec(p.Value);
                        if (amount == 0m) continue;
                        string asset = NormalizeAsset(p.Name);
                        inventory[asset] = amount;
                    }
                }
                MarkChannel(privateHealth, true, null);
                // A good private read proves the key works, so the order path follows it back up
                // after a failed start-up connect.
                IsConfigured = true;
                return inventory;
            }
            catch (Exception ex)
            {
                MarkChannel(privateHealth, false, ex.Message);
                throw;
            }
        }

        /// <summary>Spot "positions" are owned inventory marked to the current price. They are reported
        /// as <see cref="ExposureKind.Inventory"/> so the portfolio never mixes them with CFD notional.</summary>
        public async Task<IReadOnlyList<VenuePositionSnapshot>> GetPositionsAsync(CancellationToken ct = default)
        {
            var list = new List<VenuePositionSnapshot>();
            foreach (var (asset, qty) in await ReadBalancesAsync(ct))
            {
                if (IsCashAsset(asset) || qty == 0m) continue;
                decimal mark = 0m;
                try { mark = await marketData.GetLatestPriceAsync(asset + "USDT"); } catch { }
                list.Add(new VenuePositionSnapshot
                {
                    Venue = VenueId.Kraken,
                    VenueSymbol = asset + "USD",
                    Quantity = qty,
                    Exposure = ExposureKind.Inventory,
                    MarkPrice = mark > 0 ? mark : null,
                    Leverage = null
                });
            }
            return list;
        }

        public async Task<IReadOnlyList<VenueOrderSnapshot>> GetWorkingOrdersAsync(CancellationToken ct = default)
        {
            var list = new List<VenueOrderSnapshot>();
            try
            {
                var open = await ReadAsync("/0/private/OpenOrders", null, ct);
                // An error answer lists no orders. Reported as an empty book, everything resting would be
                // taken for filled or gone.
                if (open["error"] is JArray { Count: > 0 } errors)
                    throw new InvalidOperationException("Kraken OpenOrders: " + string.Join(", ", errors));
                if (open["result"]?["open"] is JObject orders)
                    foreach (var p in orders.Properties())
                        if (p.Value is JObject o) list.Add(ToSnapshot(p.Name, o));
                MarkChannel(privateHealth, true, null);
            }
            catch (Exception ex) { MarkChannel(privateHealth, false, ex.Message); throw; }
            return list;
        }

        /// <summary>The account's open margin positions, which only leveraged live sessions open. They are no part
        /// of the balances, so <see cref="GetPositionsAsync"/> does not have them.</summary>
        public async Task<IReadOnlyList<VenueMarginPosition>> GetMarginPositionsAsync(CancellationToken ct = default)
            => ParseMarginPositions(await ReadAsync("/0/private/OpenPositions",
                new Dictionary<string, string> { ["docalcs"] = "true" }, ct));

        /// <summary>An OpenPositions answer. Pure, for tests. Throws when it is an error.</summary>
        internal static IReadOnlyList<VenueMarginPosition> ParseMarginPositions(JObject response)
        {
            if (response["error"] is JArray { Count: > 0 } errors)
                throw new InvalidOperationException("Kraken OpenPositions: " + string.Join(", ", errors));
            // An account with none may answer with an empty list instead of an object.
            if (response["result"] is JArray { Count: 0 }) return Array.Empty<VenueMarginPosition>();
            if (response["result"] is not JObject result) throw new InvalidOperationException("Kraken OpenPositions: the answer has no result");
            var list = new List<VenueMarginPosition>();
            foreach (var o in result.Properties().Select(p => p.Value).OfType<JObject>())
            {
                decimal volume = ParseDec(o["vol"]), left = volume - ParseDec(o["vol_closed"]);
                if (left <= 0m) continue;
                var (asset, quote) = SplitPair((string?)o["pair"] ?? "");
                decimal value = Math.Abs(ParseDec(o["value"]));
                list.Add(new VenueMarginPosition
                {
                    BaseAsset = asset,
                    QuoteCurrency = quote,
                    Quantity = string.Equals((string?)o["type"], "sell", StringComparison.OrdinalIgnoreCase) ? -left : left,
                    // Without a current value, what it was opened at.
                    Notional = value > 0m ? value : ParseDec(o["cost"]) * left / volume
                });
            }
            return list;
        }

        /// <summary>A pair in any of Kraken's spellings (XBTUSD, XXBTZUSD) as base asset and quote currency.</summary>
        internal static (string BaseAsset, string Quote) SplitPair(string pair)
            => (NormalizeAsset(GuessBaseAsset(pair)), NormalizeAsset(GuessQuoteAsset(pair) ?? "USD"));

        /// <summary>
        /// Orders by Kraken txid, or — for a submission whose outcome is unknown and so has no txid —
        /// by the client reference sent as <c>cl_ord_id</c>, looked up in the open and closed order
        /// lists. A match must be the order's own <c>cl_ord_id</c>, which Kraken may give back with dashes. An empty
        /// answer means Kraken said it has no such order; when it did not say, this throws.
        /// </summary>
        public async Task<IReadOnlyList<VenueOrderSnapshot>> QueryOrdersAsync(IEnumerable<string> venueOrderIds, CancellationToken ct = default)
        {
            var ids = venueOrderIds.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            if (ids.Count == 0) return Array.Empty<VenueOrderSnapshot>();
            var txids = ids.Where(IsTxid).ToList();
            var list = new List<VenueOrderSnapshot>();
            static string Bare(string? id) => (id ?? "").Replace("-", "").ToLowerInvariant();
            static JObject Result(string call, JObject? answer)
                => answer?["error"] is JArray { Count: > 0 } errors ? throw new InvalidOperationException($"Kraken {call}: {string.Join(", ", errors)}")
                    : answer?["result"] as JObject ?? throw new InvalidOperationException($"Kraken {call}: the answer has no result");
            try
            {
                if (txids.Count > 0)
                {
                    foreach (var p in Result("QueryOrders", await pacer.ReadAsync(() => router.QueryOrdersAsync(txids, ct)!, ct)).Properties())
                        if (p.Value is JObject o) list.Add(ToSnapshot(p.Name, o));
                }

                foreach (var reference in ids.Except(txids))
                {
                    foreach (var (path, key) in new[] { ("/0/private/OpenOrders", "open"), ("/0/private/ClosedOrders", "closed") })
                    {
                        var resp = await ReadAsync(path, new Dictionary<string, string> { ["cl_ord_id"] = reference }, ct);
                        if (Result(path, resp)[key] is not JObject found) continue;
                        var match = found.Properties()
                            .Where(p => p.Value is JObject o && Bare((string?)o["cl_ord_id"]) == Bare(reference))
                            .Select(p => ToSnapshot(p.Name, (JObject)p.Value))
                            .FirstOrDefault();
                        if (match != null) { list.Add(match); break; }
                    }
                }
                MarkChannel(privateHealth, true, null);
            }
            catch (Exception ex) { MarkChannel(privateHealth, false, ex.Message); throw; }
            return list;
        }

        /// <summary>Whether Kraken takes this as a <c>cl_ord_id</c>: a UUID, or free text of at most 18 characters.
        /// It refuses an order that carries anything else.</summary>
        internal static bool IsClientOrderId(string? id)
            => id is { Length: > 0 and <= 18 } || Guid.TryParseExact(id, "N", out _) || Guid.TryParseExact(id, "D", out _);

        /// <summary>Kraken order ids look like <c>OQCLML-BW3P3-BUCMWZ</c>.</summary>
        private static bool IsTxid(string id)
            => System.Text.RegularExpressions.Regex.IsMatch(id, @"^[A-Z0-9]{6}-[A-Z0-9]{5}-[A-Z0-9]{6}$");

        public async Task<VenueSubmissionResult> SubmitOrderAsync(OrderRequest request, string clientReference, CancellationToken ct = default)
        {
            // The client reference IS the idempotency key: Kraken stores it as cl_ord_id, so an
            // ambiguous submission can be resolved by looking the reference up rather than retrying.
            var withRef = new OrderRequest
            {
                IntentId = clientReference,
                Side = request.Side,
                Type = request.Type,
                Symbol = request.Symbol,
                Qty = request.Qty,
                LimitPrice = request.LimitPrice,
                StopPrice = request.StopPrice,
                Leverage = 1m, // spot baseline — never inject leverage on this venue
                TakeProfitPrice = request.TakeProfitPrice,
                StopLossPrice = request.StopLossPrice
            };

            try
            {
                // A refusal for the call rate proves nothing was placed, so the same order may go again.
                var intent = await pacer.OrderAsync(() => router.PlaceOrderAsync("firm", withRef, ct),
                    i => i.Status == OrderStatus.Rejected && KrakenCallPacer.IsRateLimit(i.Error));
                if (intent.Status == OrderStatus.Rejected)
                {
                    // The router reports a timeout, a 5xx or a dropped connection as Rejected too,
                    // although AddOrder may have executed. Only an actual refusal proves it did not.
                    if (!IsDefiniteRejection(intent.Error))
                    {
                        MarkChannel(privateHealth, false, intent.Error);
                        return VenueSubmissionResult.Unknown(intent.Error ?? "AddOrder outcome unknown", clientReference);
                    }
                    MarkChannel(privateHealth, true, null);
                    return VenueSubmissionResult.Rejected(intent.Error!);
                }
                MarkChannel(privateHealth, true, null);
                if (string.IsNullOrWhiteSpace(intent.ExchangeOrderId))
                    return VenueSubmissionResult.Unknown(intent.Error ?? "Kraken accepted the request but returned no txid", clientReference);
                return VenueSubmissionResult.Accepted(intent.ExchangeOrderId!, clientReference);
            }
            catch (Exception ex)
            {
                // Transport failure — we cannot prove the order was not accepted.
                MarkChannel(privateHealth, false, ex.Message);
                return VenueSubmissionResult.Unknown(ex.Message, clientReference);
            }
        }

        public async Task<bool> CancelOrderAsync(string venueOrderId, CancellationToken ct = default)
        {
            try
            {
                var resp = await pacer.OrderAsync(() => router.QueryPrivateAsync("/0/private/CancelOrder",
                    new Dictionary<string, string> { ["txid"] = venueOrderId }, ct), KrakenCallPacer.IsRateLimit);
                bool ok = (resp["error"] as JArray)?.Count is null or 0;
                MarkChannel(privateHealth, ok, ok ? null : "cancel rejected");
                return ok;
            }
            catch (Exception ex) { MarkChannel(privateHealth, false, ex.Message); return false; }
        }

        public async Task<decimal> GetLatestPriceAsync(string venueSymbol, CancellationToken ct = default)
        {
            try
            {
                decimal p = await marketData.GetLatestPriceAsync(venueSymbol);
                MarkChannel(publicStreamHealth, p > 0, p > 0 ? null : "no price");
                return p;
            }
            catch (Exception ex) { MarkChannel(publicStreamHealth, false, ex.Message); return 0m; }
        }

        public async Task<IReadOnlyList<OHLCCandle>> GetHistoricalCandlesAsync(string venueSymbol, TimeInterval interval, int count, CancellationToken ct = default)
        {
            try
            {
                var candles = await marketData.GetHistoricalCandlesAsync(venueSymbol, interval, count);
                MarkChannel(restHealth, true, null);
                return candles;
            }
            catch (Exception ex) { MarkChannel(restHealth, false, ex.Message); return Array.Empty<OHLCCandle>(); }
        }

        // ── helpers ───────────────────────────────────────────────────────────────

        private static VenueOrderSnapshot ToSnapshot(string txid, JObject o)
        {
            var descr = o["descr"] as JObject;
            string type = (string?)descr?["type"] ?? "buy";
            decimal vol = ParseDec(o["vol"]);
            decimal volExec = ParseDec(o["vol_exec"]);
            decimal cost = ParseDec(o["cost"]);
            string status = (string?)o["status"] ?? "";
            return new VenueOrderSnapshot
            {
                Venue = VenueId.Kraken,
                VenueOrderId = txid,
                VenueSymbol = (string?)descr?["pair"] ?? "",
                Side = string.Equals(type, "sell", StringComparison.OrdinalIgnoreCase) ? OrderSide.Sell : OrderSide.Buy,
                Quantity = vol,
                FilledQuantity = volExec,
                AverageFillPrice = volExec > 0 ? cost / volExec : null,
                Fee = ParseDec(o["fee"]),
                FeeCurrency = "USD",
                Status = MapStatus(status, vol, volExec),
                ClientReference = (string?)o["cl_ord_id"] ?? (string?)o["userref"],
                ParentVenueOrderId = (string?)o["refid"],
                CreatedUtc = ParseKrakenTime(o["opentm"]),
                Reason = (string?)o["reason"],
                Price = ParseDec(descr?["price"]) is > 0m and var price ? price : null,
                OnMargin = (string?)descr?["leverage"] is { Length: > 0 } leverage && leverage != "none"
            };
        }

        internal static OrderStatus MapStatus(string krakenStatus, decimal vol, decimal volExec) => krakenStatus switch
        {
            "pending" => OrderStatus.Pending,
            "open" => volExec > 0m && volExec < vol ? OrderStatus.PartiallyFilled : OrderStatus.Open,
            "closed" => OrderStatus.Filled,
            // Cancelled is final even after a partial fill; the filled part is carried in FilledQuantity.
            "canceled" => OrderStatus.Cancelled,
            "expired" => OrderStatus.Cancelled,
            _ => OrderStatus.Open
        };

        private static DateTime? ParseKrakenTime(JToken? t)
        {
            double seconds = t?.Type is JTokenType.Float or JTokenType.Integer ? (double)t : 0;
            return seconds > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).UtcDateTime : null;
        }

        private static decimal ParseDec(JToken? t)
            => t == null ? 0m
             : decimal.TryParse((string?)t, System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0m;

        private static decimal Pow10Neg(int decimals)
        {
            decimal v = 1m;
            for (int i = 0; i < Math.Clamp(decimals, 0, 12); i++) v /= 10m;
            return v;
        }

        /// <summary>Kraken's legacy four-letter codes: an X before a crypto ticker, a Z before a fiat
        /// one. Only these carry the prefix; newer assets such as ZEUS or XCN are their own ticker.</summary>
        private static readonly HashSet<string> LegacyPrefixed = new(StringComparer.Ordinal)
        {
            "XXBT", "XETH", "XETC", "XLTC", "XXRP", "XXLM", "XXMR", "XXDG", "XZEC", "XMLN", "XREP",
            "XICN", "XNMC", "XXVN", "XDAO",
            "ZUSD", "ZEUR", "ZGBP", "ZCAD", "ZJPY", "ZAUD", "ZCHF", "ZKRW"
        };

        /// <summary>Kraken prefixes legacy assets (XXBT, ZUSD). Strip to the common ticker.</summary>
        public static string NormalizeAsset(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string a = raw.ToUpperInvariant();
            if (LegacyPrefixed.Contains(a)) a = a[1..];
            return a switch { "XBT" => "BTC", "XDG" => "DOGE", _ => a };
        }

        private static bool IsCashAsset(string asset)
            => asset is "USD" or "GBP" or "EUR" or "USDT" or "USDC" or "ZUSD" or "ZGBP" or "ZEUR";

        private static readonly string[] QuoteSuffixes = { "USDT", "USDC", "ZUSD", "USD", "ZGBP", "GBP", "ZEUR", "EUR", "XBT", "BTC" };

        private static string GuessBaseAsset(string pair)
        {
            string p = pair.ToUpperInvariant();
            foreach (var q in QuoteSuffixes)
                if (p.EndsWith(q, StringComparison.Ordinal) && p.Length > q.Length) return p[..^q.Length];
            return p;
        }

        private static string? GuessQuoteAsset(string pair)
        {
            string p = pair.ToUpperInvariant();
            foreach (var q in QuoteSuffixes)
                if (p.EndsWith(q, StringComparison.Ordinal) && p.Length > q.Length) return q;
            return null;
        }

        /// <summary>The message KrakenOrderRouter gives a non-2xx answer to AddOrder; the group is the
        /// <see cref="System.Net.HttpStatusCode"/>.</summary>
        private static readonly System.Text.RegularExpressions.Regex AddOrderHttpFailure =
            new(@"^Kraken /0/private/AddOrder (\w+):", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>True only when the order provably was not placed: every part of the error is a Kraken
        /// refusal, or the request was turned away with an HTTP 4xx other than 408. Anything else — a
        /// transport failure, a 5xx, an empty error, an internal error — is ambiguous.</summary>
        internal static bool IsDefiniteRejection(string? error)
        {
            if (string.IsNullOrWhiteSpace(error)) return false;
            var http = AddOrderHttpFailure.Match(error);
            if (http.Success)
                return Enum.TryParse<System.Net.HttpStatusCode>(http.Groups[1].Value, out var status)
                    && KrakenOrderRouter.IsRefusal(status);
            return error.Split(", ", StringSplitOptions.RemoveEmptyEntries).All(KrakenOrderRouter.IsRefusal);
        }

        /// <summary>USD value of one unit of a cash currency, or 0 when no rate can be found. Dollar
        /// stablecoins count at par, as everywhere else in the platform; GBP and EUR come from the
        /// bitcoin cross, cached for half an hour.</summary>
        private async Task<decimal> UsdPerUnitAsync(string currency, CancellationToken ct)
        {
            if (currency is "USD" or "USDT" or "USDC") return 1m;
            if (usdRates.TryGetValue(currency, out var cached) && DateTime.UtcNow - cached.AtUtc < TimeSpan.FromMinutes(30))
                return cached.UsdPerUnit;

            decimal rate = 0m;
            try
            {
                decimal btcLocal = await marketData.GetLatestPriceAsync("BTC" + currency, ct);
                decimal btcUsd = await marketData.GetLatestPriceAsync("BTCUSDT", ct);
                if (btcLocal > 0m && btcUsd > 0m) rate = btcUsd / btcLocal;
            }
            catch { }
            if (rate > 0m) usdRates[currency] = (rate, DateTime.UtcNow);
            return rate;
        }

        private static void MarkChannel(ChannelHealth h, bool ok, string? error)
        {
            h.Connected = ok;
            if (ok) { h.LastOkUtc = DateTime.UtcNow; h.ConsecutiveFailures = 0; h.LastError = null; }
            else { h.LastErrorUtc = DateTime.UtcNow; h.LastError = error; h.ConsecutiveFailures++; }
        }
    }
}
