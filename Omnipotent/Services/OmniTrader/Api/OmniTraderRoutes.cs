using Newtonsoft.Json;
using Omnipotent.Profiles;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Strategy.Strategies;
using System.Globalization;
using System.Net;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.OmniTrader.Api
{
    public sealed partial class OmniTraderRoutes
    {
        private readonly OmniTrader parent;

        public OmniTraderRoutes(OmniTrader parent)
        {
            this.parent = parent;
        }

        public async Task RegisterAsync()
        {
            await parent.RegisterRouteAsync("/api/omnitrader/status", async req =>
            {
                var payload = new
                {
                    Service = "OmniTrader",
                    DbPath = parent.GetDbPath(),
                    DeployedCount = parent.SessionManager.ActiveDeploymentIds.Count,
                    ActiveDeploymentIds = parent.SessionManager.ActiveDeploymentIds,
                    Uptime = parent.GetServiceUptime().ToString(),
                    KrakenConfigured = parent.IsKrakenConfigured
                };
                await req.ReturnResponse(JsonConvert.SerializeObject(payload));
            }, HttpMethod.Get, OmniTraderPerms.StatusView);

            await parent.RegisterRouteAsync("/api/omnitrader/strategies", async req =>
            {
                var items = parent.StrategyRegistry.All
                    .Select(d => new { d.Name, d.ClassName, d.Description, d.RequiresUniverse, d.Parameters, d.Source, d.StudioId, d.Version, d.Author })
                    .OrderBy(x => x.Name)
                    .ToList();
                await req.ReturnResponse(JsonConvert.SerializeObject(items));
            }, HttpMethod.Get, OmniTraderPerms.StrategiesRead);

            await parent.RegisterRouteAsync("/api/omnitrader/deployments", async req =>
            {
                string? body = GetDeploymentListSnapshot();
                if (body == null)
                {
                    await req.ReturnResponse("{\"Error\":\"Deployment snapshot is warming or stale.\"}",
                        "application/json", null, HttpStatusCode.ServiceUnavailable);
                    return;
                }
                await req.ReturnResponse(body, "application/json");
            }, HttpMethod.Get, OmniTraderPerms.DeploymentsRead);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                // Health comes from the clock and the session's pulse, neither of which any store tracks: a
                // cached body kept saying "ok" for exactly as long as no bar arrived.
                CacheDeps.MarkUncacheable("deployment health");
                var row = await parent.DeploymentRepo.GetAsync(id);
                if (row == null) { await req.ReturnResponse("Not found", code: HttpStatusCode.NotFound); return; }
                var orders = await parent.OrderRepo.ListByDeploymentAsync(id, 100);
                var fills = await parent.FillRepo.ListByDeploymentAsync(id, 200);
                var summaries = await parent.OrderRepo.SummariesAsync();
                summaries.TryGetValue(id, out var summary);
                var pulse = parent.SessionManager.PulseOf(id);
                bool armed = parent.SessionManager.IsDeploymentArmed(id);
                Sessions.PaperBook? book = null;
                if (row.Mode == SessionMode.Paper && parent.SessionManager.Books is { } books)
                {
                    try { book = await books.GetAsync(id); } catch { }
                }
                var descriptor = parent.StrategyRegistry.Resolve(row.StrategyClass);
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    Deployment = new
                    {
                        row.Id,
                        row.StrategyClass,
                        row.Config,
                        Mode = row.Mode.ToString(),
                        Status = row.Status.ToString(),
                        row.EquityInitial,
                        row.EquityCurrent,
                        row.CreatedUtc,
                        row.ArmedLiveUtc,
                        row.PausedUtc,
                        row.Error
                    },
                    StrategyName = row.Config.Origin?.StrategyName ?? descriptor?.Name ?? row.StrategyClass,
                    Interval = row.Config.Interval.ToString(),
                    Execution = (row.Config.Execution ?? ExecutionTiming.SignalClose).ToString(),
                    Armed = armed,
                    Health = Sessions.DeploymentHealth.Assess(row, pulse, summary, armed, DateTime.UtcNow),
                    Pulse = pulse,
                    Book = book == null ? null : new
                    {
                        book.Quote,
                        book.UpdatedUtc,
                        book.Fees,
                        Holdings = book.Holdings().ToList(),
                    },
                    Trades = DeploymentTrades(orders, fills),
                    Orders = orders,
                    Fills = fills
                }));
            }, HttpMethod.Get, OmniTraderPerms.DeploymentsRead);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/equity", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                DateTime? from = ParseUtc(req.userParameters.Get("from"));
                DateTime? to = ParseUtc(req.userParameters.Get("to"));
                // Thinned to 1,500 points unless asked otherwise (points=0 for every row): a 15-minute
                // deployment running for months returned every bar and timed out at 60 s.
                int points = int.TryParse(req.userParameters.Get("points"), out var p) ? p : 1500;
                var series = await parent.EquityRepo.GetSeriesAsync(id, from, to, maxPoints: points > 0 ? Math.Clamp(points, 50, 20_000) : null);
                await req.ReturnResponse(JsonConvert.SerializeObject(series));
            }, HttpMethod.Get, OmniTraderPerms.DeploymentsRead);

            // Total account value over time = the summed equity of all deployments of a given mode
            // (default Live = the Kraken account), forward-filled so each deployment contributes its
            // last-known equity from when it first came online.
            await parent.RegisterRouteAsync("/api/omnitrader/portfolio/equity", async req =>
            {
                string mode = req.userParameters.Get("mode") ?? "Live";
                var all = await parent.DeploymentRepo.ListAllAsync();
                var selected = all.Where(d => string.Equals(d.Mode.ToString(), mode, StringComparison.OrdinalIgnoreCase)).ToList();

                // Each series is thinned as it is read; the merged total is cut to as many points anyway.
                var read = new List<EquityPoint>[selected.Count];
                await Parallel.ForEachAsync(Enumerable.Range(0, selected.Count), new ParallelOptions { MaxDegreeOfParallelism = 4 },
                    async (i, ct) => read[i] = await parent.EquityRepo.GetSeriesAsync(selected[i].Id, ct: ct, maxPoints: MergedEquityPoints));
                var serieses = read.Where(s => s.Count > 0).ToList();

                var total = MergeEquity(serieses);
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    Mode = mode,
                    Deployments = serieses.Count,
                    Series = total.Select(p => new { Ts = p.Ts, Equity = p.Equity })
                }));
            }, HttpMethod.Get, OmniTraderPerms.PortfolioRead);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/chart", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                var row = await parent.DeploymentRepo.GetAsync(id);
                if (row == null) { await req.ReturnResponse("Not found", code: HttpStatusCode.NotFound); return; }

                int limit = 300;
                if (int.TryParse(req.userParameters.Get("limit"), out var l)) limit = Math.Clamp(l, 50, 1000);

                string symbol = row.Config.Symbol;
                var interval = row.Config.Interval;

                // Candles are cache-first (the live/paper stream upserts each candle into candle_cache),
                // so repeated polling is a fast DB read once the window is warm.
                IReadOnlyList<OHLCCandle> candles;
                try { candles = await parent.MarketData.GetHistoricalCandlesAsync(symbol, interval, limit); }
                catch { candles = Array.Empty<OHLCCandle>(); }

                // Markers from this deployment's fills, joined to their order for side. Walk the fills
                // chronologically tracking net position so each is classified as an entry or an exit
                // (opposing an open position reduces/closes it -> exit; otherwise it opens/adds -> entry).
                var orders = await parent.OrderRepo.ListByDeploymentAsync(id, 1000);
                var sideById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in orders) sideById[o.Id] = o.Side;

                var fills = await parent.FillRepo.ListByDeploymentAsync(id, 1000);
                fills.Sort((a, b) => a.FilledUtc.CompareTo(b.FilledUtc));

                var markers = new List<object>();
                decimal pos = 0m;
                foreach (var f in fills)
                {
                    if (!sideById.TryGetValue(f.OrderId, out var side)) continue;
                    bool isBuy = string.Equals(side, "buy", StringComparison.OrdinalIgnoreCase);
                    decimal prev = pos;
                    pos += isBuy ? f.Qty : -f.Qty;
                    bool opposing = prev != 0m && (isBuy ? prev < 0m : prev > 0m);
                    markers.Add(new
                    {
                        Time = f.FilledUtc.ToString("o"),
                        f.Price,
                        Side = isBuy ? "buy" : "sell",
                        Kind = opposing ? "exit" : "entry"
                    });
                }

                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    Symbol = symbol,
                    Interval = interval.ToString(),
                    Candles = candles.Select(c => new { c.Timestamp, c.Open, c.High, c.Low, c.Close }),
                    Markers = markers
                }));
            }, HttpMethod.Get, OmniTraderPerms.DeploymentsRead);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/ticks", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                var row = await parent.DeploymentRepo.GetAsync(id);
                if (row == null) { await req.ReturnResponse(JsonConvert.SerializeObject(new { Price = 0m, Forming = (object?)null })); return; }

                // The forming candle is pure market data — the live price of the deployment's chart
                // symbol, bucketed at its interval. This works identically for paper, live and
                // multi-asset sessions; no per-strategy session plumbing is involved.
                string symbol = row.Config.Symbol;
                var interval = row.Config.Interval;

                decimal price = 0m;
                object? forming = null;
                try
                {
                    var live = await parent.MarketData.GetChartCandlesAsync(symbol, interval, 2);
                    if (live.Forming is { } f)
                    {
                        price = f.Close;
                        forming = new { Timestamp = f.Timestamp, f.Open, f.High, f.Low, f.Close };
                    }
                    else if (live.Closed.Count > 0) price = live.Closed[^1].Close;
                }
                catch { }
                if (price <= 0m)
                {
                    try { price = await parent.MarketData.GetLatestPriceAsync(symbol); } catch { }
                }

                await req.ReturnResponse(JsonConvert.SerializeObject(new { Price = price, Forming = forming }));
            }, HttpMethod.Get, OmniTraderPerms.DeploymentsRead);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/create", async req =>
            {
                try
                {
                    var dto = JsonConvert.DeserializeObject<CreateDeploymentDto>(req.userMessageContent ?? "")
                        ?? throw new Exception("Invalid body");
                    var config = dto.ToDeploymentConfig();
                    // Live strategy deployments only ever reach Kraken spot; an equity or FX symbol would be
                    // created, armed and then refused order by order.
                    if (config.Mode == SessionMode.Live && MarketData.MarketDataRouter.UsesEquityFeed(config.Symbol, Venues.AssetClass.Unknown))
                        throw new InvalidOperationException($"Live deployments trade on Kraken spot only; {config.Symbol} is not a Kraken pair. Trade it by ticket from Execution.");
                    string id = await parent.SessionManager.CreateDeploymentAsync(config);
                    NotifyDeploymentMutation();
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Id = id, Mode = config.Mode.ToString() }));
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex, "create-deployment failed");
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Error = ex.Message }), code: HttpStatusCode.BadRequest);
                }
            }, HttpMethod.Post, OmniTraderPerms.DeploymentsManage);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/arm-live", async req =>
            {
                string? id = req.userParameters.Get("id");
                string? token = req.userParameters.Get("confirm");
                if (string.IsNullOrWhiteSpace(id) || token != id)
                {
                    await req.ReturnResponse("confirm token must equal id", code: HttpStatusCode.BadRequest);
                    return;
                }
                bool ok = await parent.SessionManager.ArmLiveAsync(id);
                if (ok) NotifyDeploymentMutation();
                else if (parent.SessionManager.RecoveryHoldOf(id) is { } reason)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Armed = false, Error = reason }), code: HttpStatusCode.Conflict);
                    return;
                }
                await req.ReturnResponse(JsonConvert.SerializeObject(new { Armed = ok }), code: ok ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }, HttpMethod.Post, OmniTraderPerms.DeploymentsGoLive);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/pause", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                bool mayClose = req.Can(OmniTraderPerms.OrdersPlace) || req.Can(OmniTraderPerms.RiskManage);
                bool ok, keptPosition;
                try { (ok, keptPosition) = await PauseAsync(parent.SessionManager, parent.DeploymentRepo, id, mayClose); }
                catch (Sessions.LiveFlattenException ex)
                {
                    NotifyDeploymentMutation();
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Paused = false, Disarmed = true, Error = "Disarmed, but not closed. " + ex.Message }), code: HttpStatusCode.Conflict);
                    return;
                }
                if (ok) NotifyDeploymentMutation();
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    Paused = ok,
                    KeptPosition = keptPosition,
                    Note = keptPosition ? "Disarmed. Its Kraken position was left open: closing it needs the orders.place or risk.manage permission." : null
                }), code: ok ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }, HttpMethod.Post, OmniTraderPerms.DeploymentsControl);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/resume", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                bool ok = await parent.SessionManager.ResumeAsync(id);
                if (ok) NotifyDeploymentMutation();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { Resumed = ok }), code: ok ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }, HttpMethod.Post, OmniTraderPerms.DeploymentsControl);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/kill", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                bool ok;
                // keepposition=true stops a live deployment as it stands, leaving its Kraken position and orders alone.
                try { ok = await parent.SessionManager.KillAsync(id, closePositions: req.userParameters.Get("keepposition") != "true"); }
                catch (Sessions.LiveFlattenException ex)
                {
                    NotifyDeploymentMutation();
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Killed = false, Disarmed = true, Error = "Disarmed, but not stopped. " + ex.Message }), code: HttpStatusCode.Conflict);
                    return;
                }
                if (ok) NotifyDeploymentMutation();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { Killed = ok }), code: ok ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }, HttpMethod.Post, OmniTraderPerms.DeploymentsManage);

            await parent.RegisterRouteAsync("/api/omnitrader/deployment/delete", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                try { await parent.SessionManager.DeleteAsync(id, closePositions: req.userParameters.Get("keepposition") != "true"); }
                catch (Sessions.LiveFlattenException ex)
                {
                    NotifyDeploymentMutation();
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Deleted = false, Disarmed = true, Error = "Disarmed, but not deleted. " + ex.Message }), code: HttpStatusCode.Conflict);
                    return;
                }
                NotifyDeploymentMutation();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { Deleted = true }));
            }, HttpMethod.Post, OmniTraderPerms.DeploymentsManage);

            await parent.RegisterRouteAsync("/api/omnitrader/backtests", async req =>
            {
                string? body = GetBacktestListSnapshot();
                if (body == null)
                {
                    await req.ReturnResponse("{\"Error\":\"Backtest snapshot is warming or stale.\"}",
                        "application/json", null, HttpStatusCode.ServiceUnavailable);
                    return;
                }
                await req.ReturnResponse(body, "application/json");
            }, HttpMethod.Get, OmniTraderPerms.BacktestsRead);

            await parent.RegisterRouteAsync("/api/omnitrader/backtest", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                var job = await parent.BacktestJobRepo.GetAsync(id);
                if (job == null) { await req.ReturnResponse("Not found", code: HttpStatusCode.NotFound); return; }
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    job.Id,
                    job.StrategyClass,
                    job.Config,
                    Status = job.Status.ToString(),
                    job.ProgressPct,
                    job.CandlesTotal,
                    job.CandlesDone,
                    job.QueuedUtc,
                    job.StartedUtc,
                    job.FinishedUtc,
                    job.CancellationRequested,
                    job.Error,
                    Result = job.Result
                }));
            }, HttpMethod.Get, OmniTraderPerms.BacktestsRead);

            await parent.RegisterRouteAsync("/api/omnitrader/backtest/create", async req =>
            {
                try
                {
                    var dto = JsonConvert.DeserializeObject<CreateBacktestDto>(req.userMessageContent ?? "")
                        ?? throw new Exception("Invalid body");
                    string id = await parent.BacktestQueue.EnqueueAsync(dto.ToBacktestConfig());
                    NotifyBacktestMutation();
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { JobId = id }));
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex, "backtest enqueue failed");
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Error = ex.Message }), code: HttpStatusCode.BadRequest);
                }
            }, HttpMethod.Post, OmniTraderPerms.BacktestsRun);

            await parent.RegisterRouteAsync("/api/omnitrader/backtest/cancel", async req =>
            {
                string? id = req.userParameters.Get("id");
                if (string.IsNullOrWhiteSpace(id)) { await req.ReturnResponse("Missing id", code: HttpStatusCode.BadRequest); return; }
                await parent.BacktestJobRepo.RequestCancelAsync(id);
                NotifyBacktestMutation();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { Requested = true }));
            }, HttpMethod.Post, OmniTraderPerms.BacktestsRun);

            await parent.RegisterRouteAsync("/api/omnitrader/signals/flowsignal", async req =>
            {
                try
                {
                    var payload = System.Text.Json.JsonSerializer.Deserialize<FlowSignalTraderStrategy.FlowSignalPayload>(req.userMessageContent ?? "");
                    if (payload == null || string.IsNullOrWhiteSpace(payload.Symbol))
                    {
                        await req.ReturnResponse("Bad payload", code: HttpStatusCode.BadRequest);
                        return;
                    }
                    var subscribers = FlowSignalTraderStrategy.Subscribers(payload.Symbol);
                    int delivered = 0;
                    foreach (var sub in subscribers)
                    {
                        await sub.HandleSignalAsync(payload);
                        delivered++;
                    }
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Delivered = delivered }));
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex, "flowsignal webhook failed");
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { Error = ex.Message }), code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, OmniTraderPerms.SignalsSubmit);
        }

        /// <summary>
        /// Pause a deployment. Pausing a live one also sells or buys back its Kraken positions at
        /// market, which is a real order: a caller who may not place orders only disarms it.
        /// </summary>
        internal static async Task<(bool Ok, bool KeptPosition)> PauseAsync(Sessions.SessionManager sessions,
            Persistence.DeploymentRepository deployments, string id, bool mayClosePositions)
        {
            if (mayClosePositions || sessions.LiveOf(id) is not { } live) return (await sessions.PauseAsync(id), false);
            live.Disarm();
            await deployments.SetPausedAsync(id, DateTime.UtcNow);
            return (true, live.Holdings.Count > 0);
        }

        /// <summary>
        /// Orders with what filled: quantity, average price and fees. The old drawer read Quantity, Price and
        /// Timestamp, which an order row does not have, so every line was blank.
        /// </summary>
        internal static List<object> DeploymentTrades(IReadOnlyList<Persistence.OrderRecord> orders, IReadOnlyList<Persistence.FillRecord> fills)
        {
            var byOrder = fills.GroupBy(f => f.OrderId).ToDictionary(g => g.Key, g => g.ToList());
            return orders.Select(o =>
            {
                byOrder.TryGetValue(o.Id, out var fs);
                decimal filled = fs?.Sum(f => f.Qty) ?? 0m;
                decimal? price = filled > 0m ? fs!.Sum(f => f.Qty * f.Price) / filled : null;
                return (object)new
                {
                    o.Id,
                    o.Symbol,
                    Side = o.Side.ToLowerInvariant(),
                    o.Type,
                    o.Qty,
                    FilledQty = filled,
                    Price = price,
                    Fee = fs?.Sum(f => f.Fee) ?? 0m,
                    FilledUtc = fs?.Max(f => f.FilledUtc),
                    o.Status,
                    o.PlacedUtc,
                    o.Error,
                };
            }).ToList();
        }

        private const int MergedEquityPoints = 1500;

        // Forward-fill merge of several equity series into a single total-value series. At each
        // distinct timestamp, every series contributes its last-known equity (0 before it starts).
        // Downsamples to keep the payload light.
        private static List<(DateTime Ts, decimal Equity)> MergeEquity(List<List<EquityPoint>> serieses)
        {
            var result = new List<(DateTime, decimal)>();
            if (serieses.Count == 0) return result;

            var times = serieses.SelectMany(s => s.Select(p => p.Ts)).Distinct().OrderBy(t => t).ToList();
            var idx = new int[serieses.Count];
            var last = new decimal[serieses.Count];
            var started = new bool[serieses.Count];

            foreach (var t in times)
            {
                decimal sum = 0m;
                for (int i = 0; i < serieses.Count; i++)
                {
                    var s = serieses[i];
                    while (idx[i] < s.Count && s[idx[i]].Ts <= t) { last[i] = s[idx[i]].Equity; started[i] = true; idx[i]++; }
                    if (started[i]) sum += last[i];
                }
                result.Add((t, sum));
            }

            if (result.Count > MergedEquityPoints)
            {
                int stride = (int)Math.Ceiling(result.Count / (double)MergedEquityPoints);
                var sampled = new List<(DateTime, decimal)>();
                for (int i = 0; i < result.Count; i += stride) sampled.Add(result[i]);
                if (sampled[^1].Item1 != result[^1].Item1) sampled.Add(result[^1]); // keep the latest point
                result = sampled;
            }
            return result;
        }

        // Floor a UTC time to the start of its interval bucket (matches Binance bar-open times).
        private static DateTime BucketStart(DateTime utc, TimeInterval interval)
        {
            long sec = (int)interval * 60;
            long unix = ((DateTimeOffset)DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
            return DateTimeOffset.FromUnixTimeSeconds(unix - unix % sec).UtcDateTime;
        }

        private static DateTime? ParseUtc(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                return dt;
            return null;
        }
    }

    public sealed class CreateDeploymentDto
    {
        public string StrategyClass { get; set; } = "";
        public string Symbol { get; set; } = "";
        public string Interval { get; set; } = "OneHour";
        public string Mode { get; set; } = "Paper";
        public decimal InitialQuoteBalance { get; set; } = 10_000m;
        public decimal InitialBaseBalance { get; set; } = 0m;
        public decimal FeeFraction { get; set; } = 0.001m;
        public decimal SlippageFraction { get; set; } = 0.0005m;
        public decimal Leverage { get; set; } = 1m;
        public decimal? MaxPositionQuoteUsd { get; set; }
        public decimal? MaxDailyLossUsd { get; set; }
        public int? MaxOrdersPerHour { get; set; }
        public List<string>? AllowedSymbols { get; set; }
        public Dictionary<string, object?>? Parameters { get; set; }
        /// <summary>SignalClose | NextOpen (multi-asset paper sessions honour it).</summary>
        public string? Execution { get; set; }
        /// <summary>Bars to preload at start (50–3000).</summary>
        public int? HistoryBars { get; set; }
        /// <summary>Provenance and expectations from a deploy plan.</summary>
        public DeploymentOrigin? Origin { get; set; }

        public DeploymentConfig ToDeploymentConfig()
        {
            var mode = Enum.Parse<SessionMode>(Mode, ignoreCase: true);
            var interval = Enum.Parse<TimeInterval>(Interval, ignoreCase: true);
            RiskCaps? caps = null;
            if (mode == SessionMode.Live)
            {
                caps = new RiskCaps
                {
                    MaxPositionQuoteUsd = MaxPositionQuoteUsd ?? 100m,
                    MaxDailyLossUsd = MaxDailyLossUsd ?? 50m,
                    MaxOrdersPerHour = MaxOrdersPerHour ?? 30,
                    AllowedSymbols = new HashSet<string>(AllowedSymbols ?? new List<string> { Symbol }, StringComparer.OrdinalIgnoreCase)
                };
            }
            return new DeploymentConfig
            {
                StrategyClass = StrategyClass,
                Symbol = Symbol,
                Interval = interval,
                Mode = mode,
                InitialQuoteBalance = InitialQuoteBalance,
                InitialBaseBalance = InitialBaseBalance,
                FeeFraction = FeeFraction,
                SlippageFraction = SlippageFraction,
                Margin = new MarginSettings { Leverage = Math.Clamp(Leverage, 1m, 10m) },
                Caps = caps,
                Parameters = Parameters,
                Execution = Enum.TryParse<ExecutionTiming>(Execution, true, out var timing) ? timing : null,
                HistoryBars = HistoryBars is int h ? Math.Clamp(h, 50, 3000) : null,
                Origin = Origin,
            };
        }
    }

    public sealed class CreateBacktestDto
    {
        public string StrategyClass { get; set; } = "";
        public string Coin { get; set; } = "BTC";
        public string Currency { get; set; } = "USD";
        public string Interval { get; set; } = "OneHour";
        public int CandleCount { get; set; } = 500;
        public DateTime? FromUtc { get; set; }
        public DateTime? ToUtc { get; set; }
        public decimal InitialQuoteBalance { get; set; } = 10_000m;
        public decimal InitialBaseBalance { get; set; } = 0m;
        public decimal FeeFraction { get; set; } = 0.001m;
        public decimal SlippageFraction { get; set; } = 0.0005m;
        public decimal Leverage { get; set; } = 1m;
        public Dictionary<string, object?>? Parameters { get; set; }
        /// <summary>When present, this is a cross-sectional momentum (portfolio) backtest. The universe
        /// window/params live here; Coin/Currency/Interval/CandleCount are derived from them.</summary>
        public MomentumBacktestSettings? Momentum { get; set; }
        /// <summary>When present, run the generic post-backtest validation (universe strategies only).</summary>
        public ValidationSettings? Validation { get; set; }

        public BacktestConfig ToBacktestConfig()
        {
            if (Momentum != null)
            {
                int days = Math.Max(1, (int)(Momentum.ToUtc - Momentum.FromUtc).TotalDays);
                return new BacktestConfig
                {
                    StrategyClass = string.IsNullOrWhiteSpace(StrategyClass) ? "CrossSectionalMomentumStrategy" : StrategyClass,
                    Coin = Momentum.RegimeSymbol,
                    Currency = "USD",
                    Interval = TimeInterval.OneDay,
                    CandleCount = days,
                    InitialQuoteBalance = InitialQuoteBalance,
                    FeeFraction = FeeFraction,
                    SlippageFraction = SlippageFraction,
                    Margin = new MarginSettings { Leverage = Math.Clamp(Leverage, 1m, 10m) },
                    Momentum = Momentum,
                    Parameters = Parameters,
                };
            }
            return new BacktestConfig
            {
                StrategyClass = StrategyClass,
                Coin = Coin,
                Currency = Currency,
                Interval = Enum.Parse<TimeInterval>(Interval, ignoreCase: true),
                CandleCount = CandleCount,
                FromUtc = FromUtc,
                ToUtc = ToUtc,
                InitialQuoteBalance = InitialQuoteBalance,
                InitialBaseBalance = InitialBaseBalance,
                FeeFraction = FeeFraction,
                SlippageFraction = SlippageFraction,
                Margin = new MarginSettings { Leverage = Math.Clamp(Leverage, 1m, 10m) },
                Validation = Validation,
                Parameters = Parameters,
            };
        }
    }
}
