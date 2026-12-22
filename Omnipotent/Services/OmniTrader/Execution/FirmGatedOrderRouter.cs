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
    /// </summary>
    public sealed class FirmGatedOrderRouter : IOrderRouter
    {
        private readonly IOrderRouter inner;
        private readonly Func<EmergencyControls?> controls;
        private readonly Func<string, Func<string, decimal>?> positionsOf;
        private readonly Action<string>? log;

        // Killing a deployment takes its session off the running list before flattening it, so the
        // position reader found for its earlier orders is kept for that last one.
        private readonly ConcurrentDictionary<string, Func<string, decimal>> knownPositions = new();

        // Live sessions trade the configured Kraken account.
        private static readonly string KrakenAccountId = FirmLedger.AccountFor(VenueId.Kraken, TradingEnvironment.Live);

        /// <param name="controls">The firm's emergency controls, or null while the firm layer is not running.</param>
        /// <param name="positionsOf">For a running deployment, the signed quantity it holds of a symbol;
        /// null when the deployment is not running.</param>
        public FirmGatedOrderRouter(IOrderRouter inner, Func<EmergencyControls?> controls,
            Func<string, Func<string, decimal>?> positionsOf, Action<string>? log = null)
        {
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

            if (BlockReason(deploymentId) is { } reason && !OnlyReduces(deploymentId, request))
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
                    Error = $"Blocked by firm controls: {reason}"
                };
            }
            return await inner.PlaceOrderAsync(deploymentId, request, ct);
        }

        public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default)
            => inner.CancelOrderAsync(intent, ct);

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
            if (!knownPositions.TryGetValue(deploymentId, out var held)) return false;
            decimal position;
            try { position = held(request.Symbol); }
            catch (Exception ex)
            {
                log?.Invoke($"[{deploymentId}] position in {request.Symbol} could not be read: {ex.Message}");
                return false;
            }
            return request.Side == OrderSide.Sell ? position >= request.Qty : -position >= request.Qty;
        }
    }
}
