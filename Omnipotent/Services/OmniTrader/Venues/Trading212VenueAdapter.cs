using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.MarketData;
using System.Net;
using System.Text;

namespace Omnipotent.Services.OmniTrader.Venues
{
    /// <summary>
    /// Trading 212 (Invest / ISA): owned shares and ETFs.
    ///
    /// Two things shape this adapter. First, T212 sells you the *asset* — a share you hold, like
    /// Kraken spot — so it reports <see cref="ExposureKind.Inventory"/> and its value belongs in the
    /// firm's assets rather than as notional exposure. Second, its public API is deliberately narrow:
    /// it has no historical-bar endpoint and a hard rate limit, so charts come from the shared market
    /// data router and every capability it lacks is declared in <see cref="VenueCapabilities.Limitations"/>
    /// rather than simulated.
    ///
    /// Demo and live are separate instances with separate keys and separate base URLs, so a demo
    /// instruction can never be issued against the live account.
    /// </summary>
    public sealed class Trading212VenueAdapter : IVenueAdapter
    {
        public const string LiveBase = "https://live.trading212.com/api/v0";
        public const string DemoBase = "https://demo.trading212.com/api/v0";

        private readonly HttpClient http;
        // Replaced only by tests, which cannot sit through the venue's rate limits.
        private readonly Func<DateTime> clock;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private readonly string authorization;
        private readonly string baseUrl;
        private readonly MarketDataRouter marketData;
        private readonly VenueHealthSnapshot health;

        // T212 rate-limits aggressively (as little as one call per few seconds on some endpoints), so
        // the instrument directory — thousands of rows that change rarely — is cached in memory.
        private IReadOnlyList<VenueInstrumentDescriptor>? instrumentCache;
        private DateTime instrumentCacheUtc;
        private string? accountCurrency;
        private string? accountNumber;

        private readonly SemaphoreSlim paceLock = new(1, 1);
        private readonly Dictionary<string, DateTime> lastCallUtc = new(StringComparer.OrdinalIgnoreCase);

        // Marks come from the positions payload, and a portfolio build asks for one mark per holding.
        // One read serves every holding for a few seconds instead of one paced download each.
        private static readonly TimeSpan MarkMaxAge = TimeSpan.FromSeconds(10);
        private sealed record PositionsRead(IReadOnlyList<VenuePositionSnapshot>? Positions, DateTime AtUtc);
        private volatile PositionsRead? lastPositions;
        private readonly SemaphoreSlim positionsRefresh = new(1, 1);

        // An order that filled or was cancelled leaves the pending book and is only in history, which
        // cannot be read by id and allows one page per ten seconds. So every order looked for shares
        // one walk: the newest page is re-read once per pass, and older pages continue from where the
        // last pass stopped. The state below is only touched while holding historyLock.
        private const string NewestHistoryPage = "/equity/history/orders?limit=50";
        private const int HistoryPagesPerPass = 3;
        private static readonly TimeSpan HistoryPass = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan HistoryRefusalHold = TimeSpan.FromHours(1);
        private readonly SemaphoreSlim historyLock = new(1, 1);
        private DateTime passStartedUtc;
        private int passPages;
        private int passRechecks;
        private HistoryCursor newestPage = new(null, DateTime.MaxValue, DateTime.MinValue);
        private HistoryCursor walk = new(null, DateTime.MaxValue, DateTime.MinValue);
        private DateTime historyRefusedUntilUtc;

        // An order whose row is not its last word yet has its page read again, which must neither
        // starve the walk nor be starved by it: whichever was asked for lately keeps one page a pass.
        private static readonly TimeSpan AskedLately = TimeSpan.FromMinutes(15);
        private DateTime walkAskedUtc;

        /// <summary>How far a read of history has got: the page that comes next (null at the end), the
        /// age of the last row read, and when the newest page it started from was read.</summary>
        private sealed record HistoryCursor(string? NextPage, DateTime OldestUtc, DateTime StartedUtc);

        /// <summary>Every history row read so far, by order id. Locked on itself.</summary>
        private readonly Dictionary<string, HistoryOrder> historyOrders = new();

        // The filled quantity an order last showed on the book (or LeftBook), and since when. Pages
        // read before that change prove nothing about it. An order first asked about after a restart
        // counts as unchanged since before the first page. Most is the largest fill it ever showed.
        private const decimal LeftBook = -1m;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (decimal Filled, DateTime SinceUtc, decimal Most)> bookStates = new();

        // T212 takes no client reference, so a submission whose outcome is unknown can only be found
        // again by what it asked for. Held from just before the POST until it is proven either way.
        internal sealed record PendingSubmission(string Ticker, OrderSide Side, decimal Quantity, DateTime SubmittedUtc)
        {
            /// <summary>When the book was first read without this order on it.</summary>
            public DateTime? NotOnBookSinceUtc { get; set; }
        }
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingSubmission> unresolvedSubmissions = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> platformOrderIds = new();

        /// <summary>The value of the <c>Authorization</c> header for a key, with or without a secret.</summary>
        internal static string BuildAuthorization(string apiKey, string? apiSecret)
            => string.IsNullOrWhiteSpace(apiSecret)
                ? apiKey
                : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:{apiSecret}"));

        /// <summary>
        /// The documented limit for an endpoint, and the bucket it shares with its siblings.
        ///
        /// The limits are strict enough that a naive poll trips them — the instrument directory
        /// allows one call every fifty seconds — and a 429 costs a whole refresh cycle, so the
        /// adapter paces itself rather than discovering the limit by hitting it. They vary by an
        /// order of magnitude *within* a path, though: listing orders is one call per five seconds
        /// while placing a market order is fifty a minute. Matching on a prefix alone would throttle
        /// execution to the speed of a report, so each endpoint is classified on its own.
        /// </summary>
        internal static (string Bucket, TimeSpan MinInterval)? LimitFor(string path)
        {
            if (path.StartsWith("/equity/metadata/instruments", StringComparison.OrdinalIgnoreCase))
                return ("instruments", TimeSpan.FromSeconds(50));
            if (path.StartsWith("/equity/metadata/exchanges", StringComparison.OrdinalIgnoreCase))
                return ("exchanges", TimeSpan.FromSeconds(30));
            if (path.StartsWith("/equity/account/summary", StringComparison.OrdinalIgnoreCase))
                return ("summary", TimeSpan.FromSeconds(5));
            if (path.StartsWith("/equity/positions", StringComparison.OrdinalIgnoreCase))
                return ("positions", TimeSpan.FromSeconds(1));
            if (path.StartsWith("/equity/history/orders", StringComparison.OrdinalIgnoreCase))
                return ("history-orders", TimeSpan.FromSeconds(10));

            if (path.StartsWith("/equity/orders", StringComparison.OrdinalIgnoreCase))
            {
                string tail = path["/equity/orders".Length..].Trim('/');
                return tail switch
                {
                    // Placing an order: fast, and never queued behind a listing call.
                    "market" => ("order-place", TimeSpan.FromMilliseconds(1250)),
                    "limit" or "stop" or "stop_limit" => ("order-place", TimeSpan.FromSeconds(2)),
                    // The whole book.
                    "" => ("order-list", TimeSpan.FromSeconds(5)),
                    // A single order by id — how an ambiguous submission gets resolved, so it has
                    // to stay quick enough to walk a handful of them.
                    _ => ("order-read", TimeSpan.FromSeconds(1))
                };
            }
            return null;
        }

