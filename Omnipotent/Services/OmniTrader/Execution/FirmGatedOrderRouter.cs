using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Execution
{
    /// <summary>
    /// Puts the firm's safe mode and kill switches in front of the strategy engine's live sessions.
    /// Sessions send Kraken orders through their own router and RiskGate, never through the firm's
    /// order service, so without this an engaged kill switch or automatic safe mode stopped every
    /// firm order while armed deployments carried on trading the same account.
    ///
    /// When the firm layer is not up there are no controls to consult, and new orders are refused
    /// rather than sent unguarded. Operator flattens (pause and kill) still go out: they only ever
    /// reduce exposure. Cancels and fill queries always pass.
    /// </summary>
    public sealed class FirmGatedOrderRouter : IOrderRouter
    {
        private readonly IOrderRouter inner;
        private readonly Func<EmergencyControls?> controls;
        private readonly Action<string>? log;

        // Live sessions trade the configured Kraken account; its firm account id follows FirmContext.
        private static readonly string KrakenAccountId = $"{VenueId.Kraken}-{TradingEnvironment.Live}".ToLowerInvariant();

        /// <param name="controls">The firm's emergency controls, or null while the firm layer is not running.</param>
        public FirmGatedOrderRouter(IOrderRouter inner, Func<EmergencyControls?> controls, Action<string>? log = null)
        {
            this.inner = inner;
            this.controls = controls;
            this.log = log;
        }

        public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
        {
            if (!IsOperatorFlatten(request) && BlockReason(deploymentId) is { } reason)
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

        /// <summary>Why a new order from this deployment may not go out now, or null when it may.</summary>
        public string? BlockReason(string deploymentId)
        {
            var emergency = controls();
            if (emergency == null) return "the firm layer is not running, so safe mode and kill switches cannot be checked";
            return emergency.IsBlocked(VenueId.Kraken, KrakenAccountId, deploymentId, out var reason)
                ? reason ?? "an emergency control is engaged"
                : null;
        }

        // LiveSession.FlattenAsync tags its market close this way; it runs only from pause and kill.
        private static bool IsOperatorFlatten(OrderRequest request)
            => request.Type == OrderType.Market && request.IntentId.StartsWith("flatten-", StringComparison.Ordinal);
    }
}
