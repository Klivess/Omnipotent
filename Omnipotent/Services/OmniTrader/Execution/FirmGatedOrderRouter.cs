using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniTrader.Execution
{
    /// <summary>
    /// Puts the firm's safe mode and kill switches in front of the strategy engine's live sessions.
    /// Sessions send Kraken orders through their own router and RiskGate, never through the firm's
    /// order service, so without this an engaged kill switch or automatic safe mode stopped every
    /// firm order while armed deployments carried on trading the same account.
    ///
    /// Like every firm control it blocks new exposure only. An order that does no more than reduce what
    /// the deployment holds in that symbol always goes out (a strategy's exit, a stop, an operator's
    /// flatten), or an unrelated block would leave a real position nobody can close. When the firm layer
    /// is not up there are no controls to consult, and the same rule applies: reductions go, anything
    /// that opens or adds is refused rather than sent unguarded. Cancels and fill queries always pass.
    /// The firm's gross and venue exposure limits hold for the part of an order that adds exposure.
    /// An order that turns a position over still sends the part that closes it when the rest is refused by a
    /// limit or by a safe mode that leaves the session armed: refused whole, it would leave the deployment
    /// holding the opposite of its signal, bar after bar.
    /// </summary>
    public sealed class FirmGatedOrderRouter : IOrderRouter
    {
        private readonly IOrderRouter inner;
        private readonly Func<EmergencyControls?> controls;
        private readonly Func<string, Func<string, decimal>?> positionsOf;
        private readonly Action<string>? log;
        private readonly Func<CancellationToken, Task<SessionExposureGuard?>>? exposure;

        // Killing a deployment takes its session off the running list before flattening it, so the
        // position reader found for its earlier orders is kept for that last one.
        private readonly ConcurrentDictionary<string, Func<string, decimal>> knownPositions = new();

        // Live sessions trade the configured Kraken account.
        private static readonly string KrakenAccountId = FirmLedger.AccountFor(VenueId.Kraken, TradingEnvironment.Live);

        /// <param name="controls">The firm's emergency controls, or null while the firm layer is not running.</param>
        /// <param name="positionsOf">For a running deployment, the signed quantity it holds of a symbol;
        /// null when the deployment is not running.</param>
        /// <param name="exposure">The firm's exposure limits, or null when they do not cover sessions.</param>
        public FirmGatedOrderRouter(IOrderRouter inner, Func<EmergencyControls?> controls,
            Func<string, Func<string, decimal>?> positionsOf, Action<string>? log = null,
            Func<CancellationToken, Task<SessionExposureGuard?>>? exposure = null)
        {
            this.exposure = exposure;
            this.inner = inner;
            this.controls = controls;
            this.positionsOf = positionsOf;
            this.log = log;
        }

        /// <summary>The router behind the gate, for lookups that only read.</summary>
        internal IOrderRouter Inner => inner;

        public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
        {
            if (positionsOf(deploymentId) is { } running) knownPositions[deploymentId] = running;

            var close = TakeClosing(deploymentId, request);
            OrderIntent? intent = null;
            try { return intent = await PlaceAsync(deploymentId, request, close.Quantity, ct); }
            finally { Answered(close, intent); }
        }

        /// <param name="closing">How much of the order closes what the deployment holds.</param>
        private async Task<OrderIntent> PlaceAsync(string deploymentId, OrderRequest request, decimal closing, CancellationToken ct)
        {
            string? cut = null;
            if (BlockReason(deploymentId) is { } reason)
            {
                if (!OnlyReduces(request, closing))
                {
                    if (closing <= 0m || !LeavesArmed(deploymentId)) return Refuse(deploymentId, request, "Blocked by firm controls", reason);
                    cut = reason;
                    request = ClosingPart(request, closing);
                }
                // A resting stop or limit goes as it is: one more reason for Kraken to refuse it could leave a
                // position without its stop.
                else if (request.Type == OrderType.Market) request = ClosingPart(request, request.Qty);
            }

            var guard = exposure == null ? null : await exposure(ct);
            SessionExposureGuard.Change? admitted = null;
            if (guard != null)
            {
                string? refusal;
                (admitted, refusal) = await guard.AdmitAsync(request, closing, ct);
                if (refusal != null)
                {
                    if (closing <= 0m) return Refuse(deploymentId, request, "Blocked by firm limits", refusal);
                    cut = refusal;
                    request = ClosingPart(request, closing);
                }
            }

            var sentUtc = DateTime.UtcNow;
            OrderIntent? intent = null;
            try { intent = await inner.PlaceOrderAsync(deploymentId, request, ct); }
            finally { if (admitted != null) guard!.Answered(admitted, intent); }
            // A close whose outcome is unknown has made no room yet.
            if (guard != null && request.Qty <= closing && intent.Status is not (OrderStatus.Rejected or OrderStatus.Cancelled or OrderStatus.Pending))
                await guard.NoteReductionAsync(request, sentUtc, ct);
            if (cut != null)
            {
                string note = $"Only the {closing:0.########} that closes the position was sent, without a stop or target: {cut}";
                log?.Invoke($"[{deploymentId}] {request.Side} {request.Symbol}: {note}");
                intent.Error = intent.Error == null ? note : $"{note}. {intent.Error}";
            }
            return intent;
        }

        // An attached stop or target would rest on the opening side once the close has filled. Reduce-only, because the
        // session's book lags Kraken: where a stop has just filled, a margin order would open a position the other way.
        private static OrderRequest ClosingPart(OrderRequest request, decimal closing) => new()
        {
            IntentId = request.IntentId, Side = request.Side, Type = request.Type, Symbol = request.Symbol, Qty = closing,
            LimitPrice = request.LimitPrice, StopPrice = request.StopPrice, Leverage = request.Leverage, ReduceOnly = true
        };

        private OrderIntent Refuse(string deploymentId, OrderRequest request, string by, string reason)
        {
            log?.Invoke($"[{deploymentId}] {request.Side} {request.Qty} {request.Symbol} refused: {reason}");
            return new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"),
                IntentId = request.IntentId,
                DeploymentId = deploymentId,
                Request = request,
                Status = OrderStatus.Rejected,
                PlacedUtc = DateTime.UtcNow,
                Error = $"{by}: {reason}"
            };
        }

        public async Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default)
        {
            await inner.CancelOrderAsync(intent, ct);
            if (intent.Status != OrderStatus.Cancelled || exposure == null) return;
            // Its room is free again, less what filled before the cancel. If that cannot be read, the next
            // scheduled reading of the account settles it.
            try
            {
                if (await exposure(ct) is { } guard && guard.Counts(intent.ExchangeOrderId)
                    && (await inner.QueryFillsAsync(new[] { intent.ExchangeOrderId! }, ct)).FirstOrDefault(f => f.ExchangeOrderId == intent.ExchangeOrderId) is { } fill)
                    guard.Cancelled(fill.ExchangeOrderId, fill.CumulativeQty);
            }
            catch (Exception ex) { log?.Invoke($"[{intent.DeploymentId}] fills of cancelled order {intent.ExchangeOrderId} could not be read: {ex.Message}"); }
        }

        public async Task<IReadOnlyList<ExchangeFill>> QueryFillsAsync(IEnumerable<string> exchangeOrderIds, CancellationToken ct = default)
        {
            var fills = await inner.QueryFillsAsync(exchangeOrderIds, ct);
            NoteFinished(fills);
            return fills;
        }

        /// <summary>Why this deployment may not open or add exposure now, or null when it may.</summary>
        public string? BlockReason(string deploymentId)
        {
            var emergency = controls();
            if (emergency == null) return "the firm layer is not running, so safe mode and kill switches cannot be checked";
            return emergency.IsSessionBlocked(VenueId.Kraken, KrakenAccountId, deploymentId, out var reason)
                ? reason ?? "an emergency control is engaged"
                : null;
        }

        /// <summary>Whether what blocks a deployment is only a safe mode a check tripped, under which its exits go on.</summary>
        private bool LeavesArmed(string deploymentId)
            => controls() is { } emergency && !emergency.IsStoppedByHand(VenueId.Kraken, KrakenAccountId, deploymentId, out _);

        /// <summary>Opposite side to what is held and no larger than it. An attached close leg rules it
        /// out: once an exit fills, its close is an order on the opening side.</summary>
        private static bool OnlyReduces(OrderRequest request, decimal closing)
            => request.Qty > 0m && request.Qty <= closing && !request.StopLossPrice.HasValue && !request.TakeProfitPrice.HasValue;

        // ── what is left to close ─────────────────────────────────────────────────
        // A session's position moves only when it books fills, which is after its strategy has finished. Until
        // then a close already sent speaks for its part of the position, or an entry sent right behind it on the
        // same side would pass for a second close.

        /// <summary>How long after its fills were reported a close may take to reach the session's book.</summary>
        private static readonly TimeSpan BookingTime = TimeSpan.FromMinutes(1);
        /// <summary>How long a close with no answer holds. The session looks it up by its client id, under an
        /// exchange id this router never hears of, and sends no other market order on that side meanwhile. Once it
        /// finds the close was never placed it says so (<see cref="NeverPlaced"/>).</summary>
        private static readonly TimeSpan UnansweredTime = TimeSpan.FromMinutes(3);

        private sealed class SentClose
        {
            public required string IntentId { get; init; }
            public required OrderSide Side { get; init; }
            /// <summary>How much of the order closes.</summary>
            public required decimal Quantity { get; init; }
            /// <summary>How much of that the session's position does not show yet.</summary>
            public decimal Unbooked { get; set; }
            public DateTime SentUtc { get; } = DateTime.UtcNow;
            public string? ExchangeOrderId { get; set; }
            public DateTime? FinishedUtc { get; set; }
        }

        private sealed class Closes
        {
            public decimal Position;
            public readonly List<SentClose> Sent = new();
        }

        private readonly Dictionary<string, Closes> closes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The part of an order that closes what the deployment holds, less the market closes already sent and not
        /// booked yet; none of it when the position cannot be read. A market order speaks for its part from here
        /// on, and <see cref="Answered"/> gives it back when the order did not go out.
        /// </summary>
        private SentClose TakeClosing(string deploymentId, OrderRequest request)
        {
            decimal closing = 0m;
            if (request.Qty > 0m && knownPositions.TryGetValue(deploymentId, out var held))
            {
                try
                {
                    lock (closes)
                    {
                        string key = $"{deploymentId}|{request.Symbol}";
                        if (!closes.TryGetValue(key, out var state)) closes[key] = state = new Closes();
                        BookMoves(state, held(request.Symbol));
                        decimal closable = Math.Max(0m, request.Side == OrderSide.Sell ? state.Position : -state.Position)
                            - state.Sent.Where(s => s.Side == request.Side).Sum(s => s.Unbooked);
                        closing = Math.Min(request.Qty, Math.Max(0m, closable));
                        var close = new SentClose { IntentId = request.IntentId, Side = request.Side, Quantity = closing, Unbooked = closing };
                        if (closing > 0m && request.Type == OrderType.Market) state.Sent.Add(close);
                        return close;
                    }
                }
                catch (Exception ex) { log?.Invoke($"[{deploymentId}] position in {request.Symbol} could not be read: {ex.Message}"); }
            }
            return new SentClose { IntentId = request.IntentId, Side = request.Side, Quantity = closing };
        }

        // Take what the position moved by since the last look off the closes on that side, oldest first, and drop
        // those that have nothing left to book. Call under the lock.
        private static void BookMoves(Closes state, decimal position)
        {
            decimal moved = position - state.Position;
            state.Position = position;
            foreach (var close in state.Sent.Where(s => s.Side == (moved > 0m ? OrderSide.Buy : OrderSide.Sell)))
            {
                decimal booked = Math.Min(Math.Abs(moved), close.Unbooked);
                close.Unbooked -= booked;
                moved -= Math.Sign(moved) * booked;
            }
            var now = DateTime.UtcNow;
            state.Sent.RemoveAll(s => s.Unbooked <= 0m
                || (s.FinishedUtc is { } finished ? now - finished > BookingTime
                    : s.ExchangeOrderId == null && now - s.SentUtc > UnansweredTime));
        }

        /// <summary>What became of a close; null when that is unknown.</summary>
        private void Answered(SentClose close, OrderIntent? answer)
        {
            lock (closes)
            {
                if (answer?.Status is OrderStatus.Rejected or OrderStatus.Cancelled) close.Unbooked = 0m;
                else close.ExchangeOrderId = string.IsNullOrEmpty(answer?.ExchangeOrderId) ? null : answer.ExchangeOrderId;
            }
        }

        /// <summary>The session looked an unanswered order up and the venue never got it, so it closes nothing.</summary>
        internal void NeverPlaced(string intentId)
        {
            lock (closes)
                foreach (var close in closes.Values.SelectMany(c => c.Sent).Where(s => s.IntentId == intentId)) close.Unbooked = 0m;
        }

        /// <summary>A close the venue reports as finished can still book what it filled, and no more.</summary>
        private void NoteFinished(IEnumerable<ExchangeFill> fills)
        {
            lock (closes)
                foreach (var fill in fills.Where(f => f.Closed))
                    foreach (var close in closes.Values.SelectMany(c => c.Sent).Where(s => s.ExchangeOrderId == fill.ExchangeOrderId && s.FinishedUtc == null))
                    {
                        decimal booked = close.Quantity - close.Unbooked;
                        close.Unbooked = Math.Max(0m, Math.Min(close.Quantity, fill.CumulativeQty) - booked);
                        close.FinishedUtc = DateTime.UtcNow;
                    }
        }
    }
}