        /// <summary>Open while T212 keeps rejecting this key — usually a practice key pointed at the
        /// live endpoint, or the reverse. Retrying cannot fix either.</summary>
        public AuthCircuitBreaker Auth { get; } = new();

        public VenueId Venue => VenueId.Trading212;
        public TradingEnvironment Environment { get; }
        public bool IsConfigured { get; private set; }
        public VenueHealthSnapshot Health => health;

        /// <summary>
        /// Trading 212 authenticates with an API key *pair*: the key is the username and the secret is
        /// the password of an HTTP Basic header. Older keys were a single opaque token sent raw, and
        /// T212 still accepts that (their `legacyApiKeyHeader` scheme), so a configuration with no
        /// secret falls back to it rather than failing — but a key/secret pair is what the current
        /// documentation describes and what new keys are issued as.
        /// </summary>
        public Trading212VenueAdapter(string apiKey, string? apiSecret, TradingEnvironment environment, MarketDataRouter marketData)
            : this(apiKey, apiSecret, environment, marketData, new HttpClientHandler(), () => DateTime.UtcNow, Task.Delay)
        {
        }

        internal Trading212VenueAdapter(string apiKey, string? apiSecret, TradingEnvironment environment, MarketDataRouter marketData,
            HttpMessageHandler transport, Func<DateTime> clock, Func<TimeSpan, CancellationToken, Task> delay)
        {
            http = new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(30) };
            this.clock = clock;
            this.delay = delay;
            authorization = BuildAuthorization(apiKey, apiSecret);
            this.marketData = marketData;
            Environment = environment;
            baseUrl = environment == TradingEnvironment.Live ? LiveBase : DemoBase;
            health = new VenueHealthSnapshot
            {
                Venue = VenueId.Trading212,
                Environment = environment,
                Configured = !string.IsNullOrWhiteSpace(apiKey),
                Channels =
                {
                    new ChannelHealth { Channel = "t212-rest" },
                    new ChannelHealth { Channel = "t212-orders" },
                    new ChannelHealth { Channel = "t212-history" }
                }
            };
        }

        public VenueCapabilities Capabilities { get; } = new()
        {
            Venue = VenueId.Trading212,
            DisplayName = "Trading 212",
            // Shares bought on Invest/ISA are owned outright. This is inventory, not notional.
            Exposure = ExposureKind.Inventory,
            AssetClasses = new[] { AssetClass.Equity },
            SupportsShort = false,
            SupportsLeverage = false,
            MaxLeverage = 1m,
            SupportsAttachedProtection = false,
            SupportsStreamingPrices = false,
            SupportsStreamingAccount = false,
            SupportsHistoricalData = false,
            SupportsDemoEnvironment = true,
            OrderTypes = new[] { OrderType.Market, OrderType.Limit },
            Limitations =
            {
                ["SupportsShort"] = "Trading 212 Invest holds shares outright; it cannot take short exposure. Use IG for short CFD exposure.",
                ["SupportsLeverage"] = "Invest and ISA accounts are unleveraged.",
                ["SupportsAttachedProtection"] = "The public API does not accept attached stop-loss or take-profit on Invest orders.",
                ["SupportsHistoricalData"] = "Trading 212 publishes no historical-bar endpoint; charts come from the shared market data feed.",
                ["SupportsStreamingPrices"] = "No public price stream. Prices are polled.",
                ["OrderTypes"] = "Only market and limit orders are available through the public API."
            }
        };

