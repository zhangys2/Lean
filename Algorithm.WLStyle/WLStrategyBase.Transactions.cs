/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Generic;
using System.Linq;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Fills;
using QuantConnect.Securities;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>Opaque intent identifier returned by <see cref="WLStrategyBase.QueueWLTrade"/>.</summary>
    public readonly record struct WLIntentId(long Value);

    /// <summary>Lifecycle states for a queued WL trade intent.</summary>
    public enum WLIntentStatus
    {
        Queued,
        // The submit call is in flight. A provisional binding: order events and a cancel
        // delivered synchronously inside SubmitOrderRequest are attributed to this intent
        // before the ticket-to-intent mapping exists.
        Submitting,
        Submitted,
        Partial,
        Filled,
        Canceled,
        Expired,
        Invalid,
        BrokerVeto,
        Nsf
    }

    /// <summary>Whether the intent opens or closes risk.</summary>
    public enum WLIntentSide
    {
        Entry,
        Exit
    }

    /// <summary>
    /// Snapshot of one intent visible to strategy code. <see cref="CancelPending"/> is true only
    /// when Lean has accepted a cancel request; its exit quantity stays reserved until the
    /// terminal event, and a failed cancel leaves the intent working. A caller's request made
    /// while the submit call is in flight is held separately and not shown as pending: there is
    /// no ticket for Lean to acknowledge until the call returns and the parent is bound.
    /// </summary>
    public sealed record WLIntentState(
        WLIntentId Id,
        WLIntentStatus Status,
        int? OrderId,
        WLAdmissionReason? AdmissionReason,
        bool CancelPending = false);

    /// <summary>Opt-in transaction configuration. Defaults keep native <c>PlaceTrade</c> behavior.</summary>
    public sealed record WLTransactionOptions(
        WLPortfolioRules PortfolioRules,
        int EntryExpiryBars = 1,
        decimal? EntryVolumePercent = null);

    /// <summary>Per-trade specification submitted through <see cref="WLStrategyBase.QueueWLTrade"/>.</summary>
    public sealed record WLTradeIntent(
        WLIntentSide Side,
        TransactionType TransactionType,
        OrderType OrderType,
        decimal? Quantity = null,
        WLSizeRule? SizeRule = null,
        WLBasisPrice BasisPrice = WLBasisPrice.SignalClose,
        decimal LimitPrice = 0m,
        decimal StopPrice = 0m,
        decimal? RiskStop = null,
        decimal? BracketTakeProfit = null,
        decimal? BracketStopLoss = null,
        decimal? BracketStopLimit = null,
        decimal Weight = 0m,
        string Tag = "",
        /// <summary>First dispatch slice id (bar EndTime ticks) at or after which the intent may be submitted; 0 disables deferral. Unsupported for MOO/MOC.</summary>
        long DeferredSliceId = 0);

    /// <summary>Marks WL transaction orders for fill admission and brokerage guards.</summary>
    public sealed class WLOrderProperties : OrderProperties, IWLTransactionOrderMarker
    {
        public WLOrderProperties(
            long intentId,
            DateTime signalUtcTime,
            DateTime submittedLocalTime,
            bool nextOpenFill,
            bool protectiveChild = false,
            int parentOrderId = 0)
        {
            IntentId = intentId;
            SignalUtcTime = signalUtcTime;
            SubmittedLocalTime = submittedLocalTime;
            NextOpenFill = nextOpenFill;
            ProtectiveChild = protectiveChild;
            ParentOrderId = parentOrderId;
        }

        public long IntentId { get; }
        public DateTime SignalUtcTime { get; }
        public DateTime SubmittedLocalTime { get; }
        public bool NextOpenFill { get; }
        public bool ProtectiveChild { get; set; }
        public int ParentOrderId { get; set; }

        public override IOrderProperties Clone()
        {
            return (WLOrderProperties)MemberwiseClone();
        }
    }

    public abstract partial class WLStrategyBase : IBacktestFillAdmission
    {
        private WLPortfolioAdmission _wlAdmission;
        private WLTransactionOptions _wlOptions;
        private long _wlNextIntentId = 1;
        private long _wlSliceId;
        // The bar whose execution admissions share one MaxEntriesPerBar bucket. Distinct from
        // _wlSliceId, which remains the signal slice used by the T3 emitted-signal rule.
        private long _wlExecutionSliceId;
        private bool _wlTransactionsEnabled;
        private bool _wlWithinSignalSlice;
        private readonly List<WLQueuedIntent> _wlQueued = new();
        private readonly List<WLQueuedIntent> _wlFrozen = new();
        private readonly Dictionary<long, WLQueuedIntent> _wlIntents = new();
        private readonly Dictionary<int, long> _wlOrderToIntent = new();
        // Active exit reservations only: the row is removed on a terminal release, so a
        // repeated or late event for an id already gone is a no-op. Booked cumulative fills
        // are kept on the row so a duplicate partial event cannot consume quantity twice.
        private readonly Dictionary<long, WLExitReservation> _wlExitLedger = new();
        // Sum of the active ledger rows per symbol, maintained by the same reserve, consume
        // and release operations, so per-exit sizing does not scan every reservation.
        private readonly Dictionary<Symbol, decimal> _wlExitReservedBySymbol = new();
        private readonly Dictionary<Symbol, List<(OrderTicket Ticket, DateTime SubmittedLocalTime, int BarsSeen, int ExpiryBars)>> _wlExpiring = new();
        private readonly HashSet<int> _wlParentFilledThisScan = new();
        private readonly List<int> _wlDeferredCancels = new();
        private readonly List<(WLQueuedIntent Parent, decimal FillQuantity, int OrderId)> _wlDeferredBrackets = new();
        private long _wlSignalSliceId = long.MinValue;
        private int _wlSignalSlots;

        /// <summary>Enables the WL transaction queue for this strategy instance.</summary>
        protected void EnableWLTransactions(WLTransactionOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.PortfolioRules.Validate();
            if (options.EntryExpiryBars < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "Entry expiry cannot be negative.");
            }

            _wlOptions = options;
            _wlAdmission = new WLPortfolioAdmission(options.PortfolioRules);
            _wlAdmission.Apply(this);
            _wlTransactionsEnabled = true;
            foreach (var security in Securities.Values)
            {
                EnsureWlFillModel(security.Symbol);
            }
        }

        /// <summary>
        /// Queues one trade for the end of the current signal slice. Requires opt-in. The caller info
        /// is recorded against the order this intent becomes, so a queued entry names the strategy
        /// line that queued it just like <c>PlaceTrade</c> names its own call.
        /// </summary>
        protected WLIntentId QueueWLTrade(
            BarHistory bars,
            WLTradeIntent intent,
            [System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = "",
            [System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = 0)
        {
            EnsureTransactionsEnabled();
            ArgumentNullException.ThrowIfNull(bars);
            ArgumentNullException.ThrowIfNull(intent);
            if (!_wlWithinSignalSlice)
            {
                throw new InvalidOperationException("QueueWLTrade is only valid during the signal slice.");
            }

            if (intent.Side == WLIntentSide.Exit
                && intent.OrderType is OrderType.MarketOnOpen or OrderType.MarketOnClose)
            {
                throw new ArgumentException("Exits cannot use market-on-open or market-on-close.", nameof(intent));
            }

            if (intent.DeferredSliceId != 0
                && intent.OrderType is OrderType.MarketOnOpen or OrderType.MarketOnClose)
            {
                throw new ArgumentException(
                    "DeferredSliceId is not supported for market-on-open or market-on-close orders.", nameof(intent));
            }

            if (intent.Side == WLIntentSide.Entry
                && intent.OrderType is OrderType.MarketOnOpen or OrderType.MarketOnClose
                && intent.BasisPrice == WLBasisPrice.NextRealOpen)
            {
                throw new ArgumentException("Next-open sizing is prohibited for market-on-open and market-on-close entries.", nameof(intent));
            }

            if (_wlOptions.EntryVolumePercent.HasValue
                && intent.Side == WLIntentSide.Entry
                && intent.OrderType is not (OrderType.Market or OrderType.Limit or OrderType.StopMarket or OrderType.StopLimit))
            {
                throw new ArgumentException("Entry-bar volume caps apply only to intraday entry types.", nameof(intent));
            }

            if (intent.Quantity is null or <= 0m && intent.SizeRule is null)
            {
                throw new ArgumentException("Supply a positive quantity or a size rule.", nameof(intent));
            }

            var id = _wlNextIntentId++;
            var queued = new WLQueuedIntent(
                id,
                bars.Symbol,
                intent,
                EmissionIndex: _wlQueued.Count,
                bars.DateTimes[bars.Count - 1],
                RequestedDeferralSliceId: intent.DeferredSliceId,
                Source: OrderSourceOf(callerFilePath, callerLineNumber));
            _wlQueued.Add(queued);
            _wlIntents[id] = queued with { Status = WLIntentStatus.Queued };
            return new WLIntentId(id);
        }

        /// <summary>Reads the current lifecycle snapshot for one intent.</summary>
        protected WLIntentState GetWLIntent(WLIntentId id)
        {
            EnsureTransactionsEnabled();
            if (!_wlIntents.TryGetValue(id.Value, out var intent))
            {
                throw new KeyNotFoundException($"Unknown WL intent {id.Value}.");
            }

            return ToState(intent);
        }

        /// <summary>Requests cancellation of a queued or working intent.</summary>
        protected bool CancelWLIntent(WLIntentId id)
        {
            EnsureTransactionsEnabled();
            if (!_wlIntents.TryGetValue(id.Value, out var intent))
            {
                return false;
            }

            if (intent.Status is WLIntentStatus.Filled or WLIntentStatus.Nsf or WLIntentStatus.BrokerVeto
                or WLIntentStatus.Invalid or WLIntentStatus.Expired or WLIntentStatus.Canceled)
            {
                return false;
            }

            if (intent.Status == WLIntentStatus.Queued)
            {
                _wlQueued.RemoveAll(item => item.Id == id.Value);
                // A signal-close intent is already reserved at freeze even though no order
                // exists to cancel. Give both reservations back to the caller.
                ReleaseExitReservation(intent);
                _wlAdmission.Release(id.Value);
                _wlIntents[id.Value] = intent with { Status = WLIntentStatus.Canceled };
                return true;
            }

            if (intent.SubmitInFlight)
            {
                // SubmitOrderRequest has not returned yet. An inline event may already have
                // moved the intent to Partial (or even a terminal state), but no ticket cancel
                // belongs to this window: the ticket is not bound until the call returns. Keep
                // the request separate from CancelRequested so it cannot look like Lean's own
                // pending cancel, and retain both reservations.
                _wlIntents[id.Value] = intent with { DeferredCancel = true };
                return true;
            }

            if (intent.Status == WLIntentStatus.Submitting)
            {
                // An uncertain exceptional return can leave Submitting with no live submit
                // call to drain the request. Keep the reserve and record the request; its
                // terminal event, when one arrives, decides the disposition.
                _wlIntents[id.Value] = intent with { DeferredCancel = true };
                return true;
            }

            var ticket = intent.OrderId is int orderId ? Transactions.GetOrderTicket(orderId) : null;
            if (ticket == null)
            {
                // No order exists, so no terminal event will ever release the reservation.
                ReleaseExitReservation(intent);
                _wlAdmission.Release(id.Value);
                _wlIntents[id.Value] = intent with { Status = WLIntentStatus.Canceled };
                return true;
            }

            if (ticket.Status.IsClosed())
            {
                // Lean has closed the order; its terminal event releases the reservation.
                return false;
            }

            // A working order is canceled only when Lean says so. The exit row stays reserved
            // until the terminal Canceled event: the cancel can still fail, or a fill can beat
            // the acknowledgment, and a replacement sized against freed capacity could reverse.
            var response = ticket.Cancel("WL intent canceled.");
            // A cancel already in flight (an expiry's, or an earlier request) is the same request.
            var accepted = !response.IsError || response.ErrorCode == OrderResponseErrorCode.RequestCanceled;

            // ticket.Cancel can deliver CancelPending, Canceled or a fill before it returns.
            // Work from the live state so this stale snapshot cannot overwrite a newer one.
            if (!_wlIntents.TryGetValue(id.Value, out var live)
                || live.Status is not (WLIntentStatus.Submitted or WLIntentStatus.Partial))
            {
                return accepted;
            }

            if (!accepted)
            {
                // Lean refused (for example the order is still New): it stays working and reserved.
                return false;
            }

            // Buying power is released at the request, as expiry does: an entry fill that beats
            // the acknowledgment is re-checked by AdmitFill. Exit quantity has no such gate.
            _wlAdmission.Release(id.Value);
            _wlIntents[id.Value] = live with { CancelRequested = true };
            return true;
        }

        /// <summary>Quantity still reserved for one intent; zero when it has no live row.</summary>
        protected decimal WlRemainingQuantity(WLIntentId id)
        {
            EnsureTransactionsEnabled();
            return _wlAdmission.RemainingQuantity(id.Value);
        }

        /// <summary>Exposure still reserved across every pending entry, including fee estimates.</summary>
        protected decimal WlReservedExposure
        {
            get
            {
                EnsureTransactionsEnabled();
                return _wlAdmission.ReservedExposure;
            }
        }

        /// <summary>Returns retained NSF hypotheticals for a symbol. Empty when retention is off.</summary>
        protected IReadOnlyList<WLNsfPosition> OpenWLNsfPositions(BarHistory bars)
        {
            EnsureTransactionsEnabled();
            ArgumentNullException.ThrowIfNull(bars);
            return _wlAdmission.OpenNsf(bars.Symbol);
        }

        /// <summary>Drops a retained NSF hypothetical without submitting an order.</summary>
        protected bool CloseWLNsfPosition(WLIntentId id)
        {
            EnsureTransactionsEnabled();
            return _wlAdmission.CloseNsf(id.Value);
        }

        bool IBacktestFillAdmission.AdmitFill(Order order, in OrderEvent candidate)
        {
            if (!_wlTransactionsEnabled || order.Properties is not WLOrderProperties marker)
            {
                return true;
            }

            if (candidate.FillQuantity == 0m || marker.ProtectiveChild)
            {
                return true;
            }

            if (!_wlIntents.TryGetValue(marker.IntentId, out var intent))
            {
                return true;
            }

            var gate = intent.Planned.Side == WLIntentSide.Exit ? WLAdmissionGate.Exit : WLAdmissionGate.Entry;
            var security = Securities[order.Symbol];
            var exposure = Math.Abs(candidate.FillQuantity) * candidate.FillPrice * security.QuoteCurrency.ConversionRate
                * security.SymbolProperties.ContractMultiplier;
            if (security.Type == SecurityType.Future)
            {
                exposure = Math.Abs(security.BuyingPowerModel.GetInitialMarginRequirement(security, candidate.FillQuantity));
            }

            var fee = candidate.OrderFee.Value.Amount;
            // Re-check this fill against the live reservation. A partial keeps the unfilled lots;
            // a veto stays reserved until PublishTerminalNonFill, because the order is still working until then.
            var context = BuildAdmissionContext(
                intent,
                security,
                Math.Abs(candidate.FillQuantity),
                exposure,
                fee,
                WLAdmissionPhase.Execution,
                gate);
            var decision = _wlAdmission.Evaluate(context);
            if (decision.Admitted)
            {
                return true;
            }

            PublishTerminalNonFill(order, intent, decision.Reason);
            return false;
        }

        private void PromoteDeferredFillForwardSignals(Slice slice)
        {
            var promoted = new List<WLQueuedIntent>();
            foreach (var intent in _wlIntents.Values.ToList())
            {
                if (intent.SliceId != 0 || intent.Status != WLIntentStatus.Queued)
                {
                    continue;
                }

                if (!slice.Bars.TryGetValue(intent.Symbol, out var bar) || bar.IsFillForward)
                {
                    continue;
                }

                // Check the caller's deferral before promotion sizes or reserves anything.
                // The clock is this dispatch bar's slice id, inclusive: a gap with no data
                // at the target id simply waits for the first later eligible bar.
                if (intent.RequestedDeferralSliceId > 0 && slice.Time.Ticks < intent.RequestedDeferralSliceId)
                {
                    continue;
                }

                var security = Securities[intent.Symbol];
                var nextOpenFill = intent.Planned.OrderType == OrderType.Market
                    && intent.Planned.BasisPrice == WLBasisPrice.NextRealOpen;
                promoted.Add(intent with
                {
                    SliceId = slice.Time.Ticks,
                    SignalUtc = slice.Time.ConvertToUtc(security.Exchange.TimeZone),
                    // The stale signal is replaced by this real bar. Its start stays strictly
                    // before its EndTime so a next-open wrapper is eligible on this very bar.
                    SignalBarEnd = nextOpenFill ? bar.Time : bar.EndTime,
                    SizeAtDispatch = false,
                    PromotedFromFillForward = true,
                    FrozenEquity = intent.FrozenEquity ?? Portfolio.TotalPortfolioValue
                });
            }

            promoted.Sort(CompareIntents);
            foreach (var candidate in promoted)
            {
                var bar = slice.Bars[candidate.Symbol];
                // Reserve a signal slot only after this candidate survives admission, so a
                // higher-priority entry that cannot fit leaves the cap for the next one.
                if (candidate.Planned.Side == WLIntentSide.Entry && !SignalSlotAvailable(candidate.SliceId))
                {
                    MarkIntent(candidate with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.MaxSignals);
                    continue;
                }

                // Signal-close is sized at the real bar's executable close; next-open at its
                // open. Both marks come from the bar being dispatched, never a later one.
                var basis = candidate.Planned.BasisPrice == WLBasisPrice.NextRealOpen ? bar.Open : bar.Close;
                if (basis <= 0m)
                {
                    MarkIntent(candidate with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.Invalid);
                    continue;
                }

                var entryVolume = candidate.Planned.Side == WLIntentSide.Entry && _wlOptions.EntryVolumePercent.HasValue
                    ? bar.Volume : (decimal?)null;
                if (!TrySizeWithBasis(candidate, basis, entryVolume, out var sized))
                {
                    continue;
                }

                if (sized.SizedQuantity <= 0m)
                {
                    // A promoted size rule that floors to zero is terminal, not retryable on a
                    // later real bar; freeze gives the same disposition to a zero-size entry.
                    MarkIntent(sized with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.Invalid);
                    continue;
                }

                _wlIntents[sized.Id] = sized with { Status = WLIntentStatus.Queued };
                if (!_wlFrozen.Any(item => item.Id == sized.Id))
                {
                    _wlFrozen.Add(sized with { Status = WLIntentStatus.Queued });
                }
            }
        }

        partial void DispatchWLTransactions(Slice slice, ref bool needsOpeningScan)
        {
            _wlExecutionSliceId = slice.Time.Ticks;
            FlushDeferredCancels();
            if (!_wlTransactionsEnabled)
            {
                return;
            }

            _wlParentFilledThisScan.Clear();
            PromoteDeferredFillForwardSignals(slice);
            var due = new List<WLQueuedIntent>();
            foreach (var intent in _wlIntents.Values)
            {
                if (intent.SliceId == 0)
                {
                    continue;
                }

                if (intent.Status is WLIntentStatus.Nsf or WLIntentStatus.Invalid or WLIntentStatus.BrokerVeto
                    or WLIntentStatus.Canceled or WLIntentStatus.Expired or WLIntentStatus.Filled
                    or WLIntentStatus.Submitted or WLIntentStatus.Partial or WLIntentStatus.Submitting)
                {
                    // Submitting survives only when an exceptional submit left the outcome
                    // uncertain. Never retry that submission on a later slice.
                    continue;
                }

                if (!slice.Bars.TryGetValue(intent.Symbol, out var bar) || bar.IsFillForward)
                {
                    continue;
                }

                if (intent.Planned.OrderType is OrderType.MarketOnOpen or OrderType.MarketOnClose)
                {
                    continue;
                }

                // Inclusive boundary on the dispatch clock (this bar's slice id). The signal
                // close is not the clock: a deferral to the opening slice may dispatch there.
                if (intent.RequestedDeferralSliceId > 0 && slice.Time.Ticks < intent.RequestedDeferralSliceId)
                {
                    continue;
                }

                due.Add(intent);
            }

            // Admission happens at submission, so the ticket order must be the freeze order:
            // exits first, then weight descending, ordinal Symbol.ID, then emission sequence.
            // Promoted fill-forward signals and next-open intents are due here too.
            due.Sort(CompareIntents);
            foreach (var intent in due)
            {
                // A submission callback can cancel a later intent in this sorted batch while
                // the earlier ticket is being created. Work from the live snapshot: a stale
                // frozen/queued copy must not resurrect a canceled intent or its reservation.
                if (!_wlIntents.TryGetValue(intent.Id, out var live)
                    || live.Status != WLIntentStatus.Queued || live.SliceId != intent.SliceId)
                {
                    continue;
                }

                var current = live;
                // Promoted fill-forward intents were never admitted at a signal freeze. Admit
                // them here, in the same sorted batch as every other due intent. A signal slot
                // is taken only after submission succeeds, so a rejected winner leaves it free.
                if (current.PromotedFromFillForward && current.Planned.Side == WLIntentSide.Entry)
                {
                    if (!SignalSlotAvailable(current.SliceId))
                    {
                        MarkIntent(current with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.MaxSignals);
                        continue;
                    }

                    var promotedDecision = _wlAdmission.Evaluate(BuildAdmissionContext(
                        current,
                        Securities[current.Symbol],
                        current.SizedQuantity,
                        current.Exposure,
                        current.EstimatedFee,
                        WLAdmissionPhase.Execution,
                        WLAdmissionGate.Entry,
                        slice.Time.Ticks));
                    // The admission context can run a futures margin model, which can cancel.
                    if (!StillQueued(current.Id))
                    {
                        AbandonCanceledDuringSizing(current);
                        continue;
                    }

                    if (!promotedDecision.Admitted)
                    {
                        MarkIntent(current with
                        {
                            Status = promotedDecision.IsNsf ? WLIntentStatus.Nsf : WLIntentStatus.Invalid
                        }, promotedDecision.Reason);
                        continue;
                    }
                }

                if (TrySubmitIntent(current, slice, out var submittedScan))
                {
                    if (current.PromotedFromFillForward && current.Planned.Side == WLIntentSide.Entry)
                    {
                        TakeSignalSlot(current.SliceId);
                    }

                    needsOpeningScan |= submittedScan;
                }
            }

            // Parent fills inside submission must not submit children until this callback returns.
            FlushDeferredCancels();
        }

        partial void ExpireWLOrdersBeforeUserCode(Slice slice)
        {
            _wlExecutionSliceId = slice.Time.Ticks;
            FlushDeferredCancels();
            _wlWithinSignalSlice = _wlTransactionsEnabled;
            if (!_wlTransactionsEnabled)
            {
                return;
            }

            foreach (var pair in slice.Bars)
            {
                if (pair.Value.IsFillForward || !_histories.TryGetValue(pair.Key, out var history))
                {
                    continue;
                }

                ExpireWlConditionalOrders(history, pair.Value);
            }
        }

        partial void CloseWLSignals(Slice slice)
        {
            _wlExecutionSliceId = slice.Time.Ticks;
            FlushDeferredCancels();
            if (!_wlTransactionsEnabled)
            {
                _wlWithinSignalSlice = false;
                return;
            }

            _wlSliceId = slice.Time.Ticks;
            FreezeQueuedIntents(slice);
            SubmitSessionOrders(slice);
            _wlQueued.Clear();
            _wlWithinSignalSlice = false;
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (!_wlTransactionsEnabled || orderEvent.OrderId == 0)
            {
                return;
            }

            if (!_wlOrderToIntent.TryGetValue(orderEvent.OrderId, out var intentId))
            {
                if (Transactions.GetOrderById(orderEvent.OrderId)?.Properties is not WLOrderProperties marker)
                {
                    return;
                }

                intentId = marker.IntentId;
                _wlOrderToIntent[orderEvent.OrderId] = intentId;
            }

            if (!_wlIntents.TryGetValue(intentId, out var intent))
            {
                return;
            }

            // A protective child and any other order of this intent belong to the strategy call that
            // created the intent, so an exit the framework submitted still names that call.
            RecordOrderSource(orderEvent.OrderId, intent.Source);

            var protective = Transactions.GetOrderById(orderEvent.OrderId)?.Properties is WLOrderProperties { ProtectiveChild: true };
            if (orderEvent.Status == OrderStatus.Filled || orderEvent.Status == OrderStatus.PartiallyFilled)
            {
                var live = intent;
                // Bracket children share the parent intent, whose reservation was already released.
                if (!protective && orderEvent.FillQuantity != 0m)
                {
                    if (live.Status is WLIntentStatus.Queued or WLIntentStatus.Submitting or WLIntentStatus.Submitted
                        or WLIntentStatus.Partial or WLIntentStatus.Expired)
                    {
                        // A released or terminal reservation has no remainder to consume; the base
                        // lifecycle can still deliver fills after a veto or bracket close.
                        // Expired entries are re-admitted by AdmitFill on a late fill: consume
                        // that freshly booked capacity so it cannot survive the cancel ack.
                        // Book the ticket's cumulative fill, not the event increment: an increment
                        // delivered twice still fits the remainder and would be booked twice.
                        var cumulative = CumulativeFill(orderEvent);
                        var newlyBooked = cumulative - live.BookedQuantity;
                        if (newlyBooked > 0m)
                        {
                            // A cumulative total can overshoot the row, when a fill the admission
                            // never reserved is booked. Consume what is left, as ConsumeExitFill
                            // does for exits, and keep the total so a replay stays a no-op.
                            var booked = Math.Min(newlyBooked, _wlAdmission.RemainingQuantity(intentId));
                            if (booked > 0m)
                            {
                                try
                                {
                                    _wlAdmission.NotePartialFill(intentId, booked);
                                }
                                catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
                                {
                                    // No live reservation: the base lifecycle can still deliver
                                    // fills after a veto or bracket close.
                                }
                            }

                            live = live with { BookedQuantity = cumulative };
                        }
                    }

                    // A live exit row consumes booked fills whatever the displayed disposition:
                    // after a failed expiry cancel the order is still working and filling.
                    ConsumeExitFill(intentId, orderEvent.OrderId);
                }

                if (protective)
                {
                    return;
                }

                if (orderEvent.Status == OrderStatus.Filled)
                {
                    _wlAdmission.Release(intentId);
                    ReleaseExitReservation(intent);
                    live = live with
                    {
                        Status = WLIntentStatus.Filled,
                        OrderId = orderEvent.OrderId
                    };
                    _wlIntents[intentId] = live;
                    _wlParentFilledThisScan.Add(orderEvent.OrderId);
                    var parentOrder = Transactions.GetOrderById(orderEvent.OrderId);
                    if (parentOrder?.Contingency == null)
                    {
                        _wlDeferredBrackets.Add((live, orderEvent.FillQuantity, orderEvent.OrderId));
                    }
                }
                else
                {
                    _wlIntents[intentId] = live with
                    {
                        Status = WLIntentStatus.Partial,
                        OrderId = orderEvent.OrderId
                    };
                }

                return;
            }

            if (orderEvent.Status == OrderStatus.CancelPending)
            {
                // A native ticket.Cancel is pending too. Mark it; the row stays reserved.
                if (!protective && !intent.CancelRequested
                    && intent.Status is WLIntentStatus.Submitting or WLIntentStatus.Submitted or WLIntentStatus.Partial)
                {
                    _wlIntents[intentId] = intent with { CancelRequested = true };
                }

                return;
            }

            if (intent.Status == WLIntentStatus.Partial
                && intent.AdmissionReason is WLAdmissionReason.BuyingPower or WLAdmissionReason.MaxOpen or WLAdmissionReason.BrokerVeto
                && orderEvent.Status is OrderStatus.Canceled or OrderStatus.Invalid)
            {
                // The brokerage publishes a zero-fill cancel after a rejected remainder.
                return;
            }

            if (orderEvent.Status == OrderStatus.Canceled)
            {
                // An expiry whose order filled partly before this acknowledgment is still an
                // expiry. A terminal Filled reports the fill instead and is not reached here.
                var expired = intent.ExpiryRequested
                    && intent.Status is WLIntentStatus.Expired or WLIntentStatus.Partial;
                var terminalDisposition = expired || intent.Status is WLIntentStatus.Nsf or WLIntentStatus.BrokerVeto
                    or WLIntentStatus.Invalid or WLIntentStatus.Expired;
                if (!terminalDisposition)
                {
                    _wlAdmission.Evaluate(BuildAdmissionContext(intent, Securities[intent.Symbol], intent.SizedQuantity,
                        0m, 0m, WLAdmissionPhase.Execution, WLAdmissionGate.Canceled));
                }

                // Expiry and CancelWLIntent record their request before Lean drains it. This
                // acknowledgment releases the live remainder; a no-op once the row is gone.
                ReleaseExitReservation(intent);
                if (expired)
                {
                    // A late fill on an expired entry is re-admitted by AdmitFill. The
                    // partial-fill path consumes what it can; this terminal acknowledgment
                    // is the last chance to drop any residual buying-power reservation.
                    _wlAdmission.Release(intentId);
                    if (intent.Status != WLIntentStatus.Expired)
                    {
                        _wlIntents[intentId] = intent with { Status = WLIntentStatus.Expired, OrderId = orderEvent.OrderId };
                    }
                    return;
                }

                if (terminalDisposition)
                {
                    return;
                }

                _wlIntents[intentId] = intent with { Status = WLIntentStatus.Canceled, OrderId = orderEvent.OrderId };
                return;
            }

            if (orderEvent.Status == OrderStatus.Invalid)
            {
                var gate = intent.HadExecutablePrice ? WLAdmissionGate.Invalid : WLAdmissionGate.BrokerVeto;
                _wlAdmission.Evaluate(BuildAdmissionContext(intent, Securities[intent.Symbol], intent.SizedQuantity,
                    0m, 0m, WLAdmissionPhase.Execution, gate));
                ReleaseExitReservation(intent);
                _wlIntents[intentId] = intent with
                {
                    Status = gate == WLAdmissionGate.BrokerVeto ? WLIntentStatus.BrokerVeto : WLIntentStatus.Invalid,
                    OrderId = orderEvent.OrderId
                };
            }
        }

        /// <summary>
        /// The order's cumulative filled quantity, or the event increment while no ticket is
        /// bound. Entry fills are booked against this total, so a replayed event is a no-op.
        /// </summary>
        private decimal CumulativeFill(OrderEvent orderEvent)
        {
            var ticket = Transactions.GetOrderTicket(orderEvent.OrderId);
            return ticket != null ? Math.Abs(ticket.QuantityFilled) : Math.Abs(orderEvent.FillQuantity);
        }

        /// <summary>
        /// The documented competition order, shared by the signal freeze and due dispatch so a
        /// promoted or deferred intent cannot overtake a higher-priority ticket.
        /// </summary>
        private static int CompareIntents(WLQueuedIntent left, WLQueuedIntent right)
        {
            var exit = (left.Planned.Side == WLIntentSide.Exit ? 0 : 1)
                .CompareTo(right.Planned.Side == WLIntentSide.Exit ? 0 : 1);
            if (exit != 0)
            {
                return exit;
            }

            var weight = right.Planned.Weight.CompareTo(left.Planned.Weight);
            if (weight != 0)
            {
                return weight;
            }

            var symbol = string.Compare(left.Symbol.ID.ToString(), right.Symbol.ID.ToString(), StringComparison.Ordinal);
            if (symbol != 0)
            {
                return symbol;
            }

            return left.EmissionIndex.CompareTo(right.EmissionIndex);
        }

        private bool SignalSlotAvailable(long sliceId)
        {
            ResetSignalSlots(sliceId);
            var maxSignals = _wlOptions.PortfolioRules.MaxSignalsPerBar;
            return maxSignals <= 0 || _wlSignalSlots < maxSignals;
        }

        private void TakeSignalSlot(long sliceId)
        {
            ResetSignalSlots(sliceId);
            _wlSignalSlots++;
        }

        private void ResetSignalSlots(long sliceId)
        {
            if (sliceId != _wlSignalSliceId)
            {
                _wlSignalSliceId = sliceId;
                _wlSignalSlots = 0;
            }
        }

        private void FreezeQueuedIntents(Slice slice)
        {
            if (_wlQueued.Count == 0)
            {
                return;
            }

            var ordered = _wlQueued
                .OrderBy(item => item, Comparer<WLQueuedIntent>.Create(CompareIntents))
                .ToList();

            foreach (var item in ordered)
            {
                if (!_histories.TryGetValue(item.Symbol, out var history))
                {
                    MarkIntent(item with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.Invalid);
                    continue;
                }

                var idx = history.Count - 1;
                if (history.FillForward[idx])
                {
                    // A fill-forward close is stale. Keep the signal unsized and promote it
                    // when the next real bar is dispatched.
                    _wlIntents[item.Id] = item with { Status = WLIntentStatus.Queued, SliceId = 0 };
                    continue;
                }

                if (!TrySizeIntent(history, item, out var sized))
                {
                    continue;
                }

                if (sized.Planned.Side == WLIntentSide.Entry && !SignalSlotAvailable(_wlSliceId))
                {
                    MarkIntent(sized with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.MaxSignals);
                    continue;
                }

                if (sized.SizeAtDispatch)
                {
                    var deferredSize = sized with
                    {
                        Status = WLIntentStatus.Queued,
                        SignalUtc = UtcTime,
                        SliceId = _wlSliceId,
                        FrozenEquity = sized.FrozenEquity ?? Portfolio.TotalPortfolioValue
                    };
                    if (sized.Planned.Side == WLIntentSide.Entry)
                    {
                        TakeSignalSlot(_wlSliceId);
                    }

                    _wlFrozen.Add(deferredSize);
                    _wlIntents[sized.Id] = deferredSize;
                    continue;
                }

                var signalGate = sized.Planned.Side == WLIntentSide.Exit ? WLAdmissionGate.Exit : WLAdmissionGate.Entry;
                var security = Securities[sized.Symbol];
                var decision = _wlAdmission.Evaluate(BuildAdmissionContext(
                    sized,
                    security,
                    sized.SizedQuantity,
                    sized.Exposure,
                    sized.EstimatedFee,
                    WLAdmissionPhase.Signal,
                    signalGate));
                // Sizing and the admission context can run user models (fees, futures margin)
                // that cancel this intent. The cancel wins; nothing it released is re-reserved.
                if (!StillQueued(sized.Id))
                {
                    AbandonCanceledDuringSizing(sized);
                    continue;
                }

                if (!decision.Admitted)
                {
                    ReleaseExitReservation(sized);
                    MarkIntent(sized with { Status = decision.IsNsf ? WLIntentStatus.Nsf : WLIntentStatus.Invalid }, decision.Reason);
                    continue;
                }

                if (sized.SizedQuantity == 0m)
                {
                    MarkIntent(sized with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.Invalid);
                    continue;
                }

                if (sized.Planned.Side == WLIntentSide.Entry)
                {
                    TakeSignalSlot(_wlSliceId);
                }

                _wlFrozen.Add(sized with { Status = WLIntentStatus.Queued, SignalUtc = UtcTime, SliceId = _wlSliceId });
                _wlIntents[sized.Id] = sized with { Status = WLIntentStatus.Queued, SignalUtc = UtcTime, SliceId = _wlSliceId };
            }
        }

        private bool TrySizeIntent(BarHistory history, WLQueuedIntent item, out WLQueuedIntent sized)
        {
            sized = item;
            var idx = history.Count - 1;
            var close = (decimal)history.Close[idx];
            var wantsNextOpen = item.Planned.BasisPrice == WLBasisPrice.NextRealOpen;
            decimal? nextOpen = null;
            if (wantsNextOpen && idx + 1 < history.Count && !history.FillForward[idx + 1])
            {
                nextOpen = (decimal)history.Open[idx + 1];
            }

            // The signal bar's own open is not the next real bar. Size those intents when that bar is dispatched.
            if (wantsNextOpen && nextOpen is null)
            {
                sized = item with
                {
                    SizeAtDispatch = true,
                    FrozenEquity = item.FrozenEquity ?? Portfolio.TotalPortfolioValue
                };
                return true;
            }

            decimal basis;
            try
            {
                basis = WLPortfolioMarks.Select(close, nextOpen, wantsNextOpen);
            }
            catch (Exception)
            {
                MarkIntent(item with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.Invalid);
                return false;
            }

            decimal? entryVolume = null;
            if (item.Planned.Side == WLIntentSide.Entry && _wlOptions.EntryVolumePercent.HasValue)
            {
                var volumeIndex = nextOpen.HasValue ? idx + 1 : idx;
                entryVolume = (decimal)history.Volume[volumeIndex];
            }

            return TrySizeWithBasis(item, basis, entryVolume, out sized);
        }

        private bool TryResizeAtDispatch(WLQueuedIntent item, Slice slice, out WLQueuedIntent sized)
        {
            sized = item;
            if (!slice.Bars.TryGetValue(item.Symbol, out var bar) || bar.IsFillForward)
            {
                return false;
            }

            if (bar.Open <= 0m)
            {
                MarkIntent(item with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.Invalid);
                return false;
            }

            var entryVolume = _wlOptions.EntryVolumePercent.HasValue ? bar.Volume : (decimal?)null;
            if (!TrySizeWithBasis(item, bar.Open, entryVolume, out sized))
            {
                return false;
            }

            sized = sized with { SizeAtDispatch = false, SignalUtc = item.SignalUtc, SliceId = item.SliceId };
            return true;
        }

        private bool TrySizeWithBasis(WLQueuedIntent item, decimal basis, decimal? entryVolume, out WLQueuedIntent sized)
        {
            sized = item;

            var side = item.Planned.TransactionType is TransactionType.Buy or TransactionType.Cover
                ? WLTradeSide.Long
                : WLTradeSide.Short;
            decimal quantity;
            if (item.Planned.Quantity is decimal explicitQuantity)
            {
                quantity = explicitQuantity;
            }
            else
            {
                var security = Securities[item.Symbol];
                var rule = item.Planned.SizeRule ?? throw new InvalidOperationException("Size rule required.");
                var context = new WLSizeContext(
                    side,
                    item.FrozenEquity ?? Portfolio.TotalPortfolioValue,
                    Portfolio.Cash,
                    basis,
                    item.Planned.RiskStop,
                    security.QuoteCurrency.ConversionRate,
                    security.SymbolProperties.ContractMultiplier,
                    security.Type == SecurityType.Future
                        ? security.BuyingPowerModel.GetInitialMarginRequirement(security, 1)
                        : null,
                    security.SymbolProperties.ContractMultiplier);
                quantity = WLPositionSizing.Calculate(rule, in context);
            }

            if (entryVolume is < 0m)
            {
                throw new InvalidOperationException("Entry-bar volume is not a valid signal input.");
            }

            quantity = WLPositionSizing.Constrain(
                quantity,
                Securities[item.Symbol].SymbolProperties.LotSize,
                null,
                entryVolume,
                entryVolume.HasValue ? _wlOptions.EntryVolumePercent : null);

            if (item.Planned.Side == WLIntentSide.Exit)
            {
                // The size context above can call a user buying-power model (futures margin),
                // which can cancel this very intent. Its cancel found no row to release, so
                // commit one only while the intent is still live; otherwise it is stranded.
                if (!StillQueued(item.Id))
                {
                    return false;
                }

                quantity = ClipExitQuantity(item.Symbol, item.Planned.TransactionType, quantity);
                if (quantity == 0m)
                {
                    MarkIntent(item with { Status = WLIntentStatus.Invalid }, WLAdmissionReason.Invalid);
                    return false;
                }

                ReserveExitQuantity(item, quantity);
            }

            var sizedSecurity = Securities[item.Symbol];
            var exposure = sizedSecurity.Type == SecurityType.Future
                ? Math.Abs(sizedSecurity.BuyingPowerModel.GetInitialMarginRequirement(
                    sizedSecurity, SignedQuantity(item.Planned.TransactionType, quantity)))
                : quantity * basis * sizedSecurity.QuoteCurrency.ConversionRate
                    * sizedSecurity.SymbolProperties.ContractMultiplier;
            var fee = EstimateFee(item.Symbol, quantity, basis);
            // The margin and fee models above run after the row is committed. A cancel from
            // them released it; drop anything left so the canceled intent ends with no row.
            if (!StillQueued(item.Id))
            {
                AbandonCanceledDuringSizing(item);
                return false;
            }

            sized = item with
            {
                SizedQuantity = quantity,
                Exposure = exposure,
                BasisPrice = basis,
                FrozenEquity = item.FrozenEquity ?? Portfolio.TotalPortfolioValue,
                EstimatedFee = fee
            };
            return true;
        }

        /// <summary>True while the live intent is still queued, i.e. no callback canceled or resolved it.</summary>
        private bool StillQueued(long intentId)
        {
            return _wlIntents.TryGetValue(intentId, out var live) && live.Status == WLIntentStatus.Queued;
        }

        /// <summary>Drops whatever sizing or admission committed for an intent a callback canceled.</summary>
        private void AbandonCanceledDuringSizing(WLQueuedIntent intent)
        {
            ReleaseExitReservation(intent);
            _wlAdmission.Release(intent.Id);
        }

        private void SubmitSessionOrders(Slice slice)
        {
            foreach (var intent in _wlFrozen.ToList())
            {
                if (intent.Planned.OrderType is not (OrderType.MarketOnOpen or OrderType.MarketOnClose))
                {
                    continue;
                }

                // _wlFrozen is a snapshot; a callback can cancel the session order before
                // this iteration. Always submit the live, still-queued copy.
                if (!_wlIntents.TryGetValue(intent.Id, out var live)
                    || live.Status != WLIntentStatus.Queued || live.SliceId != _wlSliceId)
                {
                    continue;
                }

                TrySubmitIntent(live, slice, out _);
            }
        }

        private bool TrySubmitIntent(WLQueuedIntent intent, Slice slice, out bool needsScan)
        {
            needsScan = false;
            if (intent.SizeAtDispatch)
            {
                if (!TryResizeAtDispatch(intent, slice, out var resized))
                {
                    return false;
                }

                intent = resized;
                // Sizing can run user callbacks (fees, fill model). A cancel from one of them
                // must not be overwritten by the resized snapshot.
                if (!StillQueued(intent.Id))
                {
                    AbandonCanceledDuringSizing(intent);
                    return false;
                }

                _wlIntents[intent.Id] = intent;
                for (var index = 0; index < _wlFrozen.Count; index++)
                {
                    if (_wlFrozen[index].Id == intent.Id)
                    {
                        _wlFrozen[index] = intent;
                        break;
                    }
                }
            }

            var security = Securities[intent.Symbol];
            var signedQuantity = SignedQuantity(intent.Planned.TransactionType, intent.SizedQuantity);
            var nextOpenFill = intent.Planned.OrderType == OrderType.Market
                && intent.Planned.BasisPrice == WLBasisPrice.NextRealOpen;
            var properties = new WLOrderProperties(
                intent.Id,
                intent.SignalUtc == default ? UtcTime : intent.SignalUtc,
                // SubmittedLocalTime is the signal bar's end, so the dispatch bar's EndTime is
                // strictly later and the wrapper fills at its open. security.LocalTime is the
                // dispatch bar's end and would skip that bar instead.
                nextOpenFill ? intent.SignalBarEnd : security.LocalTime,
                nextOpenFill: nextOpenFill);

            var gate = intent.Planned.Side == WLIntentSide.Exit ? WLAdmissionGate.Exit : WLAdmissionGate.Entry;
            var decision = _wlAdmission.Evaluate(BuildAdmissionContext(
                intent,
                security,
                intent.SizedQuantity,
                intent.Exposure,
                intent.EstimatedFee,
                WLAdmissionPhase.Execution,
                gate,
                // MaxEntriesPerBar is an execution-slice cap: every ticket admitted in this
                // dispatch shares the dispatch bar, regardless of its original signal slice.
                slice.Time.Ticks));
            // The admission context can run a futures margin model that cancels this intent.
            if (!StillQueued(intent.Id))
            {
                AbandonCanceledDuringSizing(intent);
                return false;
            }

            if (!decision.Admitted)
            {
                MarkIntent(intent with { Status = decision.IsNsf ? WLIntentStatus.Nsf : WLIntentStatus.Invalid }, decision.Reason);
                ReleaseExitReservation(intent);
                // The order was never submitted, so the signal reservation is no longer a working order.
                _wlAdmission.Release(intent.Id);
                return false;
            }

            var request = BuildSubmitRequest(intent, signedQuantity, properties, intent.SignalUtc == default ? UtcTime : intent.SignalUtc);
            EnsureWlFillModel(intent.Symbol);
            var attached = intent.Planned.Side == WLIntentSide.Entry
                && (intent.Planned.BracketTakeProfit != null || intent.Planned.BracketStopLoss != null);
            if (attached)
            {
                request = AttachBracket(request, intent, properties);
            }

            // Install a provisional binding before submitting. SubmitOrderRequest can
            // synchronously deliver an order event, and strategy code in that callback can
            // cancel this intent, before the ticket-to-intent mapping below exists. Every
            // post-submit step therefore works from the live state, not this stale snapshot.
            if (_wlIntents.TryGetValue(intent.Id, out var beforeSubmit)
                && beforeSubmit.Status == WLIntentStatus.Queued)
            {
                _wlIntents[intent.Id] = beforeSubmit with
                {
                    Status = WLIntentStatus.Submitting,
                    SubmitInFlight = true
                };
            }

            List<OrderTicket> tickets;
            try
            {
                tickets = attached ? Order(request) : new List<OrderTicket> { SubmitOrderRequest(request) };
            }
            catch
            {
                ReconcileExceptionalSubmit(intent, request);
                throw;
            }

            foreach (var submitted in tickets)
            {
                // The order a queued intent becomes names the strategy line that queued it.
                RecordOrderSource(submitted.OrderId, intent.Source);
            }

            var ticket = tickets[0];
            if (ticket.Status == OrderStatus.Invalid)
            {
                var vetoGate = intent.HadExecutablePrice ? WLAdmissionGate.Invalid : WLAdmissionGate.BrokerVeto;
                _wlAdmission.Evaluate(BuildAdmissionContext(intent, security, intent.SizedQuantity, 0m, 0m,
                    WLAdmissionPhase.Execution, vetoGate));
                ReleaseExitReservation(intent);
                MarkIntent(intent with
                {
                    Status = vetoGate == WLAdmissionGate.BrokerVeto ? WLIntentStatus.BrokerVeto : WLIntentStatus.Invalid,
                    OrderId = ticket.OrderId
                }, vetoGate == WLAdmissionGate.BrokerVeto ? WLAdmissionReason.BrokerVeto : WLAdmissionReason.Invalid);
                if (_wlIntents.TryGetValue(intent.Id, out var rejected))
                {
                    _wlIntents[intent.Id] = rejected with { SubmitInFlight = false, DeferredCancel = false };
                }

                return false;
            }

            if (ticket.OrderId > 0)
            {
                _wlOrderToIntent[ticket.OrderId] = intent.Id;
            }

            if (attached && ticket.OrderId > 0)
            {
                StampProtectiveChildren(tickets, intent.Id, ticket.OrderId);
            }

            TrackConditionalExpiry(intent, ticket, security.LocalTime);
            if (ticket.Status == OrderStatus.Filled)
            {
                var filled = ticket.QuantityFilled != 0m ? ticket.QuantityFilled : signedQuantity;
                if (_wlIntents.TryGetValue(intent.Id, out var open) && open.Status != WLIntentStatus.Filled)
                {
                    if (filled != 0m)
                    {
                        try
                        {
                            _wlAdmission.NotePartialFill(intent.Id, Math.Abs(filled));
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
                        {
                            // The fill event already consumed the reservation, or the ticket's
                            // cumulative quantity exceeds what is left on the admission row.
                        }
                    }

                    _wlAdmission.Release(intent.Id);
                    // A processor can report a filled ticket without a fill callback; the
                    // shared terminal release keeps an exit row from surviving that path.
                    ReleaseExitReservation(intent);
                }

                if (!_wlIntents.TryGetValue(intent.Id, out var filledLive))
                {
                    filledLive = intent;
                }

                var filledIntent = filledLive with
                {
                    Status = WLIntentStatus.Filled,
                    OrderId = ticket.OrderId,
                    SubmitInFlight = false,
                    DeferredCancel = false
                };
                _wlIntents[intent.Id] = filledIntent;
                if (!attached)
                {
                    _wlDeferredBrackets.Add((filledIntent, filled, ticket.OrderId));
                }
            }
            else if (_wlIntents.TryGetValue(intent.Id, out var live))
            {
                if (IsTerminal(live.Status) || ticket.Status.IsClosed())
                {
                    // An inline terminal callback already decided this intent. Send no cancel
                    // and do not let a stale post-return snapshot relabel it.
                    _wlIntents[intent.Id] = live with { SubmitInFlight = false, DeferredCancel = false };
                }
                else
                {
                    var awaitingBinding = live.Status is WLIntentStatus.Queued or WLIntentStatus.Submitting;
                    var bound = live with
                    {
                        // Preserve Partial (and any other state a callback recorded).
                        Status = awaitingBinding ? WLIntentStatus.Submitted : live.Status,
                        OrderId = live.OrderId ?? (ticket.OrderId > 0 ? ticket.OrderId : null),
                        HadExecutablePrice = live.HadExecutablePrice
                            || (awaitingBinding && HasExecutablePrice(intent.Planned.OrderType)),
                        SubmitInFlight = false
                    };
                    _wlIntents[intent.Id] = bound;
                    if (bound.DeferredCancel)
                    {
                        DrainDeferredCancel(intent.Id, ticket);
                    }
                }
            }

            needsScan = intent.Planned.OrderType == OrderType.Market;
            // Only a terminal cancel (Canceled or Expired) closes the order during submission: it
            // leaves no working order to scan, so it must not spend the dispatch bar's signal slot,
            // and the caller was told the cancel succeeded. A merely pending cancel leaves the
            // order CancelPending until the next queue pump, and a Filled entry did use the signal,
            // so both keep the slot: MaxSignalsPerBar is never exceeded.
            return !_wlIntents.TryGetValue(intent.Id, out var final)
                || final.Status is not (WLIntentStatus.Canceled or WLIntentStatus.Expired);
        }

        /// <summary>True for dispositions that cannot be re-opened by a later callback.</summary>
        private static bool IsTerminal(WLIntentStatus status)
        {
            return status is WLIntentStatus.Filled or WLIntentStatus.Canceled or WLIntentStatus.Expired
                or WLIntentStatus.Invalid or WLIntentStatus.BrokerVeto or WLIntentStatus.Nsf;
        }

        /// <summary>
        /// Drains a cancel requested while the submit call was in flight, exactly once. The flag
        /// is cleared before calling Lean because ticket.Cancel can reenter callbacks; a terminal
        /// callback then wins and no stale snapshot may overwrite it. A refused cancel is shown
        /// as not pending and keeps the live reserve.
        /// </summary>
        private void DrainDeferredCancel(long intentId, OrderTicket ticket)
        {
            if (!_wlIntents.TryGetValue(intentId, out var live) || !live.DeferredCancel)
            {
                return;
            }

            _wlIntents[intentId] = live with { DeferredCancel = false };
            if (IsTerminal(live.Status) || ticket.Status.IsClosed())
            {
                return;
            }

            var response = ticket.Cancel("WL intent canceled during submission.");
            if (!_wlIntents.TryGetValue(intentId, out var after) || IsTerminal(after.Status))
            {
                return;
            }

            var accepted = !response.IsError || response.ErrorCode == OrderResponseErrorCode.RequestCanceled;
            _wlIntents[intentId] = after with { CancelRequested = accepted };
        }

        /// <summary>
        /// Reconciles an exception thrown by the submit call. Only a discoverable parent ticket,
        /// or an already-successful request response, counts as an accepted/uncertain order: those
        /// keep both reservations and their binding. Everything else failed before registration
        /// and goes to a terminal state with both reservations released. The caller still gets
        /// the exception, and an already-delivered terminal event is never overwritten.
        /// </summary>
        private void ReconcileExceptionalSubmit(WLQueuedIntent intent, SubmitOrderRequest request)
        {
            var parent = Transactions.GetOrderTickets().FirstOrDefault(ticket =>
                ticket.SubmitRequest == request
                || (ticket.SubmitRequest?.OrderProperties is WLOrderProperties props
                    && props.IntentId == intent.Id && !props.ProtectiveChild));
            var acceptedOrUncertain = parent != null || request.Response.IsSuccess;

            if (_wlIntents.TryGetValue(intent.Id, out var live) && IsTerminal(live.Status))
            {
                // A terminal event delivered inside the failed submit already released the rows.
                _wlIntents[intent.Id] = live with { SubmitInFlight = false, DeferredCancel = false };
                return;
            }

            if (acceptedOrUncertain)
            {
                if (parent != null && parent.OrderId > 0)
                {
                    _wlOrderToIntent[parent.OrderId] = intent.Id;
                }

                if (_wlIntents.TryGetValue(intent.Id, out var working))
                {
                    _wlIntents[intent.Id] = working with
                    {
                        // An accepted ticket is working; an uncertain response stays Submitting
                        // and is skipped by dispatch, so the submission is never retried.
                        Status = parent != null ? WLIntentStatus.Submitted : working.Status,
                        OrderId = parent != null && parent.OrderId > 0 ? parent.OrderId : working.OrderId,
                        SubmitInFlight = false
                    };
                }

                return;
            }

            if (_wlIntents.TryGetValue(intent.Id, out var failed))
            {
                ReleaseExitReservation(failed);
                _wlAdmission.Release(intent.Id);
                _wlIntents[intent.Id] = failed with
                {
                    Status = WLIntentStatus.Invalid,
                    AdmissionReason = WLAdmissionReason.Invalid,
                    SubmitInFlight = false,
                    DeferredCancel = false
                };
            }
        }

        private SubmitOrderRequest BuildSubmitRequest(
            WLQueuedIntent intent,
            decimal signedQuantity,
            WLOrderProperties properties,
            DateTime signalUtc)
        {
            var security = Securities[intent.Symbol];
            var asynchronous = intent.Planned.OrderType != OrderType.Market;
            properties.TimeInForce = DefaultOrderProperties?.TimeInForce ?? TimeInForce.GoodTilCanceled;
            return intent.Planned.OrderType switch
            {
                OrderType.Market => new SubmitOrderRequest(
                    OrderType.Market,
                    security.Type,
                    intent.Symbol,
                    signedQuantity,
                    0,
                    0,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    properties,
                    asynchronous: true),
                OrderType.Limit => new SubmitOrderRequest(
                    OrderType.Limit,
                    security.Type,
                    intent.Symbol,
                    signedQuantity,
                    0,
                    intent.Planned.LimitPrice,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    properties,
                    asynchronous: asynchronous),
                OrderType.StopMarket => new SubmitOrderRequest(
                    OrderType.StopMarket,
                    security.Type,
                    intent.Symbol,
                    signedQuantity,
                    intent.Planned.StopPrice,
                    0,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    properties,
                    asynchronous: asynchronous),
                OrderType.StopLimit => new SubmitOrderRequest(
                    OrderType.StopLimit,
                    security.Type,
                    intent.Symbol,
                    signedQuantity,
                    intent.Planned.StopPrice,
                    intent.Planned.LimitPrice,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    properties,
                    asynchronous: asynchronous),
                OrderType.MarketOnOpen => new SubmitOrderRequest(
                    OrderType.MarketOnOpen,
                    security.Type,
                    intent.Symbol,
                    signedQuantity,
                    0,
                    0,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    properties),
                OrderType.MarketOnClose => new SubmitOrderRequest(
                    OrderType.MarketOnClose,
                    security.Type,
                    intent.Symbol,
                    signedQuantity,
                    0,
                    0,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    properties),
                _ => throw new NotSupportedException($"WL transaction path does not support {intent.Planned.OrderType}.")
            };
        }

        /// <summary>
        /// Holds a take-profit and a stop on the entry until it fills. Lean brackets them as one-cancels-the-other.
        /// </summary>
        private SubmitOrderRequest AttachBracket(SubmitOrderRequest request, WLQueuedIntent intent, WLOrderProperties properties)
        {
            if (intent.Planned.BracketTakeProfit is decimal takeProfit && intent.Planned.BracketStopLoss is decimal stopLoss)
            {
                return request.Bracket(takeProfit, stopLoss, intent.Planned.BracketStopLimit);
            }

            var security = Securities[intent.Symbol];
            var exitQuantity = -request.Quantity;
            var signalUtc = properties.SignalUtcTime;
            var childProps = new WLOrderProperties(intent.Id, signalUtc, properties.SubmittedLocalTime, false, true);
            if (intent.Planned.BracketTakeProfit is decimal takeOnly)
            {
                return request.Triggers(new SubmitOrderRequest(
                    OrderType.Limit,
                    security.Type,
                    intent.Symbol,
                    exitQuantity,
                    0,
                    takeOnly,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    childProps));
            }

            var stopOnly = intent.Planned.BracketStopLoss!.Value;
            var stop = intent.Planned.BracketStopLimit is decimal stopLimit
                ? new SubmitOrderRequest(
                    OrderType.StopLimit,
                    security.Type,
                    intent.Symbol,
                    exitQuantity,
                    stopOnly,
                    stopLimit,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    childProps)
                : new SubmitOrderRequest(
                    OrderType.StopMarket,
                    security.Type,
                    intent.Symbol,
                    exitQuantity,
                    stopOnly,
                    0,
                    0,
                    0,
                    false,
                    signalUtc,
                    intent.Planned.Tag,
                    childProps);
            return request.Triggers(stop);
        }

        /// <summary>
        /// The child orders share the request properties instance, so this updates the live order before the fill scan.
        /// </summary>
        private void StampProtectiveChildren(IReadOnlyList<OrderTicket> tickets, long intentId, int parentOrderId)
        {
            for (var index = 1; index < tickets.Count; index++)
            {
                var child = tickets[index];
                if (child.OrderId <= 0)
                {
                    continue;
                }

                _wlOrderToIntent[child.OrderId] = intentId;
                if (child.SubmitRequest?.OrderProperties is WLOrderProperties props)
                {
                    props.ProtectiveChild = true;
                    props.ParentOrderId = parentOrderId;
                }
            }
        }

        private void SubmitBracketChildrenIfNeeded(WLQueuedIntent parent, decimal fillQuantity, int parentOrderId)
        {
            if (parent.Planned.BracketStopLoss is null && parent.Planned.BracketTakeProfit is null)
            {
                return;
            }

            var security = Securities[parent.Symbol];
            var exitQuantity = -Math.Sign(fillQuantity) * Math.Abs(fillQuantity);
            var signalUtc = parent.SignalUtc == default ? UtcTime : parent.SignalUtc;
            var parentId = parentOrderId;
            var childProps = new WLOrderProperties(parent.Id, signalUtc, security.LocalTime, false, true, parentId);
            if (parent.Planned.BracketTakeProfit is decimal takeProfit && parent.Planned.BracketStopLoss is decimal stopLoss)
            {
                var takeProfitOrder = new SubmitOrderRequest(
                    OrderType.Limit,
                    security.Type,
                    parent.Symbol,
                    exitQuantity,
                    0,
                    takeProfit,
                    0,
                    0,
                    false,
                    signalUtc,
                    parent.Planned.Tag,
                    childProps);
                var stopProps = new WLOrderProperties(parent.Id, signalUtc, security.LocalTime, false, true, parentId);
                var stopOrder = parent.Planned.BracketStopLimit is decimal stopLimit
                    ? new SubmitOrderRequest(
                        OrderType.StopLimit,
                        security.Type,
                        parent.Symbol,
                        exitQuantity,
                        stopLoss,
                        stopLimit,
                        0,
                        0,
                        false,
                        signalUtc,
                        parent.Planned.Tag,
                        stopProps)
                    : new SubmitOrderRequest(
                        OrderType.StopMarket,
                        security.Type,
                        parent.Symbol,
                        exitQuantity,
                        stopLoss,
                        0,
                        0,
                        0,
                        false,
                        signalUtc,
                        parent.Planned.Tag,
                        stopProps);
                foreach (var ticket in OneCancelsOtherOrder(new[] { takeProfitOrder, stopOrder }))
                {
                    if (ticket.OrderId > 0)
                    {
                        _wlOrderToIntent[ticket.OrderId] = parent.Id;
                    }
                }

                return;
            }

            SubmitOrderRequest entry;
            if (parent.Planned.BracketTakeProfit is decimal takeOnly)
            {
                entry = new SubmitOrderRequest(
                    OrderType.Limit,
                    security.Type,
                    parent.Symbol,
                    exitQuantity,
                    0,
                    takeOnly,
                    0,
                    0,
                    false,
                    signalUtc,
                    parent.Planned.Tag,
                    childProps);
            }
            else if (parent.Planned.BracketStopLoss is decimal stopOnly)
            {
                entry = parent.Planned.BracketStopLimit is decimal stopLimit
                    ? new SubmitOrderRequest(
                        OrderType.StopLimit,
                        security.Type,
                        parent.Symbol,
                        exitQuantity,
                        stopOnly,
                        stopLimit,
                        0,
                        0,
                        false,
                        signalUtc,
                        parent.Planned.Tag,
                        childProps)
                    : new SubmitOrderRequest(
                        OrderType.StopMarket,
                        security.Type,
                        parent.Symbol,
                        exitQuantity,
                        stopOnly,
                        0,
                        0,
                        0,
                        false,
                        signalUtc,
                        parent.Planned.Tag,
                        childProps);
            }
            else
            {
                return;
            }

            var tickets = Order(entry);
            foreach (var ticket in tickets)
            {
                if (ticket.OrderId > 0)
                {
                    _wlOrderToIntent[ticket.OrderId] = parent.Id;
                }
            }
        }

        private void ExpireWlConditionalOrders(BarHistory history, TradeBar currentBar)
        {
            if (currentBar.IsFillForward)
            {
                return;
            }

            if (!_wlExpiring.TryGetValue(history.Symbol, out var orders))
            {
                return;
            }

            for (var index = orders.Count - 1; index >= 0; index--)
            {
                var tracked = orders[index];
                if (tracked.Ticket.Status.IsClosed())
                {
                    orders.RemoveAt(index);
                    continue;
                }

                // The pre-user expiry runs before the current slice is appended to history, so
                // its real bar is the one to count. A fill-forward slice is skipped by the caller
                // and adds neither a bar nor a gap in the count.
                if (currentBar.EndTime <= tracked.SubmittedLocalTime)
                {
                    continue;
                }

                var seen = tracked.BarsSeen + 1;
                if (seen < tracked.ExpiryBars)
                {
                    orders[index] = (tracked.Ticket, tracked.SubmittedLocalTime, seen, tracked.ExpiryBars);
                    continue;
                }

                if (_wlOrderToIntent.TryGetValue(tracked.Ticket.OrderId, out var pendingId)
                    && _wlIntents.TryGetValue(pendingId, out var pending) && IsCancelPending(pending))
                {
                    // A strategy cancel is already pending: its acknowledgment decides. Keep
                    // tracking, so a cancel that fails still expires on a later bar.
                    orders[index] = (tracked.Ticket, tracked.SubmittedLocalTime, seen, tracked.ExpiryBars);
                    continue;
                }

                tracked.Ticket.Cancel($"WL conditional not filled within {tracked.ExpiryBars} real bar(s).");
                orders.RemoveAt(index);
                if (_wlOrderToIntent.TryGetValue(tracked.Ticket.OrderId, out var intentId)
                    && _wlIntents.TryGetValue(intentId, out var intent))
                {
                    _wlAdmission.Evaluate(BuildAdmissionContext(intent, Securities[intent.Symbol], intent.SizedQuantity,
                        0m, 0m, WLAdmissionPhase.Execution, WLAdmissionGate.Expired));
                    _wlIntents[intentId] = intent with { Status = WLIntentStatus.Expired, ExpiryRequested = true };
                }
            }

            if (orders.Count == 0)
            {
                _wlExpiring.Remove(history.Symbol);
            }
        }

        private void TrackConditionalExpiry(WLQueuedIntent intent, OrderTicket ticket, DateTime submittedLocal)
        {
            if (intent.Planned.OrderType is OrderType.Market or OrderType.MarketOnOpen or OrderType.MarketOnClose)
            {
                return;
            }

            var expiryBars = intent.Planned.Side == WLIntentSide.Entry
                ? _wlOptions.EntryExpiryBars
                : 1;
            if (expiryBars == 0)
            {
                return;
            }

            if (!_wlExpiring.TryGetValue(intent.Symbol, out var list))
            {
                list = new List<(OrderTicket, DateTime, int, int)>();
                _wlExpiring.Add(intent.Symbol, list);
            }

            list.Add((ticket, submittedLocal, 0, expiryBars));
        }

        private WLAdmissionContext BuildAdmissionContext(
            WLQueuedIntent intent,
            Security security,
            decimal quantity,
            decimal exposure,
            decimal fee,
            WLAdmissionPhase phase,
            WLAdmissionGate gate,
            long? executionSliceId = null)
        {
            // Repair studio models before any WL admission evaluation: a rejected admission
            // must never be the first code to observe reset brokerage models.
            EnsureStudioModels(security);
            var holdings = new List<Symbol>();
            var filled = 0m;
            foreach (var position in Securities.Values)
            {
                if (position.Holdings.Quantity == 0)
                {
                    continue;
                }

                holdings.Add(position.Symbol);
                filled += WLPortfolioMarks.FilledExposure(position);
            }

            var side = intent.Planned.TransactionType is TransactionType.Buy or TransactionType.Cover
                ? PositionType.Long
                : PositionType.Short;
            return new WLAdmissionContext(
                intent.Symbol,
                intent.Id,
                gate,
                side,
                quantity,
                exposure,
                fee,
                Portfolio.TotalPortfolioValue,
                filled,
                holdings,
                executionSliceId ?? (phase == WLAdmissionPhase.Execution
                    ? _wlExecutionSliceId
                    : (intent.SliceId == 0 ? _wlSliceId : intent.SliceId)),
                phase);
        }

        private void MarkIntent(WLQueuedIntent intent, WLAdmissionReason reason)
        {
            var status = reason switch
            {
                WLAdmissionReason.BuyingPower or WLAdmissionReason.MaxOpen => WLIntentStatus.Nsf,
                WLAdmissionReason.BrokerVeto => WLIntentStatus.BrokerVeto,
                WLAdmissionReason.Canceled => WLIntentStatus.Canceled,
                WLAdmissionReason.Expired => WLIntentStatus.Expired,
                _ => WLIntentStatus.Invalid
            };

            _wlIntents[intent.Id] = intent with { Status = status, AdmissionReason = reason };
            if (!_wlFrozen.Any(item => item.Id == intent.Id))
            {
                _wlFrozen.Add(intent with { Status = status, AdmissionReason = reason });
            }
        }

        private void PublishTerminalNonFill(Order order, WLQueuedIntent intent, WLAdmissionReason reason)
        {
            _wlAdmission.Release(intent.Id);
            ReleaseExitReservation(intent);
            // A rejected remainder after booked fills is still a partial execution, not a
            // fresh NSF that a retry could treat as a flat position.
            var hadPartialFill = Transactions.GetOrderTicket(order.Id)?.QuantityFilled > 0m
                || intent.Status == WLIntentStatus.Partial;
            var status = hadPartialFill
                ? WLIntentStatus.Partial
                : reason switch
                {
                    WLAdmissionReason.BuyingPower or WLAdmissionReason.MaxOpen => WLIntentStatus.Nsf,
                    WLAdmissionReason.BrokerVeto => WLIntentStatus.BrokerVeto,
                    WLAdmissionReason.Canceled => WLIntentStatus.Canceled,
                    WLAdmissionReason.Expired => WLIntentStatus.Expired,
                    _ => WLIntentStatus.Invalid
                };
            _wlIntents[intent.Id] = intent with
            {
                Status = status,
                OrderId = order.Id,
                AdmissionReason = reason
            };

            if (order.Status is not OrderStatus.Canceled and not OrderStatus.Invalid)
            {
                _wlDeferredCancels.Add(order.Id);
            }
        }

        private void FlushDeferredCancels()
        {
            if (_wlDeferredBrackets.Count != 0)
            {
                var brackets = _wlDeferredBrackets.ToArray();
                _wlDeferredBrackets.Clear();
                foreach (var bracket in brackets)
                {
                    SubmitBracketChildrenIfNeeded(bracket.Parent, bracket.FillQuantity, bracket.OrderId);
                }
            }

            if (_wlDeferredCancels.Count == 0)
            {
                return;
            }

            var ids = _wlDeferredCancels.ToArray();
            _wlDeferredCancels.Clear();
            foreach (var id in ids)
            {
                var order = Transactions.GetOrderById(id);
                if (order == null || order.Status.IsClosed())
                {
                    continue;
                }

                Transactions.CancelOrder(id, "WL fill admission rejected.");
            }
        }

        /// <summary>A requested cancel Lean has neither confirmed nor refused.</summary>
        private bool IsCancelPending(WLQueuedIntent intent)
        {
            if (!intent.CancelRequested || intent.Status is not (WLIntentStatus.Submitting or WLIntentStatus.Submitted or WLIntentStatus.Partial))
            {
                return false;
            }

            if (intent.OrderId is not int orderId)
            {
                // A deferred request has no order to be pending against.
                return false;
            }

            // A failed brokerage cancel reverts the order without an event. A missing request is
            // not pending either: without one there is nothing for Lean to acknowledge, and
            // treating it as pending would defer expiry forever for a live partial.
            return Transactions.GetOrderTicket(orderId)?.CancelRequest is { Status: not OrderRequestStatus.Error };
        }

        /// <summary>One active exit reservation: the still-reserved remainder and cumulative booked fills.</summary>
        private sealed record WLExitReservation(Symbol Symbol, decimal Remaining, decimal Booked);

        private decimal ExitReserved(Symbol symbol)
        {
            return _wlExitReservedBySymbol.GetValueOrDefault(symbol);
        }

        /// <summary>Moves a symbol total by a row change. A total back at zero drops its key.</summary>
        private void AdjustExitReserved(Symbol symbol, decimal delta)
        {
            var total = _wlExitReservedBySymbol.GetValueOrDefault(symbol) + delta;
            if (total <= 0m)
            {
                _wlExitReservedBySymbol.Remove(symbol);
            }
            else
            {
                _wlExitReservedBySymbol[symbol] = total;
            }
        }

        private void ReserveExitQuantity(WLQueuedIntent intent, decimal quantity)
        {
            var existing = _wlExitLedger.GetValueOrDefault(intent.Id);
            _wlExitLedger[intent.Id] = new WLExitReservation(
                intent.Symbol,
                (existing?.Remaining ?? 0m) + quantity,
                existing?.Booked ?? 0m);
            AdjustExitReserved(intent.Symbol, quantity);
        }

        /// <summary>
        /// Consumes the newly booked part of a fill. The ticket's cumulative QuantityFilled is
        /// the only source: Lean books it before calling OnOrderEvent, so a replayed or
        /// out-of-order event for a total already seen consumes nothing. OrderEvent.FillQuantity
        /// is incremental, not a total, and is never used; a fill the ticket has not booked
        /// keeps its quantity reserved until it is booked or the terminal event releases it.
        /// </summary>
        private void ConsumeExitFill(long intentId, int orderId)
        {
            if (!_wlExitLedger.TryGetValue(intentId, out var row))
            {
                return;
            }

            var ticket = Transactions.GetOrderTicket(orderId);
            if (ticket == null)
            {
                return;
            }

            var cumulative = Math.Abs(ticket.QuantityFilled);
            var newlyBooked = cumulative - row.Booked;
            if (newlyBooked <= 0m)
            {
                return;
            }

            var consumed = Math.Min(newlyBooked, row.Remaining);
            var remaining = row.Remaining - consumed;
            AdjustExitReserved(row.Symbol, -consumed);
            if (remaining <= 0m)
            {
                _wlExitLedger.Remove(intentId);
            }
            else
            {
                _wlExitLedger[intentId] = row with { Remaining = remaining, Booked = cumulative };
            }
        }

        /// <summary>The single idempotent terminal release: removes the row and its remainder.</summary>
        private void ReleaseExitReservation(WLQueuedIntent intent)
        {
            if (_wlExitLedger.Remove(intent.Id, out var row))
            {
                AdjustExitReserved(row.Symbol, -row.Remaining);
            }
        }

        private decimal ClipExitQuantity(Symbol symbol, TransactionType side, decimal quantity)
        {
            var holding = Portfolio[symbol].Quantity;
            var reserved = ExitReserved(symbol);
            var available = side switch
            {
                TransactionType.Sell => Math.Max(0m, holding - reserved),
                TransactionType.Cover => Math.Max(0m, Math.Abs(holding) - reserved),
                _ => 0m
            };
            return Math.Min(quantity, available);
        }

        private static decimal SignedQuantity(TransactionType side, decimal quantity)
        {
            return side switch
            {
                TransactionType.Buy or TransactionType.Cover => quantity,
                TransactionType.Sell or TransactionType.Short => -quantity,
                _ => throw new ArgumentOutOfRangeException(nameof(side))
            };
        }

        private static bool HasExecutablePrice(OrderType orderType)
        {
            return orderType is not (OrderType.Market or OrderType.MarketOnOpen or OrderType.MarketOnClose);
        }

        private decimal EstimateFee(Symbol symbol, decimal quantity, decimal price)
        {
            var security = Securities[symbol];
            var template = new MarketOrder(symbol, quantity, UtcTime);
            return security.FeeModel.GetOrderFee(new OrderFeeParameters(security, template, price)).Value.Amount;
        }

        private WLIntentState ToState(WLQueuedIntent intent)
        {
            return new WLIntentState(
                new WLIntentId(intent.Id),
                intent.Status,
                intent.OrderId,
                intent.AdmissionReason,
                IsCancelPending(intent));
        }

        private void EnsureTransactionsEnabled()
        {
            if (!_wlTransactionsEnabled)
            {
                throw new InvalidOperationException("Call EnableWLTransactions before using WL transaction APIs.");
            }
        }

        private void EnsureWlFillModel(Symbol symbol)
        {
            var security = Securities[symbol];
            EnsureStudioModels(security);

            // Inspect the attached chain instead of a symbol set: universe churn can report a
            // removal without resetting the security, and a repeated install would stack wrappers.
            if (FindFillWrapper<WLTransactionFillModel>(security.FillModel) == null)
            {
                security.SetFillModel(new WLTransactionFillModel(security.FillModel));
            }
            SecurityStates.GetValue(security, _ => new StudioSecurityState()).TransactionFillRequested = true;
        }

        private sealed class WLTransactionFillModel : FillModel
        {
            private readonly IFillModel _inner;

            public WLTransactionFillModel(IFillModel inner)
            {
                _inner = inner;
            }

            /// <summary>The model this wrapper delegates to, used to detect an already attached chain.</summary>
            internal IFillModel Inner => _inner;

            public override Fill Fill(FillModelParameters parameters)
            {
                if (parameters.Order.Properties is WLOrderProperties wl && wl.NextOpenFill
                    && parameters.Order.Type == OrderType.Market)
                {
                    var tradeBar = parameters.Security.Cache.GetData<TradeBar>();
                    if (tradeBar == null
                        || tradeBar.IsFillForward
                        || tradeBar.EndTime <= wl.SubmittedLocalTime)
                    {
                        var utcTime = parameters.Security.LocalTime.ConvertToUtc(parameters.Security.Exchange.TimeZone);
                        return new Fill(new OrderEvent(parameters.Order, utcTime, OrderFee.Zero));
                    }

                    var utc = parameters.Security.LocalTime.ConvertToUtc(parameters.Security.Exchange.TimeZone);
                    var fill = new OrderEvent(parameters.Order, utc, OrderFee.Zero);
                    if (parameters.Order.Status == OrderStatus.Canceled || !IsExchangeOpen(parameters.Security, false))
                    {
                        return new Fill(fill);
                    }

                    fill.FillPrice = tradeBar.Open;
                    var slippage = OpenFillSlippage(parameters.Security, parameters.Order, tradeBar);
                    if (parameters.Order.Direction == OrderDirection.Buy)
                    {
                        fill.FillPrice += slippage;
                    }
                    else
                    {
                        fill.FillPrice -= slippage;
                    }

                    fill.FillQuantity = parameters.Order.Quantity;
                    fill.Status = OrderStatus.Filled;
                    return new Fill(fill);
                }

                return _inner.Fill(parameters);
            }
        }

        private sealed record WLQueuedIntent(
            long Id,
            Symbol Symbol,
            WLTradeIntent Planned,
            int EmissionIndex,
            DateTime SignalBarEnd,
            WLIntentStatus Status = WLIntentStatus.Queued,
            decimal SizedQuantity = 0m,
            decimal Exposure = 0m,
            decimal EstimatedFee = 0m,
            decimal BasisPrice = 0m,
            decimal? FrozenEquity = null,
            DateTime SignalUtc = default,
            long SliceId = 0,
            long RequestedDeferralSliceId = 0,
            /// <summary>Strategy source line that queued this intent, recorded on the order it becomes.</summary>
            WLOrderSource Source = null,
            int? OrderId = null,
            WLAdmissionReason? AdmissionReason = null,
            bool HadExecutablePrice = false,
            bool SizeAtDispatch = false,
            bool PromotedFromFillForward = false,
            // A cancel of the working order was requested; Lean has not confirmed it yet.
            bool CancelRequested = false,
            // SubmitOrderRequest is in flight. An inline event can move Status out of
            // Submitting before the ticket is bound, so this is tracked separately.
            bool SubmitInFlight = false,
            // A caller's cancel recorded during that window, drained once after binding.
            bool DeferredCancel = false,
            // WL expiry requested the cancel. Kept apart from Status so a partial fill
            // or the later Canceled acknowledgment cannot erase the disposition.
            bool ExpiryRequested = false,
            // Cumulative ticket fill already booked against the admission row. A replayed
            // event carries an increment, so the total is what makes the booking idempotent.
            decimal BookedQuantity = 0m);
    }
}
