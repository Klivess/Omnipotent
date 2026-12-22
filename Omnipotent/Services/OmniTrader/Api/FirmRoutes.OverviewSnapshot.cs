using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Portfolio;
using System.Threading;

namespace Omnipotent.Services.OmniTrader.Api
{
    /// <summary>
    /// The overview can spend many seconds waiting on market data and repositories. A worker
    /// builds it, and requests read only an immutable snapshot plus the firm's current controls,
    /// all from memory. A trend window other than the default is worked out the first time it
    /// is asked for. A failed refresh leaves the last good snapshot available until its age limit.
    /// </summary>
    public sealed partial class FirmRoutes
    {
        private static readonly TimeSpan OverviewRefreshDelay = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan OverviewMaxAge = TimeSpan.FromMinutes(5);
        private FirmOverviewSnapshots? overviewSnapshots;
        private int overviewLoopStarted;
        private CancellationToken overviewLifetimeToken;
        private readonly SemaphoreSlim overviewRefreshRequested = new(0, 1);
        private readonly SharedPortfolioView sharedPortfolio = new();
        /// <summary>The last year of firm value, oldest first. Replaced, never changed in place:
        /// published snapshots keep reading the array they were built with.</summary>
        private FirmValueTrendPoint[] valueHistory = Array.Empty<FirmValueTrendPoint>();

        private string OverviewSnapshotPath => Path.Combine(
            Path.GetDirectoryName(parent.Db.DbPath)!, "firm-overview-snapshot.json");

        private string? GetOverviewSnapshot(int trendDays)
        {
            // A persisted body can outlive the service that produced it. Never present
            // its trading controls while firm startup failed or shutdown is in progress.
            if (Volatile.Read(ref overviewLoopStarted) == 0 || overviewLifetimeToken.IsCancellationRequested)
                return null;
            var snapshot = Volatile.Read(ref overviewSnapshots);
            string? body = snapshot?.GetBody(trendDays, DateTime.UtcNow, OverviewMaxAge);
            if (body == null) return null;

            // Safe mode and kill switches act at once, so they are read now and not as of the snapshot.
            CacheDeps.MarkUncacheable("live firm controls");
            return FirmOverviewSnapshots.AddField(body, "Controls", JsonConvert.SerializeObject(new
            {
                Firm.Emergency.SafeModeActive,
                Firm.Emergency.SafeModeReason,
                Firm.Emergency.SafeModeSinceUtc,
                KillSwitches = Firm.Emergency.Active.Select(k => new { k.Key, k.Reason, k.TriggeredBy, k.TriggeredUtc, k.Automatic })
            }, JsonSettings));
        }

        private void RequestOverviewRefresh()
        {
            try { overviewRefreshRequested.Release(); }
            catch (SemaphoreFullException) { /* a refresh is already queued */ }
        }

        private void LoadOverviewSnapshotFromDisk()
        {
            try
            {
                FirmOverviewSnapshots? loaded = FirmOverviewSnapshots.LoadDefault(
                    OverviewSnapshotPath, DateTime.UtcNow, OverviewMaxAge);
                if (loaded != null) Volatile.Write(ref overviewSnapshots, loaded);
            }
            catch
            {
                // A damaged or inaccessible snapshot must not affect firm startup.
            }
        }

        public void StartOverviewSnapshotLoop(CancellationToken cancellationToken)
        {
            overviewLifetimeToken = cancellationToken;
            if (Interlocked.Exchange(ref overviewLoopStarted, 1) != 0) return;
            _ = Task.Run(() => RunOverviewSnapshotLoopAsync(cancellationToken));
        }

        private async Task RunOverviewSnapshotLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    FirmOverviewSnapshots next = await BuildOverviewSnapshotsAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    Volatile.Write(ref overviewSnapshots, next);
                    try { await next.SaveDefaultAsync(OverviewSnapshotPath, cancellationToken); }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        await parent.ServiceLogError(ex, "Firm overview snapshot persistence failed");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    await parent.ServiceLogError(ex, "Firm overview snapshot refresh failed");
                }