        public async Task<bool> ConnectAsync(CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(authorization)) { IsConfigured = false; return false; }
            Auth.Reset();
            historyRefusedUntilUtc = default;
            try
            {
                // The account summary is the documented identity call: it is the cheapest endpoint
                // that proves the key works *and* tells us the primary currency every figure is in.
                var info = await GetAsync("/equity/account/summary", ct);
                accountCurrency = info?["currency"]?.Value<string>() ?? "GBP";
                accountNumber = info?["id"]?.Value<string>() ?? $"t212-{Environment}".ToLowerInvariant();
                IsConfigured = true;
                MarkOk("t212-rest");
                MarkOk("t212-orders");
                MarkOk("t212-history");
                return true;
            }
            catch (Exception ex)
            {
                IsConfigured = false;
                MarkFailed("t212-rest", ex.Message);
                return false;
            }
        }

        public async Task<IReadOnlyList<VenueInstrumentDescriptor>> GetInstrumentsAsync(string? search = null, CancellationToken ct = default)
        {
            if (instrumentCache == null || DateTime.UtcNow - instrumentCacheUtc > TimeSpan.FromHours(12))
            {
                var array = await GetArrayAsync("/equity/metadata/instruments", ct);
                var list = new List<VenueInstrumentDescriptor>();
                foreach (var item in array)
                {
                    string ticker = item["ticker"]?.Value<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(ticker)) continue;
                    list.Add(new VenueInstrumentDescriptor
                    {
                        Venue = VenueId.Trading212,
                        VenueSymbol = ticker,
                        DisplayName = item["name"]?.Value<string>() ?? ticker,
                        AssetClass = AssetClass.Equity,
                        BaseAsset = item["shortName"]?.Value<string>() ?? ticker.Split('_')[0],
                        QuoteCurrency = item["currencyCode"]?.Value<string>() ?? accountCurrency ?? "GBP",
                        // T212 publishes no minimum or step size — only a maximum. Fractional shares
                        // are supported, so the step is the smallest fraction the API will accept
                        // rather than a venue-declared figure we do not actually have.
                        QuantityStep = 0.0001m,
                        MinQuantity = 0.0001m,
                        MaxQuantity = item["maxOpenQuantity"]?.Value<decimal?>(),
                        Tradeable = true,
                        TradingStatus = item["type"]?.Value<string>()
                    });
                }
                instrumentCache = list;
                instrumentCacheUtc = DateTime.UtcNow;
            }

            if (string.IsNullOrWhiteSpace(search)) return instrumentCache;
            return instrumentCache
                .Where(i => i.VenueSymbol.Contains(search, StringComparison.OrdinalIgnoreCase)
                         || i.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase))
                .Take(200).ToList();
        }

        public async Task<VenueAccountSnapshot> GetAccountAsync(CancellationToken ct = default)
        {
            var summary = await GetAsync("/equity/account/summary", ct);
            var positions = await GetPositionsAsync(ct);

            var inventory = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var position in positions) inventory[position.VenueSymbol] = position.Quantity;

            var cash = summary?["cash"];
            var investments = summary?["investments"];

            // T212 splits cash three ways and only one of them can actually be spent. Adding them
            // into a single "balance" would overstate what an order can draw on, so the spendable
            // part is reported as available funds and the whole as the balance.
            decimal? available = cash?["availableToTrade"]?.Value<decimal?>();
            decimal? inPies = cash?["inPies"]?.Value<decimal?>();
            decimal? reserved = cash?["reservedForOrders"]?.Value<decimal?>();
            decimal? totalCash = available.HasValue || inPies.HasValue || reserved.HasValue
                ? (available ?? 0m) + (inPies ?? 0m) + (reserved ?? 0m)
                : null;

            if (!string.IsNullOrWhiteSpace(summary?["currency"]?.Value<string>()))
                accountCurrency = summary!["currency"]!.Value<string>();

            return new VenueAccountSnapshot
            {
                Venue = VenueId.Trading212,
                AccountId = accountNumber ?? $"t212-{Environment}".ToLowerInvariant(),
                Environment = Environment,
                AsOfUtc = DateTime.UtcNow,
                BaseCurrency = accountCurrency ?? "GBP",
                Balance = totalCash,
                // `totalValue` is cash plus the market value of the holdings — the whole account.
                Equity = summary?["totalValue"]?.Value<decimal?>()
                         ?? (totalCash + investments?["currentValue"]?.Value<decimal?>()),
                AvailableFunds = available,
                UnrealizedPnL = investments?["unrealizedProfitLoss"]?.Value<decimal?>(),
                Inventory = inventory
            };
        }

        public async Task<IReadOnlyList<VenuePositionSnapshot>> GetPositionsAsync(CancellationToken ct = default)
        {
            var array = await GetArrayAsync("/equity/positions", ct);
            var list = new List<VenuePositionSnapshot>();
            foreach (var item in array)
            {
                decimal quantity = item["quantity"]?.Value<decimal?>() ?? 0m;
                // The ticker moved inside `instrument` in the public API; the flat form is kept as a
                // fallback so a response from either shape still identifies the holding.
                string ticker = item["instrument"]?["ticker"]?.Value<string>()
                                ?? item["ticker"]?.Value<string>() ?? "";
                if (quantity == 0m || string.IsNullOrWhiteSpace(ticker)) continue;
                list.Add(new VenuePositionSnapshot
                {
                    Venue = VenueId.Trading212,
                    VenueSymbol = ticker,
                    Quantity = quantity,
                    Exposure = ExposureKind.Inventory,
                    // Both prices are in the *instrument's* currency, not the account's.
                    AveragePrice = item["averagePricePaid"]?.Value<decimal?>(),
                    MarkPrice = item["currentPrice"]?.Value<decimal?>(),
                    // walletImpact is the same figure converted into the account currency, which is
                    // the only one that can be added to anything else the firm holds.
                    UnrealizedPnL = item["walletImpact"]?["unrealizedProfitLoss"]?.Value<decimal?>(),
                    VenuePositionId = ticker
                });
            }
            lastPositions = new PositionsRead(list, DateTime.UtcNow);
            return list;
        }

        /// <summary>The positions for marking: a read from the last few seconds if there is one,
        /// otherwise one fresh read shared by every caller waiting on it. Null when T212 failed just
        /// now, so the marks fall straight through to the market data feed.</summary>
        private async Task<IReadOnlyList<VenuePositionSnapshot>?> GetPositionsForMarksAsync(CancellationToken ct)
        {
            var last = lastPositions;
            if (last != null && DateTime.UtcNow - last.AtUtc < MarkMaxAge) return last.Positions;

            await positionsRefresh.WaitAsync(ct);
            try
            {
                last = lastPositions;
                if (last != null && DateTime.UtcNow - last.AtUtc < MarkMaxAge) return last.Positions;
                try { return await GetPositionsAsync(ct); }
                catch
                {
                    lastPositions = new PositionsRead(null, DateTime.UtcNow);
                    return null;
                }
            }
            finally { positionsRefresh.Release(); }
        }

        public async Task<IReadOnlyList<VenueOrderSnapshot>> GetWorkingOrdersAsync(CancellationToken ct = default)
        {
            var array = await GetArrayAsync("/equity/orders", ct);
            var orders = array.Select(ToOrderSnapshot).Where(o => o != null).Select(o => o!).ToList();
            // These say which orders are on the book, not what they filled at; fills are only taken
            // from QueryOrdersAsync, which finds the price first.
            foreach (var order in orders) NoteBookState(order.VenueOrderId, order.FilledQuantity);
            return orders;
        }

        public async Task<IReadOnlyList<VenueOrderSnapshot>> QueryOrdersAsync(IEnumerable<string> venueOrderIds, CancellationToken ct = default)
        {
            var results = new List<VenueOrderSnapshot>();
            foreach (var id in venueOrderIds.Distinct())
            {
                if (string.IsNullOrWhiteSpace(id)) continue;

                // A client reference from a submission whose outcome is unknown. T212 never saw it,
                // so asking for it by id can only 404; look for the order it asked for instead.
                if (unresolvedSubmissions.TryGetValue(id, out var submission))
                {
                    var found = await FindSubmittedOrderAsync(id, submission, ct);
                    if (found != null) results.Add(found);
                    continue;
                }
                // T212 order ids are numbers; anything else is a reference it cannot know.
                if (!long.TryParse(id, out _)) continue;

                if (KnownFinished(id) is { } finished) { results.Add(finished); continue; }

                VenueOrderSnapshot? snapshot = null;
                bool leftBook = false;
                try
                {
                    var item = await GetAsync($"/equity/orders/{Uri.EscapeDataString(id)}", ct);
                    snapshot = item == null ? null : ToOrderSnapshot(item);
                }
                catch (Trading212ApiException ex) when (ex.Status == HttpStatusCode.NotFound) { leftBook = true; }

                // A working order that has left the book has either filled or been cancelled, and only
                // the history can say which and at what price. If history cannot say yet, nothing is
                // returned: the caller treats absence as "still unproven".
                if (leftBook) snapshot = await FindInHistoryAsync(id, NoteBookState(id, LeftBook), 0m, ct);
                else if (snapshot != null) snapshot = await WithFillPriceAsync(snapshot, ct);
                if (snapshot != null) results.Add(snapshot);
            }
            return results;
        }

        /// <summary>Record what the book says about an order; returns when it last changed.</summary>
        private DateTime NoteBookState(string id, decimal filled)
            => bookStates.AddOrUpdate(id, _ => (filled, DateTime.MinValue, filled),
                (_, known) => known.Filled == filled ? known : (filled, clock(), Math.Max(known.Most, filled))).SinceUtc;

        /// <summary>
        /// The book reports filled quantities but not always a price. A fill passed on without one is
        /// recorded as done and never booked, so its price comes from history, and until history has it
        /// nothing is returned for the order.
        /// </summary>
        private async Task<VenueOrderSnapshot?> WithFillPriceAsync(VenueOrderSnapshot order, CancellationToken ct)
        {
            var since = NoteBookState(order.VenueOrderId, order.FilledQuantity);
            bool unpriced = order.AverageFillPrice is not > 0m
                            && (order.FilledQuantity > 0m || order.Status == OrderStatus.Filled);
            return unpriced ? await FindInHistoryAsync(order.VenueOrderId, since, order.FilledQuantity, ct) : order;
        }

        private static bool IsFinal(OrderStatus status) => status is OrderStatus.Filled or OrderStatus.Cancelled or OrderStatus.Rejected;

        private VenueOrderSnapshot? KnownFinished(string id)
        {
            lock (historyOrders)
                return historyOrders.TryGetValue(id, out var known) && IsFinal(known.Row.Status) ? known.Resolve() : null;
        }

        private bool InHistory(string id) { lock (historyOrders) return historyOrders.ContainsKey(id); }

        /// <summary>What the pages read so far prove about an order: its final outcome, or a fill of at
        /// least the quantity the book reported. History can lag the book, so any other row counts only
        /// in the pass that read it, and is read again by the next; one showing less than the book once
        /// did is held back, as passing it on would have the difference booked twice.</summary>
        private VenueOrderSnapshot? KnownFromHistory(string id, DateTime sinceUtc, decimal minFilled)
        {
            lock (historyOrders)
            {
                if (!historyOrders.TryGetValue(id, out var known)) return null;
                known.AskedUtc = clock();
                if (known.Resolve() is not { } order || order.FilledQuantity < minFilled) return null;
                if (IsFinal(order.Status) || minFilled > 0m) { known.AskedUtc = default; return order; }
                if (bookStates.TryGetValue(id, out var book) && order.FilledQuantity < book.Most) return null;
                return known.ReadUtc >= sinceUtc && clock() - known.ReadUtc <= HistoryPass ? order : null;
            }
        }

        /// <summary>True when the order's row was last read before the current newest page and is not on
        /// it, so its own page has to be read again, or when missing fills may be on the page after.</summary>
        private bool NeedsRecheck(HistoryOrder order)
            => order.ReadUtc < newestPage.StartedUtc || (order.RestOnPage != null && order.Resolve() == null);

        private bool NeedsRecheck(string id)
        {
            lock (historyOrders) return historyOrders.TryGetValue(id, out var known) && NeedsRecheck(known);
        }

        /// <summary>The order whose row has gone unread longest, of those asked for lately.</summary>
        private HistoryOrder? NextRecheck()
        {
            lock (historyOrders)
                return historyOrders.Values
                    .Where(o => clock() - o.AskedUtc <= AskedLately && NeedsRecheck(o))
                    .MinBy(o => o.ReadUtc);
        }

        /// <summary>Read the page that held the most overdue row. If the row has moved down since, the
        /// next recheck looks one page further, and starts below the newest page after the last one.</summary>
        private async Task<bool> TryRecheckAsync(CancellationToken ct)
        {
            StartPassIfDue();
            if (passRechecks > 0 && clock() - walkAskedUtc <= AskedLately) return false;
            if (NextRecheck() is not { } order) return false;
            string? rest;
            lock (historyOrders) rest = order.Resolve() == null ? order.RestOnPage : null;
            if ((rest ?? order.Page ?? newestPage.NextPage) is not { } page) return false;
            HistoryCursor? read;
            try { read = await TryReadHistoryPageAsync(page, ct); }
            catch (Trading212ApiException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            {
                // The page's address is no longer good; look for the row from the top instead.
                order.Page = order.RestOnPage = null;
                throw;
            }
            if (read == null) return false;
            passRechecks++;
            lock (historyOrders)
            {
                if (rest == null) order.Page = order.ReadUtc >= read.StartedUtc ? page : read.NextPage;
                // Not on the page after either, so the next recheck starts at its newest row again.
                else if (order.RestOnPage == rest) order.RestOnPage = null;
            }
            return true;
        }

        /// <summary>Read the next page of the shared walk, leaving a page for a recheck that is due.</summary>
        private async Task<bool> TryWalkAsync(string page, CancellationToken ct)
        {
            StartPassIfDue();
            walkAskedUtc = clock();
            if (passPages == HistoryPagesPerPass - 1 && passRechecks == 0 && NextRecheck() != null) return false;
            if (await TryReadHistoryPageAsync(page, ct) is not { } read) return false;
            walk = read with { StartedUtc = walk.StartedUtc };
            return true;
        }

        /// <summary>
        /// Look for one order in history, reading on only while a page could still hold it and this pass
        /// has pages left. Null means not proven yet; the next pass carries on from there.
        /// </summary>
        private async Task<VenueOrderSnapshot?> FindInHistoryAsync(string id, DateTime sinceUtc, decimal minFilled, CancellationToken ct)
        {
            await historyLock.WaitAsync(ct);
            try
            {
                bool walked = false;
                while (true)
                {
                    if (KnownFromHistory(id, sinceUtc, minFilled) is { } found)
                    {
                        // Found by the walk, so the walk is no longer waited for on its account.
                        if (walked) walkAskedUtc = default;
                        return found;
                    }
                    if (!NewestPageIsCurrent(sinceUtc))
                    {
                        if (await TryReadHistoryPageAsync(NewestHistoryPage, ct) == null) return null;
                    }
                    else if (NeedsRecheck(id))
                    {
                        if (!await TryRecheckAsync(ct)) return null;
                    }
                    else
                    {
                        // An order that changed a moment ago belongs on the newest page. If it is not
                        // there yet, older pages will not have it; the next pass reads the newest again.
                        if (clock() - sinceUtc < HistoryPass && !InHistory(id)) return null;
                        if (NextWalkPage(sinceUtc) is not { } page || !await TryWalkAsync(page, ct)) return null;
                        walked = true;
                    }
                }
            }
            finally { historyLock.Release(); }
        }

        /// <summary>Read history back to a point in time. False while pages are still missing; true once
        /// they are read, or when this key cannot read history and the book is all there is.</summary>
        private async Task<bool> ReadHistoryBackToAsync(DateTime oldestUtc, DateTime sinceUtc, CancellationToken ct)
        {
            await historyLock.WaitAsync(ct);
            try
            {
                while (true)
                {
                    if (!NewestPageIsCurrent(sinceUtc))
                    {
                        if (await TryReadHistoryPageAsync(NewestHistoryPage, ct) == null) return HistoryRefused;
                        continue;
                    }
                    if (newestPage.OldestUtc < oldestUtc) return true;
                    if (NextWalkPage(sinceUtc) is not { } page || walk.OldestUtc < oldestUtc) return true;
                    if (!await TryWalkAsync(page, ct)) return HistoryRefused;
                }
            }
            finally { historyLock.Release(); }
        }

        private bool HistoryRefused => clock() < historyRefusedUntilUtc;

        private bool NewestPageIsCurrent(DateTime sinceUtc)
            => newestPage.StartedUtc >= sinceUtc && newestPage.StartedUtc != default && clock() - newestPage.StartedUtc <= HistoryPass;

        /// <summary>The next older page, or null when all of them are read. If the order changed after the
        /// walk began, the pages behind it prove nothing and the walk starts over, once per change.</summary>
        private string? NextWalkPage(DateTime sinceUtc)
        {
            if (walk.StartedUtc < sinceUtc) walk = newestPage;
            return walk.NextPage;
        }

        private void StartPassIfDue()
        {
            if (clock() - passStartedUtc > HistoryPass) { passStartedUtc = clock(); passPages = 0; passRechecks = 0; }
        }

        /// <summary>Read one page of history into <see cref="historyOrders"/>. Null when this pass has
        /// used its pages or the key may not read history.</summary>
        private async Task<HistoryCursor?> TryReadHistoryPageAsync(string path, CancellationToken ct)
        {
            if (HistoryRefused) return null;
            StartPassIfDue();
            if (passPages >= HistoryPagesPerPass) return null;
            passPages++;

            await PaceAsync(path, ct);
            var readUtc = clock();
            using var request = Build(HttpMethod.Get, path);
            using var response = await http.SendAsync(request, ct);
            string text = await response.Content.ReadAsStringAsync(ct);
            string described = Describe(response.StatusCode, text);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                // History has a scope of its own. A key without it is still good for everything else,
                // so this must not count towards the credential breaker.
                historyRefusedUntilUtc = clock() + HistoryRefusalHold;
                MarkFailed("t212-history", "This Trading 212 key cannot read order history (403), so orders that have left the "
                    + "book cannot be confirmed or booked. Give the key the history:orders scope, then use Reconnect venues.");
                return null;
            }
            NoteOutcome(response, described);
            if (!response.IsSuccessStatusCode)
            {
                MarkFailed("t212-history", described);
                if (response.StatusCode == HttpStatusCode.Unauthorized) MarkFailed("t212-rest", described);
                throw new Trading212ApiException(described, response.StatusCode);
            }
            MarkOk("t212-history");

            var body = string.IsNullOrWhiteSpace(text) ? null : JObject.Parse(text);
            bool meetsKnown;
            DateTime oldest;
            lock (historyOrders) (meetsKnown, oldest) = ReadHistoryPage(body, historyOrders, readUtc, path == NewestHistoryPage ? null : path);
            var cursor = new HistoryCursor(NextHistoryPath(body), oldest, readUtc);
            if (path == NewestHistoryPage)
            {
                newestPage = cursor;
                // More new rows than one page holds: walk down again rather than leave a gap.
                if (walk.StartedUtc == default || (!meetsKnown && cursor.NextPage != null)) walk = cursor;
            }
            return cursor;
        }

        /// <summary>
        /// Find the order an unknown submission placed, if it placed one: the same ticker, side and
        /// quantity, created around the time of the request, and not already known to be another
        /// platform order. Only a single match counts — two candidates prove nothing, and the order
        /// stays unknown for a person to settle.
        /// </summary>
        private async Task<VenueOrderSnapshot?> FindSubmittedOrderAsync(string clientReference, PendingSubmission submission, CancellationToken ct)
        {
            bool OtherPlatformOrder(string id) => platformOrderIds.ContainsKey(id);

            var book = await GetWorkingOrdersAsync(ct);
            if (MatchSubmission(submission, book, OtherPlatformOrder) == null) submission.NotOnBookSinceUtc ??= clock();
            var since = submission.NotOnBookSinceUtc ?? submission.SubmittedUtc;

            if (!await ReadHistoryBackToAsync(submission.SubmittedUtc - SubmissionMatchBefore, since, ct)) return null;
            var candidates = new List<VenueOrderSnapshot>(book);
            lock (historyOrders) candidates.AddRange(historyOrders.Values.Select(o => o.Row));

            var match = MatchSubmission(submission, candidates, OtherPlatformOrder);
            if (match == null) return null;
            // A history row matches on what was ordered; its fills are added up separately.
            match = book.Contains(match)
                ? await WithFillPriceAsync(match, ct)
                : await FindInHistoryAsync(match.VenueOrderId, since, 0m, ct);
            if (match == null) return null;

            platformOrderIds[match.VenueOrderId] = 0;
            unresolvedSubmissions.TryRemove(clientReference, out _);
            return match;
        }

        private static readonly TimeSpan SubmissionMatchBefore = TimeSpan.FromMinutes(2);

        internal static VenueOrderSnapshot? MatchSubmission(PendingSubmission submission, IEnumerable<VenueOrderSnapshot> candidates, Func<string, bool> isOtherPlatformOrder)
        {
            var matches = candidates
                .Where(o => string.Equals(o.VenueSymbol, submission.Ticker, StringComparison.OrdinalIgnoreCase)
                            && o.Side == submission.Side
                            && Math.Abs(o.Quantity - submission.Quantity) < 0.00000001m
                            && o.CreatedUtc is { } created
                            && created >= submission.SubmittedUtc - SubmissionMatchBefore
                            && created <= submission.SubmittedUtc.AddMinutes(5)
                            && !isOtherPlatformOrder(o.VenueOrderId))
                .GroupBy(o => o.VenueOrderId)
                // The same order can be on the book and in history mid-transition; history is final.
                .Select(g => g.OrderByDescending(o => IsFinal(o.Status)).First())
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        /// <summary>T212 returns the next page as a path from the API root (`/api/v0/equity/…`).</summary>
        internal static string? NextHistoryPath(JObject? response)
        {
            string? next = response?["nextPagePath"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(next)) return null;
            int at = next.IndexOf("/equity/", StringComparison.OrdinalIgnoreCase);
            // Taking an unfamiliar form for the last page would wrongly prove older orders absent.
            return at >= 0 ? next[at..] : "/equity/history/orders?" + next.TrimStart('?');
        }

        /// <summary>
        /// Fold one page of history into the orders already read. T212 returns a row per fill, so an
        /// order filled in parts spans several rows and possibly several pages. Returns whether the page
        /// reached rows that were known before it, and the age of its last row.
        /// </summary>
        internal static (bool MeetsKnown, DateTime OldestUtc) ReadHistoryPage(JObject? response, Dictionary<string, HistoryOrder> orders, DateTime readUtc, string? page = null)
        {
            bool meetsKnown = false;
            var oldest = DateTime.MinValue;
            HistoryOrder? last = null;
            foreach (var item in response?["items"] as JArray ?? new JArray())
            {
                if ((item["order"] as JObject ?? item as JObject) is not { } order) continue;
                string? id = order["id"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(id)) continue;

                var row = ToHistoryRow(id!, order);
                if (!orders.TryGetValue(id!, out var known)) orders[id!] = known = new HistoryOrder(row) { Page = page };
                // A row that was on the newest page can only move to the pages just below it.
                if (page == null) known.Page = null;
                known.RestOnPage = null;
                last = known;
                meetsKnown |= known.Add(row, order, item["fill"] as JObject, readUtc);
                oldest = row.CreatedUtc ?? DateTime.MaxValue;
            }
            if (last != null) last.RestOnPage = NextHistoryPath(response);
            return (meetsKnown, oldest);
        }

        /// <summary>
        /// The order part of a history row, without its fill. The current API nests it as
        /// <c>{ order, fill }</c>; the older flat form (<c>orderedQuantity</c>, <c>fillPrice</c>,
        /// <c>dateCreated</c>) is still read so a response in either shape resolves the order.
        /// </summary>
        private static VenueOrderSnapshot ToHistoryRow(string id, JObject order)
        {
            decimal quantity = order["quantity"]?.Value<decimal?>() ?? order["orderedQuantity"]?.Value<decimal?>() ?? 0m;
            string status = order["status"]?.Value<string>() ?? "";
            string? side = order["side"]?.Value<string>();
            return new VenueOrderSnapshot
            {
                Venue = VenueId.Trading212,
                VenueOrderId = id,
                VenueSymbol = order["instrument"]?["ticker"]?.Value<string>()
                              ?? order["ticker"]?.Value<string>() ?? "",
                Side = side != null
                    ? (side.Equals("SELL", StringComparison.OrdinalIgnoreCase) ? OrderSide.Sell : OrderSide.Buy)
                    : (quantity >= 0m ? OrderSide.Buy : OrderSide.Sell),
                Quantity = Math.Abs(quantity),
                Status = MapStatus(status),
                CreatedUtc = AsUtc(order["createdAt"]?.Value<DateTime?>() ?? order["dateCreated"]?.Value<DateTime?>()),
                Reason = status
            };
        }

        /// <summary>One order as history tells it: its latest row and every fill seen for it.</summary>
        internal sealed class HistoryOrder(VenueOrderSnapshot row)
        {
            private readonly Dictionary<string, (decimal? Quantity, decimal Price)> fills = new();
            private readonly HashSet<string> rows = new();
            private decimal? filledQuantity;
            private decimal filledValue;

            public VenueOrderSnapshot Row { get; private set; } = row;
            public DateTime ReadUtc { get; private set; }
            /// <summary>The page to read for its newest row; null for the one below the newest page.</summary>
            public string? Page { get; set; }
            /// <summary>The page after, when its rows ran to the end of a page and may go on there.</summary>
            public string? RestOnPage { get; set; }
            /// <summary>When it was last asked for without a lasting answer.</summary>
            public DateTime AskedUtc { get; set; }

            /// <summary>Fold in one row. True when that row had been read before.</summary>
            public bool Add(VenueOrderSnapshot latest, JObject order, JObject? fill, DateTime readUtc)
            {
                ReadUtc = readUtc;
                if (!IsFinal(Row.Status) || IsFinal(latest.Status)) Row = latest;
                if (order["filledQuantity"]?.Value<decimal?>() is { } filled)
                    filledQuantity = Math.Max(filledQuantity ?? 0m, Math.Abs(filled));
                if (order["filledValue"]?.Value<decimal?>() is { } value && value != 0m) filledValue = Math.Abs(value);

                decimal? price = fill?["price"]?.Value<decimal?>() ?? order["fillPrice"]?.Value<decimal?>();
                string fillId = fill?["id"]?.Value<string>() ?? order["fillId"]?.Value<string>() ?? "";
                decimal? quantity = fill?["quantity"]?.Value<decimal?>();
                if (price is > 0m) fills[fillId] = (quantity is { } q ? Math.Abs(q) : null, price.Value);
                return !rows.Add(fillId);
            }

            /// <summary>The order with its whole filled quantity at the weighted average price of its
            /// fills, or null while part of that quantity still has no price.</summary>
            public VenueOrderSnapshot? Resolve()
            {
                bool weighed = fills.Count > 0 && fills.Values.All(f => f.Quantity.HasValue);
                decimal found = weighed ? fills.Values.Sum(f => f.Quantity!.Value) : 0m;
                decimal filled = filledQuantity is > 0m ? filledQuantity.Value
                    : Row.Status == OrderStatus.Filled ? Row.Quantity : found;
                if (filled <= 0m) return Row.Status == OrderStatus.Filled || fills.Count > 0 ? null : Snapshot(0m, null);

                decimal? price = null;
                if (weighed && found > 0m && found >= filled - 0.000001m)
                    price = fills.Values.Sum(f => f.Quantity!.Value * f.Price) / found;
                else if (!weighed && fills.Count == 1) price = fills.Values.First().Price;
                else if (fills.Count == 0 && filledValue > 0m) price = filledValue / filled;
                return price is > 0m ? Snapshot(filled, price) : null;
            }

            private VenueOrderSnapshot Snapshot(decimal filled, decimal? price) => new()
            {
                Venue = Row.Venue,
                VenueOrderId = Row.VenueOrderId,
                VenueSymbol = Row.VenueSymbol,
                Side = Row.Side,
                Quantity = Row.Quantity,
                FilledQuantity = filled,
                AverageFillPrice = price,
                Status = Row.Status,
                CreatedUtc = Row.CreatedUtc,
                Reason = Row.Reason
            };
        }

        private static DateTime? AsUtc(DateTime? value) => value switch
        {
            null => null,
            { Kind: DateTimeKind.Utc } v => v,
            { Kind: DateTimeKind.Local } v => v.ToUniversalTime(),
            { } v => DateTime.SpecifyKind(v, DateTimeKind.Utc)
        };

        public async Task<VenueSubmissionResult> SubmitOrderAsync(OrderRequest request, string clientReference, CancellationToken ct = default)
        {
            // T212 has no client-reference field, so idempotency cannot be pushed down to the venue.
            // The platform's own UNIQUE client reference still prevents a duplicate *proposal*, and an
            // ambiguous response is reported as Unknown so nothing is ever blindly retried.
            string path = request.Type == OrderType.Limit ? "/equity/orders/limit" : "/equity/orders/market";
            var body = new JObject
            {
                ["ticker"] = request.Symbol,
                ["quantity"] = request.Side == OrderSide.Buy ? request.Qty : -request.Qty
            };
            if (request.Type == OrderType.Limit)
            {
                body["limitPrice"] = request.LimitPrice ?? 0m;
                body["timeValidity"] = "DAY";
            }

            // Recorded before the request goes out, so a timeout or 5xx can still be traced to the
            // order it may have placed; dropped again the moment the outcome is proven.
            unresolvedSubmissions[clientReference] = new PendingSubmission(request.Symbol, request.Side, request.Qty, clock());
            try
            {
                var response = await PostAsync(path, body, ct);
                string? id = response?["id"]?.Value<string>();
                MarkOk("t212-orders");
                if (string.IsNullOrWhiteSpace(id))
                    return VenueSubmissionResult.Unknown("Trading 212 accepted the request but returned no order id.", clientReference);
                unresolvedSubmissions.TryRemove(clientReference, out _);
                platformOrderIds[id!] = 0;
                NoteBookState(id!, 0m);
                return VenueSubmissionResult.Accepted(id!, clientReference);
            }
            catch (Trading212ApiException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                                                        or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                // The venue explicitly refused: that is a proven outcome, not an unknown one. A 429
                // is refused before the order is looked at, so nothing was placed.
                unresolvedSubmissions.TryRemove(clientReference, out _);
                MarkOk("t212-orders");
                return VenueSubmissionResult.Rejected(ex.Message);
            }
            catch (Exception ex)
            {
                MarkFailed("t212-orders", ex.Message);
                return VenueSubmissionResult.Unknown($"Trading 212 submission could not be proven: {ex.Message}", clientReference);
            }
        }

        public async Task<bool> CancelOrderAsync(string venueOrderId, CancellationToken ct = default)
        {
            try
            {
                using var request = Build(HttpMethod.Delete, $"/equity/orders/{Uri.EscapeDataString(venueOrderId)}");
                using var response = await http.SendAsync(request, ct);
                return response.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        /// <summary>
        /// T212 exposes a price only as part of the portfolio payload, so an instrument the account
        /// does not hold has no venue price at all. The shared market data feed answers for those —
        /// which is also what the charts use, so a quote and its chart cannot disagree.
        /// </summary>
        public async Task<decimal> GetLatestPriceAsync(string venueSymbol, CancellationToken ct = default)
        {
            try
            {
                var positions = await GetPositionsForMarksAsync(ct);
                var held = positions?.FirstOrDefault(p => string.Equals(p.VenueSymbol, venueSymbol, StringComparison.OrdinalIgnoreCase));
                if (held?.MarkPrice is > 0m) return held.MarkPrice.Value;
            }
            catch { }

            try { return await marketData.GetLatestPriceAsync(ToMarketSymbol(venueSymbol), AssetClass.Equity, ct); }
            catch { return 0m; }
        }

        public Task<IReadOnlyList<OHLCCandle>> GetHistoricalCandlesAsync(string venueSymbol, TimeInterval interval, int count, CancellationToken ct = default)
            => marketData.GetHistoricalCandlesAsync(ToMarketSymbol(venueSymbol), interval, count, AssetClass.Equity, ct);

        /// <summary>
        /// T212 tickers carry a venue and currency suffix (`AAPL_US_EQ`, `VUSAl_EQ`). The leading
        /// segment is the exchange ticker the market-data feed knows.
        /// </summary>
        public static string ToMarketSymbol(string venueSymbol)
        {
            if (string.IsNullOrWhiteSpace(venueSymbol)) return venueSymbol;
            string root = venueSymbol.Split('_')[0];
            // London listings carry a trailing lower-case `l` and trade in pence on Yahoo as `.L`.
            return root.Length > 1 && root[^1] == 'l' && char.IsUpper(root[0]) ? $"{root[..^1]}.L" : root;
        }

        // ── transport ─────────────────────────────────────────────────────────────

        private HttpRequestMessage Build(HttpMethod method, string path)
        {
            if (Auth.IsOpen) throw new Trading212ApiException(Auth.Reason, HttpStatusCode.Forbidden);
            var request = new HttpRequestMessage(method, baseUrl + path);
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            return request;
        }

        /// <summary>Record what the response means for the credential before surfacing it.</summary>
        private void NoteOutcome(HttpResponseMessage response, string described)
        {
            if (response.IsSuccessStatusCode) { Auth.RecordSuccess(); return; }
            if (AuthCircuitBreaker.IsRejection(response.StatusCode)) Auth.RecordRejection(described);
        }

        private async Task<JObject?> GetAsync(string path, CancellationToken ct)
        {
            await PaceAsync(path, ct);
            using var request = Build(HttpMethod.Get, path);
            using var response = await http.SendAsync(request, ct);
            string text = await response.Content.ReadAsStringAsync(ct);
            NoteOutcome(response, Describe(response.StatusCode, text));
            if (!response.IsSuccessStatusCode)
            {
                // "No such order" is a proper answer, given for every order that has left the book.
                // Marking the channel down for it would block new orders.
                if (response.StatusCode == HttpStatusCode.NotFound) MarkOk("t212-rest");
                else MarkFailed("t212-rest", Describe(response.StatusCode, text));
                throw new Trading212ApiException(Describe(response.StatusCode, text), response.StatusCode);
            }
            MarkOk("t212-rest");
            return string.IsNullOrWhiteSpace(text) ? null : JObject.Parse(text);
        }

        private async Task<JArray> GetArrayAsync(string path, CancellationToken ct)
        {
            await PaceAsync(path, ct);
            using var request = Build(HttpMethod.Get, path);
            using var response = await http.SendAsync(request, ct);
            string text = await response.Content.ReadAsStringAsync(ct);
            NoteOutcome(response, Describe(response.StatusCode, text));
            if (!response.IsSuccessStatusCode)
            {
                MarkFailed("t212-rest", Describe(response.StatusCode, text));
                throw new Trading212ApiException(Describe(response.StatusCode, text), response.StatusCode);
            }
            MarkOk("t212-rest");
            return string.IsNullOrWhiteSpace(text) ? new JArray() : JArray.Parse(text);
        }

        private async Task<JObject?> PostAsync(string path, JObject body, CancellationToken ct)
        {
            await PaceAsync(path, ct);
            using var request = Build(HttpMethod.Post, path);
            request.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, ct);
            string text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new Trading212ApiException(Describe(response.StatusCode, text), response.StatusCode);
            return string.IsNullOrWhiteSpace(text) ? null : JObject.Parse(text);
        }

        private static string Describe(HttpStatusCode status, string body)
        {
            string detail = body.Length > 300 ? body[..300] : body;
            return status switch
            {
                HttpStatusCode.Unauthorized => "Trading 212 rejected the API key (401). A key only works in the environment it was generated in — switch the app to Practice mode before generating a demo key, and use an Invest/ISA key for live.",
                HttpStatusCode.Forbidden => $"Trading 212 refused the request (403) — the API key is missing a required scope. {detail}",
                HttpStatusCode.TooManyRequests => "Trading 212 rate limit hit (429). The adapter backs off rather than retrying immediately.",
                _ => $"Trading 212 request failed ({(int)status}): {detail}"
            };
        }

        internal static VenueOrderSnapshot? ToOrderSnapshot(JToken item)
        {
            string? id = item["id"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(id)) return null;
            decimal quantity = item["quantity"]?.Value<decimal?>() ?? 0m;
            decimal filled = item["filledQuantity"]?.Value<decimal?>() ?? 0m;
            decimal filledValue = item["filledValue"]?.Value<decimal?>() ?? 0m;
            string status = item["status"]?.Value<string>() ?? "";
            string? side = item["side"]?.Value<string>();

            return new VenueOrderSnapshot
            {
                Venue = VenueId.Trading212,
                VenueOrderId = id!,
                VenueSymbol = item["instrument"]?["ticker"]?.Value<string>()
                              ?? item["ticker"]?.Value<string>() ?? "",
                // T212 states the side explicitly; the sign of the quantity is only the *request*
                // convention, so trust the field and fall back to the sign only if it is absent.
                Side = side != null
                    ? (side.Equals("SELL", StringComparison.OrdinalIgnoreCase) ? OrderSide.Sell : OrderSide.Buy)
                    : (quantity >= 0m ? OrderSide.Buy : OrderSide.Sell),
                Quantity = Math.Abs(quantity),
                FilledQuantity = Math.Abs(filled),
                // There is no average-fill field: it is the filled value over the filled quantity.
                AverageFillPrice = filled != 0m && filledValue != 0m ? Math.Abs(filledValue / filled) : null,
                Status = MapStatus(status),
                CreatedUtc = AsUtc(item["createdAt"]?.Value<DateTime?>()),
                Reason = status
            };
        }

        private static OrderStatus MapStatus(string status) => status.ToUpperInvariant() switch
        {
            "FILLED" => OrderStatus.Filled,
            "CANCELLED" or "CANCELED" => OrderStatus.Cancelled,
            "REJECTED" => OrderStatus.Rejected,
            "PARTIALLY_FILLED" => OrderStatus.PartiallyFilled,
            // LOCAL, UNCONFIRMED, CONFIRMED, NEW, CANCELLING, REPLACING, REPLACED are all
            // still live on the book: the order exists and has not resolved either way.
            _ => OrderStatus.Open
        };

        /// <summary>
        /// Hold the caller until this endpoint's documented limit allows another call. T212 counts
        /// per account rather than per key, so waiting is the only way to stay inside the limit —
        /// and a short wait is always cheaper than the 429 it prevents.
        /// </summary>
        private async Task PaceAsync(string path, CancellationToken ct)
        {
            if (LimitFor(path) is not { } limit) return;

            TimeSpan wait;
            await paceLock.WaitAsync(ct);
            try
            {
                var now = clock();
                wait = lastCallUtc.TryGetValue(limit.Bucket, out var last)
                    ? limit.MinInterval - (now - last)
                    : TimeSpan.Zero;
                if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
                // Book the slot before releasing, so two concurrent callers queue rather than collide.
                lastCallUtc[limit.Bucket] = now + wait;
            }
            finally { paceLock.Release(); }

            if (wait > TimeSpan.Zero) await delay(wait, ct);
        }

        private void MarkOk(string channel)
        {
            var c = health.Channels.FirstOrDefault(x => x.Channel == channel);
            if (c == null) return;
            c.Connected = true;
            c.LastOkUtc = DateTime.UtcNow;
            c.ConsecutiveFailures = 0;
            c.LastError = null;
        }

        private void MarkFailed(string channel, string error)
        {
            var c = health.Channels.FirstOrDefault(x => x.Channel == channel);
            if (c == null) return;
            c.Connected = false;
            c.LastErrorUtc = DateTime.UtcNow;
            c.LastError = error;
            c.ConsecutiveFailures++;
        }
    }

    public sealed class Trading212ApiException : Exception
    {
        public HttpStatusCode Status { get; }
        public Trading212ApiException(string message, HttpStatusCode status) : base(message) => Status = status;
    }
}
