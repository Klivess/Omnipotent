using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.OmniTrader.OrderFlow
{
    public sealed class OrderSubmissionResult
    {
        public required FirmOrder? Order { get; init; }
        public required RiskDecision Decision { get; init; }
        public required bool Submitted { get; init; }
        public string? Message { get; init; }
        public bool AwaitingApproval => Order?.State == FirmOrderState.AwaitingApproval;
        public bool Blocked => Order == null || Order.State == FirmOrderState.RiskRejected;
    }

    /// <summary>An order resting at a venue that closes a holding: one of the firm's own, or the close leg the
    /// venue opened for a firm entry's attached stop or target, which has no firm order of its own.</summary>
    public sealed record RestingClose(string Id, string ClientReference, OrderSide Side, OrderType Type, decimal Quantity,
        decimal? LimitPrice, decimal? StopPrice, bool VenueLeg)
    {
        public override string ToString() => $"{Type} {Side} {Quantity:0.########}"
            + ((StopPrice ?? LimitPrice) is { } price ? $" at {price:0.########}" : "") + $" ({ClientReference})";
    }

    /// <summary>
    /// Owns order state, broker submission, confirmation, cancellation and reconciliation. It is the
    /// **only** path to a venue, and it cannot bypass risk: a proposal is evaluated before anything is
    /// persisted as submittable, and submission requires an approved decision id.
    ///
    /// Three invariants hold everything together:
    /// <list type="number">
    /// <item>Every submission carries a stable idempotency key, and the key is UNIQUE in the store, so
    /// the same intent cannot become two broker orders.</item>
    /// <item>A submission whose outcome cannot be proven becomes <see cref="FirmOrderState.Unknown"/>
    /// and is never retried — only reconciliation may move it out.</item>
    /// <item>Every state change is recorded as an audited transition on the order itself.</item>
    /// </list>
    /// </summary>
    public sealed class OrderService
    {
        private readonly VenueRegistry venues;
        private readonly InstrumentMaster instruments;
        private readonly RiskEngine risk;
        private readonly EmergencyControls emergency;
        private readonly FirmOrderRepository orderRepo;
        private readonly RiskDecisionRepository riskRepo;
        private readonly FirmLedger ledger;
        private readonly AlertService alerts;
        private readonly AuditRepository audit;
        private readonly Func<Task<RiskPortfolioState>> portfolioProvider;
        private readonly Action<string>? log;
        // One submission at a time per venue, so a slow venue cannot hold up every other venue's orders.
        private readonly ConcurrentDictionary<VenueId, SemaphoreSlim> submitLocks = new();
        // Risk is measured and the order persisted under this lock, so two proposals cannot each pass a
        // limit that only together they break.
        private readonly SemaphoreSlim proposalLock = new(1, 1);
        // Every read-modify-write of one stored order (approve, reject, cancel, submit, reconcile) runs
        // under its stripe and starts from the stored row, never from a caller's possibly stale copy.
        private readonly SemaphoreSlim[] orderLocks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        // An order's filled state and its ledger entries are written under this lock, and working orders
        // are read under it, so a fill is always seen as one or the other and never as neither.
        private readonly SemaphoreSlim bookingLock = new(1, 1);
        // Orders a submission is carrying right now. A stored RiskApproved or Submitting row that is not
        // here was left behind by a restart or an error. Static, because a service restart can briefly
        // leave two instances over one database.
        private static readonly ConcurrentDictionary<string, bool> inFlight = new();
        /// <summary>How long an acknowledged IG deal counts as pending. IG deals are fill-or-kill, so
        /// after a few reconciliation sweeps its holding is in the book whether or not the order settled.</summary>
        private static readonly TimeSpan IgDealPendingWindow = TimeSpan.FromMinutes(15);
        /// <summary>How long after its submission an order Kraken says it does not have can count as never placed,
        /// and how many such answers that takes.</summary>
        internal TimeSpan AbsentAfter { get; set; } = TimeSpan.FromMinutes(5);
        private const int AbsentAnswers = 3;
        private readonly ConcurrentDictionary<string, int> absent = new();

        public OrderService(
            VenueRegistry venues,
            InstrumentMaster instruments,
            RiskEngine risk,
            EmergencyControls emergency,
            FirmOrderRepository orderRepo,
            RiskDecisionRepository riskRepo,
            FirmLedger ledger,
            AlertService alerts,
            AuditRepository audit,
            Func<Task<RiskPortfolioState>> portfolioProvider,
            Action<string>? log = null)
        {
            this.venues = venues;
            this.instruments = instruments;
            this.risk = risk;
            this.emergency = emergency;
            this.orderRepo = orderRepo;
            this.riskRepo = riskRepo;
            this.ledger = ledger;
            this.alerts = alerts;
            this.audit = audit;
            this.portfolioProvider = portfolioProvider;
            this.log = log;
        }

        /// <summary>
        /// Take a proposal all the way to a decision, and — when authority and risk allow — to the
        /// venue. Returns the recorded decision either way, so a rejection is as auditable as a fill.
        /// </summary>
        public Task<OrderSubmissionResult> SubmitProposalAsync(TradeProposal proposal, string actor, CancellationToken ct = default)
            => SubmitProposalAsync(proposal, null, Array.Empty<RestingClose>(), null, actor, ct);

        /// <param name="reducesHolding">For an emergency reduction, how much is held now.</param>
        /// <param name="exits">The resting closes it replaces. They are measured as gone, and stay until it is sent.</param>
        /// <param name="working">For an emergency reduction, the venue's working orders <paramref name="exits"/> came from.</param>
        private async Task<OrderSubmissionResult> SubmitProposalAsync(TradeProposal proposal, decimal? reducesHolding,
            IReadOnlyList<RestingClose> exits, IReadOnlyList<VenueOrderSnapshot>? working, string actor, CancellationToken ct)
        {
            var adapter = venues.Resolve(proposal.Venue, proposal.Environment);
            var instrument = instruments.Resolve(proposal.InstrumentId, proposal.Venue);

            FirmOrder order;
            RiskDecision decision;
            await proposalLock.WaitAsync(ct);
            try
            {
                await ResolveOrphansAsync(ct);
                var freshness = instruments.GetFreshness(instrument?.Id ?? proposal.InstrumentId);
                var portfolio = await BuildPortfolioAsync(proposal, exits, null, null, ct);
                decision = await DecideAsync(proposal, instrument, adapter, freshness, portfolio, ct);

                await riskRepo.RecordAsync(proposal, decision, ct);

                if (decision.Verdict == RiskVerdict.Rejected)
                {
                    await audit.AppendAsync(actor, "order.risk_rejected", proposal.InstrumentId, decision.Summary, decision, ct);
                    return new OrderSubmissionResult { Order = null, Decision = decision, Submitted = false, Message = decision.Summary };
                }

                order = BuildOrder(proposal, decision, adapter!, reducesHolding);
                // Idempotency at the boundary: if this reference already produced an order, that IS the
                // order. Callers retrying a proposal get the original back rather than a second submission.
                var existing = await orderRepo.GetByClientReferenceAsync(order.ClientReference, ct);
                if (existing != null)
                    return new OrderSubmissionResult
                    {
                        Order = existing,
                        Decision = decision,
                        Submitted = false,
                        Message = "Idempotent replay — this client reference already has an order."
                    };

                if (decision.Verdict == RiskVerdict.RequiresApproval)
                {
                    OrderStateMachine.Apply(order, FirmOrderState.AwaitingApproval, actor, decision.Summary);
                    await orderRepo.UpsertAsync(order, ct);
                    await audit.AppendAsync(actor, "order.awaiting_approval", order.InstrumentId, decision.Summary, null, ct);
                    await alerts.RaiseAsync(AlertSeverity.Medium, "orders", "Order awaiting approval",
                        $"{order.Side} {order.Quantity} {order.InstrumentId} on {order.Venue} needs a decision: {decision.Summary}",
                        dedupeKey: $"approval:{order.Id}", venue: order.Venue.ToString(),
                        environment: order.Environment.ToString(), ct: ct);
                    return new OrderSubmissionResult { Order = order, Decision = decision, Submitted = false,
                        Message = exits.Count == 0 ? "Awaiting approval" : "Awaiting approval. The orders already closing it stay in place until then." };
                }

                OrderStateMachine.Apply(order, FirmOrderState.RiskApproved, "risk-engine");
                await PersistForSubmissionAsync(order, ct);
            }
            finally { proposalLock.Release(); }

            try { await SendAsync(order, adapter!, working, actor, ct); }
            finally { inFlight.TryRemove(order.Id, out _); }
            return new OrderSubmissionResult
            {
                Order = order,
                Decision = decision,
                Submitted = order.SubmittedUtc.HasValue,
                Message = order.Error
            };
        }

        /// <summary>The risk engine's verdict with the kill switches on top. Nothing is stored.</summary>
        private async Task<RiskDecision> DecideAsync(TradeProposal proposal, Instrument? instrument, IVenueAdapter? adapter,
            DataFreshness freshness, RiskPortfolioState portfolio, CancellationToken ct)
        {
            var operations = await BuildOperationalStateAsync(adapter, ct);

            var capabilities = adapter?.Capabilities ?? new VenueCapabilities
            {
                Venue = proposal.Venue,
                DisplayName = proposal.Venue.ToString(),
                Exposure = ExposureKind.Inventory,
                AssetClasses = Array.Empty<AssetClass>(),
                Limitations = { ["Configured"] = "No adapter is registered for this venue and environment." }
            };

            var decision = risk.Evaluate(proposal, instrument, capabilities, freshness, portfolio, operations);

            // An engaged kill switch is a hard block layered on top of the rule engine so an operator's
            // explicit decision cannot be out-voted by a clean rule sweep. It stops new exposure only:
            // an order that closes what is held is how the book gets cut while the switch is on.
            if (emergency.IsBlocked(proposal.Venue, proposal.AccountId, proposal.StrategyId, decision.ReducesExposure, out var blockReason))
            {
                decision.Rules.Add(RiskRuleResult.Hard(RiskLayer.OperationalRisk, "killswitch.engaged",
                    blockReason ?? "An emergency control is engaged for this scope."));
                decision = Reject(decision);
            }

            if (adapter == null)
                decision = Reject(WithRule(decision, RiskRuleResult.Hard(RiskLayer.OperationalRisk, "venue.not_registered",
                    $"No adapter registered for {proposal.Venue}/{proposal.Environment}.")));
            return decision;
        }

        /// <summary>Human approval of a held order. The approval itself is audited and stamped onto the
        /// order — a live fill can always be traced back to who authorised it.</summary>
        public async Task<FirmOrder?> ApproveAsync(string orderId, string approvedBy, CancellationToken ct = default)
        {
            FirmOrder? order;
            IVenueAdapter? adapter;
            IReadOnlyList<VenueOrderSnapshot>? working = null;
            var gate = LockFor(orderId);
            await gate.WaitAsync(ct);
            try
            {
                order = await orderRepo.GetAsync(orderId, ct);
                if (order == null || order.State != FirmOrderState.AwaitingApproval) return null;

                adapter = venues.Resolve(order.Venue, order.Environment);
                if (adapter == null)
                {
                    order.Error = $"No adapter for {order.Venue}/{order.Environment}";
                    OrderStateMachine.Apply(order, FirmOrderState.RiskRejected, approvedBy, order.Error);
                    await orderRepo.UpsertAsync(order, ct);
                    return order;
                }

                // A switch engaged while the order was held outranks the approval, exactly as it
                // outranks a clean rule sweep at proposal time. A reduction is decided again in full,
                // because approving it takes the holding's exits off.
                string? refusal = null;
                if (order.ReducesHolding.HasValue) (refusal, working) = await ReductionRefusalAsync(order, adapter, ct);
                else if (emergency.IsBlocked(order.Venue, order.AccountId, order.StrategyId, out var blockReason)
                    && !await StillReducesAsync(order, ct))
                    refusal = blockReason ?? "An emergency control is engaged for this scope.";
                if (refusal != null)
                {
                    order.Error = refusal;
                    OrderStateMachine.Apply(order, FirmOrderState.RiskRejected, approvedBy, order.Error);
                    await orderRepo.UpsertAsync(order, ct);
                    await audit.AppendAsync(approvedBy, "order.approval_blocked", order.InstrumentId, order.Error, null, ct);
                    await alerts.ResolveByDedupeAsync($"approval:{order.Id}", ct);
                    return order;
                }

                order.ApprovedBy = approvedBy;
                order.ApprovedUtc = DateTime.UtcNow;
                OrderStateMachine.Apply(order, FirmOrderState.RiskApproved, approvedBy, "approved by operator");
                await PersistForSubmissionAsync(order, ct);
            }
            finally { gate.Release(); }

            try
            {
                await audit.AppendAsync(approvedBy, "order.approved", order.InstrumentId,
                    $"{order.Side} {order.Quantity} {order.InstrumentId}", null, ct);
                await alerts.ResolveByDedupeAsync($"approval:{order.Id}", ct);

                await SendAsync(order, adapter, working, approvedBy, ct);
            }
            finally { inFlight.TryRemove(order.Id, out _); }
            return order;
        }

        /// <summary>Store a RiskApproved order marked as being submitted. The caller takes the mark off
        /// when its submission ends, however it ends.</summary>
        private async Task PersistForSubmissionAsync(FirmOrder order, CancellationToken ct)
        {
            inFlight[order.Id] = true;
            try { await orderRepo.UpsertAsync(order, ct); }
            catch { inFlight.TryRemove(order.Id, out _); throw; }
        }

        public async Task<FirmOrder?> RejectAsync(string orderId, string rejectedBy, string reason, CancellationToken ct = default)
        {
            FirmOrder? order;
            var gate = LockFor(orderId);
            await gate.WaitAsync(ct);
            try
            {
                order = await orderRepo.GetAsync(orderId, ct);
                if (order == null || order.State != FirmOrderState.AwaitingApproval) return null;
                order.Error = reason;
                OrderStateMachine.Apply(order, FirmOrderState.RiskRejected, rejectedBy, reason);
                await orderRepo.UpsertAsync(order, ct);
            }
            finally { gate.Release(); }
            await audit.AppendAsync(rejectedBy, "order.rejected_by_operator", order.InstrumentId, reason, null, ct);
            await alerts.ResolveByDedupeAsync($"approval:{order.Id}", ct);
            return order;
        }

        /// <summary>
        /// The single place a venue is written to. Serialised so two callers cannot race the same
        /// order onto the wire, and the outcome is always resolved into a definite state — including
        /// the definite state of "we do not know".
        /// </summary>
        private async Task SubmitApprovedAsync(FirmOrder order, IVenueAdapter adapter, string actor, CancellationToken ct)
        {
            var submitLock = submitLocks.GetOrAdd(order.Venue, _ => new SemaphoreSlim(1, 1));
            bool accepted = false;
            await submitLock.WaitAsync(ct);
            try
            {
                var gate = LockFor(order.Id);
                await gate.WaitAsync(ct);
                try
                {
                    // Only the stored row can say whether another approval already sent this order.
                    var stored = await orderRepo.GetAsync(order.Id, ct);
                    if (stored != null) CopyState(stored, order);
                    if (order.State != FirmOrderState.RiskApproved) return;

                    if (emergency.IsBlocked(order.Venue, order.AccountId, order.StrategyId, out var blockReason)
                        && !await StillReducesAsync(order, ct))
                    {
                        order.Error = blockReason ?? "An emergency control is engaged for this scope.";
                        OrderStateMachine.Apply(order, FirmOrderState.Cancelled, actor, order.Error);
                        await orderRepo.UpsertAsync(order, ct);
                        await audit.AppendAsync(actor, "order.submission_blocked", order.InstrumentId, order.Error, null, ct);
                        return;
                    }

                    OrderStateMachine.Apply(order, FirmOrderState.Submitting, actor);
                    order.SubmittedUtc = DateTime.UtcNow;
                    await orderRepo.UpsertAsync(order, ct);

                    var request = new OrderRequest
                    {
                        IntentId = order.ClientReference,
                        Side = order.Side,
                        Type = order.Type,
                        Symbol = order.VenueSymbol,
                        Qty = order.Quantity,
                        LimitPrice = order.LimitPrice,
                        StopPrice = order.StopPrice,
                        StopLossPrice = order.StopLossPrice,
                        TakeProfitPrice = order.TakeProfitPrice
                    };

                    VenueSubmissionResult result;
                    try { result = await adapter.SubmitOrderAsync(request, order.ClientReference, ct); }
                    catch (Exception ex) { result = VenueSubmissionResult.Unknown(ex.Message, order.ClientReference); }

                    order.AcknowledgedUtc = DateTime.UtcNow;

                    switch (result.Outcome)
                    {
                        case SubmissionOutcome.Accepted:
                            order.VenueOrderId = result.VenueOrderId;
                            OrderStateMachine.Apply(order, FirmOrderState.Acknowledged, adapter.Venue.ToString());
                            await orderRepo.UpsertAsync(order, ct);
                            await audit.AppendAsync(actor, "order.submitted", order.InstrumentId,
                                $"{order.Side} {order.Quantity} {order.VenueSymbol} → {order.VenueOrderId}", null, ct);
                            accepted = true;
                            break;

                        case SubmissionOutcome.Rejected:
                            order.Error = result.Reason;
                            OrderStateMachine.Apply(order, FirmOrderState.Rejected, adapter.Venue.ToString(), result.Reason);
                            await orderRepo.UpsertAsync(order, ct);
                            await audit.AppendAsync(actor, "order.venue_rejected", order.InstrumentId, result.Reason, null, ct);
                            await alerts.RaiseAsync(AlertSeverity.Medium, "orders", "Broker rejected an order",
                                $"{order.Venue} rejected {order.Side} {order.Quantity} {order.VenueSymbol}: {result.Reason}",
                                dedupeKey: $"reject:{order.Venue}:{order.VenueSymbol}",
                                venue: order.Venue.ToString(), environment: order.Environment.ToString(), ct: ct);
                            break;

                        default:
                            // We cannot prove what happened. Park the order, block automation, and shout.
                            order.Error = result.Reason;
                            order.VenueOrderId = result.VenueOrderId;
                            OrderStateMachine.Apply(order, FirmOrderState.Unknown, adapter.Venue.ToString(), result.Reason);
                            await orderRepo.UpsertAsync(order, ct);
                            await ReportUnknownAsync(order, result.Reason, actor, ct);
                            break;
                    }
                }
                finally { gate.Release(); }
            }
            finally { submitLock.Release(); }

            // The internal simulator fills synchronously; pull its state straight back so
            // paper P&L is booked on the same code path live uses. Outside the submit lock: this reads the
            // venue, and the next order need not wait for it, because this one is stored as acknowledged and
            // so already counts against every limit and against what may still be closed.
            if (accepted) await ReconcileOrderAsync(order, adapter, ct);
        }

        private async Task ReportUnknownAsync(FirmOrder order, string? reason, string actor, CancellationToken ct)
        {
            bool holdsSessions = HoldsSessions(order);
            emergency.EnterSafeMode(
                $"Order {order.ClientReference} has an unproven outcome at {order.Venue}",
                "order-service", automatic: true, trigger: EmergencyControls.UnknownOrders, holdsSessions: holdsSessions);
            await alerts.CriticalAsync("orders", "Unknown live order outcome",
                $"{order.Side} {order.Quantity} {order.VenueSymbol} at {order.Venue} could not be resolved: {reason}. "
                + (holdsSessions ? "Firm orders and new entries of live bots are blocked" : "Firm orders are blocked, live bots go on trading,")
                + " and this order will NOT be retried.",
                dedupeKey: $"unknown:{order.Id}",
                recoveryHint: holdsSessions
                    ? "It is looked up at Kraken every few minutes. The block ends once it is found, or once Kraken has shown that it never got the order."
                    : "It is looked up every few minutes. If that does not settle it, check at the broker whether the order exists.",
                ct: ct);
            await audit.AppendAsync(actor, "order.unknown_outcome", order.InstrumentId, reason, null, ct);
        }

        /// <summary>
        /// Settle orders whose submission ended without reaching a definite state, because the process
        /// stopped or the store failed. A RiskApproved one was never sent (Submitting is stored before
        /// the venue is called), so it is cancelled. A Submitting one may have been sent, so it becomes
        /// Unknown and the venue is asked. Left alone, both would take up exposure limits for ever.
        /// </summary>
        private async Task ResolveOrphansAsync(CancellationToken ct)
        {
            var rows = await orderRepo.ListByStateAsync(new[] { FirmOrderState.RiskApproved, FirmOrderState.Submitting }, 500, ct);
            foreach (var row in rows.Where(r => !inFlight.ContainsKey(r.Id)))
            {
                var gate = LockFor(row.Id);
                await gate.WaitAsync(ct);
                try
                {
                    // An approval marks its order in flight under this lock, so the stored row and the
                    // mark agree here.
                    var order = await orderRepo.GetAsync(row.Id, ct);
                    if (order == null || inFlight.ContainsKey(order.Id)) continue;

                    if (order.State == FirmOrderState.RiskApproved)
                    {
                        const string reason = "approved but never sent: its submission was interrupted";
                        order.Error = reason;
                        OrderStateMachine.Apply(order, FirmOrderState.Cancelled, "order-service", reason);
                        await orderRepo.UpsertAsync(order, ct);
                        await audit.AppendAsync("order-service", "order.cancelled", order.InstrumentId, reason, null, ct);
                        await alerts.RaiseAsync(AlertSeverity.Medium, "orders", "Approved order was never sent",
                            $"{order.Side} {order.Quantity} {order.InstrumentId} on {order.Venue} was approved, but its submission was "
                            + "interrupted before it reached the venue. It has been cancelled; place it again if it is still wanted."
                            + (order.ReducesHolding.HasValue ? " It was an emergency reduction, so the stops and targets of that holding may already be cancelled: check it." : ""),
                            dedupeKey: $"orphan:{order.Id}", venue: order.Venue.ToString(),
                            environment: order.Environment.ToString(), ct: ct);
                    }
                    else if (order.State == FirmOrderState.Submitting)
                        await ReconcileLockedAsync(order, venues.Resolve(order.Venue, order.Environment), ct);
                }
                finally { gate.Release(); }
            }
        }

        /// <summary>Cancel a working order. A cancellation is a new audited action linked to the
        /// original; it never rewrites the original's history.</summary>
        public async Task<bool> CancelAsync(string orderId, string actor, CancellationToken ct = default)
        {
            FirmOrder? order;
            var gate = LockFor(orderId);
            await gate.WaitAsync(ct);
            try
            {
                order = await orderRepo.GetAsync(orderId, ct);
                if (order == null) return false;

                // Neither has reached a venue. A submission still queued for a RiskApproved order
                // re-reads the row under this lock and sends nothing.
                if (order.State is FirmOrderState.AwaitingApproval or FirmOrderState.RiskApproved)
                {
                    string reason = order.State == FirmOrderState.AwaitingApproval ? "cancelled before approval" : "cancelled before submission";
                    OrderStateMachine.Apply(order, FirmOrderState.Cancelled, actor, reason);
                    await orderRepo.UpsertAsync(order, ct);
                    await audit.AppendAsync(actor, "order.cancelled", order.InstrumentId, reason, null, ct);
                    return true;
                }
            }
            finally { gate.Release(); }

            if (!order.IsLive || string.IsNullOrWhiteSpace(order.VenueOrderId)) return false;
            var adapter = venues.Resolve(order.Venue, order.Environment);
            if (adapter == null) return false;

            bool ok = await adapter.CancelOrderAsync(order.VenueOrderId!, ct);
            await audit.AppendAsync(actor, "order.cancel_requested", order.InstrumentId,
                $"{order.VenueOrderId} → {(ok ? "accepted" : "refused")}", null, ct);
            // Broker truth decides the resulting state, not our request.
            await ReconcileOrderAsync(order, adapter, ct);
            return ok;
        }

        /// <summary>
        /// The firm's own orders that already speak for part of a holding: approved, sent or resting closes, and
        /// closes whose outcome is unknown. One waiting for approval holds nothing back.
        /// </summary>
        public async Task<List<FirmOrder>> ListClosesAsync(string instrumentId, VenueId venue, TradingEnvironment environment,
            decimal held, CancellationToken ct = default)
        {
            var side = held > 0m ? OrderSide.Sell : OrderSide.Buy;
            string key = HeldKey(instrumentId, venue, environment);
            return (await orderRepo.ListByStateAsync(new[]
                {
                    FirmOrderState.RiskApproved, FirmOrderState.Submitting, FirmOrderState.Acknowledged,
                    FirmOrderState.Working, FirmOrderState.PartiallyFilled, FirmOrderState.Unknown
                }, 2000, ct))
                .Where(o => o.Side == side && o.RemainingQuantity > 0m && !IsSettledIgDeal(o)
                    && string.Equals(HeldKey(o.InstrumentId, o.Venue, o.Environment), key, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// What already closes a holding, apart from <paramref name="except"/>: the orders that can be cancelled,
        /// and the quantity closes of unknown outcome may have closed. Throws when the venue cannot say what
        /// rests there.
        /// </summary>
        /// <param name="working">What <see cref="ReadWorkingOrdersAsync"/> said, when the caller has just asked.</param>
        public async Task<(List<RestingClose> Resting, decimal Unknown)> ListRestingClosesAsync(string instrumentId, VenueId venue,
            TradingEnvironment environment, decimal held, string? except = null, IReadOnlyList<VenueOrderSnapshot>? working = null,
            CancellationToken ct = default)
        {
            var closes = (await ListClosesAsync(instrumentId, venue, environment, held, ct)).Where(o => o.Id != except).ToList();
            var resting = closes.Where(o => o.State != FirmOrderState.Unknown)
                .Select(o => new RestingClose(o.Id, o.ClientReference, o.Side, o.Type, o.RemainingQuantity, o.LimitPrice, o.StopPrice, false)).ToList();
            decimal unknown = closes.Where(o => o.State == FirmOrderState.Unknown).Sum(o => o.RemainingQuantity);

            foreach (var leg in working ?? await ReadWorkingOrdersAsync(venue, environment, ct))
            {
                if (leg.Side != (held > 0m ? OrderSide.Sell : OrderSide.Buy) || leg.Quantity <= leg.FilledQuantity || leg.OnMargin
                    || string.IsNullOrWhiteSpace(leg.VenueOrderId) || string.IsNullOrWhiteSpace(leg.ParentVenueOrderId)) continue;
                // A live session's legs hang from orders that are not in the firm's table.
                var parent = await orderRepo.GetByVenueOrderIdAsync(leg.ParentVenueOrderId, ct);
                if (parent == null || !string.Equals(HeldKey(parent.InstrumentId, parent.Venue, parent.Environment),
                        HeldKey(instrumentId, venue, environment), StringComparison.OrdinalIgnoreCase)
                    || await orderRepo.GetByVenueOrderIdAsync(leg.VenueOrderId, ct) != null) continue;
                bool stop = parent.StopLossPrice.HasValue;
                resting.Add(new RestingClose(leg.VenueOrderId, leg.VenueOrderId, leg.Side, stop ? OrderType.StopLoss : OrderType.TakeProfit,
                    leg.Quantity - leg.FilledQuantity, stop ? null : leg.Price ?? parent.TakeProfitPrice, stop ? leg.Price ?? parent.StopLossPrice : null, true));
            }
            return (resting, unknown);
        }

        /// <summary>
        /// The same for every position of a plan, in the same order, asking each venue once however many positions
        /// it holds. Unreadable says why a position's could not be listed.
        /// </summary>
        public async Task<List<(List<RestingClose> Resting, decimal Unknown, string? Unreadable)>> ListRestingClosesAsync(
            IReadOnlyList<FirmPosition> positions, CancellationToken ct = default)
        {
            var read = new Dictionary<(VenueId, TradingEnvironment), (IReadOnlyList<VenueOrderSnapshot> Working, string? Error)>();
            var list = new List<(List<RestingClose>, decimal, string?)>();
            foreach (var p in positions)
            {
                if (!read.TryGetValue((p.Venue, p.Environment), out var venue))
                {
                    try { venue = (await ReadWorkingOrdersAsync(p.Venue, p.Environment, ct), null); }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { venue = (Array.Empty<VenueOrderSnapshot>(), ex.Message); }
                    read[(p.Venue, p.Environment)] = venue;
                }
                string? error = venue.Error;
                if (error == null)
                    try
                    {
                        var (resting, unknown) = await ListRestingClosesAsync(p.InstrumentId, p.Venue, p.Environment, p.Quantity, null, venue.Working, ct);
                        list.Add((resting, unknown, null));
                        continue;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { error = ex.Message; }
                list.Add((new List<RestingClose>(), 0m, $"{p.Venue} could not be asked which orders already close it: {error}"));
            }
            return list;
        }

        /// <summary>The working orders of a venue that opens an entry's attached stop or target as an order of its
        /// own: only a spot venue that takes them, on IG they are part of the deal. Others are not asked.</summary>
        private async Task<IReadOnlyList<VenueOrderSnapshot>> ReadWorkingOrdersAsync(VenueId venue, TradingEnvironment environment, CancellationToken ct)
            => venues.Resolve(venue, environment) is { Capabilities: { SupportsAttachedProtection: true, Exposure: ExposureKind.Inventory } } adapter
                ? await adapter.GetWorkingOrdersAsync(ct) : Array.Empty<VenueOrderSnapshot>();

        /// <summary>Read what a venue holds now into the book's positions. When it cannot be read the last
        /// known quantities stay, and the answer is false.</summary>
        public async Task<bool> ReadVenueQuantitiesAsync(VenueId venue, TradingEnvironment environment, CancellationToken ct = default)
        {
            if (venues.Resolve(venue, environment) is not { } adapter) return false;
            var held = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in await adapter.GetPositionsAsync(ct))
                {
                    string id = instruments.Resolve(p.VenueSymbol, venue)?.Id ?? p.VenueSymbol;
                    held[id] = held.GetValueOrDefault(id) + p.Quantity;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log?.Invoke($"could not read what {venue} holds: {ex.Message}");
                return false;
            }
            foreach (var position in ledger.Positions.Where(p => p.Venue == venue && p.Environment == environment))
                position.VenueQuantity = held.GetValueOrDefault(position.InstrumentId);
            return true;
        }

        /// <summary>What the risk engine would say to a reduction now. Nothing is stored or cancelled.</summary>
        /// <param name="book">The portfolio, when the caller has just built it.</param>
        public async Task<RiskDecision> AssessReductionAsync(TradeProposal proposal, IReadOnlyList<RestingClose> exits,
            RiskPortfolioState? book = null, CancellationToken ct = default)
        {
            var portfolio = await BuildPortfolioAsync(proposal, exits, null, book, ct);
            var instrument = instruments.Resolve(proposal.InstrumentId, proposal.Venue);
            return await DecideAsync(proposal, instrument, venues.Resolve(proposal.Venue, proposal.Environment),
                instruments.GetFreshness(instrument?.Id ?? proposal.InstrumentId), portfolio, ct);
        }

        /// <summary>How often a venue is asked again whether a cancelled order is gone and what it left, and the
        /// first wait between two times. The waits double up to 16 of it, 47 seconds in all: Kraken refuses reads
        /// until its counter has drained, and by then the position has no exit.</summary>
        internal int CancelChecks { get; set; } = 6;
        internal TimeSpan CancelCheckInterval { get; set; } = TimeSpan.FromSeconds(1);
        private Task WaitToAskAgainAsync(int asked, CancellationToken ct) => Task.Delay(CancelCheckInterval * Math.Min(1 << (asked - 1), 16), ct);

        /// <summary>
        /// Close a holding now, for the emergency reduction. The orders already closing it speak for the quantity,
        /// so they have to go first, but they are its protection: the close is decided as though they were gone,
        /// and they are cancelled only when it is about to be sent (<see cref="SendAsync"/>), which for one that
        /// needs approval is after the approval. Returns why nothing was sent, or the order's own result.
        /// </summary>
        public async Task<(OrderSubmissionResult? Result, string? Refusal)> ReduceAsync(FirmPosition position, decimal quantity,
            Func<decimal, TradeProposal> close, string actor, CancellationToken ct = default)
        {
            decimal held = position.Closable;
            if (held == 0m) return (null, NothingLeftReason);
            List<RestingClose> exits;
            decimal unknown;
            IReadOnlyList<VenueOrderSnapshot> working;
            try
            {
                working = await ReadWorkingOrdersAsync(position.Venue, position.Environment, ct);
                (exits, unknown) = await ListRestingClosesAsync(position.InstrumentId, position.Venue, position.Environment, held, null, working, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { return (null, UnreadableClosesReason(position.Venue, ex)); }

            decimal left = ToStep(position.InstrumentId, position.Venue, Math.Min(quantity, Math.Abs(held) - unknown));
            if (left <= 0m) return (null, unknown > 0m ? UnknownCloseReason : NothingLeftReason);
            var result = await SubmitProposalAsync(close(left), Math.Abs(held), exits, working, actor, ct);
            return result.Order is { State: FirmOrderState.Cancelled, SubmittedUtc: null } unsent ? (null, unsent.Error) : (result, null);
        }

        /// <summary>What a reduction still has to close when <paramref name="held"/> is left: its quantity less
        /// what the holding has shrunk by since it was decided. The rest may be a live session's.</summary>
        public static decimal LeftToClose(FirmOrder reduction, decimal held)
        {
            if (Math.Sign(held) != (reduction.Side == OrderSide.Sell ? 1 : -1)) return 0m;
            return Math.Max(0m, Math.Min(Math.Abs(held),
                reduction.Quantity - Math.Max(0m, (reduction.ReducesHolding ?? 0m) - Math.Abs(held))));
        }

        /// <summary>A quantity cut down to the venue's step: balances can carry more decimals than an order may.</summary>
        public decimal ToStep(string instrumentId, VenueId venue, decimal quantity)
        {
            decimal step = instruments.Get(instrumentId)?.MappingFor(venue)?.QuantityStep ?? 0m;
            return step > 0m ? quantity - quantity % step : quantity;
        }

        private decimal Closable(FirmOrder order) => ledger.GetPosition(order.AccountId, order.InstrumentId)?.Closable ?? 0m;

        /// <summary>Why a held reduction may not go out now that it is approved, or null. Asked before its
        /// exits are touched, and answered with the venue's working orders it was decided on.</summary>
        private async Task<(string? Refusal, IReadOnlyList<VenueOrderSnapshot>? Working)> ReductionRefusalAsync(FirmOrder order, IVenueAdapter adapter, CancellationToken ct)
        {
            await ReadVenueQuantitiesAsync(order.Venue, order.Environment, ct);
            decimal held = Closable(order);
            List<RestingClose> exits;
            decimal unknown;
            IReadOnlyList<VenueOrderSnapshot> working;
            try
            {
                working = await ReadWorkingOrdersAsync(order.Venue, order.Environment, ct);
                (exits, unknown) = await ListRestingClosesAsync(order.InstrumentId, order.Venue, order.Environment, held, order.Id, working, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { return (UnreadableClosesReason(order.Venue, ex), null); }
            decimal left = ToStep(order.InstrumentId, order.Venue, Math.Min(LeftToClose(order, held), Math.Abs(held) - unknown));
            if (left <= 0m) return (unknown > 0m ? UnknownCloseReason : NothingLeftReason, null);

            var proposal = new TradeProposal
            {
                Id = order.ProposalId, InstrumentId = order.InstrumentId, Venue = order.Venue, Environment = order.Environment,
                AccountId = order.AccountId, Side = order.Side, Type = order.Type, Quantity = left, LimitPrice = order.LimitPrice,
                StopPrice = order.StopPrice, StrategyId = order.StrategyId, DecisionPrice = order.DecisionPrice,
                Authority = ExecutionAuthority.Automated
            };
            var instrument = instruments.Resolve(order.InstrumentId, order.Venue);
            var portfolio = await BuildPortfolioAsync(proposal, exits, order.Id, null, ct);
            var decision = await DecideAsync(proposal, instrument, adapter,
                instruments.GetFreshness(instrument?.Id ?? order.InstrumentId), portfolio, ct);
            return (decision.Verdict == RiskVerdict.Rejected ? decision.Summary : null, working);
        }

        /// <summary>
        /// Send an approved order. For a reduction the holding's resting closes are cancelled first: left there,
        /// they would speak for the quantity, and once this close had filled they could sell what is no longer
        /// held. Nothing is sent until the venue shows each of them gone, and what they filled meanwhile comes
        /// off the order. When it does not go through after that, the holding has no exit, which is said and alerted.
        /// </summary>
        /// <param name="working">The venue's working orders the reduction has just been decided on.</param>
        private async Task SendAsync(FirmOrder order, IVenueAdapter adapter, IReadOnlyList<VenueOrderSnapshot>? working, string actor, CancellationToken ct)
        {
            if (!order.ReducesHolding.HasValue) { await SubmitApprovedAsync(order, adapter, actor, ct); return; }

            var gone = new List<RestingClose>();
            string? stop = null;
            bool closed = false;
            try
            {
                var exits = new List<RestingClose>();
                try
                {
                    exits = (await ListRestingClosesAsync(order.InstrumentId, order.Venue, order.Environment,
                        order.Side == OrderSide.Sell ? 1m : -1m, order.Id, working, ct)).Resting;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { stop = UnreadableClosesReason(order.Venue, ex); }
                foreach (var exit in exits)
                {
                    gone.Add(exit);
                    bool confirmed = false;
                    try { confirmed = await TakeBackAsync(exit, adapter, actor, ct); }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { log?.Invoke($"cancelling {exit} failed: {ex.Message}"); }
                    if (confirmed) continue;
                    stop = $"{order.Venue} has not confirmed that {exit}, which already closes this, is cancelled. "
                        + "Nothing was sent; check it on the Execution page and run the preview again.";
                    break;
                }

                // The platform does not see a venue leg's fills, so only the venue can say what it left.
                if (stop == null && gone.Count > 0 && !await ReadWhatIsLeftAsync(order, gone.Any(e => e.VenueLeg), ct))
                    stop = $"{order.Venue} could not be asked what is left after its attached exit was cancelled. Nothing was sent.";
                if (stop == null)
                {
                    decimal held = Closable(order);
                    decimal unknown = (await ListClosesAsync(order.InstrumentId, order.Venue, order.Environment, held, ct))
                        .Where(o => o.State == FirmOrderState.Unknown).Sum(o => o.RemainingQuantity);
                    decimal left = ToStep(order.InstrumentId, order.Venue, Math.Min(LeftToClose(order, held), Math.Abs(held) - unknown));
                    closed = ToStep(order.InstrumentId, order.Venue, LeftToClose(order, held)) == 0m;
                    if (left <= 0m) stop = unknown > 0m ? UnknownCloseReason : NothingLeftReason;
                    await SettleReductionAsync(order, stop, left, actor, ct);
                }
                else await SettleReductionAsync(order, stop, 0m, actor, ct);

                // Sends nothing when the order was cancelled just now, here or by somebody else.
                await SubmitApprovedAsync(order, adapter, actor, ct);
            }
            catch (Exception ex)
            {
                if (gone.Count > 0) await ReportWithoutExitAsync(order, gone, ex.Message);
                throw;
            }

            if (closed || gone.Count == 0 || order.IsLive || order.State == FirmOrderState.Filled) return;
            string failure = await ReportWithoutExitAsync(order, gone, order.Error ?? $"the close is {order.State}");
            var gate = LockFor(order.Id);
            await gate.WaitAsync(ct);
            try
            {
                if (await orderRepo.GetAsync(order.Id, ct) is { } stored) CopyState(stored, order);
                order.Error = failure;
                await orderRepo.UpsertAsync(order, ct);
            }
            finally { gate.Release(); }
        }

        /// <summary>Store what is left for a reduction to close, or cancel it with the reason nothing is sent.</summary>
        private async Task SettleReductionAsync(FirmOrder order, string? stop, decimal left, string actor, CancellationToken ct)
        {
            var gate = LockFor(order.Id);
            await gate.WaitAsync(ct);
            try
            {
                if (await orderRepo.GetAsync(order.Id, ct) is { } stored) CopyState(stored, order);
                if (order.State != FirmOrderState.RiskApproved) return;
                if (stop != null)
                {
                    order.Error = stop;
                    OrderStateMachine.Apply(order, FirmOrderState.Cancelled, actor, stop);
                    await audit.AppendAsync(actor, "order.cancelled", order.InstrumentId, stop, null, ct);
                }
                else order.Quantity = left;
                await orderRepo.UpsertAsync(order, ct);
            }
            finally { gate.Release(); }
        }

        /// <summary>Read what the cancelled exits left. When only the venue can say, it is asked again until it
        /// does; false when it never did.</summary>
        private async Task<bool> ReadWhatIsLeftAsync(FirmOrder order, bool onlyVenueKnows, CancellationToken ct)
        {
            for (int i = 0; i <= CancelChecks; i++)
            {
                if (i > 0) await WaitToAskAgainAsync(i, ct);
                if (await ReadVenueQuantitiesAsync(order.Venue, order.Environment, ct) || !onlyVenueKnows) return true;
            }
            return false;
        }

        /// <summary>Cancel a resting close and wait for the venue to show it gone. False when it does not.</summary>
        private async Task<bool> TakeBackAsync(RestingClose exit, IVenueAdapter adapter, string actor, CancellationToken ct)
        {
            if (exit.VenueLeg)
            {
                bool accepted = false, listed = true;
                for (int i = 0; i <= CancelChecks; i++)
                {
                    if (i > 0) await WaitToAskAgainAsync(i, ct);
                    if (!accepted || listed) accepted = await adapter.CancelOrderAsync(exit.Id, ct);
                    if (i == 0)
                        await audit.AppendAsync(actor, "order.cancel_requested", exit.Id, $"{exit} → {(accepted ? "accepted" : "refused")}", null, ct);
                    try
                    {
                        listed = (await adapter.GetWorkingOrdersAsync(ct)).Any(o => o.VenueOrderId == exit.Id);
                        if (!listed) return true;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { listed = false; log?.Invoke($"could not see whether {exit.Id} is cancelled: {ex.Message}"); }
                }
                return false;
            }

            await CancelAsync(exit.Id, actor, ct);
            var now = await orderRepo.GetAsync(exit.Id, ct);
            for (int i = 1; i <= CancelChecks && now is { IsTerminal: false }; i++)
            {
                await WaitToAskAgainAsync(i, ct);
                // Again: the order may have been on its way when it was first cancelled.
                if (now.IsLive && !string.IsNullOrWhiteSpace(now.VenueOrderId)) await CancelAsync(exit.Id, actor, ct);
                now = await ReconcileOrderAsync(await orderRepo.GetAsync(exit.Id, ct) ?? now, adapter, ct);
            }
            return now is not { IsTerminal: false };
        }

        /// <summary>Alert that a holding's exits were cancelled for a close that did not go through. Returns the text.</summary>
        private async Task<string> ReportWithoutExitAsync(FirmOrder order, IReadOnlyList<RestingClose> gone, string why)
        {
            string text = $"{why.TrimEnd('.')}. Cancelled, or asked to be, to make room for this close, with nothing in their place: {string.Join(", ", gone)}. "
                + $"What is left of {order.InstrumentId} on {order.AccountId} may have no exit.";
            await alerts.CriticalAsync("orders", "Position without an exit", text,
                dedupeKey: $"no-exit:{order.AccountId}:{order.InstrumentId}",
                recoveryHint: "Run the reduction again, or place a new stop for the position.");
            return text;
        }

        private const string NothingLeftReason = "Nothing is left to close: what was held has already gone.";
        private static string UnreadableClosesReason(VenueId venue, Exception ex)
            => $"{venue} could not be asked which orders already close this ({ex.Message}). Nothing was sent or cancelled.";
        public const string UnknownCloseReason = "A closing order for this was sent and its outcome is unknown; it may have filled. Resolve it on the Execution page first.";

        /// <summary>
        /// Pull broker truth for one order and fold it in. This is the only way an order leaves
        /// <see cref="FirmOrderState.Unknown"/>, and the only place fills are booked to the ledger.
        /// </summary>
        public async Task<FirmOrder> ReconcileOrderAsync(FirmOrder order, IVenueAdapter adapter, CancellationToken ct = default)
        {
            var gate = LockFor(order.Id);
            await gate.WaitAsync(ct);
            try
            {
                // Diff against the stored row, not the caller's copy: a sweep working through a list it
                // read minutes ago must not book a fill that another pass has booked since.
                var stored = await orderRepo.GetAsync(order.Id, ct);
                if (stored != null) CopyState(stored, order);
                return await ReconcileLockedAsync(order, adapter, ct);
            }
            finally { gate.Release(); }
        }

        private async Task<FirmOrder> ReconcileLockedAsync(FirmOrder order, IVenueAdapter? adapter, CancellationToken ct)
        {
            // No submission is carrying it, so whether the venue ever got it is unknown until it answers.
            const string interruption = "the submission was interrupted before its outcome was recorded";
            bool interrupted = order.State == FirmOrderState.Submitting && !inFlight.ContainsKey(order.Id);
            if (interrupted)
            {
                OrderStateMachine.Apply(order, FirmOrderState.Unknown, "order-service", interruption);
                await orderRepo.UpsertAsync(order, ct);
            }

            VenueOrderSnapshot? snapshot = null;
            bool answered = false;
            try
            {
                if (adapter != null)
                {
                    foreach (var key in LookupKeys(order))
                    {
                        snapshot = (await adapter.QueryOrdersAsync(new[] { key }, ct)).FirstOrDefault();
                        if (snapshot != null) break;
                    }
                    answered = true;
                }
            }
            catch (Exception ex) { log?.Invoke($"reconcile {order.Id} failed: {ex.Message}"); }

            if (snapshot == null)
            {
                // Absence is not proof, so an unknown order stays unknown, unless Kraken cannot have taken it or goes
                // on showing it has none.
                if (order.State == FirmOrderState.Unknown && HasRefusedReference(order) && IsPastAbsentAfter(order))
                    await CloseAsNeverPlacedAsync(order, "Kraken refuses its reference, so it was never placed", ct);
                else if (interrupted)
                {
                    order.Error = interruption;
                    await orderRepo.UpsertAsync(order, ct);
                    await ReportUnknownAsync(order, interruption, "order-service", ct);
                }
                else if (order.State == FirmOrderState.Unknown)
                {
                    if (answered && IsShownAbsent(order))
                        await CloseAsNeverPlacedAsync(order, "it never reached the venue: Kraken has no order with its reference", ct);
                    else log?.Invoke($"order {order.ClientReference} still unresolved at {order.Venue}");
                }
                return order;
            }
            absent.TryRemove(order.Id, out _);

            decimal previouslyFilled = order.FilledQuantity;
            decimal? previousAverage = order.AverageFillPrice;
            decimal previousFees = order.Fees;
            decimal newlyFilled = snapshot.FilledQuantity - previouslyFilled;

            order.VenueOrderId ??= snapshot.VenueOrderId;
            order.FilledQuantity = snapshot.FilledQuantity;
            order.AverageFillPrice = snapshot.AverageFillPrice ?? order.AverageFillPrice;
            order.Fees = snapshot.Fee;
            order.FeeCurrency = string.IsNullOrWhiteSpace(snapshot.FeeCurrency) ? order.FeeCurrency : snapshot.FeeCurrency;
            // IG gives a reason for every deal, and for an accepted one it is "SUCCESS".
            if (snapshot.Status is OrderStatus.Rejected or OrderStatus.Cancelled && !string.IsNullOrWhiteSpace(snapshot.Reason))
                order.Error = snapshot.Reason;

            var target = OrderStateMachine.FromVenueStatus(snapshot.Status, order.Quantity, snapshot.FilledQuantity);
            bool wasUnknown = order.State == FirmOrderState.Unknown;
            if (!OrderStateMachine.Apply(order, target, $"reconcile:{order.Venue}"))
                log?.Invoke($"order {order.Id}: refused illegal transition {order.State} → {target}");

            // Reconciliation adopts an untracked holding whole, so a fill that finished without us hearing of
            // it is already in the book if that happened since the order was acknowledged: an IG deal is
            // done by then, and a Trading 212 order is only found in the history after it leaves the book.
            bool adoptedSince = newlyFilled > 0m && order.Venue is VenueId.IG or VenueId.Trading212
                && await orderRepo.HoldingAdoptedSinceAsync(order.Venue, order.Environment,
                    order.InstrumentId, order.AcknowledgedUtc ?? order.SubmittedUtc ?? order.CreatedUtc, ct);
            // A Trading 212 limit order can also rest through an adoption and fill after it. Then the
            // venue holds exactly this fill more than the book does.
            decimal? venueHeld = adoptedSince && order.Venue == VenueId.Trading212
                ? await VenueQuantityAsync(adapter!, order.InstrumentId, ct) : null;

            await bookingLock.WaitAsync(ct);
            try
            {
                await orderRepo.UpsertAsync(order, ct);

                // Book only the increment, so a repeated reconciliation cannot double-count a fill. Venues
                // report a cumulative average price and fee, so the increment's own price and fee are
                // what the totals moved by since the last booking.
                if (newlyFilled > 0m && order.AverageFillPrice is > 0m)
                {
                    decimal booked = ledger.Positions
                        .Where(p => p.Venue == order.Venue && p.Environment == order.Environment
                            && string.Equals(p.InstrumentId, order.InstrumentId, StringComparison.OrdinalIgnoreCase))
                        .Sum(p => p.Quantity);
                    decimal afterFill = booked + (order.Side == OrderSide.Buy ? newlyFilled : -newlyFilled);
                    bool filledAfterAdoption = venueHeld is { } atVenue && Math.Abs(atVenue - afterFill) < 0.00000001m;
                    if (adoptedSince && !filledAfterAdoption)
                        await audit.AppendAsync("reconciliation", "order.fill_already_adopted", order.InstrumentId,
                            $"{order.ClientReference}: {newlyFilled} was already in the book as an adopted holding", null, ct);
                    else
                    {
                        decimal price = IncrementPrice(previouslyFilled, previousAverage, order.FilledQuantity, order.AverageFillPrice.Value);
                        await ledger.BookFillAsync(order, newlyFilled, price, Math.Max(0m, order.Fees - previousFees), ct);
                    }
                }
            }
            finally { bookingLock.Release(); }

            if (wasUnknown && order.State != FirmOrderState.Unknown) await NoteResolvedAsync(order, ct);

            return order;
        }

        private async Task NoteResolvedAsync(FirmOrder order, CancellationToken ct)
        {
            await alerts.ResolveByDedupeAsync($"unknown:{order.Id}", ct);
            await audit.AppendAsync("reconciliation", "order.unknown_resolved", order.InstrumentId,
                $"{order.ClientReference} resolved to {order.State}", null, ct);
            // Automation stays blocked until *every* unknown clears, not just this one.
            var remaining = await orderRepo.ListUnknownAsync(ct);
            if (remaining.Count == 0) emergency.ConditionCleared(EmergencyControls.UnknownOrders, "reconciliation");
        }

        /// <summary>
        /// Whether Kraken, which has just answered that it does not have this order, has now shown that it never got
        /// it: it finds an order, open or closed, by the reference it was sent with, so enough such answers
        /// well after the submission are proof. No other venue can be asked that way for good. Counts the answer.
        /// </summary>
        private bool IsShownAbsent(FirmOrder order)
            => order.Venue == VenueId.Kraken && string.IsNullOrWhiteSpace(order.VenueOrderId) && !HasRefusedReference(order)
                && IsPastAbsentAfter(order)
                && absent.AddOrUpdate(order.Id, 1, (_, n) => n + 1) >= AbsentAnswers;

        private bool IsPastAbsentAfter(FirmOrder order)
            => DateTime.UtcNow - (order.AcknowledgedUtc ?? order.SubmittedUtc ?? order.CreatedUtc) >= AbsentAfter;

        /// <summary>An order from an earlier version, sent to Kraken with a reference it takes no order with. Kraken
        /// cannot have it, and cannot be asked for it either.</summary>
        private static bool HasRefusedReference(FirmOrder order)
            => order.Venue == VenueId.Kraken && string.IsNullOrWhiteSpace(order.VenueOrderId) && !KrakenVenueAdapter.IsClientOrderId(order.ClientReference);

        private async Task CloseAsNeverPlacedAsync(FirmOrder order, string reason, CancellationToken ct)
        {
            order.Error = reason;
            OrderStateMachine.Apply(order, FirmOrderState.Rejected, $"reconcile:{order.Venue}", reason);
            await orderRepo.UpsertAsync(order, ct);
            absent.TryRemove(order.Id, out _);
            await NoteResolvedAsync(order, ct);
            await alerts.RaiseAsync(AlertSeverity.Medium, "orders", "Order never reached Kraken",
                $"{order.Side} {order.Quantity} {order.InstrumentId} had no known outcome, but {reason}. It is closed "
                + "as rejected. Place it again if it is still wanted."
                + (order.ReducesHolding.HasValue ? " It was an emergency reduction, so the stops and targets of that holding may already be cancelled: check it." : ""),
                dedupeKey: $"never-placed:{order.Id}", venue: order.Venue.ToString(), environment: order.Environment.ToString(), ct: ct);
        }

        /// <summary>Whether an order of unknown outcome holds live engine sessions back too: only at the account they
        /// trade. One with a reference Kraken refuses does not either: Kraken cannot have taken it, and it is closed
        /// as never placed once it is <see cref="AbsentAfter"/> old.</summary>
        private static bool HoldsSessions(FirmOrder order)
            => EmergencyControls.IsSessionVenue(order.Venue, order.Environment) && !HasRefusedReference(order);

        /// <summary>Reconcile everything that is open or unknown. Called at startup, after reconnects,
        /// after ambiguous outcomes and on a schedule.</summary>
        public async Task<int> ReconcileOutstandingAsync(CancellationToken ct = default)
        {
            await ResolveOrphansAsync(ct);
            var open = await orderRepo.ListOpenAsync(ct);
            var unknown = await orderRepo.ListUnknownAsync(ct);
            int count = 0;
            foreach (var order in open.Concat(unknown).DistinctBy(o => o.Id))
            {
                var adapter = venues.Resolve(order.Venue, order.Environment);
                if (adapter == null) continue;
                await ReconcileOrderAsync(order, adapter, ct);
                count++;
            }
            return count;
        }

        public async Task<RiskOperationalState> BuildOperationalStateAsync(IVenueAdapter? adapter, CancellationToken ct = default)
        {
            var unknown = await orderRepo.ListUnknownAsync(ct);
            int rejections = await orderRepo.CountRejectionsSinceAsync(DateTime.UtcNow.AddHours(-1), ct);
            var breaks = await ledger.ListMaterialBreaksAsync(ct);
            return new RiskOperationalState
            {
                UnknownOrders = unknown.Count,
                UnreconciledBreaks = breaks.Count,
                UnknownOrdersHoldingSessions = unknown.Count(HoldsSessions),
                BreaksHoldingSessions = breaks.Count(b => b.HoldsSessions),
                RecentRejections = rejections,
                VenueOrderPathHealthy = adapter?.Health.OrderPathHealthy ?? false,
                SafeModeActive = emergency.SafeModeActive,
                SafeModeReason = emergency.SafeModeReason
            };
        }

        /// <summary>
        /// The keys a venue may resolve this order by, best first. IG confirms a deal by the reference
        /// we sent (/confirms/{dealReference}), but only for a short time; after that the dealId some
        /// orders were stored with is what finds it in the account's history. Every other venue is asked
        /// by its own order id, falling back to our reference when no id was ever returned.
        /// </summary>
        private static IEnumerable<string> LookupKeys(FirmOrder order)
        {
            if (order.Venue != VenueId.IG)
            {
                yield return order.VenueOrderId ?? order.ClientReference;
                yield break;
            }
            string reference = IGVenueAdapter.SanitiseReference(order.ClientReference);
            yield return reference;
            if (!string.IsNullOrWhiteSpace(order.VenueOrderId) && order.VenueOrderId != reference)
                yield return order.VenueOrderId;
        }

        /// <summary>What the venue holds of an instrument now, or null when it could not be read.</summary>
        private async Task<decimal?> VenueQuantityAsync(IVenueAdapter adapter, string instrumentId, CancellationToken ct)
        {
            try
            {
                return (await adapter.GetPositionsAsync(ct))
                    .Where(p => string.Equals(instruments.Resolve(p.VenueSymbol, adapter.Venue)?.Id ?? p.VenueSymbol,
                        instrumentId, StringComparison.OrdinalIgnoreCase))
                    .Sum(p => p.Quantity);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log?.Invoke($"could not read the {adapter.Venue} holding of {instrumentId}: {ex.Message}");
                return null;
            }
        }

        /// <summary>The price of the quantity filled since the last booking, from the venue's
        /// cumulative averages before and after it.</summary>
        public static decimal IncrementPrice(decimal previousFilled, decimal? previousAverage, decimal filled, decimal average)
        {
            decimal increment = filled - previousFilled;
            if (previousFilled <= 0m || previousAverage is not > 0m || increment <= 0m) return average;
            decimal price = (average * filled - previousAverage.Value * previousFilled) / increment;
            return price > 0m ? price : average;
        }

        /// <summary>
        /// The portfolio the risk engine sees, plus every order that may still become exposure: held,
        /// approved, in flight, working or unknown. The orders are read before the portfolio, which
        /// takes seconds to build: one that fills meanwhile is counted twice, never missed.
        /// </summary>
        /// <param name="exits">Resting closes the proposal replaces: they count as gone.</param>
        /// <param name="ownId">The stored order the proposal was read back from.</param>
        /// <param name="book">The portfolio, when the caller has just built it.</param>
        private async Task<RiskPortfolioState> BuildPortfolioAsync(TradeProposal proposal, IReadOnlyList<RestingClose> exits,
            string? ownId, RiskPortfolioState? book, CancellationToken ct)
        {
            string ownReference = BuildClientReference(proposal);
            List<FirmOrder> pending;
            var held = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            await bookingLock.WaitAsync(ct);
            try
            {
                pending = await orderRepo.ListByStateAsync(new[]
                {
                    FirmOrderState.AwaitingApproval, FirmOrderState.RiskApproved, FirmOrderState.Submitting,
                    FirmOrderState.Acknowledged, FirmOrderState.Working, FirmOrderState.PartiallyFilled,
                    FirmOrderState.Unknown
                }, 2000, ct);
                foreach (var p in ledger.Positions)
                {
                    string key = HeldKey(p.InstrumentId, p.Venue, p.Environment);
                    held[key] = (held.TryGetValue(key, out var q) ? q : 0m) + p.Quantity;
                }
            }
            finally { bookingLock.Release(); }

            pending.RemoveAll(o => o.ClientReference == ownReference || o.Id == ownId || IsSettledIgDeal(o) || exits.Any(e => e.Id == o.Id));
            var portfolio = await WithoutExitsAsync(book ?? await portfolioProvider(), proposal, exits, ct);
            portfolio = portfolio with { HeldQuantity = LessSentCloses(portfolio.HeldQuantity, pending) };
            return AddWorkingOrders(portfolio, pending, proposal, held);
        }

        /// <summary>Give back the inventory that <paramref name="exits"/> hold reserved at the venue. Free inventory
        /// no longer says how much of it others reserve, so the balances behind it are used, and the account is
        /// asked only when the portfolio came without them.</summary>
        private async Task<RiskPortfolioState> WithoutExitsAsync(RiskPortfolioState portfolio, TradeProposal proposal,
            IReadOnlyList<RestingClose> exits, CancellationToken ct)
        {
            if (exits.Count == 0 || proposal.Side != OrderSide.Sell || instruments.Resolve(proposal.InstrumentId, proposal.Venue) is not { } instrument
                || venues.Resolve(proposal.Venue, proposal.Environment) is not { Capabilities.Exposure: ExposureKind.Inventory } adapter) return portfolio;
            string accountKey = RiskPortfolioState.AccountKey(proposal.Venue, proposal.Environment);
            portfolio.Accounts.TryGetValue(accountKey, out var state);
            var (balances, reservations) = (state?.Inventory, state?.Reserved);
            if (balances == null || reservations == null)
            {
                // Left as they are, the figures refuse the close and nothing is cancelled.
                try { var account = await adapter.GetAccountAsync(ct); (balances, reservations) = (account.Inventory, account.Reserved); }
                catch (Exception) when (!ct.IsCancellationRequested) { return portfolio; }
            }

            string? key = new[] { instrument.MappingFor(proposal.Venue)?.VenueSymbol, instrument.BaseAsset }
                .FirstOrDefault(k => !string.IsNullOrEmpty(k) && balances.ContainsKey(k));
            if (key == null) return portfolio;
            decimal reserved = Math.Max(0m, reservations.GetValueOrDefault(key) - exits.Sum(e => e.Quantity));
            decimal free = Math.Max(0m, balances[key] - reserved);
            Dictionary<string, decimal> With(Dictionary<string, decimal> inventory)
                => new(inventory, StringComparer.OrdinalIgnoreCase) { [key] = free };

            if (state == null) return portfolio with { FreeInventory = With(portfolio.FreeInventory) };
            return portfolio with
            {
                Accounts = new Dictionary<string, RiskAccountState>(portfolio.Accounts, StringComparer.OrdinalIgnoreCase)
                {
                    [accountKey] = new RiskAccountState { FreeInventory = With(state.FreeInventory), AvailableFunds = state.AvailableFunds, Currency = state.Currency, ReservedUnknown = state.ReservedUnknown }
                }
            };
        }

        /// <summary>
        /// What is left of each position to close: the held quantity less every close already approved or
        /// sent, one with an unproven outcome included. Two closes of the same holding would otherwise both
        /// count as reducing it, and the second would open the other side past every control. A close still
        /// waiting for approval holds nothing back; it is measured again when it is approved.
        /// </summary>
        private static Dictionary<string, decimal> LessSentCloses(IReadOnlyDictionary<string, decimal> held, IEnumerable<FirmOrder> pending)
        {
            var left = new Dictionary<string, decimal>(held, StringComparer.OrdinalIgnoreCase);
            foreach (var o in pending.Where(o => o.State != FirmOrderState.AwaitingApproval && o.RemainingQuantity > 0m))
            {
                string key = HeldKey(o.InstrumentId, o.Venue, o.Environment);
                if (!left.TryGetValue(key, out var quantity) || quantity == 0m) continue;
                if (o.Side == (quantity > 0m ? OrderSide.Sell : OrderSide.Buy))
                    left[key] = Math.Sign(quantity) * Math.Max(0m, Math.Abs(quantity) - o.RemainingQuantity);
            }
            return left;
        }

        /// <summary>
        /// Whether a stored order would still only close what is held if it were sent now, which is what lets
        /// it past safe mode and the kill switches. Read from the book at that moment: the position may have
        /// been closed since the decision. Orders not sent yet are not counted against it, because a
        /// venue's submissions go one at a time and each is measured in its turn.
        /// </summary>
        private async Task<bool> StillReducesAsync(FirmOrder order, CancellationToken ct)
        {
            if (order.StopLossPrice.HasValue || order.TakeProfitPrice.HasValue || order.Quantity <= 0m) return false;
            string key = HeldKey(order.InstrumentId, order.Venue, order.Environment);
            await bookingLock.WaitAsync(ct);
            try
            {
                decimal held = ledger.Positions
                    .Where(p => string.Equals(HeldKey(p.InstrumentId, p.Venue, p.Environment), key, StringComparison.OrdinalIgnoreCase))
                    .Sum(p => p.Closable);
                var sent = (await orderRepo.ListByStateAsync(new[]
                {
                    FirmOrderState.Submitting, FirmOrderState.Acknowledged, FirmOrderState.Working,
                    FirmOrderState.PartiallyFilled, FirmOrderState.Unknown
                }, 2000, ct)).Where(o => o.Id != order.Id && !IsSettledIgDeal(o));
                decimal left = LessSentCloses(new Dictionary<string, decimal> { [key] = held }, sent)[key];
                return order.Side == (left > 0m ? OrderSide.Sell : OrderSide.Buy) && order.Quantity <= Math.Abs(left);
            }
            finally { bookingLock.Release(); }
        }

        /// <summary>An acknowledged IG deal never rests, so an old one is not waiting to become
        /// exposure: its holding is already in the book, only the order's own record is unsettled.</summary>
        private static bool IsSettledIgDeal(FirmOrder order) => order.Venue == VenueId.IG && order.IsLive
            && DateTime.UtcNow - (order.AcknowledgedUtc ?? order.CreatedUtc) > IgDealPendingWindow;

        /// <summary>How <see cref="AddWorkingOrders"/> looks up a held quantity.</summary>
        public static string HeldKey(string instrumentId, VenueId venue, TradingEnvironment environment)
            => $"{instrumentId}|{venue}|{environment}";

        /// <summary>
        /// Add pending orders to a portfolio. Orders on the proposal's own side are added to instrument
        /// and net exposure in full, and opposite-side orders are left out of both, because a resting
        /// order that never fills must not make room for a new one. Gross and venue exposure take only
        /// the part of an order that exceeds the position it closes. <paramref name="held"/> is the
        /// signed quantity per <see cref="HeldKey"/>, not the portfolio's per-instrument exposure,
        /// which pools venues and environments: a paper holding must not excuse a live short.
        /// </summary>
        public static RiskPortfolioState AddWorkingOrders(RiskPortfolioState portfolio, IReadOnlyList<FirmOrder> pending,
            TradeProposal proposal, IReadOnlyDictionary<string, decimal>? held = null)
        {
            if (pending.Count == 0) return portfolio;

            var byInstrument = new Dictionary<string, decimal>(portfolio.ExposureByInstrument, StringComparer.OrdinalIgnoreCase);
            var byVenue = new Dictionary<VenueId, decimal>(portfolio.ExposureByVenue);
            decimal gross = portfolio.GrossExposure, net = portfolio.NetExposure;
            // What is left of each position for further closing orders to close.
            var closable = held == null
                ? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, decimal>(held, StringComparer.OrdinalIgnoreCase);

            foreach (var o in pending.Where(o => o.RemainingQuantity > 0m))
            {
                decimal price = Math.Abs(o.LimitPrice ?? o.DecisionPrice);
                if (price == 0m) continue;
                int direction = o.Side == OrderSide.Buy ? 1 : -1;

                string key = HeldKey(o.InstrumentId, o.Venue, o.Environment);
                decimal closing = 0m;
                if (closable.TryGetValue(key, out var left) && Math.Sign(left) == -direction)
                {
                    closing = Math.Min(o.RemainingQuantity, Math.Abs(left));
                    closable[key] = left + direction * closing;
                }
                decimal added = (o.RemainingQuantity - closing) * price;

                byVenue[o.Venue] = (byVenue.TryGetValue(o.Venue, out var v) ? v : 0m) + added;
                // Gross and net are real-money figures, as the portfolio's own are.
                if (o.Environment == TradingEnvironment.Live) gross += added;
                if (o.Side != proposal.Side) continue;
                decimal signed = direction * o.RemainingQuantity * price;
                byInstrument[o.InstrumentId] = (byInstrument.TryGetValue(o.InstrumentId, out var e) ? e : 0m) + signed;
                if (o.Environment == TradingEnvironment.Live) net += signed;
            }

            return portfolio with
            {
                GrossExposure = gross,
                NetExposure = net,
                ExposureByInstrument = byInstrument,
                ExposureByVenue = byVenue
            };
        }

        private SemaphoreSlim LockFor(string orderId)
            => orderLocks[(StringComparer.Ordinal.GetHashCode(orderId) & int.MaxValue) % orderLocks.Length];

        /// <summary>Bring a caller's copy up to the stored row, keeping the caller's instance so
        /// whoever holds it sees the outcome.</summary>
        private static void CopyState(FirmOrder from, FirmOrder to)
        {
            if (ReferenceEquals(from, to)) return;
            to.State = from.State;
            to.Quantity = from.Quantity;
            to.VenueOrderId = from.VenueOrderId;
            to.FilledQuantity = from.FilledQuantity;
            to.AverageFillPrice = from.AverageFillPrice;
            to.Fees = from.Fees;
            to.FeeCurrency = from.FeeCurrency;
            to.Error = from.Error;
            to.SubmittedUtc = from.SubmittedUtc;
            to.AcknowledgedUtc = from.AcknowledgedUtc;
            to.CompletedUtc = from.CompletedUtc;
            to.ApprovedBy = from.ApprovedBy;
            to.ApprovedUtc = from.ApprovedUtc;
            to.History.Clear();
            to.History.AddRange(from.History);
        }

        // ── construction helpers ──────────────────────────────────────────────────

        private FirmOrder BuildOrder(TradeProposal proposal, RiskDecision decision, IVenueAdapter adapter, decimal? reducesHolding)
        {
            var instrument = instruments.Resolve(proposal.InstrumentId, proposal.Venue);
            string venueSymbol = instrument != null
                ? instruments.VenueSymbolFor(instrument.Id, proposal.Venue)
                : proposal.InstrumentId;

            return new FirmOrder
            {
                Id = Guid.NewGuid().ToString("N"),
                ClientReference = BuildClientReference(proposal),
                ProposalId = proposal.Id,
                RiskDecisionId = decision.Id,
                Venue = proposal.Venue,
                Environment = proposal.Environment,
                AccountId = proposal.AccountId,
                InstrumentId = instrument?.Id ?? proposal.InstrumentId,
                VenueSymbol = venueSymbol,
                Side = proposal.Side,
                Type = proposal.Type,
                Quantity = proposal.Quantity,
                LimitPrice = proposal.LimitPrice,
                StopPrice = proposal.StopPrice,
                StopLossPrice = proposal.StopLossPrice,
                TakeProfitPrice = proposal.TakeProfitPrice,
                StrategyId = proposal.StrategyId,
                StrategyVersion = proposal.StrategyVersion,
                DeploymentId = proposal.DeploymentId,
                DecisionPrice = proposal.DecisionPrice,
                ReducesHolding = reducesHolding
            };
        }

        /// <summary>
        /// Derive the idempotency key from the proposal's identity, not from a clock or a random value.
        /// Re-submitting the same proposal therefore produces the same key — and the UNIQUE constraint
        /// on it turns a duplicate submission into a no-op rather than a second live order.
        /// </summary>
        public static string BuildClientReference(TradeProposal proposal)
        {
            string material = string.Join("|", proposal.Id, proposal.InstrumentId, proposal.Venue,
                proposal.Environment, proposal.Side, proposal.Type, proposal.Quantity.ToString("G29"),
                proposal.LimitPrice?.ToString("G29") ?? "-", proposal.AccountId);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            // 18 characters: Kraken takes a cl_ord_id that is not a UUID only as free text of at most
            // 18 characters, and IG takes deal references of up to 30 alphanumerics, so this one key
            // is sent unchanged to both.
            return "OT" + Convert.ToHexString(hash)[..16];
        }

        private static RiskDecision Reject(RiskDecision decision) => new()
        {
            Id = decision.Id,
            ProposalId = decision.ProposalId,
            Verdict = RiskVerdict.Rejected,
            DecidedUtc = decision.DecidedUtc,
            Rules = decision.Rules,
            ProjectedGrossExposure = decision.ProjectedGrossExposure,
            ProjectedNetExposure = decision.ProjectedNetExposure,
            ProjectedVenueExposure = decision.ProjectedVenueExposure,
            ReducesExposure = decision.ReducesExposure
        };

        private static RiskDecision WithRule(RiskDecision decision, RiskRuleResult rule)
        {
            decision.Rules.Add(rule);
            return decision;
        }
    }
}
