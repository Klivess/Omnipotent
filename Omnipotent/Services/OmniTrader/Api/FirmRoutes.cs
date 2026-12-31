using Newtonsoft.Json;
using Omnipotent.Profiles;
using Omnipotent.Services.OmniTrader.Analytics;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Journal;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Research;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
// `KliveAPI` alone binds to the namespace here, not the class, so the nested request type needs the
// full path. Aliasing it keeps the handler signatures readable.
using UserRequest = Omnipotent.Services.KliveAPI.KliveAPI.UserRequest;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.OmniTrader.Api
{
    /// <summary>
    /// HTTP surface for the firm layer, organised by operating function rather than by broker:
    /// command centre, markets, portfolio, risk, execution, research, performance, journal, systems.
    ///
    /// Every route names its <see cref="Omnipotent.Profiles.Permissions.OmniTraderPerms"/> key: reads
    /// are Read-tier keys, and anything that changes exposure, authority or emergency state needs a
    /// Manage or Critical key. The genuinely dangerous actions additionally require a typed
    /// confirmation token so a mis-click cannot arm live trading or unwind a book.
    /// </summary>
    public sealed partial class FirmRoutes
    {
        /// <summary>
        /// How far behind wall-clock a firm figure is allowed to be.
        ///
        /// Firm reads mix two kinds of time dependence the response cache cannot see on
        /// its own: sliding windows (<c>from = now - 30d</c>) and clock-derived flags
        /// (<c>LondonOpen</c>). Neither is a stored version — no write happens when the
        /// window slides or the session closes — so a cached entry could stay pinned to
        /// a window it no longer describes. Anchoring these fills to a clock bucket makes
        /// them self-invalidating, which is what lets them be cached at all.
        /// </summary>
        private static readonly TimeSpan FirmFreshness = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Wall-clock for a firm read. Returns the true instant of computation — a cached
        /// body therefore reports when it was actually built, not when it was served, so
        /// an <c>AsOfUtc</c> never claims to be fresher than the figures beneath it.
        /// </summary>
        private static DateTime FirmNowUtc()
        {
            KliveAPI.Caching.CacheDeps.NoteTimeBucket(FirmFreshness);
            return DateTime.UtcNow;
        }

        /// <summary>
        /// Market-session flags, stamped with the instant they were evaluated. Whether
        /// London is open is a pure function of the clock, so it carries its own
        /// <c>UtcNow</c> rather than being read as current by whoever receives it.
        /// </summary>
        private static object SessionStamp()
        {
            DateTime now = FirmNowUtc();
            return new
            {
                UtcNow = now,
                // Crypto never closes; the equity/index session drives the IG side.
                CryptoOpen = true,
                LondonOpen = IsLondonSessionOpen(now)
            };
        }

        private readonly OmniTrader parent;
        private FirmContext Firm => parent.Firm;

        public FirmRoutes(OmniTrader parent)
        {
            this.parent = parent;
            LoadOverviewSnapshotFromDisk();
        }

        public async Task RegisterAsync()
        {
            await RegisterCommandCentreAsync();
            await RegisterMarketsAsync();
            await RegisterPortfolioAsync();
            await RegisterRiskAsync();
            await RegisterExecutionAsync();
            await RegisterResearchAsync();
            await RegisterPerformanceAsync();
            await RegisterJournalAsync();
            await RegisterSystemsAsync();
        }

        // ── command centre ────────────────────────────────────────────────────────

        private async Task RegisterCommandCentreAsync()
        {
            await Get("/api/omnitrader/firm/overview", OmniTraderPerms.StatusView, async req =>
            {
                int trendDays = ParseInt(req.userParameters.Get("trendDays"), 30, 1, 365);
                string? body = GetOverviewSnapshot(trendDays);
                if (body == null)
                {
                    await req.ReturnResponse("{\"Error\":\"Firm overview snapshot is warming or stale.\"}",
                        "application/json", null, HttpStatusCode.ServiceUnavailable);
                    return;
                }
                if (!req.Can(OmniTraderPerms.PortfolioRead)) body = WithoutMoney(body, trendDays);
                await req.ReturnResponse(body, "application/json");
            });

            await Get("/api/omnitrader/firm/environments", OmniTraderPerms.StatusView, async req =>
            {
                var accounts = await Firm.Accounts.ListAsync();
                await Json(req, new
                {
                    Environments = Enum.GetNames<TradingEnvironment>(),
                    Accounts = accounts.Select(a => new
                    {
                        a.Id,
                        Venue = a.Venue.ToString(),
                        Environment = a.Environment.ToString(),
                        a.DisplayName,
                        a.BaseCurrency,
                        Authority = a.Authority.ToString(),
                        a.Enabled
                    }),
                    Capabilities = Firm.Venues.Capabilities.Select(c => new
                    {
                        Venue = c.Venue.ToString(),
                        c.DisplayName,
                        Exposure = c.Exposure.ToString(),
                        AssetClasses = c.AssetClasses.Select(a => a.ToString()),
                        c.SupportsShort,
                        c.SupportsLeverage,
                        c.MaxLeverage,
                        c.SupportsAttachedProtection,
                        c.SupportsStreamingPrices,
                        c.SupportsStreamingAccount,
                        c.SupportsDemoEnvironment,
                        OrderTypes = c.OrderTypes.Select(o => o.ToString()),
                        c.Limitations
                    }),
                    Firm.Portfolio.ReportingCurrency
                });
            });
        }

        /// <summary>
        /// The overview for a caller who may see engine status but not the firm's money
        /// (portfolio.read): real-account value, cash, P&amp;L, exposure, holdings warnings and the
        /// value history are blanked, and so is the free text of controls, blockers and alerts, which
        /// quotes losses and order sizes. Simulated figures, health flags and venues stay.
        /// </summary>
        internal static string WithoutMoney(string body, int trendDays)
        {
            var parsed = Newtonsoft.Json.Linq.JObject.Parse(body);
            if (parsed["Portfolio"] is Newtonsoft.Json.Linq.JObject portfolio)
            {
                foreach (string field in new[] { "TotalValue", "Cash", "InventoryValue", "DerivativeEquity",
                             "DerivativeNotional", "GrossExposure", "NetExposure", "UnrealizedPnL",
                             "RealizedPnLToday", "CostsToday", "Positions" })
                    if (portfolio.ContainsKey(field)) portfolio[field] = Newtonsoft.Json.Linq.JValue.CreateNull();
                portfolio["Warnings"] = new Newtonsoft.Json.Linq.JArray();
            }
            if (parsed["Controls"] is Newtonsoft.Json.Linq.JObject controls)
            {
                Replace(controls, "SafeModeReason", MoneyHiddenText);
                foreach (var killSwitch in (controls["KillSwitches"] as Newtonsoft.Json.Linq.JArray ?? new()).OfType<Newtonsoft.Json.Linq.JObject>())
                    Replace(killSwitch, "Reason", MoneyHiddenText);
            }
            if (parsed["Health"] is Newtonsoft.Json.Linq.JObject health) HideHealthMoney(health);
            foreach (var alert in (parsed["Alerts"] as Newtonsoft.Json.Linq.JArray ?? new()).OfType<Newtonsoft.Json.Linq.JObject>())
            {
                Replace(alert, "Message", MoneyHiddenText);
                Replace(alert, "RecoveryHint", null);
            }
            parsed["Trend"] = Newtonsoft.Json.Linq.JToken.FromObject(new FirmValueTrend { WindowDays = trendDays },
                JsonSerializer.Create(JsonSettings));
            parsed["MoneyHidden"] = true;
            return parsed.ToString(Formatting.None);
        }

        private const string MoneyHiddenText = "Details need portfolio access.";

        private static void Replace(Newtonsoft.Json.Linq.JObject target, string field, string? with)
        {
            if (target[field] is { Type: not Newtonsoft.Json.Linq.JTokenType.Null }) target[field] = with;
        }

        /// <summary>The health blockers and the "Safe mode" signal repeat the safe-mode and kill-switch
        /// reasons, which quote losses, and the summary joins the blockers.</summary>
        private static void HideHealthMoney(Newtonsoft.Json.Linq.JObject health)
        {
            var blockers = (health["Blockers"] as Newtonsoft.Json.Linq.JArray ?? new())
                .Select(b => (string?)b ?? "")
                .Select(b => b.StartsWith("safe mode:", StringComparison.OrdinalIgnoreCase) ? "safe mode is active"
                    : b.StartsWith("kill switch ", StringComparison.OrdinalIgnoreCase) ? "a kill switch is engaged" : b)
                .ToList();
            health["Blockers"] = new Newtonsoft.Json.Linq.JArray(blockers);
            if (blockers.Count > 0) Replace(health, "Summary", $"Trading blocked: {string.Join("; ", blockers)}");
            foreach (var signal in health.SelectTokens("Areas[*].Signals[*]").OfType<Newtonsoft.Json.Linq.JObject>())
                if ((string?)signal["Name"] == HealthMonitor.SafeModeSignal) Replace(signal, "Detail", MoneyHiddenText);
        }

        /// <summary>The full health verdict for a caller without portfolio.read.</summary>
        internal static Newtonsoft.Json.Linq.JObject HealthWithoutMoney(FirmHealth health)
        {
            var parsed = Newtonsoft.Json.Linq.JObject.FromObject(health, JsonSerializer.Create(JsonSettings));
            HideHealthMoney(parsed);
            return parsed;
        }

        /// <summary>Audit events without their detail, which quotes losses, cash and order sizes.</summary>
        internal static List<AuditEvent> AuditWithoutDetail(IEnumerable<AuditEvent> events) => events
            .Select(e => new AuditEvent { Ts = e.Ts, Actor = e.Actor, Action = e.Action, Scope = e.Scope })
            .ToList();

        // ── markets ───────────────────────────────────────────────────────────────

        private const int MaxMarketInstruments = 50;

        private async Task RegisterMarketsAsync()
        {
            await Get("/api/omnitrader/firm/markets/watchlists", OmniTraderPerms.MarketsRead, async req =>
            {
                var lists = await Firm.Watchlists.ListAsync();
                await Json(req, lists);
            });

            await Get("/api/omnitrader/firm/markets", OmniTraderPerms.MarketsRead, async req =>
            {
                string? watchlistId = req.userParameters.Get("watchlist");
                string? symbols = req.userParameters.Get("instruments");
                var interval = ParseInterval(req.userParameters.Get("interval")) ?? TimeInterval.OneHour;

                List<string> ids;
                if (!string.IsNullOrWhiteSpace(symbols))
                {
                    ids = symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    // Each symbol costs several live market-data fetches on the gates live sessions share.
                    if (ids.Count > MaxMarketInstruments)
                    {
                        await Bad(req, $"at most {MaxMarketInstruments} instruments per request");
                        return;
                    }
                }
                else
                {
                    var lists = await Firm.Watchlists.ListAsync();
                    var chosen = lists.FirstOrDefault(w => w.Id == watchlistId) ?? lists.FirstOrDefault();
                    ids = chosen?.InstrumentIds ?? new List<string>();
                }

                // Rows and breadth read different bars; fetch them side by side.
                var rowsTask = Firm.Watchlists.EvaluateAsync(ids, interval);
                var breadthTask = Firm.Watchlists.BreadthAsync(ids);
                var rows = await rowsTask;
                var breadth = await breadthTask;
                await Json(req, new
                {
                    Interval = interval.ToString(),
                    Rows = rows,
                    Breadth = breadth,
                    Session = SessionStamp()
                });
            });

            await Get("/api/omnitrader/firm/instruments", OmniTraderPerms.MarketsRead, async req =>
            {
                string? search = req.userParameters.Get("q");
                var results = Firm.Instruments.Search(search ?? "", 200);
                await Json(req, results.Select(i => new
                {
                    i.Id,
                    i.DisplayName,
                    AssetClass = i.AssetClass.ToString(),
                    i.BaseAsset,
                    i.QuoteCurrency,
                    Exposure = i.Exposure.ToString(),
                    Venues = i.Venues.Select(v => new
                    {
                        Venue = v.Venue.ToString(),
                        v.VenueSymbol,
                        v.TickSize,
                        v.QuantityStep,
                        v.MinQuantity,
                        v.MaxQuantity,
                        v.MarginFactor,
                        v.Tradeable,
                        v.TradingStatus
                    }),
                    Freshness = Firm.Instruments.GetFreshness(i.Id)
                }));
            });

            await Post("/api/omnitrader/firm/instruments/refresh", OmniTraderPerms.MarketsManage, async req =>
            {
                int added = await Firm.Instruments.RefreshFromVenuesAsync();
                await Firm.Audit.AppendAsync(Actor(req), "instruments.refreshed", "instrument-master", $"{added} new");
                await Json(req, new { Added = added, Total = Firm.Instruments.Count, Firm.Instruments.LastRefreshUtc });
            });

            await Post("/api/omnitrader/firm/markets/watchlist/save", OmniTraderPerms.MarketsManage, async req =>
            {
                var dto = Body<WatchlistDto>(req);
                if (dto == null || string.IsNullOrWhiteSpace(dto.Name)) { await Bad(req, "name required"); return; }
                var watchlist = new Watchlist
                {
                    Id = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id!,
                    Name = dto.Name!
                };
                watchlist.InstrumentIds.AddRange(dto.InstrumentIds ?? new List<string>());
                await Firm.Watchlists.SaveAsync(watchlist);
                await Json(req, watchlist);
            });

            await Post("/api/omnitrader/firm/markets/watchlist/delete", OmniTraderPerms.MarketsManage, async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                await Firm.Watchlists.DeleteAsync(id);
                await Json(req, new { Deleted = true });
            });

            // Add or remove a single instrument. Saving the whole list to add one row makes two
            // browser tabs overwrite each other, and it forces the UI into an edit-then-commit
            // ceremony for what should be one gesture.
            await Post("/api/omnitrader/firm/markets/watchlist/instrument", OmniTraderPerms.MarketsManage, async req =>
            {
                var dto = Body<WatchlistInstrumentDto>(req);
                if (dto == null || string.IsNullOrWhiteSpace(dto.InstrumentId))
                { await Bad(req, "instrumentId required"); return; }

                var updated = await Firm.Watchlists.ToggleInstrumentAsync(
                    dto.WatchlistId, dto.InstrumentId!, dto.Remove);
                if (updated == null) { await Bad(req, "no such watchlist"); return; }
                await Json(req, updated);
            });

            // ── live data for any symbol ──────────────────────────────────────────
            // These take a *symbol* rather than an instrument id, so anything listed can be charted
            // and quoted whether or not the firm has ever traded it.

            await Get("/api/omnitrader/firm/candles", OmniTraderPerms.MarketsRead, async req =>
            {
                string? symbol = req.userParameters.Get("symbol") ?? req.userParameters.Get("instrument");
                if (string.IsNullOrWhiteSpace(symbol)) { await Bad(req, "symbol required"); return; }

                var interval = ParseInterval(req.userParameters.Get("interval")) ?? TimeInterval.OneHour;
                int count = ParseInt(req.userParameters.Get("count"), 300, 20, 2000);

                var (marketSymbol, assetClass, instrument) = ResolveSymbol(symbol);
                var fetch = await parent.MarketData.GetChartCandlesAsync(marketSymbol, interval, count, assetClass);
                var bars = fetch.Closed.Select(c => new { Ts = c.Timestamp, c.Open, c.High, c.Low, c.Close, c.Volume, Forming = false }).ToList();
                if (fetch.Forming is { } f)
                    bars.Add(new { Ts = f.Timestamp, f.Open, f.High, f.Low, f.Close, f.Volume, Forming = true });

                await Json(req, new
                {
                    Symbol = marketSymbol,
                    InstrumentId = instrument?.Id,
                    DisplayName = instrument?.DisplayName ?? marketSymbol,
                    AssetClass = assetClass.ToString(),
                    Interval = interval.ToString(),
                    Source = fetch.Source,
                    Streaming = MarketDataRouter.IsStreamingLive(marketSymbol, assetClass),
                    Candles = bars
                });
            });

            await Get("/api/omnitrader/firm/quote", OmniTraderPerms.MarketsRead, async req =>
            {
                string? symbol = req.userParameters.Get("symbol") ?? req.userParameters.Get("instrument");
                if (string.IsNullOrWhiteSpace(symbol)) { await Bad(req, "symbol required"); return; }

                var (marketSymbol, assetClass, instrument) = ResolveSymbol(symbol);
                bool equity = MarketDataRouter.UsesEquityFeed(marketSymbol, assetClass);

                if (equity)
                {
                    YahooQuote? quote = null;
                    try { quote = await parent.MarketData.Yahoo.GetQuoteAsync(marketSymbol); }
                    catch (HttpRequestException ex) when (FirmQuoteSymbolStatus(ex) is not null)
                    {
                        // A symbol Yahoo cannot parse (400) or a ticker it does not list (404) is the
                        // caller's bad input, not a gateway failure. Any other upstream failure (a Yahoo
                        // 5xx, 429, 401, a timeout, a socket error) does not match the filter and reaches
                        // the same unhandled path as before.
                        HttpStatusCode refused = FirmQuoteSymbolStatus(ex).Value;
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { Error = FirmQuoteSymbolMessage(refused) }), code: refused);
                        return;
                    }
                    await Json(req, new
                    {
                        Symbol = marketSymbol,
                        InstrumentId = instrument?.Id,
                        DisplayName = instrument?.DisplayName ?? quote?.Symbol ?? marketSymbol,
                        AssetClass = assetClass.ToString(),
                        Price = quote?.Price,
                        quote?.PreviousClose,
                        ChangePercent = quote?.ChangePercent,
                        Currency = quote?.Currency,
                        Exchange = quote?.ExchangeName,
                        // An equity chart that is flat because the exchange is shut is not a dead feed.
                        MarketState = quote?.MarketState,
                        AsOfUtc = quote?.AsOfUtc,
                        Streaming = false
                    });
                    return;
                }

                decimal price = await parent.MarketData.GetLatestPriceAsync(marketSymbol, assetClass);
                // Closed daily bars only: the newest one IS the previous session's close.
                var recent = await parent.MarketData.GetHistoricalCandlesAsync(marketSymbol, TimeInterval.OneDay, 2, assetClass);
                decimal previous = recent.Count > 0 ? recent[^1].Close : 0m;

                await Json(req, new
                {
                    Symbol = marketSymbol,
                    InstrumentId = instrument?.Id,
                    DisplayName = instrument?.DisplayName ?? marketSymbol,
                    AssetClass = assetClass.ToString(),
                    Price = price,
                    PreviousClose = previous,
                    ChangePercent = previous > 0m ? Math.Round((price - previous) / previous * 100m, 2) : (decimal?)null,
                    Currency = instrument?.QuoteCurrency ?? "USD",
                    Exchange = (string?)null,
                    MarketState = "REGULAR",  // crypto never closes
                    AsOfUtc = DateTime.UtcNow,
                    Streaming = true
                });
            });

            await Get("/api/omnitrader/firm/search", OmniTraderPerms.MarketsRead, async req =>
            {
                string query = req.userParameters.Get("q") ?? "";
                if (string.IsNullOrWhiteSpace(query)) { await Json(req, Array.Empty<object>()); return; }

                await Json(req, (await SearchSymbolsAsync(query, 12)).Select(m => new
                {
                    m.Symbol,
                    m.DisplayName,
                    m.Exchange,
                    AssetClass = m.AssetClass.ToString(),
                    m.Source,
                    m.InstrumentId,
                    m.TradableOn,
                    Tradable = m.TradableOn.Count > 0
                }));
            });

            // Search that answers with *evaluated* instruments rather than a list of names. Deciding
            // whether to watch something is a judgement about its price action, and a ticker alone
            // cannot support it — so each match comes back as a full market row, ready to render as
            // the same card the watchlist shows.
            await Get("/api/omnitrader/firm/markets/search", OmniTraderPerms.MarketsRead, async req =>
            {
                string query = req.userParameters.Get("q") ?? "";
                if (string.IsNullOrWhiteSpace(query)) { await Json(req, Array.Empty<object>()); return; }

                var interval = ParseInterval(req.userParameters.Get("interval")) ?? TimeInterval.OneHour;
                // Every match costs a candle fetch, so the limit is small on purpose: this runs on
                // each keystroke pause, and eight considered options beat forty unusable ones.
                int limit = ParseInt(req.userParameters.Get("limit"), 8, 1, 16);

                var matches = (await SearchSymbolsAsync(query, limit)).Take(limit).ToList();
                var keys = matches.Select(m => m.InstrumentId ?? m.Symbol).ToList();
                var rows = await Firm.Watchlists.EvaluateAsync(keys, interval);
                var byKey = rows.ToDictionary(r => r.InstrumentId, StringComparer.OrdinalIgnoreCase);

                await Json(req, matches.Select(m =>
                {
                    string key = m.InstrumentId ?? m.Symbol;
                    byKey.TryGetValue(key, out var row);
                    return new
                    {
                        Row = row,
                        m.Symbol,
                        m.Exchange,
                        m.Source,
                        m.InstrumentId,
                        DisplayName = row?.DisplayName ?? m.DisplayName,
                        AssetClass = (row?.AssetClass ?? m.AssetClass).ToString(),
                        // The id a watchlist should store: canonical when the firm knows the
                        // instrument, the raw feed symbol when it is chart-only.
                        WatchKey = key,
                        m.TradableOn,
                        Tradable = m.TradableOn.Count > 0
                    };
                }));
            });
        }

        /// <summary>
        /// Symbol lookup, master first. Things the firm can actually trade outrank things it can
        /// merely look at, and a Yahoo outage still leaves the master's own matches worth returning.
        /// </summary>
        private async Task<List<SymbolMatch>> SearchSymbolsAsync(string query, int mastered)
        {
            var known = Firm.Instruments.Search(query, mastered).Select(i => new SymbolMatch
            {
                Symbol = Firm.Instruments.EngineSymbolFor(i.Id),
                DisplayName = i.DisplayName,
                AssetClass = i.AssetClass,
                Source = "instrument-master",
                InstrumentId = i.Id,
                TradableOn = i.Venues.Where(v => v.Tradeable).Select(v => v.Venue.ToString()).ToList()
            }).ToList();

            var seen = known.Select(k => k.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var match in await parent.MarketData.Yahoo.SearchAsync(query, 20))
                    if (seen.Add(match.Symbol)) known.Add(match);
            }
            catch { /* the master's own matches are still worth returning */ }

            return known;
        }

        /// <summary>
        /// The firm's accounts on a venue, each with what it can actually spend right now.
        ///
        /// Spending power is asked of the venue rather than inferred: a cash balance is not the same
        /// as buying power (a margin account has more, an account with reserved cash has less), and
        /// sizing an order against the wrong one is how a ticket gets rejected at the broker. When
        /// the venue cannot be reached the figure is null — not zero, which would read as "you have
        /// nothing" rather than "we do not know".
        ///
        /// Balances are money, so they are read only for a caller who may see them
        /// (<see cref="CanSeeBalances"/>); for anyone else they stay null and no venue is asked.
        /// </summary>
        private async Task<List<object>> SpendingPowerAsync(VenueId venue, bool includeBalances)
        {
            var accounts = (await Firm.Accounts.ListAsync()).Where(a => a.Venue == venue).ToList();
            var results = new List<object>(accounts.Count);
            // Live broker state: a cached body would show pre-trade funds until the next snapshot.
            if (includeBalances) KliveAPI.Caching.CacheDeps.MarkUncacheable("venue-balances");

            foreach (var account in accounts)
            {
                decimal? power = null, balance = null;
                string currency = account.BaseCurrency;
                string? issue = null;

                var adapter = Firm.Venues.Resolve(venue, account.Environment);
                if (adapter == null) issue = $"{venue} {account.Environment} is not connected.";
                else if (includeBalances)
                {
                    try
                    {
                        var snapshot = await adapter.GetAccountAsync();
                        // Fall back to the balance only when the venue reports no separate available
                        // figure — for a cash account the two are the same number.
                        power = snapshot.AvailableFunds ?? snapshot.Balance;
                        balance = snapshot.Balance;
                        if (!string.IsNullOrWhiteSpace(snapshot.BaseCurrency)) currency = snapshot.BaseCurrency;
                    }
                    catch (Exception ex) { issue = ex.Message; }
                }

                results.Add(new
                {
                    account.Id,
                    account.DisplayName,
                    Environment = account.Environment.ToString(),
                    Authority = account.Authority.ToString(),
                    Currency = currency,
                    SpendingPower = power,
                    Balance = balance,
                    Issue = issue
                });
            }
            return results;
        }

        /// <summary>Live balances and spending power are portfolio data; an order placer needs them to
        /// size a ticket, a viewer with orders.read alone does not get them.</summary>
        private static bool CanSeeBalances(UserRequest req)
            => req.Can(OmniTraderPerms.OrdersPlace) || req.Can(OmniTraderPerms.PortfolioRead);

        /// <summary>
        /// Turn whatever the caller passed — a canonical instrument id, an exchange ticker, a Yahoo
        /// symbol — into the symbol the market-data feed understands, plus what we know about it.
        /// </summary>
        private (string Symbol, AssetClass AssetClass, Instruments.Instrument? Instrument) ResolveSymbol(string raw)
        {
            var instrument = Firm.Instruments.Resolve(raw);
            if (instrument != null)
                return (Firm.Instruments.EngineSymbolFor(instrument.Id), instrument.AssetClass, instrument);

            // Not in the master: chart it anyway, inferring the feed from the symbol's own shape.
            var inferred = MarketDataRouter.UsesEquityFeed(raw, AssetClass.Unknown) ? AssetClass.Equity : AssetClass.Crypto;
            return (raw, inferred, null);
        }

        // ── portfolio ─────────────────────────────────────────────────────────────

        private async Task RegisterPortfolioAsync()
        {
            await Get("/api/omnitrader/firm/portfolio", OmniTraderPerms.PortfolioRead, async req =>
            {
                var view = await Firm.Portfolio.BuildAsync();
                await Json(req, view);
            });

            // Firm value history and what it is made of. Every figure is real money in the reporting
            // currency: the composition adds up to the total, so a mark moving in owned inventory can
            // be told apart from cash arriving.
            await Get("/api/omnitrader/firm/portfolio/value-series", OmniTraderPerms.PortfolioRead, async req =>
            {
                // An explicit `from` is a fixed window and needs no clock anchor; the
                // default one slides, so it takes the bucket (see FirmNowUtc).
                var from = ParseUtc(req.userParameters.Get("from")) ?? FirmNowUtc().AddDays(-30);
                // History is kept two years; asking further back reads nothing more.
                DateTime earliest = DateTime.UtcNow.AddDays(-ValueSeriesMaxDays);
                if (from < earliest) from = earliest;
                int maxPoints = ParseInt(req.userParameters.Get("maxPoints"), ValueSeriesDefaultPoints, 10, ValueSeriesMaxPoints);
                var series = Thin(await Firm.Portfolio.ValueSeriesAsync(from), maxPoints);
                await Json(req, new
                {
                    Firm.Portfolio.ReportingCurrency,
                    Points = series.Select(p => new
                    {
                        p.Ts,
                        Total = p.TotalValue,
                        p.Cash,
                        p.InventoryValue,
                        p.DerivativeEquity,
                        p.UnrealizedPnL,
                        p.Positions,
                        p.HasRealAccounts
                    })
                });
            });

            // Per-account broker balances, in each account's own currency and labelled with it.
            // Deliberately separate from value history: these are not addable to each other, and the
            // simulated ones are not money at all.
            await Get("/api/omnitrader/firm/portfolio/account-balances", OmniTraderPerms.PortfolioRead, async req =>
            {
                var from = ParseUtc(req.userParameters.Get("from")) ?? FirmNowUtc().AddDays(-30);
                var series = await Firm.Accounts.SnapshotSeriesAsync(from);
                bool includeSimulated = req.userParameters.Get("includeSimulated") == "true";
                await Json(req, series
                    .Where(s => includeSimulated || s.Environment == nameof(TradingEnvironment.Live))
                    .Select(s => new
                    {
                        s.Ts,
                        Venue = s.Venue.ToString(),
                        s.Environment,
                        s.AccountId,
                        s.Currency,
                        s.Value
                    }));
            });

            await Get("/api/omnitrader/firm/ledger", OmniTraderPerms.PortfolioRead, async req =>
            {
                var from = ParseUtc(req.userParameters.Get("from"));
                string? account = req.userParameters.Get("account");
                int limit = ParseInt(req.userParameters.Get("limit"), 200, 1, 2000);
                var entries = await Firm.LedgerRepo.ListAsync(from, account, limit);
                await Json(req, entries);
            });

            await Get("/api/omnitrader/firm/reconciliation", OmniTraderPerms.RiskRead, async req =>
            {
                var breaks = await Firm.Reconciliation.ListOpenBreaksAsync();
                var runs = await Firm.Reconciliation.ListRunsAsync(25);
                await Json(req, new
                {
                    Firm.Reconciliation.LastRunUtc,
                    OpenBreaks = breaks,
                    MaterialBreaks = breaks.Count(b => b.Material),
                    Runs = runs.Select(r => new
                    {
                        r.Id,
                        Venue = r.Venue.ToString(),
                        Environment = r.Environment.ToString(),
                        r.Trigger,
                        r.StartedUtc,
                        r.FinishedUtc,
                        r.Checked,
                        Breaks = r.Breaks.Count,
                        r.MaterialBreaks,
                        // What the run actually did, so "nothing to see" is a reported outcome
                        // rather than an absence the operator has to take on trust.
                        r.Adopted,
                        r.DustIgnored,
                        r.AutoResolved,
                        r.SuppressedDuplicates,
                        r.Error
                    }),
                    LastRun = runs.Count == 0 ? null : new
                    {
                        Adopted = runs.Sum(r => r.Adopted),
                        DustIgnored = runs.Sum(r => r.DustIgnored),
                        AutoResolved = runs.Sum(r => r.AutoResolved),
                        Checked = runs.Sum(r => r.Checked)
                    }
                });
            });

            await Post("/api/omnitrader/firm/reconciliation/run", OmniTraderPerms.ReconciliationRun, async req =>
            {
                var runs = await Firm.Reconciliation.ReconcileAllAsync("manual");
                await Firm.Audit.AppendAsync(Actor(req), "reconciliation.manual_run", "firm",
                    $"{runs.Sum(r => r.MaterialBreaks)} material break(s)");
                await Json(req, new
                {
                    Runs = runs.Count,
                    Checked = runs.Sum(r => r.Checked),
                    MaterialBreaks = runs.Sum(r => r.MaterialBreaks)
                });
            });

            await Post("/api/omnitrader/firm/reconciliation/resolve", OmniTraderPerms.ReconciliationRun, async req =>
            {
                string? id = req.userParameters.Get("id");
                string? resolution = req.userParameters.Get("resolution");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                await Firm.Reconciliation.ResolveBreakAsync(id, resolution ?? "resolved", Actor(req));
                await Firm.Audit.AppendAsync(Actor(req), "reconciliation.break_resolved", id, resolution);
                await Json(req, new { Resolved = true });
            });
        }

        // ── risk ──────────────────────────────────────────────────────────────────

        private async Task RegisterRiskAsync()
        {
            await Get("/api/omnitrader/firm/risk", OmniTraderPerms.RiskRead, async req =>
            {
                string? body = GetRiskSnapshot();
                if (body == null)
                {
                    await req.ReturnResponse("{\"Error\":\"Firm risk snapshot is warming or stale.\"}",
                        "application/json", null, HttpStatusCode.ServiceUnavailable);
                    return;
                }
                await req.ReturnResponse(body, "application/json");
            });

            await Post("/api/omnitrader/firm/risk/limits", OmniTraderPerms.RiskManage, async req =>
            {
                var dto = Body<RiskLimits>(req);
                if (dto == null) { await Bad(req, "invalid limits body"); return; }
                await Firm.UpdateLimitsAsync(dto);
                await Firm.Audit.AppendAsync(Actor(req), "risk.limits_changed", "firm", null, dto);
                NotifyRiskMutation();
                await Json(req, Firm.Limits);
            });

            await Post("/api/omnitrader/firm/risk/safe-mode", OmniTraderPerms.RiskManage, async req =>
            {
                bool enable = string.Equals(req.userParameters.Get("enable"), "true", StringComparison.OrdinalIgnoreCase);
                string reason = req.userParameters.Get("reason") ?? "manual";
                if (enable) Firm.Emergency.EnterSafeMode(reason, Actor(req));
                else Firm.Emergency.ExitSafeMode(Actor(req));
                await Firm.Audit.AppendAsync(Actor(req), enable ? "risk.safe_mode_entered" : "risk.safe_mode_cleared", "firm", reason);
                NotifyRiskMutation();
                await Json(req, new { Firm.Emergency.SafeModeActive, Firm.Emergency.SafeModeReason });
            });

            await Post("/api/omnitrader/firm/risk/killswitch", OmniTraderPerms.RiskManage, async req =>
            {
                var dto = Body<KillSwitchDto>(req);
                if (dto == null) { await Bad(req, "invalid body"); return; }
                if (!Enum.TryParse<KillScopeKind>(dto.Kind, true, out var kind)) { await Bad(req, "unknown scope kind"); return; }

                if (dto.Release)
                {
                    bool released = Firm.Emergency.Release(kind, dto.Scope ?? "", Actor(req));
                    await Firm.Audit.AppendAsync(Actor(req), "risk.killswitch_released", $"{kind}:{dto.Scope}", dto.Reason);
                    NotifyRiskMutation();
                    await Json(req, new { Released = released, Active = Firm.Emergency.Active });
                    return;
                }

                Firm.Emergency.Engage(new KillSwitch
                {
                    Kind = kind,
                    Scope = dto.Scope ?? "",
                    Reason = dto.Reason ?? "engaged from the risk page",
                    TriggeredBy = Actor(req)
                });
                await Firm.Audit.AppendAsync(Actor(req), "risk.killswitch_engaged", $"{kind}:{dto.Scope}", dto.Reason);
                NotifyRiskMutation();
                await Json(req, new { Engaged = true, Active = Firm.Emergency.Active });
            });

            // For money moved where the ledger cannot see it, such as a withdrawal from an IG account.
            await Post("/api/omnitrader/firm/risk/peak/reset", OmniTraderPerms.RiskManage, async req =>
            {
                decimal before = Firm.Portfolio.PeakEquity, peak;
                try { peak = await Firm.Portfolio.ResetPeakAsync(); }
                catch (InvalidOperationException ex) { await Bad(req, ex.Message); return; }
                string currency = Firm.Portfolio.ReportingCurrency;
                await Firm.Audit.AppendAsync(Actor(req), "risk.peak_reset", "firm",
                    $"drawdown is measured from {peak:F2} {currency} (was {before:F2})");
                NotifyRiskMutation();
                await Json(req, new { PeakEquity = peak, PreviousPeakEquity = before, Currency = currency });
            });

            // Reducing exposure is deliberately separate from disabling automation, and previews what
            // it will do before it does it.
            await Post("/api/omnitrader/firm/risk/reduce/preview", OmniTraderPerms.RiskManage, async req =>
            {
                string? venueFilter = req.userParameters.Get("venue");
                var plan = await BuildReducePlanAsync(venueFilter);
                var affected = plan.Where(l => l.Skip == null).ToList();
                if (affected.Count > 0)
                {
                    // One valuation serves every line.
                    try
                    {
                        var book = await Firm.Portfolio.BuildRiskStateAsync();
                        foreach (var line in affected)
                            line.Decision = await Firm.Orders.AssessReductionAsync(ReduceProposal(line, Math.Abs(line.Quantity)), line.Cancels, book);
                    }
                    catch (Exception ex) { await parent.ServiceLogError(ex, "the reduce preview could not ask the risk engine"); }
                }
                string token = ReduceToken(venueFilter, affected);
                IssueReduceToken(token);

                await Json(req, new
                {
                    Positions = affected.Select(ReduceLineDto),
                    // Lines that stay open and why: held by a live engine session, or on an account
                    // the platform may not submit to.
                    Skipped = plan.Where(l => l.Skip != null).Select(ReduceLineDto),
                    TotalNotional = affected.Sum(l => l.Notional),
                    ExpectedRealized = affected.Sum(l => l.UnrealizedPnL),
                    ConfirmToken = token,
                    TokenExpiresUtc = DateTime.UtcNow.Add(ReduceTokenLifetime),
                    Warning = ReduceWarning(plan)
                });
            });

            await Post("/api/omnitrader/firm/risk/reduce/execute", OmniTraderPerms.RiskManage, async req =>
            {
                string? venueFilter = req.userParameters.Get("venue");
                string? token = req.userParameters.Get("confirm");
                var plan = await BuildReducePlanAsync(venueFilter);
                var affected = plan.Where(l => l.Skip == null).ToList();

                // The token names the exact positions and quantities the operator saw, not their
                // live-marked value, so a price tick does not void it but a changed book does.
                string expected = ReduceToken(venueFilter, affected);
                if (token != expected)
                {
                    await Bad(req, "confirmation token does not match the current book — re-run the preview");
                    return;
                }
                // Single use: a repeated or concurrent execute cannot send the closing orders twice.
                if (!reduceTokens.TryRemove(expected, out var expiresUtc) || expiresUtc < DateTime.UtcNow)
                {
                    await Bad(req, "confirmation token has expired or was already used — re-run the preview");
                    return;
                }

                var results = new List<object>();
                foreach (var line in affected)
                {
                    var (result, refusal) = await Firm.Orders.ReduceAsync(line.Position, Math.Abs(line.Quantity),
                        quantity => ReduceProposal(line, quantity), Actor(req));
                    results.Add(new
                    {
                        line.Position.InstrumentId,
                        line.Position.AccountId,
                        Submitted = result?.Submitted ?? false,
                        State = result?.Order?.State.ToString(),
                        Verdict = result?.Decision.Verdict.ToString(),
                        Message = refusal ?? result?.Message
                    });
                }
                await Firm.Audit.AppendAsync(Actor(req), "risk.exposure_reduced", venueFilter ?? "firm",
                    $"{affected.Count} position(s), {plan.Count - affected.Count} left open", results);
                NotifyRiskMutation();
                await Json(req, new
                {
                    Requested = affected.Count,
                    Results = results,
                    Skipped = plan.Where(l => l.Skip != null).Select(ReduceLineDto)
                });
            });
        }

        /// <summary>How far through the live price a limit may be set. Beyond it a sell limit fills
        /// near the mark while the risk engine sized it at the limit, and either side is likely a
        /// mistyped price.</summary>
        private const decimal MaxLimitThroughMark = 0.10m;

        /// <summary>Why the order's prices cannot be trusted to size it, or null.</summary>
        internal static string? PriceRefusal(TradeProposal proposal, decimal mark)
        {
            if (mark <= 0m)
                // Only a buy limit caps what the order can cost; a sell limit is a floor, so it says
                // nothing about the size.
                return proposal is { Type: OrderType.Limit, Side: OrderSide.Buy, LimitPrice: > 0m } ? null
                    : "No live price for this instrument, so the order cannot be sized; try again or use a buy limit order.";
            if (proposal.LimitPrice is decimal limit && limit > 0m)
            {
                decimal through = proposal.Side == OrderSide.Buy ? (limit - mark) / mark : (mark - limit) / mark;
                if (through > MaxLimitThroughMark)
                    return $"The limit {limit.ToString(CultureInfo.InvariantCulture)} is more than "
                         + $"{MaxLimitThroughMark * 100m:0}% through the live price {mark.ToString(CultureInfo.InvariantCulture)}.";
            }
            return null;
        }

        /// <summary>
        /// What the firm may sell of an asset on Kraken: the balance, less what live engine sessions
        /// hold, less the firm's own resting sells. The venue's reserved amount is left out because it
        /// includes the sessions' own stops, whose coins are already counted as held; the risk engine
        /// separately caps every sell at the unreserved balance.
        /// </summary>
        internal static decimal FirmFreeToSell(decimal balance, decimal sessionHeld, decimal firmOpenSells)
            => Math.Max(0m, balance - sessionHeld - firmOpenSells);

        /// <summary>Why a firm sell would dip into coins live engine sessions hold on Kraken, or null.</summary>
        private async Task<string?> SessionHoldingRefusalAsync(OrderSide side, VenueId venue,
            TradingEnvironment environment, string instrumentId, decimal sellQuantity, bool replacesOwnSells = false)
        {
            if (side != OrderSide.Sell || venue != VenueId.Kraken || environment != TradingEnvironment.Live) return null;
            var instrument = Firm.Instruments.Resolve(instrumentId, venue);
            if (instrument == null || instrument.Exposure != ExposureKind.Inventory) return null;
            if (!LiveSessionHoldings().TryGetValue(instrument.BaseAsset, out decimal held) || held <= 0m) return null;

            var adapter = Firm.Venues.Resolve(venue, environment);
            if (adapter == null) return null; // the order service refuses an unregistered venue itself
            decimal balance;
            try
            {
                var account = await adapter.GetAccountAsync();
                balance = account.Inventory.TryGetValue(instrument.BaseAsset, out var q) ? q : 0m;
            }
            catch (Exception ex)
            {
                return $"Could not read the Kraken balance to keep live sessions' {instrument.BaseAsset} apart: {ex.Message}";
            }

            // An order with an unproven outcome may be resting, so it counts as open.
            decimal firmOpenSells = (replacesOwnSells ? new List<FirmOrder>() : await Firm.OrderRepo.ListOpenAsync())
                .Concat(await Firm.OrderRepo.ListUnknownAsync())
                .DistinctBy(o => o.Id)
                .Where(o => o.Side == OrderSide.Sell && o.Venue == venue && o.Environment == environment
                    && string.Equals(Firm.Instruments.Resolve(o.InstrumentId, venue)?.BaseAsset, instrument.BaseAsset, StringComparison.OrdinalIgnoreCase))
                .Sum(o => o.RemainingQuantity);

            decimal firmFree = FirmFreeToSell(balance, held, firmOpenSells);
            return sellQuantity <= firmFree ? null
                : $"Live engine sessions hold {held.ToString(CultureInfo.InvariantCulture)} {instrument.BaseAsset}; "
                + $"only {firmFree.ToString(CultureInfo.InvariantCulture)} is free for the firm to sell.";
        }

        /// <summary>
        /// The proposal id for a caller-supplied idempotency key. The order's client reference is
        /// derived from the proposal id, so the same key and order produce the same reference and
        /// the order service returns the existing order rather than placing another.
        /// </summary>
        internal static bool TryIdempotentProposalId(string? key, string actor, out string? id)
        {
            id = null;
            if (string.IsNullOrWhiteSpace(key)) return true;
            if (key.Length is < 8 or > 64 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"propose|{actor}|{key}"));
            id = Convert.ToHexString(hash)[..32].ToLowerInvariant();
            return true;
        }

        private static readonly TimeSpan ReduceTokenLifetime = TimeSpan.FromMinutes(10);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> reduceTokens = new(StringComparer.Ordinal);

        private void IssueReduceToken(string token)
        {
            DateTime now = DateTime.UtcNow;
            foreach (var (key, expires) in reduceTokens)
                if (expires < now) reduceTokens.TryRemove(key, out _);
            reduceTokens[token] = now.Add(ReduceTokenLifetime);
        }

        private static TradeProposal ReduceProposal(ReducePlanLine line, decimal quantity) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            InstrumentId = line.Position.InstrumentId,
            Venue = line.Position.Venue,
            Environment = line.Position.Environment,
            // The account the position is booked under, so the closing fill nets it off.
            AccountId = line.Position.AccountId,
            Side = line.Quantity > 0 ? OrderSide.Sell : OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = quantity,
            Authority = ExecutionAuthority.Automated,
            DecisionPrice = line.Price,
            Rationale = "Emergency exposure reduction",
            ExpiresUtc = DateTime.UtcNow.AddMinutes(2)
        };

        internal sealed class ReducePlanLine
        {
            public required FirmPosition Position { get; init; }
            public required string DisplayName { get; init; }
            /// <summary>Signed quantity to close: what the book and the venue agree is held, less anything a
            /// live engine session holds.</summary>
            public required decimal Quantity { get; init; }
            public required decimal Price { get; init; }
            public decimal? MarkPrice { get; init; }
            public decimal Notional { get; init; }
            public decimal UnrealizedPnL { get; init; }
            public decimal SessionHeld { get; init; }
            /// <summary>The firm's own orders already closing this, and the venue's close legs of its entries. They
            /// are cancelled just before the close is sent.</summary>
            public IReadOnlyList<RestingClose> Cancels { get; init; } = Array.Empty<RestingClose>();
            /// <summary>What the risk engine says to the close now. Only a preview asks.</summary>
            public RiskDecision? Decision { get; set; }
            /// <summary>Why less is closed than the book holds, when the venue holds less.</summary>
            public string? Shortfall => !Position.Disagrees || Position.Closable == Position.Quantity ? null
                : $"{Position.Venue} holds {Number(Position.VenueQuantity ?? 0m)}, the book says {Number(Position.Quantity)}";
            /// <summary>Why this line is left open, or null when it will be closed.</summary>
            public string? Skip { get; init; }
        }

        private static object ReduceLineDto(ReducePlanLine l) => new
        {
            l.Position.InstrumentId,
            l.DisplayName,
            Venue = l.Position.Venue.ToString(),
            Environment = l.Position.Environment.ToString(),
            l.Position.AccountId,
            Exposure = l.Position.Exposure.ToString(),
            l.Quantity,
            ClosingSide = l.Quantity > 0 ? "Sell" : "Buy",
            l.MarkPrice,
            l.Notional,
            l.UnrealizedPnL,
            l.SessionHeld,
            BookQuantity = l.Position.Quantity,
            l.Position.VenueQuantity,
            l.Shortfall,
            Cancels = l.Cancels.Select(o => new { o.Id, o.ClientReference, Side = o.Side.ToString(), Type = o.Type.ToString(), o.Quantity, o.LimitPrice, o.StopPrice }),
            Verdict = l.Decision?.Verdict.ToString(),
            VerdictDetail = l.Decision is { Verdict: not RiskVerdict.Approved } ? l.Decision.Summary : null,
            l.Skip
        };

        private static string Number(decimal value) => value.ToString("0.########", CultureInfo.InvariantCulture);

        /// <summary>
        /// The preview's banner. It names everything the reduction leaves open and why, so an
        /// operator never reads an empty or short list as a flat book.
        /// </summary>
        internal static string ReduceWarning(IReadOnlyList<ReducePlanLine> plan)
        {
            var parts = new List<string>();
            var skipped = plan.Where(l => l.Skip != null).ToList();
            if (skipped.Count > 0)
                parts.Add($"{skipped.Count} position(s) will stay open: " + string.Join("; ",
                    skipped.Select(l => $"{l.DisplayName} on {l.Position.AccountId} - {l.Skip!.TrimEnd('.')}")) + ".");
            var partial = plan.Where(l => l.Skip == null && l.SessionHeld > 0m).ToList();
            if (partial.Count > 0)
                parts.Add("Held by live engine sessions and left open: " + string.Join("; ",
                    partial.Select(l => $"{l.SessionHeld.ToString(CultureInfo.InvariantCulture)} of {l.DisplayName} on {l.Position.AccountId}")) + ".");
            var closing = plan.Where(l => l.Skip == null).ToList();
            var less = closing.Where(l => l.Shortfall != null).ToList();
            if (less.Count > 0)
                parts.Add("Only what the venue holds is closed: " + string.Join("; ",
                    less.Select(l => $"{l.DisplayName} on {l.Position.AccountId} - {l.Shortfall}")) + ".");
            var refused = closing.Where(l => l.Decision?.Verdict == RiskVerdict.Rejected).ToList();
            if (refused.Count > 0)
                parts.Add("Would be refused now, leaving the position and its orders as they are: " + string.Join("; ",
                    refused.Select(l => $"{l.DisplayName} on {l.Position.AccountId} - {l.Decision!.Summary.TrimEnd('.')}")) + ".");
            var waiting = closing.Where(l => l.Decision?.Verdict == RiskVerdict.RequiresApproval).ToList();
            if (waiting.Count > 0)
                parts.Add("Will wait for approval on the Execution page, open and with their orders in place until then: " + string.Join("; ",
                    waiting.Select(l => $"{l.DisplayName} on {l.Position.AccountId}")) + ".");
            var cancels = closing.Where(l => l.Cancels.Count > 0).ToList();
            if (cancels.Count > 0)
                parts.Add("Just before a close is sent, the orders already closing it are cancelled first: " + string.Join("; ", cancels.Select(l =>
                    $"{l.Cancels.Count} for {Number(l.Cancels.Sum(o => o.Quantity))} of {l.DisplayName} on {l.Position.AccountId}")) + ".");
            parts.Add(plan.Count > 0 && skipped.Count == plan.Count
                ? "Nothing can be closed from here."
                : "This submits real closing orders through the risk engine. Review each line before confirming.");
            return string.Join(" ", parts);
        }

        /// <summary>
        /// What an exposure reduction would close, read from the ledger positions themselves so each
        /// closing order carries the account its position is booked under. Notional and P&amp;L are in
        /// the reporting currency, as the portfolio reports them.
        /// </summary>
        private async Task<List<ReducePlanLine>> BuildReducePlanAsync(string? venueFilter)
        {
            var accounts = (await Firm.Accounts.ListAsync())
                .GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var sessionHeld = LiveSessionHoldings();
            var marks = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var plan = new List<ReducePlanLine>();

            var positions = Firm.Ledger.Positions
                .Where(p => string.IsNullOrWhiteSpace(venueFilter) || p.Venue.ToString().Equals(venueFilter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.AccountId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.InstrumentId, StringComparer.OrdinalIgnoreCase)
                .ToList();
            // A close is measured against what the venue holds too, and that was last read up to five minutes
            // ago: before a buy booked since, or a sale made at the broker.
            await Task.WhenAll(positions.Select(p => (p.Venue, p.Environment)).Distinct()
                .Select(v => Firm.Orders.ReadVenueQuantitiesAsync(v.Venue, v.Environment)));
            var closes = await Firm.Orders.ListRestingClosesAsync(positions);
            foreach (var (position, (exits, unknown, unreadable)) in positions.Zip(closes))
            {
                var instrument = Firm.Instruments.Get(position.InstrumentId);
                string markKey = $"{position.Venue}|{position.InstrumentId}";
                if (!marks.TryGetValue(markKey, out decimal mark))
                    marks[markKey] = mark = await Firm.Portfolio.GetMarkAsync(position.InstrumentId, position.Venue);
                decimal price = mark > 0m ? mark : position.MarkPrice ?? position.AveragePrice;
                decimal rate = await Firm.Portfolio.GetRateAsync(instrument?.QuoteCurrency ?? "USD");

                decimal quantity = position.Closable;
                bool noneAtVenue = quantity == 0m;
                decimal held = 0m;
                if (quantity > 0m && position.Venue == VenueId.Kraken && position.Environment == TradingEnvironment.Live
                    && position.Exposure == ExposureKind.Inventory && instrument != null
                    && sessionHeld.TryGetValue(instrument.BaseAsset, out var remaining) && remaining > 0m)
                {
                    held = Math.Min(quantity, remaining);
                    sessionHeld[instrument.BaseAsset] = remaining - held;
                    quantity -= held;
                }

                // What a close of unknown outcome may have sold already is not sold again.
                bool sessionHoldsAll = quantity == 0m;
                decimal free = Math.Max(0m, Math.Abs(position.Closable) - unknown);
                bool unproven = !sessionHoldsAll && free == 0m;
                quantity = Math.Sign(quantity) * Firm.Orders.ToStep(position.InstrumentId, position.Venue, Math.Min(Math.Abs(quantity), free));

                accounts.TryGetValue(position.AccountId, out var account);
                string? skip = noneAtVenue ? $"{position.Venue} holds {Number(position.VenueQuantity ?? 0m)}, the book says {Number(position.Quantity)}."
                    : sessionHoldsAll ? "Held by a live engine session."
                    : unreadable != null ? unreadable
                    : unproven ? OrderService.UnknownCloseReason
                    : quantity == 0m ? "Too small to trade at the venue."
                    : TradingRefusal(account, position.AccountId, position.Venue, position.Environment);

                plan.Add(new ReducePlanLine
                {
                    Position = position,
                    DisplayName = instrument?.DisplayName ?? position.InstrumentId,
                    Quantity = quantity,
                    Price = price,
                    MarkPrice = mark > 0m ? mark : position.MarkPrice,
                    Notional = Math.Abs(quantity) * price * rate,
                    UnrealizedPnL = price > 0m ? (price - position.AveragePrice) * quantity * rate : 0m,
                    SessionHeld = held,
                    Cancels = exits,
                    Skip = skip
                });
            }
            return plan;
        }

        /// <summary>
        /// Coins live engine sessions hold, by base asset. Live sessions trade the firm's Kraken
        /// account, whose holdings reconciliation adopts into the firm book, so a firm sell of them
        /// would leave a session believing it holds a position that no longer exists.
        /// </summary>
        private Dictionary<string, decimal> LiveSessionHoldings()
        {
            var held = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var sessions = parent.SessionManager;
            if (sessions == null) return held;

            void Add(string symbol, decimal qty)
            {
                if (qty <= 0m || string.IsNullOrWhiteSpace(symbol)) return;
                string? asset = Firm.Instruments.Resolve(symbol)?.BaseAsset;
                if (string.IsNullOrEmpty(asset)) asset = Instruments.InstrumentMaster.SplitEnginePair(symbol).BaseAsset;
                if (string.IsNullOrEmpty(asset)) return;
                held[asset] = (held.TryGetValue(asset, out var q) ? q : 0m) + qty;
            }

            foreach (string id in sessions.ActiveDeploymentIds)
            {
                if (sessions.TryGetLive(id, out var live) && live != null)
                {
                    var position = live.GetPosition();
                    if (position != null) Add(position.Symbol, position.Qty);
                }
                else if (sessions.TryGetMulti(id, out var multi) && multi != null && multi.Mode == SessionMode.Live)
                {
                    foreach (var (symbol, qty) in multi.PortfolioPositions()) Add(symbol, qty);
                }
            }
            return held;
        }

        /// <summary>
        /// Why nothing may be submitted to this account, or null when it may trade. The account's
        /// authority is the switch venues.manage controls behind a typed confirmation, so it bounds
        /// whatever a request asks for.
        /// </summary>
        internal static string? TradingRefusal(TradingAccount? account, string accountId, VenueId venue, TradingEnvironment environment)
        {
            if (account == null) return $"There is no trading account '{accountId}'.";
            if (account.Venue != venue || account.Environment != environment)
                return $"{account.DisplayName} is a {account.Venue} {account.Environment} account, not {venue} {environment}.";
            if (!account.Enabled) return $"{account.DisplayName} is disabled.";
            if (account.Authority == ExecutionAuthority.Observe)
                return $"{account.DisplayName} is set to Observe: nothing is submitted to it.";
            if (environment == TradingEnvironment.Live && account.Authority < ExecutionAuthority.ApprovalRequired)
                return $"{account.DisplayName} has no real-money authority ({account.Authority}).";
            return null;
        }

        /// <summary>
        /// The most a manual order may run with on this account. A request can ask for less than the
        /// account allows, never more; on a live account anything short of Automated on both sides
        /// waits for a human.
        /// </summary>
        internal static ExecutionAuthority EffectiveAuthority(TradingAccount account, ExecutionAuthority requested)
        {
            if (requested == ExecutionAuthority.ApprovalRequired) return requested;
            if (account.Environment == TradingEnvironment.Live)
                return requested == ExecutionAuthority.Automated && account.Authority == ExecutionAuthority.Automated
                    ? ExecutionAuthority.Automated : ExecutionAuthority.ApprovalRequired;
            return requested < account.Authority ? requested : account.Authority;
        }

        // ── execution ─────────────────────────────────────────────────────────────

        private readonly SemaphoreSlim keyedProposeLock = new(1, 1);

        private static object SubmissionDto(FirmOrder? order, RiskDecision? decision, bool submitted, string? message) => new
        {
            Order = order == null ? null : OrderDto(order),
            Decision = decision == null ? null : new
            {
                decision.Id,
                Verdict = decision.Verdict.ToString(),
                decision.Summary,
                decision.ProjectedGrossExposure,
                decision.ProjectedNetExposure,
                Rules = decision.Rules.Select(r => new { Layer = r.Layer.ToString(), r.Rule, Severity = r.Severity.ToString(), r.Detail, r.Observed, r.Limit })
            },
            Submitted = submitted,
            AwaitingApproval = order?.State == FirmOrderState.AwaitingApproval,
            Blocked = order == null || order.State == FirmOrderState.RiskRejected,
            Message = message
        };

        private async Task RegisterExecutionAsync()
        {
            await Get("/api/omnitrader/firm/orders", OmniTraderPerms.OrdersRead, async req =>
            {
                string? state = req.userParameters.Get("state");
                string? search = req.userParameters.Get("q");
                string? venue = req.userParameters.Get("venue");
                string? environment = req.userParameters.Get("environment");
                string? strategy = req.userParameters.Get("strategy");
                var since = ParseUtc(req.userParameters.Get("from"));
                int limit = ParseInt(req.userParameters.Get("limit"), 200, 1, 1000);
                int offset = ParseInt(req.userParameters.Get("offset"), 0, 0, 100_000);

                // The blotter is read as evidence, so the counts must be honest: the scan is over the
                // whole recent set and the response says how much of it the page is showing.
                var scanned = await Firm.OrderRepo.ListRecentAsync(2000);

                var filtered = scanned.AsEnumerable();
                if (!string.IsNullOrWhiteSpace(state))
                {
                    var states = state.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => Enum.TryParse<FirmOrderState>(s, true, out var v) ? v : (FirmOrderState?)null)
                        .Where(v => v.HasValue).Select(v => v!.Value).ToHashSet();
                    if (states.Count > 0) filtered = filtered.Where(o => states.Contains(o.State));
                }
                if (!string.IsNullOrWhiteSpace(venue))
                    filtered = filtered.Where(o => o.Venue.ToString().Equals(venue, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(environment))
                    filtered = filtered.Where(o => o.Environment.ToString().Equals(environment, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(strategy))
                    filtered = filtered.Where(o => string.Equals(o.StrategyId ?? "manual", strategy, StringComparison.OrdinalIgnoreCase));
                if (since.HasValue)
                    filtered = filtered.Where(o => o.CreatedUtc >= since.Value);
                if (!string.IsNullOrWhiteSpace(search))
                    filtered = filtered.Where(o => Matches(search, o.InstrumentId, o.ClientReference, o.VenueSymbol,
                        o.VenueOrderId, o.StrategyId, o.Id, o.Error));

                var rows = filtered.ToList();
                await Json(req, new
                {
                    Rows = rows.Skip(offset).Take(limit).Select(OrderDto),
                    Filtered = rows.Count,
                    Total = scanned.Count,
                    Returned = Math.Max(0, Math.Min(limit, rows.Count - offset)),
                    Offset = offset,
                    // Facets let the filter chips show what selecting them would actually yield,
                    // rather than offering states with nothing behind them.
                    StateCounts = scanned.GroupBy(o => o.State.ToString())
                                         .ToDictionary(g => g.Key, g => g.Count()),
                    Venues = scanned.Select(o => o.Venue.ToString()).Distinct().OrderBy(v => v),
                    Strategies = scanned.Select(o => o.StrategyId ?? "manual").Distinct().OrderBy(s => s)
                });
            });

            await Get("/api/omnitrader/firm/order", OmniTraderPerms.OrdersRead, async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                var order = await Firm.OrderRepo.GetAsync(id);
                if (order == null) { await NotFound(req); return; }
                var decision = await Firm.RiskRepo.GetAsync(order.RiskDecisionId);
                var proposal = await Firm.RiskRepo.GetProposalAsync(order.ProposalId);
                await Json(req, new
                {
                    Order = OrderDto(order),
                    History = order.History.Select(h => new { From = h.From.ToString(), To = h.To.ToString(), h.AtUtc, h.Actor, h.Reason }),
                    Decision = decision == null ? null : new
                    {
                        decision.Id,
                        Verdict = decision.Verdict.ToString(),
                        decision.DecidedUtc,
                        decision.ProjectedGrossExposure,
                        decision.ProjectedNetExposure,
                        Rules = decision.Rules.Select(r => new { Layer = r.Layer.ToString(), r.Rule, Severity = r.Severity.ToString(), r.Detail, r.Observed, r.Limit })
                    },
                    Proposal = proposal
                });
            });

            await Get("/api/omnitrader/firm/ticket", OmniTraderPerms.OrdersRead, async req =>
            {
                // The order ticket is capability-driven: the UI renders exactly what the venue can do
                // and shows a reason next to everything it cannot.
                string? instrumentId = req.userParameters.Get("instrument");
                string? venueRaw = req.userParameters.Get("venue");
                if (string.IsNullOrWhiteSpace(instrumentId)) { await Bad(req, "instrument required"); return; }

                var instrument = Firm.Instruments.Resolve(instrumentId);
                if (instrument == null) { await NotFound(req); return; }

                var venue = Enum.TryParse<VenueId>(venueRaw, true, out var v) ? v
                          : instrument.Venues.FirstOrDefault()?.Venue ?? VenueId.Internal;
                var adapter = Firm.Venues.All.FirstOrDefault(a => a.Venue == venue);
                var mapping = instrument.MappingFor(venue);

                // Three venue calls in turn (p95 15.7 s over 13 tickets in 30 days, 2.0 s the period before).
                // Not run side by side: the account calls can log in to a broker, and parallel logins are what
                // once produced 57 failed IG logins in 8 minutes. The spans say which call is slow.
                // A ticket is live venue state (mark, funds, inventory); a cached one would size
                // an order against figures from before the last trade.
                KliveAPI.Caching.CacheDeps.MarkUncacheable("order-ticket");
                bool balances = CanSeeBalances(req);
                decimal mark;
                using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("ticket-mark")) mark = await Firm.Portfolio.GetMarkAsync(instrument.Id, venue);
                var freshness = Firm.Instruments.GetFreshness(instrument.Id);
                Omnipotent.Services.OmniTrader.Risk.RiskPortfolioState? riskState = null;
                if (balances)
                    using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("ticket-risk")) riskState = await Firm.Portfolio.BuildRiskStateAsync();
                List<object> accounts;
                using (Omnipotent.Services.KliveAPI.Telemetry.RequestTrace.AmbientSpan("ticket-accounts")) accounts = await SpendingPowerAsync(venue, balances);

                await Json(req, new
                {
                    Instrument = new
                    {
                        instrument.Id,
                        instrument.DisplayName,
                        AssetClass = instrument.AssetClass.ToString(),
                        instrument.BaseAsset,
                        instrument.QuoteCurrency,
                        Exposure = instrument.Exposure.ToString()
                    },
                    Venue = venue.ToString(),
                    VenueSymbol = mapping?.VenueSymbol ?? Firm.Instruments.VenueSymbolFor(instrument.Id, venue),
                    Capabilities = adapter?.Capabilities,
                    DealingRules = mapping,
                    Mark = mark,
                    Freshness = freshness,
                    Limits = Firm.Limits,
                    FreeInventory = riskState == null ? (decimal?)null
                        : riskState.FreeInventory.TryGetValue(instrument.BaseAsset, out var free) ? free : 0m,
                    AvailableFunds = riskState?.AvailableFunds,
                    Accounts = accounts
                });
            });

            // Spending power on its own, for when the ticket only needs to re-price the account
            // rather than re-derive every dealing rule.
            await Get("/api/omnitrader/firm/ticket/accounts", OmniTraderPerms.OrdersRead, async req =>
            {
                string? venueRaw = req.userParameters.Get("venue");
                if (!Enum.TryParse<VenueId>(venueRaw, true, out var venue)) { await Bad(req, "venue required"); return; }
                await Json(req, await SpendingPowerAsync(venue, CanSeeBalances(req)));
            });

            await Post("/api/omnitrader/firm/order/propose", OmniTraderPerms.OrdersPlace, async req =>
            {
                var dto = Body<ProposeOrderDto>(req);
                if (dto == null) { await Bad(req, "invalid body"); return; }
                if (!TryIdempotentProposalId(dto.IdempotencyKey, Actor(req), out string? proposalId))
                { await Bad(req, "idempotencyKey must be 8-64 letters, digits, '-' or '_'"); return; }
                bool keyed = false;
                try
                {
                    var requested = dto.ToProposal(id: proposalId);
                    if (proposalId != null)
                    {
                        // One keyed ticket at a time, so a double click finds the first click's order.
                        await keyedProposeLock.WaitAsync();
                        keyed = true;
                        // Before any check: the first submission may have spent the very cash or coins
                        // those checks look at, and the retry must still be told its order exists.
                        var placed = await Firm.OrderRepo.GetByClientReferenceAsync(OrderService.BuildClientReference(requested));
                        if (placed != null)
                        {
                            await Json(req, SubmissionDto(placed, await Firm.RiskRepo.GetAsync(placed.RiskDecisionId),
                                placed.SubmittedUtc != null, "Idempotent replay — this client reference already has an order."));
                            return;
                        }
                    }
                    if (requested.Authority == ExecutionAuthority.Observe)
                    { await Bad(req, "Observe authority records signals only; there is nothing to submit."); return; }

                    // The account's own authority, set through venues.manage, bounds what the ticket asks for.
                    var account = (await Firm.Accounts.ListAsync())
                        .FirstOrDefault(a => string.Equals(a.Id, requested.AccountId, StringComparison.OrdinalIgnoreCase));
                    string? refusal = TradingRefusal(account, requested.AccountId, requested.Venue, requested.Environment);
                    if (refusal != null) { await Bad(req, refusal); return; }

                    // The risk engine sizes the order from its decision price, so that price is the
                    // server's live mark, never the caller's.
                    decimal mark = await Firm.Portfolio.GetMarkAsync(requested.InstrumentId, requested.Venue);
                    refusal = PriceRefusal(requested, mark) ?? await SessionHoldingRefusalAsync(requested.Side,
                        requested.Venue, requested.Environment, requested.InstrumentId, requested.Quantity);
                    if (refusal != null) { await Bad(req, refusal); return; }

                    var proposal = dto.ToProposal(
                        mark > 0m ? mark : requested.LimitPrice ?? 0m,
                        EffectiveAuthority(account!, requested.Authority),
                        proposalId);
                    var result = await Firm.Orders.SubmitProposalAsync(proposal, Actor(req));
                    await Json(req, SubmissionDto(result.Order, result.Decision, result.Submitted, result.Message));
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex, "propose order failed");
                    await Bad(req, ex.Message);
                }
                finally { if (keyed) keyedProposeLock.Release(); }
            });

            await Post("/api/omnitrader/firm/order/approve", OmniTraderPerms.OrdersPlace, async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                var held = await Firm.OrderRepo.GetAsync(id);
                if (held == null || held.State != FirmOrderState.AwaitingApproval) { await NotFound(req); return; }
                // The account may have been moved to Observe or disabled since the order was queued.
                var account = (await Firm.Accounts.ListAsync())
                    .FirstOrDefault(a => string.Equals(a.Id, held.AccountId, StringComparison.OrdinalIgnoreCase));
                // A reduction closes what is left when it is sent, after taking the firm's own closes back.
                bool reduction = held.ReducesHolding.HasValue;
                decimal selling = !reduction ? held.Quantity
                    : OrderService.LeftToClose(held, Firm.Ledger.GetPosition(held.AccountId, held.InstrumentId)?.Closable ?? 0m);
                string? refusal = TradingRefusal(account, held.AccountId, held.Venue, held.Environment)
                    ?? await SessionHoldingRefusalAsync(held.Side, held.Venue, held.Environment, held.InstrumentId, selling, reduction);
                if (refusal != null) { await Bad(req, refusal); return; }
                var order = await Firm.Orders.ApproveAsync(id, Actor(req));
                if (order == null) { await NotFound(req); return; }
                await Json(req, OrderDto(order));
            });

            await Post("/api/omnitrader/firm/order/reject", OmniTraderPerms.OrdersPlace, async req =>
            {
                string? id = req.userParameters.Get("id");
                string reason = req.userParameters.Get("reason") ?? "rejected by operator";
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                var order = await Firm.Orders.RejectAsync(id, Actor(req), reason);
                if (order == null) { await NotFound(req); return; }
                await Json(req, OrderDto(order));
            });

            await Post("/api/omnitrader/firm/order/cancel", OmniTraderPerms.OrdersPlace, async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                bool ok = await Firm.Orders.CancelAsync(id, Actor(req));
                await Json(req, new { Cancelled = ok });
            });

            await Post("/api/omnitrader/firm/orders/reconcile", OmniTraderPerms.ReconciliationRun, async req =>
            {
                int count = await Firm.Orders.ReconcileOutstandingAsync();
                await Firm.Audit.AppendAsync(Actor(req), "orders.reconciled", "firm", $"{count} order(s)");
                var unknown = await Firm.OrderRepo.ListUnknownAsync();
                await Json(req, new { Reconciled = count, StillUnknown = unknown.Count });
            });
        }

        // ── research ──────────────────────────────────────────────────────────────

        private async Task RegisterResearchAsync()
        {
            await Get("/api/omnitrader/firm/experiments", OmniTraderPerms.ExperimentsRead, async req =>
            {
                var experiments = await Firm.Research.ListAsync();
                await Json(req, experiments);
            });

            await Post("/api/omnitrader/firm/experiment/create", OmniTraderPerms.ExperimentsManage, async req =>
            {
                var dto = Body<ExperimentDto>(req);
                if (dto == null || string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.StrategyClass))
                { await Bad(req, "name and strategyClass required"); return; }
                var experiment = await Firm.Research.CreateAsync(dto.Name!, dto.StrategyClass!, dto.Hypothesis ?? "", dto.Parameters);
                await Json(req, experiment);
            });

            await Post("/api/omnitrader/firm/experiment/attach", OmniTraderPerms.ExperimentsManage, async req =>
            {
                string? id = req.userParameters.Get("id");
                string? jobId = req.userParameters.Get("job");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(jobId)) { await Bad(req, "id and job required"); return; }
                var experiment = await Firm.Research.AttachJobAsync(id, jobId);
                if (experiment == null) { await NotFound(req); return; }
                await Json(req, experiment);
            });

            await Post("/api/omnitrader/firm/experiment/update", OmniTraderPerms.ExperimentsManage, async req =>
            {
                string? id = req.userParameters.Get("id");
                var dto = Body<ExperimentDto>(req);
                if (string.IsNullOrWhiteSpace(id) || dto == null) { await Bad(req, "id and body required"); return; }
                ExperimentStatus? status = Enum.TryParse<ExperimentStatus>(dto.Status, true, out var s) ? s : null;
                var experiment = await Firm.Research.UpdateAsync(id, dto.Name, dto.Hypothesis, dto.Notes, status);
                if (experiment == null) { await NotFound(req); return; }
                await Json(req, experiment);
            });

            await Get("/api/omnitrader/firm/strategy-versions", OmniTraderPerms.StrategiesRead, async req =>
            {
                string? strategyClass = req.userParameters.Get("strategy");
                var versions = await Firm.Research.ListVersionsAsync(strategyClass);
                await Json(req, versions.Select(v => new
                {
                    v.Id,
                    v.StrategyClass,
                    v.Version,
                    v.Status,
                    Authority = v.Authority.ToString(),
                    v.CreatedUtc,
                    v.ApprovedBy,
                    v.ApprovedUtc,
                    v.Parameters,
                    v.Notes
                }));
            });

            await Post("/api/omnitrader/firm/strategy-version/create", OmniTraderPerms.ExperimentsManage, async req =>
            {
                var dto = Body<StrategyVersionDto>(req);
                if (dto == null || string.IsNullOrWhiteSpace(dto.StrategyClass)) { await Bad(req, "strategyClass required"); return; }
                var record = await Firm.Research.CreateVersionAsync(dto.StrategyClass!, dto.Parameters, dto.Notes);
                await Firm.Audit.AppendAsync(Actor(req), "strategy.version_created", record.Id, dto.Notes);
                await Json(req, record);
            });

            await Get("/api/omnitrader/firm/promotion/assess", OmniTraderPerms.ExperimentsRead, async req =>
            {
                string? strategyClass = req.userParameters.Get("strategy");
                int version = ParseInt(req.userParameters.Get("version"), 1, 1, 10_000);
                var requested = Enum.TryParse<ExecutionAuthority>(req.userParameters.Get("authority"), true, out var a)
                    ? a : ExecutionAuthority.Paper;
                if (string.IsNullOrWhiteSpace(strategyClass)) { await Bad(req, "strategy required"); return; }
                var assessment = await Firm.Research.AssessPromotionAsync(strategyClass, version, requested);
                await Json(req, new
                {
                    assessment.StrategyClass,
                    assessment.Version,
                    CurrentAuthority = assessment.CurrentAuthority.ToString(),
                    RequestedAuthority = assessment.RequestedAuthority.ToString(),
                    assessment.Eligible,
                    assessment.Summary,
                    assessment.Requirements
                });
            });

            await Post("/api/omnitrader/firm/promotion/promote", OmniTraderPerms.DeploymentsGoLive, async req =>
            {
                string? strategyClass = req.userParameters.Get("strategy");
                int version = ParseInt(req.userParameters.Get("version"), 1, 1, 10_000);
                var requested = Enum.TryParse<ExecutionAuthority>(req.userParameters.Get("authority"), true, out var a)
                    ? a : ExecutionAuthority.Paper;
                if (string.IsNullOrWhiteSpace(strategyClass)) { await Bad(req, "strategy required"); return; }

                var (promoted, assessment) = await Firm.Research.PromoteAsync(strategyClass, version, requested, Actor(req));
                await Firm.Audit.AppendAsync(Actor(req), promoted ? "strategy.promoted" : "strategy.promotion_refused",
                    $"{strategyClass}:v{version}", assessment.Summary);
                await Json(req, new
                {
                    Promoted = promoted,
                    assessment.Eligible,
                    assessment.Summary,
                    assessment.Requirements,
                    CurrentAuthority = assessment.CurrentAuthority.ToString(),
                    RequestedAuthority = assessment.RequestedAuthority.ToString()
                });
            });
        }

        // ── performance ───────────────────────────────────────────────────────────

        private async Task RegisterPerformanceAsync()
        {
            await Get("/api/omnitrader/firm/performance", OmniTraderPerms.PortfolioRead, async req =>
            {
                var from = ParseUtc(req.userParameters.Get("from")) ?? DateTime.UtcNow.AddDays(-30);
                var report = await Firm.PerformanceService.BuildAsync(from);
                await Json(req, report);
            });
        }

        // ── journal ───────────────────────────────────────────────────────────────

        private async Task RegisterJournalAsync()
        {
            await Get("/api/omnitrader/firm/journal", OmniTraderPerms.JournalRead, async req =>
            {
                string? reviewState = req.userParameters.Get("review");
                string? strategy = req.userParameters.Get("strategy");
                string? search = req.userParameters.Get("q");
                string? tag = req.userParameters.Get("tag");
                string? venue = req.userParameters.Get("venue");
                string? environment = req.userParameters.Get("environment");
                string? outcome = req.userParameters.Get("outcome");
                var since = ParseUtc(req.userParameters.Get("from"));
                int limit = ParseInt(req.userParameters.Get("limit"), 200, 1, 1000);
                int offset = ParseInt(req.userParameters.Get("offset"), 0, 0, 100_000);

                var scanned = await Firm.Journal.ListAsync(reviewState, strategy, 2000);

                var filtered = scanned.AsEnumerable();
                if (!string.IsNullOrWhiteSpace(venue))
                    filtered = filtered.Where(r => r.Venue.ToString().Equals(venue, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(environment))
                    filtered = filtered.Where(r => r.Environment.ToString().Equals(environment, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(tag))
                    filtered = filtered.Where(r => r.Tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase)));
                if (since.HasValue)
                    filtered = filtered.Where(r => r.Ts >= since.Value);
                filtered = outcome?.ToLowerInvariant() switch
                {
                    "wins" => filtered.Where(r => (r.RealizedPnL ?? 0m) > 0m),
                    "losses" => filtered.Where(r => r.RealizedPnL.HasValue && r.RealizedPnL.Value <= 0m),
                    "open" => filtered.Where(r => !r.RealizedPnL.HasValue && r.ExitTimeUtc == null && !r.ClosesPosition),
                    "intervened" => filtered.Where(r => r.Interventions.Count > 0),
                    _ => filtered
                };
                if (!string.IsNullOrWhiteSpace(search))
                    filtered = filtered.Where(r => Matches(search, r.InstrumentId, r.StrategyId, r.Notes,
                        r.Rationale, r.ExitReason, r.RiskSummary, string.Join(' ', r.Tags)));

                var rows = filtered.ToList();
                await Json(req, new
                {
                    Rows = rows.Skip(offset).Take(limit),
                    Filtered = rows.Count,
                    Total = scanned.Count,
                    Offset = offset,
                    Tags = scanned.SelectMany(r => r.Tags).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t),
                    Strategies = scanned.Select(r => r.StrategyId ?? "manual").Distinct().OrderBy(s => s),
                    ReviewCounts = scanned.GroupBy(r => r.ReviewState.ToString()).ToDictionary(g => g.Key, g => g.Count())
                });
            });

            await Get("/api/omnitrader/firm/journal/record", OmniTraderPerms.JournalRead, async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                var record = await Firm.Journal.GetAsync(id);
                if (record == null) { await NotFound(req); return; }
                await Json(req, record);
            });

            await Post("/api/omnitrader/firm/journal/annotate", OmniTraderPerms.JournalWrite, async req =>
            {
                var dto = Body<AnnotateDto>(req);
                if (dto == null || string.IsNullOrWhiteSpace(dto.Id)) { await Bad(req, "id required"); return; }
                ReviewState? review = Enum.TryParse<ReviewState>(dto.ReviewState, true, out var r) ? r : null;
                var record = await Firm.Journal.AnnotateAsync(dto.Id!, dto.Notes, dto.Tags, review);
                if (record == null) { await NotFound(req); return; }
                await Firm.Audit.AppendAsync(Actor(req), "journal.annotated", dto.Id!, dto.ReviewState);
                await Json(req, record);
            });

            await Post("/api/omnitrader/firm/journal/intervention", OmniTraderPerms.JournalWrite, async req =>
            {
                var dto = Body<InterventionDto>(req);
                if (dto == null || string.IsNullOrWhiteSpace(dto.Id)) { await Bad(req, "id required"); return; }
                var record = await Firm.Journal.RecordInterventionAsync(dto.Id!, Actor(req), dto.Action ?? "manual",
                    dto.StateBefore, dto.StateAfter, dto.Reason);
                if (record == null) { await NotFound(req); return; }
                await Json(req, record);
            });
        }

        // ── systems ───────────────────────────────────────────────────────────────

        private async Task RegisterSystemsAsync()
        {
            await Get("/api/omnitrader/firm/systems", OmniTraderPerms.StatusView, async req =>
            {
                var health = await Firm.Health.EvaluateAsync();
                var audit = await Firm.Audit.ListAsync(100);
                bool showMoney = req.Can(OmniTraderPerms.PortfolioRead);
                await Json(req, new
                {
                    Health = showMoney ? (object)health : HealthWithoutMoney(health),
                    Venues = Firm.Venues.HealthSnapshots.Select(h => new
                    {
                        Venue = h.Venue.ToString(),
                        Environment = h.Environment.ToString(),
                        h.Configured,
                        h.OrderPathHealthy,
                        h.AsOfUtc,
                        Channels = h.Channels.Select(c => new
                        {
                            c.Channel, c.Connected, c.LastOkUtc, c.LastErrorUtc, c.LastError,
                            c.ConsecutiveFailures, c.QuotaRemaining, c.Degraded,
                            // Up / Down / Unknown / Unsupported — "not yet used" and "not offered"
                            // are not failures, and must not be rendered as any.
                            State = c.State.ToString(), c.Probed, c.Unsupported
                        })
                    }),
                    DataFreshness = Firm.Instruments.AllFreshness().Take(50),
                    Audit = showMoney ? audit : AuditWithoutDetail(audit),
                    Service = new
                    {
                        Name = parent.GetName(),
                        DbPath = parent.GetDbPath(),
                        Uptime = parent.GetServiceUptime().ToString(),
                        Strategies = parent.StrategyRegistry.All.Count,
                        Instruments = Firm.Instruments.Count
                    },
                    // Every venue the deployment knows about, whether or not it is configured —
                    // a hardcoded pair of flags stopped being the truth the moment a third venue
                    // existed, and an unconfigured venue must be visible as *unconfigured* rather
                    // than absent.
                    Connections = AllVenues.Select(v =>
                    {
                        var registered = Firm.Venues.All.FirstOrDefault(a => a.Venue == v.Venue && a.Environment == v.Environment);
                        Firm.CredentialSources.TryGetValue(VenueRegistry.Key(v.Venue, v.Environment), out var source);
                        return new
                        {
                            Venue = v.Venue.ToString(),
                            Environment = v.Environment.ToString(),
                            v.DisplayName,
                            Registered = registered != null,
                            Configured = registered?.IsConfigured ?? false,
                            OrderPathHealthy = registered != null && SafeOrderPath(registered),
                            Exposure = registered?.Capabilities.Exposure.ToString() ?? v.Exposure,
                            AssetClasses = registered?.Capabilities.AssetClasses.Select(a => a.ToString()).ToArray()
                                           ?? v.AssetClasses,
                            v.SharedKeys,
                            v.EnvironmentKeys,
                            v.Guidance,
                            // Which setting actually supplied the key — so a shared key doing the work
                            // of two is visible rather than guessed at.
                            CredentialSource = string.IsNullOrWhiteSpace(source) ? null : source,
                            RealMoney = v.Environment == TradingEnvironment.Live
                        };
                    })
                });
            });

            await Get("/api/omnitrader/firm/alerts", OmniTraderPerms.RiskRead, async req =>
            {
                bool openOnly = !string.Equals(req.userParameters.Get("all"), "true", StringComparison.OrdinalIgnoreCase);
                var alerts = await Firm.Alerts.ListAsync(openOnly, 200);
                await Json(req, alerts.Select(AlertDto));
            });

            await Post("/api/omnitrader/firm/alert/acknowledge", OmniTraderPerms.AlertsAct, async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                bool ok = await Firm.Alerts.AcknowledgeAsync(id, Actor(req));
                await Firm.Audit.AppendAsync(Actor(req), "alert.acknowledged", id);
                await Json(req, new { Acknowledged = ok });
            });

            await Post("/api/omnitrader/firm/alert/resolve", OmniTraderPerms.AlertsAct, async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await Bad(req, "id required"); return; }
                bool ok = await Firm.Alerts.ResolveAsync(id);
                await Firm.Audit.AppendAsync(Actor(req), "alert.resolved", id);
                await Json(req, new { Resolved = ok });
            });

            await Post("/api/omnitrader/firm/venues/connect", OmniTraderPerms.VenuesManage, async req =>
            {
                var failures = await Firm.Venues.ConnectAllAsync();
                await Firm.Audit.AppendAsync(Actor(req), "venues.reconnected", "firm",
                    failures.Count == 0 ? "all connected" : $"failed: {string.Join(", ", failures)}");
                // A reconnect is one of the moments the design requires reconciliation to run.
                if (failures.Count < Firm.Venues.All.Count)
                    await Firm.Reconciliation.ReconcileAllAsync("reconnect");
                await Json(req, new { Failures = failures, Health = Firm.Venues.HealthSnapshots });
            });

            await Post("/api/omnitrader/firm/account/authority", OmniTraderPerms.VenuesManage, async req =>
            {
                string? id = req.userParameters.Get("id");
                string? authorityRaw = req.userParameters.Get("authority");
                string? confirm = req.userParameters.Get("confirm");
                if (string.IsNullOrWhiteSpace(id) || !Enum.TryParse<ExecutionAuthority>(authorityRaw, true, out var authority))
                { await Bad(req, "id and authority required"); return; }

                var accounts = await Firm.Accounts.ListAsync();
                var account = accounts.FirstOrDefault(a => a.Id == id);
                if (account == null) { await NotFound(req); return; }

                // Granting real-money authority requires an explicit typed confirmation.
                if (authority >= ExecutionAuthority.ApprovalRequired && account.Environment == TradingEnvironment.Live
                    && confirm != account.Id)
                {
                    await Bad(req, "granting live authority requires confirm=<accountId>");
                    return;
                }

                var previous = account.Authority;
                account.Authority = authority;
                await Firm.Accounts.UpsertAsync(account);
                await Firm.Audit.AppendAsync(Actor(req), "account.authority_changed", account.Id, $"{previous} → {authority}");
                await Firm.Alerts.RaiseAsync(AlertSeverity.High, "security", "Execution authority changed",
                    $"{account.DisplayName} moved from {previous} to {authority}.",
                    dedupeKey: $"authority:{account.Id}:{authority}");
                await Json(req, account);
            });
        }

        // ── helpers ───────────────────────────────────────────────────────────────

        private Task Get(string path, PermissionDef permission, Func<UserRequest, Task> handler)
            => parent.RegisterRouteAsync(path, handler, HttpMethod.Get, permission);

        private Task Post(string path, PermissionDef permission, Func<UserRequest, Task> handler)
            => parent.RegisterRouteAsync(path, handler, HttpMethod.Post, permission);

        private static Task Json(UserRequest req, object payload)
            => req.ReturnResponse(JsonConvert.SerializeObject(payload, JsonSettings));

        /// <summary>
        /// Enums serialise as their names, not their ordinals. A UI that renders "Classification 3"
        /// has told the operator nothing, and a contract built on ordinals breaks silently the first
        /// time a value is inserted into the middle of an enum.
        /// </summary>
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            NullValueHandling = NullValueHandling.Include,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() }
        };

        /// <summary>YahooMarketDataProvider.GetChartByRangeAsync (MarketData/YahooMarketDataProvider.cs:163)
        /// throws an HttpRequestException whose message is the raw upstream status ("Yahoo chart {code}") and
        /// carries no StatusCode, for any status >= 400 other than 404 (404 returns null instead).
        /// The firm quote handler calls parent.MarketData.Yahoo.GetQuoteAsync directly, bypassing the
        /// MarketDataRouter per-source catch, so a symbol Yahoo cannot parse (a control character, a typo)
        /// or a ticker it does not list should be the caller's bad input, not a 500.</summary>
        /// <returns>404 when the ticker is not listed (Yahoo chart 404), 400 when the symbol cannot be
        /// parsed (Yahoo chart 400), null for everything else -- a Yahoo 5xx, 429, 401, a timeout, a
        /// socket failure, any other exception -- so those keep answering 500 exactly as before. The
        /// match is exact and ordinal: this text is formatted in one place only and a real upstream
        /// outage must not be downgraded to a 4xx.</returns>
        internal static HttpStatusCode? FirmQuoteSymbolStatus(Exception ex)
        {
            if (ex is not HttpRequestException h) return null;
            string message = h.Message;
            if (message == "Yahoo chart 400") return HttpStatusCode.BadRequest;
            if (message == "Yahoo chart 404") return HttpStatusCode.NotFound;
            return null;
        }

        /// <summary>The body message for a classified firm quote symbol refusal (see FirmQuoteSymbolStatus).</summary>
        internal static string FirmQuoteSymbolMessage(HttpStatusCode status)
            => status == HttpStatusCode.NotFound ? "unknown symbol" : "invalid symbol";
        private static Task Bad(UserRequest req, string message)
            => req.ReturnResponse(JsonConvert.SerializeObject(new { Error = message }), code: HttpStatusCode.BadRequest);

        private static Task NotFound(UserRequest req)
            => req.ReturnResponse(JsonConvert.SerializeObject(new { Error = "Not found" }), code: HttpStatusCode.NotFound);

        private static T? Body<T>(UserRequest req) where T : class
        {
            try { return JsonConvert.DeserializeObject<T>(req.userMessageContent ?? ""); }
            catch { return null; }
        }

        /// <summary>Who is acting. Every audited action is attributed, and an unattributed call is
        /// recorded as such rather than silently credited to the owner.</summary>
        private static string Actor(UserRequest req)
        {
            try
            {
                string? name = req.user?.Name;
                return string.IsNullOrWhiteSpace(name) ? "api" : name!;
            }
            catch { return "api"; }
        }

        private static bool SafeOrderPath(IVenueAdapter adapter)
        {
            try { return adapter.Health.OrderPathHealthy; }
            catch { return false; }
        }

        private static object OrderDto(FirmOrder o) => new
        {
            o.Id,
            o.ClientReference,
            o.ProposalId,
            o.RiskDecisionId,
            Venue = o.Venue.ToString(),
            Environment = o.Environment.ToString(),
            o.AccountId,
            o.InstrumentId,
            o.VenueSymbol,
            Side = o.Side.ToString(),
            Type = o.Type.ToString(),
            o.Quantity,
            o.LimitPrice,
            o.StopPrice,
            o.StopLossPrice,
            o.TakeProfitPrice,
            State = o.State.ToString(),
            o.VenueOrderId,
            o.FilledQuantity,
            o.RemainingQuantity,
            o.AverageFillPrice,
            o.Fees,
            o.FeeCurrency,
            o.Error,
            o.DecisionPrice,
            o.SlippageBps,
            LatencyMs = o.SubmissionLatency?.TotalMilliseconds,
            o.StrategyId,
            o.StrategyVersion,
            o.DeploymentId,
            o.CreatedUtc,
            o.SubmittedUtc,
            o.AcknowledgedUtc,
            o.CompletedUtc,
            o.ApprovedBy,
            o.ApprovedUtc,
            o.IsTerminal,
            o.IsLive,
            o.BlocksAutomation
        };

        private static object AlertDto(Alert a) => new
        {
            a.Id,
            Severity = a.Severity.ToString(),
            a.Category,
            a.Title,
            a.Message,
            a.RaisedUtc,
            a.AcknowledgedUtc,
            a.AcknowledgedBy,
            a.ResolvedUtc,
            a.OccurrenceCount,
            a.Venue,
            a.Environment,
            a.StrategyId,
            a.RecoveryHint,
            a.Open,
            a.NeedsAcknowledgement
        };

        private static decimal Pct(decimal value, decimal limit) => limit <= 0m ? 0m : Math.Round(value / limit * 100m, 1);

        /// <summary>
        /// Every (venue, environment) this build can connect to, and the Omni settings each one
        /// needs. The Systems page renders this, so an operator can see that Trading 212 exists and
        /// what key it wants without reading the source.
        /// </summary>
        /// <summary>
        /// `Shared` settings are read when the environment-specific one is unset, which is what lets
        /// each broker be configured the way it actually issues credentials rather than the way the
        /// platform would prefer. `Guidance` is shown verbatim, because "which key goes where" is
        /// the single most confusing part of connecting either broker.
        /// </summary>
        private static readonly (VenueId Venue, TradingEnvironment Environment, string DisplayName,
            string Exposure, string[] AssetClasses, string[] SharedKeys, string[] EnvironmentKeys,
            string Guidance)[] AllVenues =
        {
            (VenueId.Internal, TradingEnvironment.Paper, "Paper simulator", "Inventory",
                new[] { "Crypto" }, Array.Empty<string>(), Array.Empty<string>(),
                "Built in. Holds no money and never counts toward firm value."),
            (VenueId.Kraken, TradingEnvironment.Live, "Kraken (spot crypto)", "Inventory",
                new[] { "Crypto" },
                new[] { "OmniTrader.Kraken.ApiKey", "OmniTrader.Kraken.ApiSecret" }, Array.Empty<string>(),
                "One key pair. Exclude withdrawal permission when you create it."),
            (VenueId.IG, TradingEnvironment.Demo, "IG (CFD demo)", "Derivative",
                new[] { "Index", "Equity", "Forex", "Commodity" },
                new[] { "OmniTrader.IG.ApiKey" },
                new[] { "OmniTrader.IG.Demo.Username", "OmniTrader.IG.Demo.Password" },
                "IG issues one API key per account, so the shared key covers demo too. What differs is the "
                + "username and password: log in live, switch to the demo account, then My Account → Settings → "
                + "Web API and create demo details."),
            (VenueId.IG, TradingEnvironment.Live, "IG (CFD live)", "Derivative",
                new[] { "Index", "Equity", "Forex", "Commodity" },
                new[] { "OmniTrader.IG.ApiKey", "OmniTrader.IG.Username", "OmniTrader.IG.Password" },
                Array.Empty<string>(),
                "Your live API key and live platform login. A demo account cannot create an API key on its own."),
            (VenueId.Trading212, TradingEnvironment.Demo, "Trading 212 (practice)", "Inventory",
                new[] { "Equity" }, Array.Empty<string>(),
                new[] { "OmniTrader.Trading212.Demo.ApiKey", "OmniTrader.Trading212.Demo.ApiSecret" },
                "Trading 212 issues an API key *and* a secret — both are needed. A key only works in the "
                + "environment it was generated in, so switch the app to Practice mode *before* generating "
                + "this one, or it will be rejected here."),
            (VenueId.Trading212, TradingEnvironment.Live, "Trading 212 (invest/ISA)", "Inventory",
                new[] { "Equity" },
                new[] { "OmniTrader.Trading212.ApiKey" },
                new[] { "OmniTrader.Trading212.Live.ApiKey", "OmniTrader.Trading212.Live.ApiSecret" },
                "Generated from Settings → API while in Invest/ISA mode; you get a key and a secret, and "
                + "both are required. The API is enabled only for Invest and Stocks ISA accounts.")
        };

        /// <summary>Case-insensitive substring match across a record's identifying fields — the one
        /// search box an operator uses when they only remember part of a reference.</summary>
        private static bool Matches(string query, params string?[] fields)
            => fields.Any(f => !string.IsNullOrEmpty(f) && f!.Contains(query, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Firm value over time, downsampled for display, with the 24-hour comparison the command
        /// centre reads. Each recorded point is already a whole-firm valuation in the reporting
        /// currency, so this only thins and compares — it never sums across venues, which is what
        /// previously turned a set of per-account balances into a sawtooth. <c>Points</c> is empty
        /// rather than fabricated when nothing has been recorded: an unknown value must never render
        /// as zero.
        /// </summary>
        internal static FirmValueTrend BuildValueTrend(List<FirmValuePoint> series, int windowDays)
        {
            var totals = series
                .Select(p => new FirmValueTrendPoint { Ts = p.Ts, Value = p.TotalValue })
                .OrderBy(p => p.Ts)
                .ToArray();
            return BuildValueTrendFromOrdered(totals, 0, windowDays, DateTime.UtcNow);
        }

        internal static FirmValueTrend BuildValueTrendFromOrdered(
            IReadOnlyList<FirmValueTrendPoint> totals, int start, int windowDays, DateTime nowUtc)
        {
            int count = totals.Count - start;
            if (count == 0)
                return new FirmValueTrend { WindowDays = windowDays };

            // Keep at most ~120 points: enough shape for a wide chart, small enough to stay cheap.
            const int MaxPoints = 120;
            List<FirmValueTrendPoint> points;
            if (count > MaxPoints)
            {
                double step = (double)count / MaxPoints;
                points = Enumerable.Range(0, MaxPoints)
                    .Select(i => totals[Math.Min(totals.Count - 1, start + (int)(i * step))])
                    .ToList();
                points[^1] = totals[^1];
            }
            else points = totals.Skip(start).ToList();

            decimal latest = totals[^1].Value;
            FirmValueTrendPoint? dayAgo = null;
            DateTime dayAgoCutoff = nowUtc.AddHours(-24);
            // The whole history, not just the window: a 1-day window starts at the cutoff itself,
            // so the point a day ago usually sits just before it.
            for (int i = totals.Count - 1; i >= 0; i--)
            {
                if (totals[i].Ts > dayAgoCutoff) continue;
                dayAgo = totals[i];
                break;
            }
            decimal? change = dayAgo == null ? null : latest - dayAgo.Value;

            decimal peak = totals[start].Value, trough = peak;
            for (int i = start + 1; i < totals.Count; i++)
            {
                decimal value = totals[i].Value;
                if (value > peak) peak = value;
                if (value < trough) trough = value;
            }

            return new FirmValueTrend
            {
                WindowDays = windowDays,
                Points = points,
                Change24h = change,
                ChangePercent24h = change.HasValue && dayAgo!.Value != 0m
                    ? Math.Round(change.Value / Math.Abs(dayAgo.Value) * 100m, 2) : null,
                PeakValue = peak,
                TroughValue = trough,
                FirstUtc = totals[start].Ts,
                LastUtc = totals[^1].Ts
            };
        }

        /// <summary>Deterministic token over the accounts, instruments and quantities in the preview and the
        /// orders it cancels, so confirming after those changed fails while a price tick alone does not.</summary>
        internal static string ReduceToken(string? venueFilter, IReadOnlyList<ReducePlanLine> lines)
        {
            string material = string.Join(";", lines
                .Select(l => $"{l.Position.AccountId.ToLowerInvariant()}|{l.Position.InstrumentId.ToLowerInvariant()}|"
                           + l.Quantity.ToString("0.############################", CultureInfo.InvariantCulture)
                           + string.Concat(l.Cancels.Select(o => $"|{o.Id}").OrderBy(id => id, StringComparer.Ordinal)))
                .OrderBy(s => s, StringComparer.Ordinal));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{venueFilter?.Trim().ToLowerInvariant()}#{material}"));
            return $"REDUCE-{lines.Count}-{Convert.ToHexString(hash)[..6]}";
        }

        private static readonly TimeZoneInfo? LondonTimeZone = FindLondonTimeZone();

        private static TimeZoneInfo? FindLondonTimeZone()
        {
            foreach (string id in new[] { "Europe/London", "GMT Standard Time" })
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch { /* try the other naming scheme */ }
            }
            return null;
        }

        /// <summary>London cash session, 08:00–16:30 London time, so the hours follow BST.</summary>
        internal static bool IsLondonSessionOpen(DateTime utc)
        {
            DateTime local = LondonTimeZone == null ? utc
                : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), LondonTimeZone);
            if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
            return local.TimeOfDay >= TimeSpan.FromHours(8) && local.TimeOfDay < TimeSpan.FromHours(16.5);
        }

        private static DateTime? ParseUtc(string? raw)
            => string.IsNullOrWhiteSpace(raw) ? null
             : DateTime.TryParse(raw, CultureInfo.InvariantCulture,
                 DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt) ? dt : null;

        private const int ValueSeriesMaxDays = 730;
        private const int ValueSeriesDefaultPoints = 1500;
        private const int ValueSeriesMaxPoints = 5000;

        /// <summary>Evenly spaced points from an ordered series, keeping the first and the last, so
        /// a long window costs a chart's worth of points rather than every five-minute sample.</summary>
        internal static List<T> Thin<T>(IReadOnlyList<T> points, int maxPoints)
        {
            if (points.Count <= maxPoints || maxPoints < 2) return points.ToList();
            double step = (double)(points.Count - 1) / (maxPoints - 1);
            var thinned = new List<T>(maxPoints);
            for (int i = 0; i < maxPoints; i++) thinned.Add(points[(int)Math.Round(i * step)]);
            return thinned;
        }

        private static int ParseInt(string? raw, int fallback, int min, int max)
            => int.TryParse(raw, out var v) ? Math.Clamp(v, min, max) : fallback;

        private static TimeInterval? ParseInterval(string? raw) => MarketData.CandleClock.Parse(raw);
    }

    // ── response DTOs ─────────────────────────────────────────────────────────────

    public sealed class FirmValueTrendPoint
    {
        public required DateTime Ts { get; init; }
        public required decimal Value { get; init; }
    }

    /// <summary>
    /// Firm value over a window, shaped for the chart that reads it. Every field is nullable rather
    /// than zeroed: with no recorded valuations the honest answer is "not known yet", and a £0 peak
    /// would read as a wiped-out book.
    /// </summary>
    public sealed class FirmValueTrend
    {
        public required int WindowDays { get; init; }
        public IReadOnlyList<FirmValueTrendPoint> Points { get; init; } = Array.Empty<FirmValueTrendPoint>();
        public decimal? Change24h { get; init; }
        public decimal? ChangePercent24h { get; init; }
        public decimal? PeakValue { get; init; }
        public decimal? TroughValue { get; init; }
        public DateTime? FirstUtc { get; init; }
        public DateTime? LastUtc { get; init; }
    }

    // ── request DTOs ──────────────────────────────────────────────────────────────

    public sealed class WatchlistDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public List<string>? InstrumentIds { get; set; }
    }

    public sealed class WatchlistInstrumentDto
    {
        /// <summary>Blank targets the first watchlist — the common case, and one fewer thing for the
        /// caller to know when there is only one list.</summary>
        public string? WatchlistId { get; set; }
        public string? InstrumentId { get; set; }
        public bool Remove { get; set; }
    }

    public sealed class KillSwitchDto
    {
        public string Kind { get; set; } = "Firm";
        public string? Scope { get; set; }
        public string? Reason { get; set; }
        public bool Release { get; set; }
    }

    public sealed class ProposeOrderDto
    {
        public string InstrumentId { get; set; } = "";
        public string Venue { get; set; } = "Internal";
        public string Environment { get; set; } = "Paper";
        /// <summary>Blank means the venue's own account for that environment.</summary>
        public string? AccountId { get; set; }
        public string Side { get; set; } = "Buy";
        public string Type { get; set; } = "Market";
        public decimal Quantity { get; set; }
        public decimal? LimitPrice { get; set; }
        public decimal? StopPrice { get; set; }
        public decimal? StopLossPrice { get; set; }
        public decimal? TakeProfitPrice { get; set; }
        public decimal DecisionPrice { get; set; }
        public string? StrategyId { get; set; }
        public string? DeploymentId { get; set; }
        public string Authority { get; set; } = "ApprovalRequired";
        public string? Rationale { get; set; }
        public int ExpirySeconds { get; set; } = 300;
        /// <summary>Optional, chosen by the caller once per ticket. Resubmitting with the same key
        /// returns the order the first submission made instead of placing a second one.</summary>
        public string? IdempotencyKey { get; set; }

        public TradeProposal ToProposal(decimal? decisionPrice = null, ExecutionAuthority? authority = null, string? id = null) => new()
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            InstrumentId = InstrumentId,
            Venue = Enum.Parse<VenueId>(Venue, true),
            Environment = Enum.Parse<TradingEnvironment>(Environment, true),
            AccountId = ResolveAccountId(AccountId, Enum.Parse<VenueId>(Venue, true), Enum.Parse<TradingEnvironment>(Environment, true)),
            Side = Enum.Parse<OrderSide>(Side, true),
            Type = Enum.Parse<OrderType>(Type, true),
            Quantity = Quantity,
            LimitPrice = UsesLimitPrice(Enum.Parse<OrderType>(Type, true), Enum.Parse<VenueId>(Venue, true)) && LimitPrice > 0m ? LimitPrice : null,
            StopPrice = StopPrice,
            StopLossPrice = StopLossPrice,
            TakeProfitPrice = TakeProfitPrice,
            DecisionPrice = decisionPrice ?? DecisionPrice,
            StrategyId = StrategyId,
            DeploymentId = DeploymentId,
            Authority = authority ?? Enum.Parse<ExecutionAuthority>(Authority, true),
            Rationale = Rationale,
            DataTimestampUtc = DateTime.UtcNow,
            ExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Clamp(ExpirySeconds, 10, 3600))
        };

        /// <summary>The risk engine sizes an order at its limit price when it has one, so a price the
        /// venue would ignore is dropped. Kraken takes a take-profit order's trigger from it.</summary>
        private static bool UsesLimitPrice(OrderType type, VenueId venue)
            => type == OrderType.Limit || (type == OrderType.TakeProfit && venue == VenueId.Kraken);

        /// <summary>Accounts are named "{venue}-{environment}". A blank id, the old default "paper" and
        /// a bare venue name, which the website sends when it has no account list, mean that one.</summary>
        private static string ResolveAccountId(string? id, VenueId venue, TradingEnvironment environment)
        {
            string standard = $"{venue}-{environment}".ToLowerInvariant();
            bool usesStandard = string.IsNullOrWhiteSpace(id)
                || new[] { "paper", venue.ToString(), standard }.Contains(id.Trim(), StringComparer.OrdinalIgnoreCase);
            return usesStandard ? standard : id!;
        }
    }

    public sealed class ExperimentDto
    {
        public string? Name { get; set; }
        public string? StrategyClass { get; set; }
        public string? Hypothesis { get; set; }
        public string? Notes { get; set; }
        public string? Status { get; set; }
        public Dictionary<string, object?>? Parameters { get; set; }
    }

    public sealed class StrategyVersionDto
    {
        public string? StrategyClass { get; set; }
        public string? Notes { get; set; }
        public Dictionary<string, object?>? Parameters { get; set; }
    }

    public sealed class AnnotateDto
    {
        public string? Id { get; set; }
        public string? Notes { get; set; }
        public List<string>? Tags { get; set; }
        public string? ReviewState { get; set; }
    }

    public sealed class InterventionDto
    {
        public string? Id { get; set; }
        public string? Action { get; set; }
        public string? StateBefore { get; set; }
        public string? StateAfter { get; set; }
        public string? Reason { get; set; }
    }
}