                try { await overviewRefreshRequested.WaitAsync(OverviewRefreshDelay, cancellationToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task<FirmOverviewSnapshots> BuildOverviewSnapshotsAsync(CancellationToken cancellationToken)
        {
            // Age the snapshot from the first account observation, not from the
            // end of several potentially slow venue and repository calls.
            var portfolio = await sharedPortfolio.GetAsync(Firm.Portfolio.BuildAsync, cancellationToken);
            DateTime asOf = portfolio.AsOfUtc;
            var health = await Firm.Health.EvaluateAsync(cancellationToken);
            var alerts = await Firm.Alerts.ListAsync(openOnly: true, limit: 50, ct: cancellationToken);
            var awaiting = await Firm.OrderRepo.ListAwaitingApprovalAsync(cancellationToken);
            var unknown = await Firm.OrderRepo.ListUnknownAsync(cancellationToken);
            var breaks = await Firm.Reconciliation.ListOpenBreaksAsync(cancellationToken);
            var deployments = await parent.DeploymentRepo.ListAllAsync(cancellationToken);
            // The whole year is read once; after that only the points added since.
            DateTime historyFrom = valueHistory.Length > 0 ? valueHistory[^1].Ts : asOf.AddDays(-365);
            valueHistory = AppendHistory(valueHistory,
                await Firm.Portfolio.ValueSeriesAsync(historyFrom, cancellationToken), asOf.AddDays(-365));
            var history = valueHistory;
            cancellationToken.ThrowIfCancellationRequested();

            // Serialise the common fields just once. This freezes enumerables and mutable
            // firm state at the same instant for every trendDays variant.
            string shared = JsonConvert.SerializeObject(new
            {
                AsOfUtc = asOf,
                Portfolio = new
                {
                    portfolio.ReportingCurrency,
                    portfolio.TotalValue,
                    portfolio.Cash,
                    portfolio.InventoryValue,
                    portfolio.DerivativeEquity,
                    portfolio.DerivativeNotional,
                    portfolio.GrossExposure,
                    portfolio.NetExposure,
                    portfolio.UnrealizedPnL,
                    portfolio.RealizedPnLToday,
                    portfolio.CostsToday,
                    Positions = portfolio.Real.Positions,
                    portfolio.HasRealAccounts,
                    portfolio.Warnings
                },
                Simulated = new
                {
                    portfolio.Simulated.TotalValue,
                    portfolio.Simulated.Cash,
                    portfolio.Simulated.InventoryValue,
                    portfolio.Simulated.UnrealizedPnL,
                    portfolio.Simulated.GrossExposure,
                    portfolio.Simulated.Positions,
                    RealizedPnLToday = portfolio.SimulatedRealizedPnLToday
                },
                Health = new { health.TradingPermitted, health.Summary, health.Blockers },
                Exceptions = new
                {
                    AwaitingApproval = awaiting.Count,
                    UnknownOrders = unknown.Count,
                    MaterialBreaks = breaks.Count(b => b.Material),
                    CriticalAlerts = alerts.Count(a => a.Severity == AlertSeverity.Critical),
                    UnacknowledgedCritical = alerts.Count(a => a.NeedsAcknowledgement)
                },
                Alerts = alerts.Take(20).Select(AlertDto),
                Venues = Firm.Venues.All.Select(v => new
                {
                    Venue = v.Venue.ToString(),
                    Environment = v.Environment.ToString(),
                    v.IsConfigured,
                    v.Capabilities.DisplayName,
                    Exposure = v.Capabilities.Exposure.ToString(),
                    OrderPathHealthy = SafeOrderPath(v)
                }),
                Strategies = new
                {
                    Total = parent.StrategyRegistry.All.Count,
                    Running = deployments.Count(d => d.Status == DeploymentStatus.Running),
                    Deployments = deployments.Count
                }
            }, JsonSettings);

            string BuildBody(int days) => FirmOverviewSnapshots.AddField(shared, "Trend",
                JsonConvert.SerializeObject(BuildValueTrendFromOrdered(history,
                    FirstHistoryPointAtOrAfter(history, asOf.AddDays(-days)), days, asOf), JsonSettings));

            var bodies = new string?[366];
            bodies[FirmOverviewSnapshots.DefaultTrendDays] = BuildBody(FirmOverviewSnapshots.DefaultTrendDays);
            return new FirmOverviewSnapshots(asOf, bodies, BuildBody);
        }

        /// <summary>
        /// The history with the points newer than its last one added and those before
        /// <paramref name="oldest"/> dropped. The same array comes back when nothing is new, which is
        /// most refreshes: points are recorded minutes apart.
        /// </summary>
        internal static FirmValueTrendPoint[] AppendHistory(FirmValueTrendPoint[] history,
            List<FirmValuePoint> read, DateTime oldest)
        {
            DateTime last = history.Length > 0 ? history[^1].Ts : DateTime.MinValue;
            var added = read
                .Where(p => p.Ts > last)
                .Select(p => new FirmValueTrendPoint { Ts = p.Ts, Value = p.TotalValue })
                .OrderBy(p => p.Ts)
                .ToArray();
            if (added.Length == 0) return history;
            int start = FirstHistoryPointAtOrAfter(history, oldest);
            return history.Skip(start).Concat(added).ToArray();
        }

        private static int FirstHistoryPointAtOrAfter(IReadOnlyList<FirmValueTrendPoint> points, DateTime from)
        {
            int low = 0, high = points.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (points[middle].Ts < from) low = middle + 1;
                else high = middle;
            }
            return low;
        }
    }

