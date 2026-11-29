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
using System.Globalization;
using System.IO;
using System.Linq;
using QuantConnect;
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Configuration;
using QuantConnect.Interfaces;
using QuantConnect.Orders;

namespace QuantConnect.Algorithm.CSharp.WLStyle
{
    /// <summary>
    /// End-to-end Phase 4 WealthLab-parity demo: max-risk sizing, portfolio NSF admission,
    /// and AddParameter ranges exported for Lean's grid optimizer.
    /// </summary>
    /// <remarks>
    /// Monthly: rank eligible SPY/QQQ/IWM by lookback return, keep the top two as pending
    /// candidates, exit an existing holding, then submit the entry only after that exit has
    /// filled and the book is flat. With MaxOpenPositions=1 the second candidate is NSF.
    /// QQQ has no daily bars in this checkout from 2004-11-30 to 2011-03-22, so early ranks
    /// contain only SPY and IWM. The last decision is November 2020: no exit is submitted on
    /// the final session of the sample, so the December holding is simply marked to market.
    /// </remarks>
    public sealed class WLParityDemo : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private const string OrderTagPrefix = "WL parity";
        private readonly List<Symbol> _universe = new(3);
        private WLPortfolioAdmission _admission;
        private readonly Dictionary<int, long> _entryIntents = new();
        private long _nextIntentId = 1;
        private decimal _riskPct;
        private decimal _stopPct;
        private int _lookback;
        private DateTime _lastDecisionMonth;
        private DateTime _pendingDecisionMonth;
        private bool _rebalancePending;
        private readonly List<Symbol> _pendingCandidates = new();
        private bool _parametersReady;
        private bool _exportDone;

        // Deterministic transition evidence: decision, actual exit fill, actual entry fill.
        private sealed class RotationEvidence
        {
            public DateTime DecisionDate { get; init; }
            public Symbol Target { get; init; }
            public DateTime ExitFillDate { get; set; }
            public DateTime EntryFillDate { get; set; }
        }

        private RotationEvidence _pendingEvidence;
        private readonly List<RotationEvidence> _rotations = new();

        // Hand-check captures for the first admitted entry, the first NSF and rank eligibility.
        private bool _capturedEntry;
        private bool _capturedNsf;
        private Symbol _firstEntrySymbol;
        private decimal _firstEntryQty;
        private decimal _firstEntryBasis;
        private decimal _firstEntryStop;
        private decimal _firstEntryEquity;
        private DateTime _firstEntrySession;
        private Symbol _firstNsfSymbol;
        private WLAdmissionReason _firstNsfReason;
        private decimal _firstNsfQty;
        private int _nsfTotal;
        private int _admittedEntries;
        private int _firstDecisionRankCount;
        private bool _firstDecisionRankHadQqq;
        private DateTime _firstQqqRankDate;

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 27570;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;

