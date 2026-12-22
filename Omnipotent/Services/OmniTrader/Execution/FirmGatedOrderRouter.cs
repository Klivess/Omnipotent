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

        public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
        {
            if (positionsOf(deploymentId) is { } running) knownPositions[deploymentId] = running;

            if (BlockReason(deploymentId) is { } reason && !OnlyReduces(deploymentId, request))
                return Refuse(deploymentId, request, "Blocked by firm controls", reason);

            var guard = exposure == null ? null : await exposure(ct);
            if (guard == null) return await inner.PlaceOrderAsync(deploymentId, request, ct);

            decimal added = AddedQuantity(deploymentId, request);
            var (admitted, refusal) = await guard.AdmitAsync(request, added, ct);
            if (refusal != null) return Refuse(deploymentId, request, "Blocked by firm limits", refusal);

            var sentUtc = DateTime.UtcNow;
            OrderIntent? intent = null;
            try { intent = await inner.PlaceOrderAsync(deploymentId, request, ct); }
            finally { if (admitted != null) guard.Answered(admitted, intent); }
            // A close whose outcome is unknown has made no room yet.
            if (added == 0m && intent.Status is not (OrderStatus.Rejected or OrderStatus.Cancelled or OrderStatus.Pending))
                await guard.NoteReductionAsync(request, sentUtc, ct);
            return intent;
        }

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

        public Task<IReadOnlyList<ExchangeFill>> QueryFillsAsync(IEnumerable<string> exchangeOrderIds, CancellationToken ct = default)
            => inner.QueryFillsAsync(exchangeOrderIds, ct);

        /// <summary>Why this deployment may not open or add exposure now, or null when it may.</summary>
        public string? BlockReason(string deploymentId)
        {
            var emergency = controls();
            if (emergency == null) return "the firm layer is not running, so safe mode and kill switches cannot be checked";
            return emergency.IsBlocked(VenueId.Kraken, KrakenAccountId, deploymentId, out var reason)
                ? reason ?? "an emergency control is engaged"
                : null;
        }

        /// <summary>Opposite side to what is held and no larger than it. An attached close leg rules it
        /// out: once an exit fills, its close is an order on the opening side.</summary>
        private bool OnlyReduces(string deploymentId, OrderRequest request)
        {
            if (request.Qty <= 0m || request.StopLossPrice.HasValue || request.TakeProfitPrice.HasValue) return false;
            return AddedQuantity(deploymentId, request) == 0m;
        }

        /// <summary>The part of an order that goes beyond closing what the deployment holds; all of it when
        /// that cannot be read.</summary>
        private decimal AddedQuantity(string deploymentId, OrderRequest request)
        {
            if (!knownPositions.TryGetValue(deploymentId, out var held)) return request.Qty;
            decimal position;
            try { position = held(request.Symbol); }
            catch (Exception ex)
            {
                log?.Invoke($"[{deploymentId}] position in {request.Symbol} could not be read: {ex.Message}");
                return request.Qty;
            }
            decimal closable = Math.Max(0m, request.Side == OrderSide.Sell ? position : -position);
            return Math.Max(0m, request.Qty - closable);
        }
    }
}