    /// <summary>
    /// One valuation of the firm, read by both the overview and the risk worker. Each used to value
    /// the firm for itself on the same cadence, so every private account call was made twice.
    /// </summary>
    internal sealed class SharedPortfolioView
    {
        // Shorter than either worker's delay, so no worker ever sees its own last view again. Counted
        // from the end of the build: slow venues can make one take longer than this by itself, and the
        // caller that waited for it must still get it.
        private static readonly TimeSpan ReuseFor = TimeSpan.FromSeconds(10);
        private readonly TimeProvider clock;
        private readonly SemaphoreSlim gate = new(1, 1);
        private FirmPortfolioView? current;
        private long builtAt;
        private long notBeforeTicks;

        public SharedPortfolioView(TimeProvider? clock = null) => this.clock = clock ?? TimeProvider.System;

        /// <summary>The next caller gets a valuation that started after this moment.</summary>
        public void Invalidate() => Interlocked.Exchange(ref notBeforeTicks, DateTime.UtcNow.Ticks);

        public async Task<FirmPortfolioView> GetAsync(Func<CancellationToken, Task<FirmPortfolioView>> build,
            CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (current is { } view && view.AsOfUtc.Ticks > Interlocked.Read(ref notBeforeTicks)
                    && clock.GetElapsedTime(builtAt) <= ReuseFor)
                    return view;
                current = await build(cancellationToken);
                builtAt = clock.GetTimestamp();
                return current;
            }
            finally { gate.Release(); }
        }
    }

    internal sealed class FirmOverviewSnapshots
    {
        public const int DefaultTrendDays = 30;
        private readonly string?[] bodies;
        private readonly Func<int, string>? buildBody;
        public DateTime AsOfUtc { get; }

        /// <param name="buildBody">Makes the body of a window that <paramref name="bodies"/> leaves
        /// empty, from data already in memory. Without it such a window is not available.</param>
        public FirmOverviewSnapshots(DateTime asOfUtc, string?[] bodies, Func<int, string>? buildBody = null)
        {
            if (bodies.Length != 366) throw new ArgumentException("Expected trend windows 1 through 365.", nameof(bodies));
            AsOfUtc = asOfUtc;
            this.bodies = (string?[])bodies.Clone();
            this.buildBody = buildBody;
        }

        /// <summary>Append one field to a serialized, non-empty JSON object.</summary>
        public static string AddField(string jsonObject, string name, string valueJson)
            => string.Concat(jsonObject.AsSpan(0, jsonObject.Length - 1), $",\"{name}\":", valueJson, "}");

        public string? GetBody(int trendDays, DateTime nowUtc, TimeSpan maxAge)
        {
            if (trendDays is < 1 or > 365 || nowUtc - AsOfUtc > maxAge || AsOfUtc > nowUtc.AddMinutes(1)) return null;
            string? body = Volatile.Read(ref bodies[trendDays]);
            if (body == null && buildBody != null)
                Volatile.Write(ref bodies[trendDays], body = buildBody(trendDays));
            return body;
        }

        public static FirmOverviewSnapshots? LoadDefault(string path, DateTime nowUtc, TimeSpan maxAge)
        {
            if (!File.Exists(path)) return null;
            string body = File.ReadAllText(path);
            JObject parsed = JObject.Parse(body);
            DateTime? asOf = parsed.Value<DateTime?>("AsOfUtc");
            // Controls are added live to every response. A file that holds its own was written before
            // that, and its last-known state must not be served beside the current one.
            if (asOf == null || parsed["Portfolio"] == null || parsed["Controls"] != null
                || parsed["Trend"]?.Value<int?>("WindowDays") != DefaultTrendDays)
                return null;
            var bodies = new string?[366];
            bodies[DefaultTrendDays] = body;
            var snapshot = new FirmOverviewSnapshots(asOf.Value.ToUniversalTime(), bodies);
            return snapshot.GetBody(DefaultTrendDays, nowUtc, maxAge) == null ? null : snapshot;
        }

        public async Task SaveDefaultAsync(string path, CancellationToken cancellationToken)
        {
            string body = bodies[DefaultTrendDays] ?? throw new InvalidOperationException("Default overview missing.");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, body, cancellationToken);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
    }
}