        // Pins are updated to the corrected rotation; see Algorithm.WLStyle/readme.md.
        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "OrderListHash", "89116a398c2d4a5c9ad345784daed23c" }
        };

        public override void Initialize()
        {
            SetStartDate(2010, 1, 1);
            SetEndDate(2020, 12, 31);
            SetCash(100000);
            SetWarmUp(_lookback > 0 ? _lookback : 40, Resolution.Daily);

            _universe.Add(AddEquity("SPY", Resolution.Daily).Symbol);
            _universe.Add(AddEquity("QQQ", Resolution.Daily).Symbol);
            _universe.Add(AddEquity("IWM", Resolution.Daily).Symbol);

            _admission = new WLPortfolioAdmission(new WLPortfolioRules(
                StartingCapital: 100000m,
                MarginFactor: 1m,
                MaxOpenPositions: 1,
                RetainNsf: false));
            _admission.Apply(this);
        }

        protected override void Initialize(BarHistory bars)
        {
            // Identical declarations on every symbol (T6 contract).
            _riskPct = AddParameter("riskPct", 2m, 1m, 3m, 1m);
            _stopPct = AddParameter("stopPct", 5m, 3m, 7m, 2m);
            _lookback = (int)AddParameter("lookback", 20m, 10m, 40m, 10m);
            _parametersReady = true;
        }

        protected override void Execute(BarHistory bars, int idx)
        {
        }

        protected override void PostExecute(DateTime time, List<BarHistory> histories)
        {
            if (IsWarmingUp || !_parametersReady)
            {
                return;
            }

            FeedLeanOrders();

            var spy = FindHistory(histories, _universe[0]);
            if (!IsCurrentRealBar(spy, time))
            {
                return;
            }

            var sessionDate = time.AddTicks(-1).Date;
            var nextOpen = Securities[_universe[0]].Exchange.Hours.GetNextMarketOpen(time.AddTicks(-1), false);
            var monthEnd = nextOpen.Year != sessionDate.Year || nextOpen.Month != sessionDate.Month;
            var newMonth = _lastDecisionMonth.Year != sessionDate.Year || _lastDecisionMonth.Month != sessionDate.Month;

            // Never submit an exit on the last session of the sample: an MOO there cannot fill.
            if (monthEnd && newMonth && sessionDate < new DateTime(2020, 12, 1))
            {
                DecideRotation(histories, time, sessionDate);
            }

            AdvancePendingRotation(histories, time, sessionDate);
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            base.OnOrderEvent(orderEvent);
            if (orderEvent.Status != OrderStatus.Filled || _pendingEvidence == null)
            {
                return;
            }

            var order = Transactions.GetOrderById(orderEvent.OrderId);
            if (order == null || !order.Tag.StartsWith(OrderTagPrefix, StringComparison.Ordinal))
            {
                return;
            }

            if (order.Tag.Contains(" exit ", StringComparison.Ordinal))
            {
                _pendingEvidence.ExitFillDate = orderEvent.UtcTime;
            }
            else if (order.Tag.Contains(" entry ", StringComparison.Ordinal))
            {
                _pendingEvidence.EntryFillDate = orderEvent.UtcTime;
                if (_pendingEvidence.ExitFillDate != default
                        && _pendingEvidence.EntryFillDate > _pendingEvidence.ExitFillDate)
                {
                    _rotations.Add(_pendingEvidence);
                    _pendingEvidence = null;
                }
            }
        }

        private void DecideRotation(List<BarHistory> histories, DateTime time, DateTime sessionDate)
        {
            var ranked = RankByLookback(histories, time, sessionDate);
            Ensure(ranked.Count > 0, $"No eligible rank on {sessionDate:yyyy-MM-dd}.");
            if (_firstDecisionRankCount == 0)
            {
                _firstDecisionRankCount = ranked.Count;
                _firstDecisionRankHadQqq = ranked.Contains(_universe[1]);
            }

            _pendingCandidates.Clear();
            _pendingCandidates.AddRange(ranked.Take(2));
            _pendingDecisionMonth = sessionDate;
            _rebalancePending = true;

            var held = _universe.FirstOrDefault(symbol => Portfolio[symbol].Quantity != 0);
            if (held != null && held != _pendingCandidates[0])
            {
                var exitHistory = FindHistory(histories, held);
                if (exitHistory != null && IsCurrentRealBar(exitHistory, time) && !HasOpenAdapterOrder(held))
                {
                    _pendingEvidence = new RotationEvidence
                    {
                        DecisionDate = sessionDate,
                        Target = _pendingCandidates[0]
                    };
                    var exitDecision = _admission.Evaluate(BuildContext(exitHistory, _nextIntentId++,
                        WLAdmissionGate.Exit, Math.Abs(Portfolio[held].Quantity), 0m));
                    Ensure(exitDecision.Admitted && !exitDecision.IsNsf, "Exit was not admitted.");
                    ClosePosition(exitHistory, $"{OrderTagPrefix} exit {sessionDate:yyyyMMdd}");
                    FeedLeanOrders();
                }
            }
        }

        private void AdvancePendingRotation(List<BarHistory> histories, DateTime time, DateTime sessionDate)
        {
            if (!_rebalancePending)
            {
                return;
            }

            if (HasOpenAdapterOrder())
            {
                return;
            }

            var held = _universe.FirstOrDefault(symbol => Portfolio[symbol].Quantity != 0);
            if (held != null && held != _pendingCandidates[0])
            {
                var exitHistory = FindHistory(histories, held);
                if (exitHistory != null && IsCurrentRealBar(exitHistory, time))
                {
                    if (_pendingEvidence == null)
                    {
                        _pendingEvidence = new RotationEvidence
                        {
                            DecisionDate = _pendingDecisionMonth,
                            Target = _pendingCandidates[0]
                        };
                    }

                    var exitDecision = _admission.Evaluate(BuildContext(exitHistory, _nextIntentId++,
                        WLAdmissionGate.Exit, Math.Abs(Portfolio[held].Quantity), 0m));
                    Ensure(exitDecision.Admitted && !exitDecision.IsNsf, "Exit was not admitted.");
                    ClosePosition(exitHistory, $"{OrderTagPrefix} exit {sessionDate:yyyyMMdd}");
                    FeedLeanOrders();
                }

                return;
            }

            if (held == _pendingCandidates[0])
            {
                CompleteDecision();
                return;
            }

            foreach (var symbol in _pendingCandidates)
            {
                SubmitEntryIfEligible(symbol, histories, time, sessionDate);
            }

            if (_admittedEntries > 0 || _nsfTotal > 0)
            {
                CompleteDecision();
            }
        }

        private void CompleteDecision()
        {
            _lastDecisionMonth = _pendingDecisionMonth;
            _rebalancePending = false;
            _pendingCandidates.Clear();
        }

        private void SubmitEntryIfEligible(Symbol symbol, List<BarHistory> histories, DateTime time, DateTime sessionDate)
        {
            var history = FindHistory(histories, symbol);
            if (!IsCurrentRealBar(history, time) || Portfolio[symbol].Quantity != 0)
            {
                return;
            }

            var close = (decimal)history.Close[history.Count - 1];
            if (close <= 0m)
            {
                return;
            }

            var stop = close * (1m - _stopPct / 100m);
            var equity = Portfolio.TotalPortfolioValue;
            var rawQty = WLPositionSizing.Calculate(
                new WLSizeRule(WLSizeMode.MaxRiskPercent, _riskPct),
                new WLSizeContext(WLTradeSide.Long, equity, Portfolio.Cash, close, stop));
            var quantity = WLPositionSizing.Constrain(rawQty, lotSize: 1m, roundLotSize: null, entryVolume: null, volumePercent: null);
            if (quantity <= 0m)
            {
                return;
            }

            var intentId = _nextIntentId++;
            var exposure = quantity * close;
            var decision = _admission.Evaluate(BuildContext(history, intentId, WLAdmissionGate.Entry, quantity, exposure));
            if (!decision.Admitted)
            {
                if (decision.IsNsf)
                {
                    _nsfTotal++;
                    if (!_capturedNsf)
                    {
                        _capturedNsf = true;
                        _firstNsfSymbol = symbol;
                        _firstNsfReason = decision.Reason;
                        _firstNsfQty = quantity;
                    }
                }

                return;
            }

            var ticket = PlaceTrade(
                history,
                TransactionType.Buy,
                OrderType.Market,
                quantity,
                signalName: $"{OrderTagPrefix} entry {sessionDate:yyyyMMdd}");
            _entryIntents[ticket.OrderId] = intentId;
            _admittedEntries++;

            if (!_capturedEntry)
            {
                _capturedEntry = true;
                _firstEntrySymbol = symbol;
                _firstEntryQty = quantity;
                _firstEntryBasis = close;
                _firstEntryStop = stop;
                _firstEntryEquity = equity;
                _firstEntrySession = sessionDate;
            }

            FeedLeanOrders();
        }

        protected override void BacktestComplete()
        {
            if (_exportDone)
            {
                return;
            }

            var configured = Config.Get("wl-parity-export-path", string.Empty);
            var path = string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Path.GetTempPath(), $"wl-parity-{Guid.NewGuid():N}", "wl-parity-optimizer.json")
                : configured;
            ExportWLParameters(path, new WLOptimizationExportOptions
            {
                MaximumGridRuns = 1000,
                Objective = "Statistics.Net Profit",
                Extremum = "max"
            });
            _exportDone = true;
            Log($"WL parity exported optimizer fragment to {path}");
        }

        public override void OnEndOfAlgorithm()
        {
            Ensure(_capturedEntry, "No admitted entry was captured for the hand check.");
            Ensure(_capturedNsf, "No NSF entry was captured for the hand check.");
            Ensure(_firstNsfReason == WLAdmissionReason.MaxOpen,
                $"First NSF reason was {_firstNsfReason}, expected MaxOpen.");
            Ensure(_nsfTotal > 0, "Expected at least one NSF over the sample.");
            Ensure(_admittedEntries > 0, "Expected at least one admitted entry.");
            Ensure(_firstDecisionRankCount == 2 && !_firstDecisionRankHadQqq,
                "The first rank must contain SPY and IWM only while QQQ has no bars.");
            Ensure(_firstQqqRankDate >= new DateTime(2011, 3, 23),
                $"QQQ ranked on {_firstQqqRankDate:yyyy-MM-dd} before its real data resumed.");
            Ensure(_rotations.Count > 0, "No complete decision -> exit fill -> entry fill transition was observed.");
            foreach (var rotation in _rotations)
            {
                Ensure(rotation.ExitFillDate > rotation.DecisionDate
                        && rotation.EntryFillDate > rotation.ExitFillDate,
                    $"Broken rotation transition: decision={rotation.DecisionDate:yyyy-MM-dd} "
                    + $"exit={rotation.ExitFillDate:yyyy-MM-dd} entry={rotation.EntryFillDate:yyyy-MM-dd}.");
            }

            // Hand check #1: first admitted size from the published constants, not live outputs.
            const decimal firstClose = 85.97480958m;
            const decimal riskPercent = 2m;
            const decimal stopPercent = 5m;
            const decimal startingCash = 100000m;
            var firstStop = firstClose * (1m - stopPercent / 100m);
            var expectedRaw = WLPositionSizing.Calculate(
                new WLSizeRule(WLSizeMode.MaxRiskPercent, riskPercent),
                new WLSizeContext(WLTradeSide.Long, startingCash, null, firstClose, firstStop));
            var expectedQty = WLPositionSizing.Constrain(expectedRaw, 1m, null, null, null);
            Ensure(_firstEntrySymbol.Value == "SPY", $"First entry symbol was {_firstEntrySymbol.Value}, expected SPY.");
            Ensure(_firstEntrySession == new DateTime(2010, 1, 29),
                $"First entry session was {_firstEntrySession:yyyy-MM-dd}, expected 2010-01-29.");
            Ensure(_firstEntryBasis == firstClose, $"First entry basis {_firstEntryBasis} != {firstClose}.");
            Ensure(_firstEntryStop == firstStop, $"First entry stop {_firstEntryStop} != {firstStop}.");
            Ensure(_firstEntryQty == expectedQty && expectedQty == 465m,
                $"First entry qty {_firstEntryQty} != independently checked 465.");

            // Hand check #2: first NSF was a different symbol while max-open was 1.
            Ensure(_firstNsfSymbol.Value == "IWM", $"First NSF symbol was {_firstNsfSymbol.Value}, expected IWM.");
            Ensure(_firstNsfSymbol != _firstEntrySymbol, "First NSF should be a different symbol than the first entry.");
            Ensure(_firstNsfQty > 0m, "First NSF quantity should be positive.");

            SetRuntimeStatistic("WL_ParityNsfTotal", _nsfTotal.ToStringInvariant());
            SetRuntimeStatistic("WL_ParityAdmittedEntries", _admittedEntries.ToStringInvariant());
            SetRuntimeStatistic("WL_ParityFirstEntryQty", _firstEntryQty.ToStringInvariant());
            SetRuntimeStatistic("WL_ParityFirstEntrySymbol", _firstEntrySymbol.Value);
            SetRuntimeStatistic("WL_ParityFirstEntrySession", _firstEntrySession.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            SetRuntimeStatistic("WL_ParityFirstNsfSymbol", _firstNsfSymbol.Value);
            SetRuntimeStatistic("WL_ParityFirstNsfReason", _firstNsfReason.ToString());
            SetRuntimeStatistic("WL_ParityFirstRankCount", _firstDecisionRankCount.ToStringInvariant());
            SetRuntimeStatistic("WL_ParityFirstRankHasQqq", _firstDecisionRankHadQqq.ToString(CultureInfo.InvariantCulture));
            SetRuntimeStatistic("WL_ParityFirstQqqRankDate", _firstQqqRankDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            SetRuntimeStatistic("WL_ParityTransitions", _rotations.Count.ToStringInvariant());

            Log(string.Format(
                CultureInfo.InvariantCulture,
                "WL-PARITY entry={0} qty={1} basis={2} stop={3} equity={4} session={5:yyyy-MM-dd} nsf={6} reason={7} nsfTotal={8} entries={9} transitions={10} firstQqqRank={11:yyyy-MM-dd} firstRankCount={12} firstRankQqq={13}",
                _firstEntrySymbol.Value,
                _firstEntryQty,
                _firstEntryBasis,
                _firstEntryStop,
                _firstEntryEquity,
                _firstEntrySession,
                _firstNsfSymbol.Value,
                _firstNsfReason,
                _nsfTotal,
                _admittedEntries,
                _rotations.Count,
                _firstQqqRankDate,
                _firstDecisionRankCount,
                _firstDecisionRankHadQqq));
            base.OnEndOfAlgorithm();
        }

        private List<Symbol> RankByLookback(List<BarHistory> histories, DateTime time, DateTime sessionDate)
        {
            var scored = new List<(Symbol Symbol, double Return)>();
            foreach (var symbol in _universe)
            {
                var history = FindHistory(histories, symbol);
                if (!IsCurrentRealBar(history, time) || history.Count <= _lookback)
                {
                    continue;
                }

                var end = history.Count - 1;
                var start = end - _lookback;
                if (history.FillForward[end] || history.FillForward[start])
                {
                    continue;
                }

                var previous = history.Close[start];
                var current = history.Close[end];
                if (previous <= 0 || !double.IsFinite(previous) || !double.IsFinite(current))
                {
                    continue;
                }

                if (symbol == _universe[1] && _firstQqqRankDate == default)
                {
                    _firstQqqRankDate = sessionDate;
                }

                scored.Add((symbol, current / previous - 1d));
            }

            return scored
                .OrderByDescending(row => row.Return)
                .ThenBy(row => _universe.IndexOf(row.Symbol))
                .Select(row => row.Symbol)
                .ToList();
        }

        private WLAdmissionContext BuildContext(
            BarHistory bars,
            long intentId,
            WLAdmissionGate gate,
            decimal quantity,
            decimal accountCurrencyExposure)
        {
            var holdings = new List<Symbol>();
            var filled = 0m;
            foreach (var security in Securities.Values)
            {
                if (security.Holdings.Quantity == 0)
                {
                    continue;
                }

                holdings.Add(security.Symbol);
                filled += WLPortfolioMarks.FilledExposure(security);
            }

            return new WLAdmissionContext(
                bars.Symbol,
                intentId,
                gate,
                PositionType.Long,
                quantity,
                accountCurrencyExposure,
                EstimatedFee: 0m,
                Equity: Portfolio.TotalPortfolioValue,
                GrossFilledExposure: filled,
                HoldingSymbols: holdings,
                SliceId: bars.DateTimes[bars.Count - 1].Ticks,
                Phase: WLAdmissionPhase.Execution);
        }

        private void FeedLeanOrders()
        {
            var pending = new List<WLPendingOrder>();
            foreach (var ticket in Transactions.GetOpenOrderTickets())
            {
                if (!_entryIntents.TryGetValue(ticket.OrderId, out var intentId))
                {
                    continue;
                }

                var remaining = Math.Abs(ticket.QuantityRemaining);
                if (remaining == 0m)
                {
                    continue;
                }

                var mark = Securities[ticket.Symbol].Price;
                pending.Add(new WLPendingOrder(
                    intentId,
                    ticket.Symbol,
                    ticket.Quantity > 0 ? PositionType.Long : PositionType.Short,
                    remaining,
                    remaining * mark));
            }

            _admission.RestorePending(pending);
        }

        private bool HasOpenAdapterOrder(Symbol symbol = null)
        {
            return Transactions.GetOpenOrderTickets().Any(ticket =>
                (symbol == null || ticket.Symbol == symbol)
                && ticket.Tag.StartsWith(OrderTagPrefix, StringComparison.Ordinal));
        }

        private static bool IsCurrentRealBar(BarHistory history, DateTime endTime)
        {
            return history != null
                && history.Count > 0
                && history.DateTimes[history.Count - 1] == endTime
                && !history.FillForward[history.Count - 1];
        }

        private static BarHistory FindHistory(List<BarHistory> histories, Symbol symbol)
        {
            foreach (var history in histories)
            {
                if (history.Symbol == symbol)
                {
                    return history;
                }
            }

            return null;
        }

        private static void Ensure(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
