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
using QuantConnect.Algorithm.WLStyle;
using QuantConnect.Orders;
using QuantConnect.Securities;

namespace QuantConnect.Algorithm.CSharp.WLStyle
{
    /// <summary>
    /// Opt-in Studio example: the same SMA crossover as <see cref="SmaCrossWLStyle"/>,
    /// but resolves symbols and the Phase 4 size rule through the WLStudio helpers.
    /// With no overrides it trades one share of SPY exactly as the original does.
    /// </summary>
    [WLStudioCapabilities(1, "wl-symbols", "wl-sizer", "wl-sizer-amount")]
    public sealed class StudioSmaCrossWLStyle : WLStrategyBase
    {
        private readonly Dictionary<Symbol, TimeSeries> _fast = new();
        private readonly Dictionary<Symbol, TimeSeries> _slow = new();
        private Symbol _traded;
        private WLSizeRule _sizeRule;

        protected override WLStudioCapabilities StudioCapabilities => WLStudioCapabilities.SymbolsAndSizer;

        /// <summary>Resolved values captured for the integration assertions.</summary>
        public IReadOnlyList<Symbol> SubscribedSymbols => Securities.Keys.ToList();
        public DateTime EffectiveStart => StartDate;
        public DateTime EffectiveEnd => EndDate;
        public decimal EffectiveCash => Portfolio.Cash;
        public decimal InitialCash { get; private set; }
        public DateTime ConfiguredStart { get; private set; }
        public DateTime ConfiguredEnd { get; private set; }
        public WLSizeRule EffectiveRule => _sizeRule;

        public override void Initialize()
        {
            // Strategy defaults only. Overrides are applied once by the base after engine
            // setup, so job period and cash are honoured first.
            ConfiguredStart = WLStudioStartDate ?? new DateTime(2013, 10, 7);
            ConfiguredEnd = WLStudioEndDate ?? new DateTime(2013, 10, 11);
            InitialCash = WLStudioCash ?? 100000m;
            if (!WLStudioStartDate.HasValue)
            {
                SetStartDate(ConfiguredStart);
            }
            if (!WLStudioEndDate.HasValue)
            {
                SetEndDate(ConfiguredEnd);
            }
            if (!WLStudioCash.HasValue)
            {
                SetCash(InitialCash);
            }

            _sizeRule = WLSizeRuleOrDefault(new WLSizeRule(WLSizeMode.Quantity, 1m));

            var seen = new HashSet<Symbol>();
            foreach (var ticker in WLSymbolsOrDefault("SPY"))
            {
                // Deduplicate resolved identities, not just ticker text.
                var identity = QuantConnect.Symbol.Create(ticker, SecurityType.Equity, Market.USA);
                if (!seen.Add(identity))
                {
                    continue;
                }

                var security = AddEquity(ticker, Resolution.Minute);
                _traded ??= security.Symbol;
            }

            ValidateWLStudioCapabilities();
        }

        protected override void Initialize(BarHistory bars)
        {
            var fastPeriod = AddParameter("Fast", 10, 5, 15, 1);
            var slowPeriod = AddParameter("Slow", 30, 20, 50, 1);
            _fast.Add(bars.Symbol, WLSeries.SMA(bars.Close, fastPeriod));
            _slow.Add(bars.Symbol, WLSeries.SMA(bars.Close, slowPeriod));
        }

        protected override void Execute(BarHistory bars, int idx)
        {
            if (bars.Symbol != _traded || idx == 0)
            {
                return;
            }

            var bullish = _fast[bars.Symbol].CrossesOver(_slow[bars.Symbol], idx);
            var bearish = _fast[bars.Symbol].CrossesUnder(_slow[bars.Symbol], idx);
            if (!bullish && !bearish)
            {
                return;
            }

            if (bearish)
            {
                ClosePosition(bars, "SMA crossunder");
                return;
            }
            if (HasOpenPosition(bars, PositionType.Long))
            {
                return;
            }

            var basis = (decimal)bars.Close[idx];
            var raw = WLPositionSizing.Calculate(
                _sizeRule,
                new WLSizeContext(
                    WLTradeSide.Long,
                    Portfolio.TotalPortfolioValue,
                    Portfolio.Cash,
                    basis,
                    RiskStop: basis * 0.95m));
            var quantity = WLPositionSizing.Constrain(raw, 1m, null, null, null);
            if (quantity <= 0m)
            {
                return;
            }

            PlaceTrade(bars, TransactionType.Buy, OrderType.Market, quantity, signalName: "SMA crossover");
        }
    }
}
