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
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Interfaces;
using QuantConnect.Orders;

namespace QuantConnect.Algorithm.CSharp.WLStyle
{
    /// <summary>
    /// End-to-end Phase 4 WealthLab-parity demo: max-risk sizing, portfolio NSF admission,
    /// and AddParameter ranges exported for Lean's grid optimizer.
    /// </summary>
    /// <remarks>
    /// Monthly: rank SPY/QQQ/IWM by lookback return, try the top two with MaxOpenPositions=1
    /// so the second entry is NSF, and size the admitted entry with MaxRiskPercent plus a stop.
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
        private bool _parametersReady;
        private bool _exportDone;

        // Hand-check captures for the first admitted entry and the first NSF.
        private bool _capturedEntry;
        private bool _capturedNsf;
        private Symbol _firstEntrySymbol;
        private decimal _firstEntryQty;
        private decimal _firstEntryBasis;
        private decimal _firstEntryStop;
        private decimal _firstEntryEquity;
        private DateTime _firstEntrySignalUtc;
        private Symbol _firstNsfSymbol;
        private WLAdmissionReason _firstNsfReason;
        private decimal _firstNsfQty;
        private int _nsfTotal;
        private int _admittedEntries;

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 27570;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;

        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "OrderListHash", "3de4ce72945ea97c5ce9a38c9690dfcb" }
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
            if (!monthEnd || (_lastDecisionMonth.Year == sessionDate.Year && _lastDecisionMonth.Month == sessionDate.Month))
            {
                return;
            }

            _lastDecisionMonth = sessionDate;

            // Exit any filled holding before considering new entries this month.
            foreach (var symbol in _universe)
            {
                if (Portfolio[symbol].Quantity == 0)
                {
                    continue;
                }

                var held = FindHistory(histories, symbol);
                if (held == null || HasOpenAdapterOrder(symbol))
                {
                    continue;
                }

                var exitDecision = _admission.Evaluate(BuildContext(held, _nextIntentId++, WLAdmissionGate.Exit, Math.Abs(Portfolio[symbol].Quantity), 0m));
                Ensure(exitDecision.Admitted && !exitDecision.IsNsf, "Exit was not admitted.");
                ClosePosition(held, $"{OrderTagPrefix} exit {sessionDate:yyyyMMdd}");
                FeedLeanOrders();
                return; // wait for the exit to fill before entering
            }

            if (HasOpenAdapterOrder())
            {
                return;
            }

            var ranked = RankByLookback(histories, time);
            var attempts = 0;
            foreach (var symbol in ranked)
            {
                if (attempts >= 2)
                {
                    break;
                }

                attempts++;
                var history = FindHistory(histories, symbol);
                if (!IsCurrentRealBar(history, time) || Portfolio[symbol].Quantity != 0)
                {
                    continue;
                }

                var close = (decimal)history.Close[history.Count - 1];
                if (close <= 0m)
                {
                    continue;
                }

                var stop = close * (1m - _stopPct / 100m);
                var equity = Portfolio.TotalPortfolioValue;
                var rawQty = WLPositionSizing.Calculate(
                    new WLSizeRule(WLSizeMode.MaxRiskPercent, _riskPct),
                    new WLSizeContext(WLTradeSide.Long, equity, Portfolio.Cash, close, stop));
                var quantity = WLPositionSizing.Constrain(rawQty, lotSize: 1m, roundLotSize: null, entryVolume: null, volumePercent: null);
                if (quantity <= 0m)
                {
                    continue;
                }

                var intentId = _nextIntentId++;
                var exposure = quantity * close;
                var decision = _admission.Evaluate(BuildContext(history, intentId, WLAdmissionGate.Entry, quantity, exposure));
                if (!decision.Admitted)
                {
                    if (!_capturedNsf && decision.IsNsf)
                    {
                        _capturedNsf = true;
                        _firstNsfSymbol = symbol;
                        _firstNsfReason = decision.Reason;
                        _firstNsfQty = quantity;
                    }

                    if (decision.IsNsf)
                    {
                        _nsfTotal++;
                    }

                    continue;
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
                    _firstEntrySignalUtc = history.DateTimes[history.Count - 1];
                }

                FeedLeanOrders();
            }
        }

        protected override void BacktestComplete()
        {
            if (_exportDone)
            {
                return;
            }

            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "tmp",
                "lean-p4-demo");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "wl-parity-optimizer.json");
            if (File.Exists(path))
            {
                File.Delete(path);
            }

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
            Ensure(_nsfTotal >= 1, "Expected at least one NSF over the sample.");
            Ensure(_admittedEntries >= 1, "Expected at least one admitted entry.");

            // Hand check #1: first admitted size matches MaxRiskPercent on the recorded basis/stop/equity.
            var expectedRaw = WLPositionSizing.Calculate(
                new WLSizeRule(WLSizeMode.MaxRiskPercent, _riskPct),
                new WLSizeContext(
                    WLTradeSide.Long,
                    _firstEntryEquity,
                    null,
                    _firstEntryBasis,
                    _firstEntryStop));
            var expectedQty = WLPositionSizing.Constrain(expectedRaw, 1m, null, null, null);
            Ensure(_firstEntryQty == expectedQty,
                $"First entry qty {_firstEntryQty} != hand-check {expectedQty} "
                + $"(equity={_firstEntryEquity} basis={_firstEntryBasis} stop={_firstEntryStop}).");

            // Hand check #2: first NSF was a second-symbol attempt while max-open was 1.
            Ensure(_firstNsfSymbol != null && _firstNsfSymbol != _firstEntrySymbol,
                "First NSF should be a different symbol than the first admitted entry.");
            Ensure(_firstNsfQty > 0m, "First NSF quantity should be positive.");

            Log(string.Format(
                CultureInfo.InvariantCulture,
                "WL-PARITY entry={0} qty={1} basis={2} stop={3} equity={4} signal={5:yyyy-MM-dd} nsf={6} reason={7} nsfTotal={8} entries={9}",
                _firstEntrySymbol.Value,
                _firstEntryQty,
                _firstEntryBasis,
                _firstEntryStop,
                _firstEntryEquity,
                _firstEntrySignalUtc,
                _firstNsfSymbol.Value,
                _firstNsfReason,
                _nsfTotal,
                _admittedEntries));

            base.OnEndOfAlgorithm();
        }

        private List<Symbol> RankByLookback(List<BarHistory> histories, DateTime time)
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
