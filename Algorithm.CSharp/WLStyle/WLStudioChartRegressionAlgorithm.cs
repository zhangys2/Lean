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
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Data;
using QuantConnect.Orders;

namespace QuantConnect.Algorithm.CSharp.WLStyle
{
    /// <summary>
    /// Small local SPY minute round trip used by the P5-F chart artifact regression.
    /// The three warm-up bars are delivered but never traded; the two fills come from
    /// Lean's own transaction handler so the artifact markers can be compared with the
    /// real order-event file instead of a recomputed signal.
    /// </summary>
    public sealed class WLStudioChartRegressionAlgorithm : WLStrategyBase
    {
        private const string EntryTag = "studio-chart-entry";
        private const string ExitTag = "studio-chart-exit";
        private bool _entrySent;
        private bool _exitSent;

        public override void Initialize()
        {
            SetStartDate(2013, 10, 7);
            SetEndDate(2013, 10, 7);
            SetCash(100000m);
            SetWarmUp(3);
            AddEquity("SPY", Resolution.Minute);
        }

        protected override void Initialize(BarHistory bars)
        {
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (bars.Symbol.Value != "SPY" || bars.DateTimes[idx].Date != StartDate.Date)
            {
                return;
            }

            if (!_entrySent)
            {
                _entrySent = true;
                PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: EntryTag);
                return;
            }

            if (!_exitSent && HasOpenPosition(bars, PositionType.Long))
            {
                _exitSent = true;
                ClosePosition(bars, ExitTag);
            }
        }
    }
}
