using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Strategy;
using System.Collections.Concurrent;
using System.Reflection;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>Which session runs a strategy, decided by what it declares it trades.</summary>
    public enum SessionKind
    {
        /// <summary>One symbol: <see cref="PaperSession"/> / <see cref="LiveSession"/> (OnCandleClose).</summary>
        Single,
        /// <summary>A fixed list of symbols: <see cref="MultiAssetSession"/> over exactly that list (OnUniverseBar).</summary>
        Basket,
        /// <summary>A dynamic top-N universe: <see cref="MultiAssetSession"/> resolving it (OnUniverseBar).</summary>
        Universe,
    }

    public sealed class SessionManager
    {
        // In-memory live/armed state that deployment routes read alongside the tracked
        // repos. Bumped on every create/arm/pause/resume/kill so a cached deployment
        // list can never serve a stale Armed flag or active-set.
        private const string CacheKey = "omnitrader:sessions";

        private readonly MarketDataRouter marketData;
        private readonly StrategyRegistry registry;
        private readonly DeploymentRepository deploymentRepo;
        private readonly OrderRepository orderRepo;
        private readonly FillRepository fillRepo;
        private readonly EquityRepository equityRepo;
        private readonly Func<IOrderRouter?> krakenFactory;
        private readonly Action<string> log;
        private readonly Action<string, Exception?> err;
        private readonly PaperBookStore? books;
        private readonly LiveBookStore? liveBooks;

        private readonly ConcurrentDictionary<string, PaperSession> paperSessions = new();
        private readonly ConcurrentDictionary<string, LiveSession> liveSessions = new();
        private readonly ConcurrentDictionary<string, MultiAssetSession> multiSessions = new();
        private readonly MarketData.BinanceUniverseProvider universeProvider = new();

        // Live deployments brought back after a restart with coins or open orders but no readable live book
        // (last run before books were saved, or a damaged one). The recovered session cannot see what it
        // holds, so once armed its strategy would buy again on top of it. Arming them is refused (the reason
        // is kept here) until the holding is dealt with on Kraken and the deployment is stopped and created again.
        private readonly ConcurrentDictionary<string, string> recoveryHolds = new();

        // Why the last attempt to arm was refused because the book and Kraken disagree; asked again each time.
        private readonly ConcurrentDictionary<string, string> disagreements = new();

        // Arming, pausing and stopping one live deployment take turns. A pause or stop disarms before it waits for
        // its turn, and an arm that began before that disarm does not go through.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> turns = new();

        private async Task<IDisposable> TurnAsync(string id, CancellationToken ct)
        {
            var turn = turns.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
            await turn.WaitAsync(ct);
            return new Turn(turn);
        }

        private sealed class Turn(SemaphoreSlim held) : IDisposable
        {
            public void Dispose() => held.Release();
        }

        /// <summary>Prices for the holdings check of a recovery; null uses the market data router (tests replace it).</summary>
        internal Func<string, CancellationToken, Task<decimal>>? HoldingPriceSource { get; set; }

        public SessionManager(
            MarketDataRouter marketData,
            StrategyRegistry registry,
            DeploymentRepository deploymentRepo,
            OrderRepository orderRepo,
            FillRepository fillRepo,
            EquityRepository equityRepo,
            Func<IOrderRouter?> krakenFactory,
            Action<string> log,
            Action<string, Exception?> err,
            PaperBookStore? books = null,
            LiveBookStore? liveBooks = null)
        {
            this.marketData = marketData;
            this.registry = registry;
            this.deploymentRepo = deploymentRepo;
            this.orderRepo = orderRepo;
            this.fillRepo = fillRepo;
            this.equityRepo = equityRepo;
            this.krakenFactory = krakenFactory;
            this.log = log;
            this.err = err;
            this.books = books;
            this.liveBooks = liveBooks;
        }

        public PaperBookStore? Books => books;

        public IReadOnlyCollection<string> ActiveDeploymentIds
        {
            get
            {
                CacheDeps.NoteRead(CacheKey);
                return paperSessions.Keys.Concat(liveSessions.Keys).Concat(multiSessions.Keys).ToList();
            }
        }

        /// <summary>
        /// The session a declaration needs. The backtester already ran any strategy declaring more than one
        /// fixed symbol on the portfolio engine (BacktestJobQueue.RunPreparedAsync); deployments only looked
        /// at <see cref="StrategySymbols.IsUniverse"/>, so a fixed basket was given a single-symbol session
        /// whose OnCandleClose a basket strategy never implements, and it could not place a single order.
        /// </summary>
        public static SessionKind KindOf(StrategySymbols declaration)
            => declaration.IsUniverse ? SessionKind.Universe
             : (declaration.Fixed?.Count ?? 1) > 1 ? SessionKind.Basket
             : SessionKind.Single;

        public static string ShapeName(SessionKind kind) => kind switch
        {
            SessionKind.Basket => "basket",
            SessionKind.Universe => "universe",
            _ => "single",
        };

        /// <summary>
        /// Counts what follows as this strategy's work. A session's loop calls it first: it runs for weeks, and would
        /// otherwise stay the work of the request that started it.
        /// </summary>
        internal static void NameWork(DeploymentConfig config, TradingStrategy strategy)
        {
            string name = config.Origin?.StrategyName
                ?? strategy.GetType().GetCustomAttribute<TradingStrategyAttribute>()?.Name
                ?? $"for {config.Symbol}";
            WorkMeter.Enter(WorkMeter.TagFor(nameof(OmniTrader), $"Strategy {name}"));
        }

        private static DeploymentConfig WithSymbol(DeploymentConfig c, string symbol) => new()
        {
            StrategyClass = c.StrategyClass,
            Symbol = symbol,
            Interval = c.Interval,
            Mode = c.Mode,
            InitialQuoteBalance = c.InitialQuoteBalance,
            InitialBaseBalance = c.InitialBaseBalance,
            FeeFraction = c.FeeFraction,
            SlippageFraction = c.SlippageFraction,
            Margin = c.Margin,
            Caps = c.Caps,
            Parameters = c.Parameters,
            Execution = c.Execution,
            HistoryBars = c.HistoryBars,
            Origin = c.Origin,
        };

        public bool TryGetPaper(string id, out PaperSession? session)
        {
            bool ok = paperSessions.TryGetValue(id, out var s);
            session = s;
            return ok;
        }

        public bool TryGetMulti(string id, out MultiAssetSession? session)
        {
            bool ok = multiSessions.TryGetValue(id, out var s);
            session = s;
            return ok;
        }

        public bool TryGetLive(string id, out LiveSession? session)
        {
            bool ok = liveSessions.TryGetValue(id, out var s);
            session = s;
            return ok;
        }

        /// <summary>What the running session for a deployment reports; null when none runs in this process.</summary>
        public SessionPulse? PulseOf(string id)
        {
            if (paperSessions.TryGetValue(id, out var p)) return p.Pulse();
            if (multiSessions.TryGetValue(id, out var m)) return m.Pulse();
            if (liveSessions.TryGetValue(id, out var l)) return l.Pulse();
            return null;
        }

        public async Task<string> CreateDeploymentAsync(DeploymentConfig config, CancellationToken ct = default)
        {
            var descriptor = registry.Resolve(config.StrategyClass)
                ?? throw new InvalidOperationException($"Unknown strategy {config.StrategyClass}");

            var strategy = registry.CreateInstance(descriptor.ClassName);
            // Apply params (form's symbol is a fallback for the declared TradeSymbol), then key the
            // deployment off the symbol(s) the strategy declares.
            var pars = new Dictionary<string, object?>(config.Parameters ?? new(), StringComparer.OrdinalIgnoreCase);
            if (!pars.ContainsKey("TradeSymbol") && !string.IsNullOrWhiteSpace(config.Symbol))
                pars["TradeSymbol"] = config.Symbol;
            Strategy.Params.StrategyParams.Apply(strategy, pars);
            var declaration = strategy.DeclareSymbols();
            var kind = KindOf(declaration);
            if (kind == SessionKind.Single && !string.IsNullOrWhiteSpace(declaration.Primary) && declaration.Primary != config.Symbol)
                config = WithSymbol(config, declaration.Primary);
            else if (kind == SessionKind.Universe)
                config = WithSymbol(config, declaration.Universe!.RegimeSymbol);
            else if (kind == SessionKind.Basket && declaration.Primary != config.Symbol)
                config = WithSymbol(config, declaration.Primary);
            string id = Guid.NewGuid().ToString("N");

            // Live deployments start paused; user must call ArmLive to activate.
            var status = config.Mode == SessionMode.Live ? DeploymentStatus.Paused : DeploymentStatus.Running;

            decimal initialEquity = config.InitialQuoteBalance;
            var row = new DeploymentRow
            {
                Id = id,
                StrategyClass = descriptor.ClassName,
                Config = config,
                Mode = config.Mode,
                Status = status,
                CreatedUtc = DateTime.UtcNow,
                EquityInitial = initialEquity,
                EquityCurrent = initialEquity
            };
            await deploymentRepo.InsertAsync(row, ct);

            if (kind != SessionKind.Single)
            {
                IOrderRouter? exchange = config.Mode == SessionMode.Live
                    ? krakenFactory() ?? throw new InvalidOperationException("Kraken credentials not configured")
                    : null;
                var session = new MultiAssetSession(id, config, strategy, config.Mode, marketData, universeProvider,
                    exchange, orderRepo, fillRepo, equityRepo, deploymentRepo, log, err,
                    basket: kind == SessionKind.Basket ? declaration.Fixed : null, books: books, liveBooks: liveBooks);
                if (multiSessions.TryAdd(id, session))
                    await session.StartAsync(ct);
            }
            else if (config.Mode == SessionMode.Paper)
            {
                var session = new PaperSession(id, config, strategy, marketData,
                    orderRepo, fillRepo, equityRepo, deploymentRepo, log, err, books: books);
                if (paperSessions.TryAdd(id, session))
                    await session.StartAsync(ct);
            }
            else
            {
                var exchange = krakenFactory()
                    ?? throw new InvalidOperationException("Kraken credentials not configured");
                var session = new LiveSession(id, config, strategy, marketData, exchange,
                    orderRepo, fillRepo, equityRepo, deploymentRepo, log, err, books: liveBooks);
                if (liveSessions.TryAdd(id, session))
                    await session.StartAsync(ct);
            }

            CacheDeps.Bump(CacheKey);
            return id;
        }

        /// <summary>Why a live deployment may not be armed; null when nothing holds it.</summary>
        public string? RecoveryHoldOf(string id)
            => recoveryHolds.TryGetValue(id, out var reason) || disagreements.TryGetValue(id, out reason) ? reason : null;

        /// <summary>The running live session of a deployment, single- or multi-asset.</summary>
        internal ILiveSession? LiveOf(string id)
            => liveSessions.TryGetValue(id, out var live) ? live
             : multiSessions.TryGetValue(id, out var multi) && multi.Mode == SessionMode.Live ? multi : null;

        /// <summary>False until the deployments from before the restart have their sessions back, so what they hold
        /// is not known yet.</summary>
        public bool Recovered { get; private set; }

        /// <summary>The books of every live session that trades without leverage.</summary>
        internal IReadOnlyList<LiveBook> SpotBooks()
            => liveSessions.Values.Cast<ILiveSession>().Concat(multiSessions.Values.Where(m => m.Mode == SessionMode.Live))
                .Where(s => s.Leverage <= 1m).Select(s => s.CaptureBook()).ToList();

        public async Task<bool> ArmLiveAsync(string id, CancellationToken ct = default)
        {
            if (recoveryHolds.TryGetValue(id, out var hold))
            {
                err($"Refused to arm live deployment {id}: {hold}", null);
                return false;
            }
            if (LiveOf(id) is not { } session) return false;
            int disarms = session.Disarms;
            if (await CheckAgainstVenueAsync(id, session, ct) is { } reason)
            {
                err($"Refused to arm live deployment {id}: {reason}", null);
                return false;
            }
            using var turn = await TurnAsync(id, ct);
            if (!ReferenceEquals(LiveOf(id), session)) return false;   // stopped or deleted meanwhile
            // A pause already under way when this began may have sent its closing order since the check.
            if (session.Disarms == disarms && !session.StillClosing)
            {
                session.MarkVerified();
                // The row first: whatever disarms it from here on writes its own status after this one.
                await deploymentRepo.SetArmedLiveAsync(id, DateTime.UtcNow, ct);
                bool armed = session.ArmUnlessDisarmedSince(disarms);
                if (!armed) await deploymentRepo.SetPausedAsync(id, DateTime.UtcNow, CancellationToken.None);
                CacheDeps.Bump(CacheKey);
                if (armed) return true;
            }
            disagreements[id] = "It was paused or stopped while Kraken was being checked, so it was not armed.";
            err($"Live deployment {id} was not armed: it was paused or stopped meanwhile", null);
            return false;
        }

        /// <summary>
        /// Book what Kraken did in the meantime, then compare what the live deployments hold with what the
        /// account has. Returns why they disagree (kept for <see cref="RecoveryHoldOf"/>), or null. A deployment
        /// that holds nothing and follows no order is not asked about.
        /// </summary>
        private async Task<string?> CheckAgainstVenueAsync(string id, ILiveSession session, CancellationToken ct)
        {
            string? reason = await VenueDisagreementAsync(session, ct);
            if (reason == null) disagreements.TryRemove(id, out _);
            else disagreements[id] = reason;
            return reason;
        }

        private async Task<string?> VenueDisagreementAsync(ILiveSession session, CancellationToken ct)
        {
            if (session.HasOpenOrders) await session.ReconcileFillsAsync(ct);
            for (int i = 0; i < 2 && session.UnknownOrders > 0; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                await session.ReconcileFillsAsync(ct);
            }
            if (session.UnknownOrders > 0)
                return $"The outcome of {session.UnknownOrders} order(s) sent to Kraken is still unknown. They are being looked up; try again in a couple of minutes.";

            if (session.StillClosing) return "The order closing its position is still working on Kraken. Try again in a moment.";
            var held = session.Holdings;
            if (held.Count == 0) return null;
            if (krakenFactory() is not { } exchange || LiveOrderDesk.HoldingsFor(exchange) is not { } venue) return null;
            bool margin = session.Leverage > 1m;
            Func<string, decimal> atVenue;
            try { atVenue = await venue.ReadHoldingsAsync(margin, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return $"What the Kraken account holds could not be read ({ex.Message}), so this deployment's position could not be checked. Try again."; }

            // The account is shared: every live deployment's holding of a coin has to be in it.
            static string Asset(string symbol) => Instruments.InstrumentMaster.SplitEnginePair(symbol).BaseAsset is { Length: > 0 } a ? a : symbol.ToUpperInvariant();
            var all = liveSessions.Values.Cast<ILiveSession>().Concat(multiSessions.Values.Where(m => m.Mode == SessionMode.Live))
                .Where(s => s.Leverage > 1m == margin).Append(session).Distinct().SelectMany(s => s.Holdings).ToList();
            var wrong = new List<string>();
            foreach (var (symbol, qty) in held)
            {
                decimal expected = all.Where(h => Asset(h.Key) == Asset(symbol)).Sum(h => h.Value);
                decimal actual = atVenue(symbol);
                // Holding more than expected is Klives's own coins. 1% allows for fees taken in the coin.
                bool covered = expected == 0m || actual * Math.Sign(expected) >= Math.Abs(expected) * 0.99m;
                if (!covered) wrong.Add($"{actual:0.########} {Asset(symbol)} where the live deployments hold {expected:0.########} ({qty:0.########} of it this one's)");
            }
            return wrong.Count == 0 ? null
                : "Kraken has " + string.Join("; ", wrong) + ". Something was closed outside this deployment. Stop it (it sells what is left of its own and writes off the rest) and create it again.";
        }

        /// <summary>
        /// Close everything a live session holds and wait briefly for the fills. When that cannot be shown done
        /// the deployment is marked errored, its session stays (disarmed) so it can be tried again, and this throws
        /// <see cref="LiveFlattenException"/>. Only a stop needs it flat now (<paramref name="mustBeFlat"/>): after a
        /// pause the session goes on watching a closing order that has not filled yet.
        /// </summary>
        private async Task FlattenOrRecordAsync(string id, ILiveSession live, bool mustBeFlat, CancellationToken ct)
        {
            try
            {
                await live.FlattenAsync(ct);
                if (mustBeFlat && live.Holdings.Count > 0)
                    throw new LiveFlattenException("the closing order was accepted but Kraken has not shown it filled yet ("
                        + string.Join(", ", live.Holdings.Select(h => $"{h.Value:0.########} {h.Key}")) + "); try again in a moment");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                string message = $"The position may still be open on Kraken: {ex.Message}";
                err($"[{id}] disarmed, but not closed. {message}", ex is LiveFlattenException ? null : ex);
                await deploymentRepo.UpdateStatusAsync(id, DeploymentStatus.Errored, message, CancellationToken.None);
                CacheDeps.Bump(CacheKey);
                throw new LiveFlattenException(mustBeFlat
                    ? message + ". Try again, or send keepposition=true to stop it and leave what it holds on Kraken as it is." : message);
            }
        }

        /// <summary>Pause a deployment; a live one is disarmed and its positions closed. Throws
        /// <see cref="LiveFlattenException"/> when they could not be, and it is then marked errored, not paused.
        /// With <paramref name="closePositions"/> false a live one is only disarmed.</summary>
        public async Task<bool> PauseAsync(string id, CancellationToken ct = default, bool closePositions = true)
        {
            if (LiveOf(id) is { } live)
            {
                live.Disarm();
                using var turn = await TurnAsync(id, ct);
                if (!ReferenceEquals(LiveOf(id), live)) return false;   // stopped meanwhile
                if (closePositions) await FlattenOrRecordAsync(id, live, mustBeFlat: false, ct);
                await deploymentRepo.SetPausedAsync(id, DateTime.UtcNow, ct);
                CacheDeps.Bump(CacheKey);
                return true;
            }
            if (multiSessions.TryRemove(id, out var multi))
            {
                await multi.StopAsync();
                await deploymentRepo.SetPausedAsync(id, DateTime.UtcNow, ct);
                CacheDeps.Bump(CacheKey);
                return true;
            }
            if (paperSessions.TryRemove(id, out var paper))
            {
                await paper.StopAsync();
                await deploymentRepo.SetPausedAsync(id, DateTime.UtcNow, ct);
                CacheDeps.Bump(CacheKey);
                return true;
            }
            return false;
        }

        public async Task<bool> ResumeAsync(string id, CancellationToken ct = default)
        {
            var row = await deploymentRepo.GetAsync(id, ct);
            if (row == null) return false;
            if (row.Mode != SessionMode.Paper) return false;
            if (paperSessions.ContainsKey(id) || multiSessions.ContainsKey(id)) return true;

            var strategy = registry.CreateInstance(row.StrategyClass);
            Strategy.Params.StrategyParams.Apply(strategy, row.Config.Parameters);
            var declaration = strategy.DeclareSymbols();
            var kind = KindOf(declaration);
            var book = await LoadBookAsync(id, ct);
            if (kind != SessionKind.Single)
            {
                var session = new MultiAssetSession(id, row.Config, strategy, SessionMode.Paper, marketData,
                    universeProvider, null, orderRepo, fillRepo, equityRepo, deploymentRepo, log, err,
                    startingQuote: row.EquityCurrent,
                    basket: kind == SessionKind.Basket ? declaration.Fixed : null, books: books, restore: book);
                if (multiSessions.TryAdd(id, session)) { await session.StartAsync(ct); await deploymentRepo.UpdateStatusAsync(id, DeploymentStatus.Running, ct: ct); }
                CacheDeps.Bump(CacheKey);
                return true;
            }
            var paper = new PaperSession(id, row.Config, strategy, marketData,
                orderRepo, fillRepo, equityRepo, deploymentRepo, log, err,
                startingQuote: row.EquityCurrent, books: books, restore: book);
            if (paperSessions.TryAdd(id, paper))
            {
                await paper.StartAsync(ct);
                await deploymentRepo.UpdateStatusAsync(id, DeploymentStatus.Running, ct: ct);
            }
            CacheDeps.Bump(CacheKey);
            return true;
        }

        /// <summary>
        /// Stop a deployment for good; a live one is disarmed and its positions closed first. Throws
        /// <see cref="LiveFlattenException"/> when they could not be: the session is kept and the deployment marked
        /// errored, so it can be stopped again. With <paramref name="closePositions"/> false it is stopped as it
        /// stands and whatever it holds stays on Kraken.
        /// </summary>
        public async Task<bool> KillAsync(string id, CancellationToken ct = default, bool closePositions = true)
        {
            bool killed = false;
            // What stays behind on Kraken, for the row: a stopped deployment is not watched any more.
            string? note = null, tooSmall = null;
            var toStop = LiveOf(id);
            toStop?.Disarm();
            using var turn = toStop == null ? null : await TurnAsync(id, ct);
            if (LiveOf(id) is { } running)
            {
                if (closePositions) await FlattenOrRecordAsync(id, running, mustBeFlat: true, ct);
                if (recoveryHolds.TryGetValue(id, out var hold)) note = "Stopped without closing what it may have held: " + hold;
                else if (Leftover(running) is { } left) note = "Stopped with this left on Kraken: " + left;
                if (closePositions && running.LeftBehind is { } rest) tooSmall = $"Stopped with {rest} left on Kraken: below its minimum order size, so it could not be closed.";
                if (liveSessions.TryRemove(id, out var live)) { await live.DisposeAsync(); killed = true; }
            }
            else if (await SavedLeftoverAsync(id, ct) is { } saved) note = "Stopped with no session to close it, so this is left on Kraken: " + saved;
            recoveryHolds.TryRemove(id, out _);
            disagreements.TryRemove(id, out _);
            if (note != null)
            {
                err($"[{id}] {note}", null);
                await LiveOrderGate.AlertAsync("Live deployment stopped without closing", $"{id}: {note}", $"stopped-holding:{id}");
            }
            if (multiSessions.TryRemove(id, out var multi))
            {
                multi.Disarm();
                await multi.DisposeAsync();
                killed = true;
            }
            if (paperSessions.TryRemove(id, out var paper))
            {
                await paper.StopAsync();
                await paper.DisposeAsync();
                killed = true;
            }
            if (!killed)
            {
                // A paused paper deployment, or one that errored or failed to recover, has no session in
                // memory. Stopping it used to answer 404 "Action failed", so it could only be resumed or
                // deleted. Stopping is a status change on the row.
                var row = await deploymentRepo.GetAsync(id, ct);
                if (row == null) return false;
                if (row.Status == DeploymentStatus.Stopped) return true;
            }
            await deploymentRepo.UpdateStatusAsync(id, DeploymentStatus.Stopped, note ?? tooSmall, ct);
            CacheDeps.Bump(CacheKey);
            return true;
        }

        private static string? Leftover(ILiveSession live)
        {
            var parts = live.Holdings.Select(h => $"{h.Value:0.########} {h.Key} held").ToList();
            if (live.HasOpenOrders) parts.Add("orders still working");
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }

        // A live deployment with no session in this process (Kraken not configured, or it failed to recover)
        // cannot close anything; its saved book says what it leaves behind.
        private async Task<string?> SavedLeftoverAsync(string id, CancellationToken ct)
        {
            if (liveBooks == null) return null;
            if (await deploymentRepo.GetAsync(id, ct) is not { Mode: SessionMode.Live, Status: not DeploymentStatus.Stopped }) return null;
            try { return await liveBooks.GetAsync(id, ct) is { HasExposure: true } book ? book.Describe() : null; }
            catch (Exception ex) when (!ct.IsCancellationRequested) { return "unknown: " + ex.Message; }
        }

        /// <summary>Stop and remove. Throws like <see cref="KillAsync"/>, and then nothing is removed.</summary>
        public async Task<bool> DeleteAsync(string id, CancellationToken ct = default, bool closePositions = true)
        {
            await KillAsync(id, ct, closePositions);
            await deploymentRepo.DeleteAsync(id, ct);
            if (books != null) { try { await books.DeleteAsync(id, ct); } catch { } }
            if (liveBooks != null) { try { await liveBooks.DeleteAsync(id, ct); } catch { } }
            return true;
        }

        private async Task<PaperBook?> LoadBookAsync(string id, CancellationToken ct)
        {
            if (books == null) return null;
            try { return await books.GetAsync(id, ct); }
            catch (Exception ex) { err($"Paper book for {id} could not be read; continuing from its equity alone", ex); return null; }
        }

        public async Task RecoverAsync(CancellationToken ct = default)
        {
            try { await RecoverSessionsAsync(ct); }
            finally { Recovered = true; }
            await CheckRecoveredAsync(ct);
        }

        private async Task RecoverSessionsAsync(CancellationToken ct)
        {
            var runnable = await deploymentRepo.ListRunnableAsync(ct);
            // A live one that errored (a flatten that failed, a loop that crashed) with something still open needs
            // its session back, or nothing can close it.
            foreach (var row in await deploymentRepo.ListAllAsync(ct))
                if (row is { Mode: SessionMode.Live, Status: DeploymentStatus.Errored } && await SavedLeftoverAsync(row.Id, ct) != null) runnable.Add(row);
            foreach (var row in runnable)
            {
                try
                {
                    var strategy = registry.CreateInstance(row.StrategyClass);
                    Strategy.Params.StrategyParams.Apply(strategy, row.Config.Parameters);
                    var declaration = strategy.DeclareSymbols();
                    var kind = KindOf(declaration);
                    var basket = kind == SessionKind.Basket ? declaration.Fixed : null;

                    if (row.Mode == SessionMode.Paper && row.Status == DeploymentStatus.Running)
                    {
                        // The saved book carries positions across the restart; without one (older rows) the
                        // deployment restarts from its equity as cash, as before.
                        var book = await LoadBookAsync(row.Id, ct);
                        if (kind != SessionKind.Single)
                        {
                            var session = new MultiAssetSession(row.Id, row.Config, strategy, SessionMode.Paper, marketData,
                                universeProvider, null, orderRepo, fillRepo, equityRepo, deploymentRepo, log, err,
                                startingQuote: row.EquityCurrent, basket: basket, books: books, restore: book);
                            if (multiSessions.TryAdd(row.Id, session)) await session.StartAsync(ct);
                        }
                        else
                        {
                            var session = new PaperSession(row.Id, row.Config, strategy, marketData,
                                orderRepo, fillRepo, equityRepo, deploymentRepo, log, err,
                                startingQuote: row.EquityCurrent, books: books, restore: book);
                            if (paperSessions.TryAdd(row.Id, session))
                                await session.StartAsync(ct);
                        }
                    }
                    else if (row.Mode == SessionMode.Live)
                    {
                        // Always recover live deployments as paused — user must re-arm.
                        var exchange = krakenFactory();
                        if (exchange == null)
                        {
                            err($"Cannot recover live deployment {row.Id} — Kraken not configured", null);
                            continue;
                        }
                        await RecoverLiveAsync(row, strategy, kind, basket, exchange, ct);
                    }
                }
                catch (Exception ex)
                {
                    err($"Failed to recover deployment {row.Id}", ex);
                    try { await deploymentRepo.UpdateStatusAsync(row.Id, DeploymentStatus.Errored, ex.Message, ct); } catch { }
                }
            }
            CacheDeps.Bump(CacheKey);
        }

        // Once all are back: a stop that filled while the process was down is booked, and a book Kraken bears
        // out has its exits looked after again. One that cannot be checked now is tried again on its next bar.
        private async Task CheckRecoveredAsync(CancellationToken ct)
        {
            using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            checkCts.CancelAfter(TimeSpan.FromMinutes(1));
            foreach (string id in liveSessions.Keys.Concat(multiSessions.Keys).ToList())
            {
                if (LiveOf(id) is not { Unverified: true } session) continue;
                try
                {
                    if (await CheckAgainstVenueAsync(id, session, checkCts.Token) is not { } reason) { session.MarkVerified(); continue; }
                    err($"Live deployment {id} recovered, but its book does not match Kraken: {reason}", null);
                    await LiveOrderGate.AlertAsync("Recovered live deployment needs a look", $"{id}: {reason}", $"recovery-mismatch:{id}");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { err($"Live deployment {id} could not be checked against Kraken yet", ex); }
            }
        }

        /// <summary>Bring one live deployment back, disarmed, with the position and orders its saved book has.</summary>
        private async Task RecoverLiveAsync(DeploymentRow row, TradingStrategy strategy, SessionKind kind,
            IReadOnlyList<string>? basket, IOrderRouter exchange, CancellationToken ct)
        {
            LiveBook? saved = null;
            string? hold = null;
            try { if (liveBooks != null) saved = await liveBooks.GetAsync(row.Id, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                hold = $"Its saved book could not be read ({ex.Message}), so what it holds is not known. "
                    + "Check Kraken, then stop this deployment and create it again.";
            }

            // Cash and coins as of the last bar it booked, where it used to restart with its whole equity as cash.
            var last = kind == SessionKind.Single ? await equityRepo.GetLatestAsync(row.Id, ct) : null;
            if (saved == null && hold == null)
            {
                string? holding = kind == SessionKind.Single ? await SingleAssetHoldingAsync(row, last, ct) : await MultiAssetHoldingAsync(row.Id, ct);
                if (holding != null)
                    hold = $"{holding} from before the restart, which the recovered session cannot see. "
                        + "Settle it on Kraken, then stop this deployment and create it again.";
            }
            // A held session does not save: its empty book must not pass for the real one at the next restart.
            var store = hold == null ? liveBooks : null;

            ILiveSession session = kind == SessionKind.Single
                ? new LiveSession(row.Id, row.Config, strategy, marketData, exchange,
                    orderRepo, fillRepo, equityRepo, deploymentRepo, log, err,
                    startingQuote: last?.QuoteBalance ?? row.EquityCurrent,
                    startingBase: last?.BaseBalance ?? row.Config.InitialBaseBalance, books: store, restore: saved)
                : new MultiAssetSession(row.Id, row.Config, strategy, SessionMode.Live, marketData,
                    universeProvider, exchange, orderRepo, fillRepo, equityRepo, deploymentRepo, log, err,
                    startingQuote: row.EquityCurrent, basket: basket, liveBooks: store, restoreLive: saved);
            if (saved != null)
            {
                int adopted = session.AdoptUnknownRows(await orderRepo.ListByDeploymentAsync(row.Id, int.MaxValue, ct), saved.UpdatedUtc);
                if (adopted > 0) err($"[{row.Id}] {adopted} order(s) were missing from the saved book and are being looked up on Kraken", null);
            }
            session.Verify = token => CheckAgainstVenueAsync(row.Id, session, token);

            // Hold and paused status come before the session is reachable: from then on it can be armed.
            if (!await StillToRecoverAsync(row.Id, ct)) return;
            if (row.Status != DeploymentStatus.Errored) await deploymentRepo.SetPausedAsync(row.Id, DateTime.UtcNow, ct);
            if (hold != null)
            {
                recoveryHolds[row.Id] = hold;
                err($"Live deployment {row.Id} recovered but held from arming: {hold}", null);
            }
            bool added = session is LiveSession single ? liveSessions.TryAdd(row.Id, single) : multiSessions.TryAdd(row.Id, (MultiAssetSession)session);
            if (!added) return;
            await session.StartAsync(ct);
            log($"Recovered live deployment {row.Id} as paused{(saved?.HasExposure == true ? $" with {saved.Describe()}" : "")}; it requires re-arming.");
        }

        /// <summary>
        /// False when a live deployment was stopped or deleted while its holdings were checked (that can take
        /// minutes), or was created during start-up and already has its session.
        /// </summary>
        private async Task<bool> StillToRecoverAsync(string id, CancellationToken ct)
        {
            if (liveSessions.ContainsKey(id) || multiSessions.ContainsKey(id)) return false;
            var now = await deploymentRepo.GetAsync(id, ct);
            return now?.Status is DeploymentStatus.Running or DeploymentStatus.Paused or DeploymentStatus.Errored;
        }

        /// <summary>What a recovered single-symbol live deployment still holds or has working; null when flat.</summary>
        internal async Task<string?> SingleAssetHoldingAsync(DeploymentRow row, EquityPoint? last, CancellationToken ct)
        {
            var parts = new List<string>();
            var open = await orderRepo.ListOpenAsync(row.Id, ct);
            if (open.Count > 0) parts.Add($"{open.Count} order(s) not yet reconciled");
            if (last != null)
            {
                decimal held = last.BaseBalance - row.Config.InitialBaseBalance;
                if (held != 0m && Math.Abs(held * last.MarkPrice) >= DustWorth(row.Config.Symbol))
                    parts.Add($"{held:0.########} {row.Config.Symbol} held");
            }
            return parts.Count == 0 ? null : string.Join(" and ", parts);
        }

        /// <summary>
        /// The net of a recovered multi-asset live deployment's placed orders per symbol (the session's book
        /// is built from them and is not saved); null when every symbol nets to zero or to dust.
        /// <paramref name="priceOf"/> defaults to the latest market price; 0 means unknown.
        /// </summary>
        internal async Task<string?> MultiAssetHoldingAsync(string id, CancellationToken ct,
            Func<string, CancellationToken, Task<decimal>>? priceOf = null)
        {
            priceOf ??= HoldingPriceSource ?? marketData.GetLatestPriceAsync;
            var net = new Dictionary<string, (decimal Net, decimal Gross)>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in await orderRepo.ListByDeploymentAsync(id, int.MaxValue, ct))
            {
                if (o.Status is nameof(OrderStatus.Rejected) or nameof(OrderStatus.Cancelled)) continue;
                decimal signed = o.Side == "buy" ? o.Qty : -o.Qty;
                var cur = net.GetValueOrDefault(o.Symbol);
                net[o.Symbol] = (cur.Net + signed, cur.Gross + Math.Abs(o.Qty));
            }
            var held = new List<string>();
            foreach (var (symbol, (qty, gross)) in net)
            {
                // Quantities are stored as doubles, so buys and the sell of their exact sum need not cancel.
                if (Math.Abs(qty) <= gross * 1e-9m) continue;
                decimal price = 0m;
                using (var priceCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    priceCts.CancelAfter(TimeSpan.FromSeconds(15));
                    try { price = await priceOf(symbol, priceCts.Token); }
                    catch (Exception) when (!ct.IsCancellationRequested) { }   // no price: reported as held
                }
                if (price > 0m && Math.Abs(qty * price) < DustWorth(symbol)) continue;
                held.Add($"{qty:0.########} {symbol}");
            }
            return held.Count == 0 ? null : string.Join(", ", held) + " held";
        }

        /// <summary>
        /// Worth, in the pair's quote currency, below which a holding is dust and not a position: one unit
        /// of a cash quote, about the same in a coin quote (one whole BTC of ETHBTC is no dust).
        /// </summary>
        private static decimal DustWorth(string symbol)
            => new[] { "BTC", "ETH", "BNB" }.Any(q => symbol.EndsWith(q, StringComparison.OrdinalIgnoreCase)) ? 0.00001m : 1m;

        /// <summary>Whether a live deployment (single- or multi-asset) is currently armed for real orders.</summary>
        public bool IsDeploymentArmed(string id)
        {
            CacheDeps.NoteRead(CacheKey);
            if (liveSessions.TryGetValue(id, out var live)) return live.IsArmed;
            if (multiSessions.TryGetValue(id, out var multi)) return multi.Mode == SessionMode.Live && multi.IsArmed;
            return false;
        }

        public async Task ShutdownAsync()
        {
            foreach (var s in paperSessions.Values) try { await s.StopAsync(); } catch { }
            foreach (var s in liveSessions.Values) try { await s.StopAsync(); } catch { }
            foreach (var s in multiSessions.Values) try { await s.StopAsync(); } catch { }
        }
    }
}
