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
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Statistics;

namespace QuantConnect.Algorithm.CSharp.WLStyle
{
    /// <summary>Validates that opt-in ScoreCard sampling sees one completed Lean trade and exports artifacts.</summary>
    public sealed class WLPhase4ScoreCardRegressionAlgorithm : WLStrategyBase, IRegressionAlgorithmDefinition
    {
        private const string EntryTag = "WL ScoreCard entry";
        private const string ExitTag = "WL ScoreCard exit";
        private bool _entrySubmitted;
        private bool _exitSubmitted;
        private int _fillCount;

        public bool CanRunLocally => true;
        public List<Language> Languages => new() { Language.CSharp };
        public long DataPoints => 795;
        public int AlgorithmHistoryDataPoints => 0;
        public AlgorithmStatus AlgorithmStatus => AlgorithmStatus.Completed;

        public Dictionary<string, string> ExpectedStatistics => new()
        {
            { "Total Orders", "2" },
            { "Start Equity", "100000" },
            { "WL_NetProfit", "-2.086462660" },
            { "WL_NetProfitPct", "-0.00208646266" },
            { "WL_TradeCount", "1" },
            { "WL_NsfCount", "0" },
            { "OrderListHash", "d81217c8fcb19f7c791c4508b7549aac" }
        };

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            SetCash(100000);
            AddEquity("SPY", Resolution.Minute);
            EnableWLScoreCard(new WLScoreCardOptions());
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (!_entrySubmitted)
            {
                _entrySubmitted = true;
                PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: EntryTag);
                return;
            }

            if (!_exitSubmitted && HasOpenPosition(bars, PositionType.Long))
            {
                _exitSubmitted = true;
                ClosePosition(bars, ExitTag);
            }
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            if (orderEvent.Status == OrderStatus.Filled)
            {
                _fillCount++;
            }
        }

        protected override void BacktestComplete()
        {
            Ensure(_entrySubmitted && _exitSubmitted, "Expected one market round trip to be submitted.");
            Ensure(_fillCount == 2, $"Expected two fills; got {_fillCount}.");
            var report = WLBacktestReport;
            Ensure(report != null, "ScoreCard was not sampled after the closing scan.");
            Ensure(report.StartingEquity == 100000m, $"Unexpected starting equity {report.StartingEquity}.");
            Ensure(report.ClosedTrades.Count == 1, $"Expected one closed trade; got {report.ClosedTrades.Count}.");
            Ensure(report.TradeCount == 1, "Trade count did not match the fills-derived closed trade list.");
            var trade = report.ClosedTrades[0];
            Ensure(trade.Direction == TradeDirection.Long.ToString(), $"Unexpected trade side {trade.Direction}.");
            Ensure(trade.BarsHeld > 0, $"Expected a real held bar for the market round trip; got {trade.BarsHeld}.");
            Ensure(report.EquityAndDrawdownCurve.Count > 0, "Equity/drawdown curve was empty.");
            Ensure(report.NsfCount == 0, "Unexpected NSF positions.");
            Ensure(ObjectStore.ContainsKey("wl-scorecard/equity-drawdown.json"), "Equity artifact was not saved.");
            Ensure(ObjectStore.ContainsKey("wl-scorecard/closed-trades.json"), "Trade artifact was not saved.");
            Ensure(ObjectStore.ContainsKey("wl-scorecard/nsf-positions.json"), "NSF artifact was not saved.");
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
