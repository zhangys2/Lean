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
using System.Text.Json;
using NodaTime;
using QuantConnect.Data;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Statistics;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>Options controlling opt-in WL-style ScoreCard sampling and artifacts.</summary>
    public sealed record WLScoreCardOptions
    {
        /// <summary>Whether to count a market-exit bar as a full held bar.</summary>
        public bool CountMarketExitAsFullBar { get; init; }

        /// <summary>Object-store key prefix for the equity, trade, and NSF artifacts.</summary>
        public string ArtifactKeyPrefix { get; init; } = "wl-scorecard";

        /// <summary>Monthly minimum acceptable return used for Sortino.</summary>
        public decimal MonthlyMinimumAcceptableReturn { get; init; }

        /// <summary>Optional effective monthly risk-free returns keyed by algorithm-local month start.</summary>
        public IReadOnlyDictionary<DateTime, decimal> MonthlyRiskFreeReturns { get; init; }
    }

    public abstract partial class WLStrategyBase
    {
        private readonly List<WLScoreCardEquityPoint> _wlScoreCardEquityPoints = new();
        private readonly Dictionary<Symbol, List<WLScoreCardBar>> _wlScoreCardBars = new();
        private readonly Dictionary<Symbol, WLFutureMarginSnapshot> _wlFutureEntryMargins = new();
        private readonly Dictionary<string, WLScoreCardTrade> _wlClosedTradeRows = new(StringComparer.Ordinal);
        private readonly HashSet<string> _wlPublishedSummaryMetrics = new(StringComparer.Ordinal);
        private WLScoreCardOptions _wlScoreCardOptions;
        private Func<WLScoreCardNsfSnapshot> _wlScoreCardNsf;
        private decimal _wlScoreCardStartingEquity;
        private WLBacktestReport _wlBacktestReport;

        /// <summary>Gets the latest calculated report, or null when ScoreCard is disabled/not sampled.</summary>
        protected WLBacktestReport WLBacktestReport => _wlBacktestReport;

        /// <summary>Enables opt-in sampling after each eligible closing scan.</summary>
        protected void EnableWLScoreCard(
            WLScoreCardOptions options,
            Func<WLScoreCardNsfSnapshot> nsf = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (_wlScoreCardOptions != null)
            {
                throw new InvalidOperationException("WL ScoreCard has already been enabled.");
            }
            if (string.IsNullOrWhiteSpace(options.ArtifactKeyPrefix)
                || options.ArtifactKeyPrefix.Contains('\\', StringComparison.Ordinal)
                || options.ArtifactKeyPrefix.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException("ScoreCard artifact prefix must be a safe non-empty object-store path.", nameof(options));
            }

            _wlScoreCardOptions = options with
            {
                MonthlyRiskFreeReturns = options.MonthlyRiskFreeReturns == null
                    ? null
                    : new Dictionary<DateTime, decimal>(options.MonthlyRiskFreeReturns)
            };
            _wlScoreCardNsf = nsf;
            _wlScoreCardStartingEquity = Portfolio.TotalPortfolioValue;
        }

        /// <summary>Samples account state after the final transaction scan for an eligible real-data slice.</summary>
        partial void SampleWLScoreCard(Slice slice)
        {
            if (_wlScoreCardOptions == null || IsWarmingUp || slice?.Bars == null ||
                !slice.Bars.Any(bar => !bar.Value.IsFillForward))
            {
                return;
            }

            var timeUtc = DateTime.SpecifyKind(slice.UtcTime, DateTimeKind.Utc);
            if (_wlScoreCardEquityPoints.Count > 0 && timeUtc <= _wlScoreCardEquityPoints[^1].TimeUtc)
            {
                return;
            }

            RecordScoreCardBars(slice);
            var exposure = Securities.Values.Any(security => security.Holdings.Quantity != 0m);
            _wlScoreCardEquityPoints.Add(
                new WLScoreCardEquityPoint(timeUtc, Portfolio.TotalPortfolioValue, exposure));

            CaptureFutureEntryMargins();
            var trades = TradeBuilder.ClosedTrades.Select(GetOrConvertTrade).ToArray();
            RemoveClosedFutureEntryMargins();
            var nsf = _wlScoreCardNsf?.Invoke();
            var input = new WLScoreCardInput(
                _wlScoreCardStartingEquity,
                _wlScoreCardEquityPoints.ToArray(),
                trades,
                nsf,
                _wlScoreCardOptions.MonthlyMinimumAcceptableReturn,
                _wlScoreCardOptions.MonthlyRiskFreeReturns,
                TimeZone);
            _wlBacktestReport = WLScoreCard.Calculate(input);
            AddSummaryMetrics(_wlBacktestReport);
            SaveArtifacts(_wlBacktestReport);
        }

        private WLScoreCardTrade GetOrConvertTrade(Trade trade)
        {
            var key = trade.Id ?? string.Join(",", trade.OrderIds.OrderBy(orderId => orderId));
            if (!_wlClosedTradeRows.TryGetValue(key, out var converted))
            {
                converted = ConvertTrade(trade);
                _wlClosedTradeRows.Add(key, converted);
            }
            return converted;
        }

        private WLScoreCardTrade ConvertTrade(Trade trade)
        {
            var symbols = trade.Symbols ?? new List<Symbol>();
            var symbolNames = symbols.Select(symbol => symbol.ID.ToString()).OrderBy(name => name, StringComparer.Ordinal);
            var representativeSymbol = symbols.FirstOrDefault();
            var entryBasis = 0m;
            var barsHeld = 0;
            if (representativeSymbol != null && Securities.TryGetValue(representativeSymbol, out var security))
            {
                var multiplier = security.SymbolProperties.ContractMultiplier;
                if (security.Type == SecurityType.Future
                    && _wlFutureEntryMargins.TryGetValue(representativeSymbol, out var marginSnapshot))
                {
                    entryBasis = marginSnapshot.Margin;
                }
                else
                {
                    entryBasis = Math.Abs(trade.EntryPrice * trade.Quantity * multiplier
                        * security.QuoteCurrency.ConversionRate);
                }
                barsHeld = GetBarsHeld(
                    representativeSymbol,
                    trade.EntryTime,
                    trade.ExitTime,
                    IsExitAtOpen(trade));
            }

            var fees = Math.Abs(trade.TotalFees);
            return new WLScoreCardTrade(
                string.Join(";", symbolNames),
                DateTime.SpecifyKind(trade.EntryTime, DateTimeKind.Utc),
                DateTime.SpecifyKind(trade.ExitTime, DateTimeKind.Utc),
                trade.Quantity,
                trade.EntryPrice,
                trade.ExitPrice,
                fees,
                entryBasis,
                trade.ProfitLoss - fees,
                barsHeld);
        }

        private void CaptureFutureEntryMargins()
        {
            foreach (var security in Securities.Values.Where(security => security.Type == SecurityType.Future))
            {
                var quantity = Portfolio[security.Symbol].Quantity;
                if (quantity == 0m)
                {
                    continue;
                }

                _wlFutureEntryMargins.TryGetValue(security.Symbol, out var prior);
                var margin = UpdateFutureEntryMargin(
                    prior?.Quantity ?? 0m,
                    prior?.Margin ?? 0m,
                    quantity,
                    amount => Math.Abs(security.BuyingPowerModel.GetInitialMarginRequirement(
                        new InitialMarginParameters(security, amount)).Value));
                _wlFutureEntryMargins[security.Symbol] = new WLFutureMarginSnapshot(quantity, margin);
            }
        }

        protected static decimal UpdateFutureEntryMargin(
            decimal priorQuantity,
            decimal priorMargin,
            decimal quantity,
            Func<decimal, decimal> marginForQuantity)
        {
            ArgumentNullException.ThrowIfNull(marginForQuantity);
            if (quantity == 0m)
            {
                return 0m;
            }
            if (priorQuantity == 0m || Math.Sign(quantity) != Math.Sign(priorQuantity))
            {
                return marginForQuantity(Math.Abs(quantity));
            }
            if (Math.Abs(quantity) == Math.Abs(priorQuantity))
            {
                return priorMargin;
            }
            if (Math.Abs(quantity) < Math.Abs(priorQuantity))
            {
                return priorMargin * Math.Abs(quantity / priorQuantity);
            }
            return priorMargin + marginForQuantity(Math.Abs(quantity) - Math.Abs(priorQuantity));
        }

        private void RemoveClosedFutureEntryMargins()
        {
            foreach (var symbol in _wlFutureEntryMargins.Keys.ToArray())
            {
                if (Portfolio[symbol].Quantity == 0m && !TradeBuilder.HasOpenPosition(symbol))
                {
                    _wlFutureEntryMargins.Remove(symbol);
                }
            }
        }

        private void RecordScoreCardBars(Slice slice)
        {
            foreach (var entry in slice.Bars)
            {
                if (!_wlScoreCardBars.TryGetValue(entry.Key, out var bars))
                {
                    bars = new List<WLScoreCardBar>();
                    _wlScoreCardBars.Add(entry.Key, bars);
                }

                var bar = entry.Value;
                if (bars.Count == 0 || bar.EndTime > bars[^1].EndTimeLocal)
                {
                    bars.Add(new WLScoreCardBar(bar.Time, bar.EndTime, bar.IsFillForward));
                }
            }
        }

        private int GetBarsHeld(Symbol symbol, DateTime entryUtc, DateTime exitUtc, bool exitAtOpen)
        {
            if (!_wlScoreCardBars.TryGetValue(symbol, out var bars))
            {
                return 0;
            }

            var timeZone = Securities[symbol].Exchange.TimeZone;
            var entryLocal = Instant.FromDateTimeUtc(DateTime.SpecifyKind(entryUtc, DateTimeKind.Utc))
                .InZone(timeZone).LocalDateTime.ToDateTimeUnspecified();
            var exitLocal = Instant.FromDateTimeUtc(DateTime.SpecifyKind(exitUtc, DateTimeKind.Utc))
                .InZone(timeZone).LocalDateTime.ToDateTimeUnspecified();
            return WLScoreCard.CalculateBarsHeld(
                bars, entryLocal, exitLocal, exitAtOpen, _wlScoreCardOptions.CountMarketExitAsFullBar);
        }

        private bool IsExitAtOpen(Trade trade)
        {
            var closingDirection = trade.Direction == TradeDirection.Long
                ? OrderDirection.Sell
                : OrderDirection.Buy;
            var closingOrder = trade.OrderIds
                .Select(Transactions.GetOrderById)
                .Where(order => order != null && order.Direction == closingDirection)
                .OrderBy(order => order.Time)
                .LastOrDefault();
            return closingOrder?.Type is OrderType.Market or OrderType.MarketOnOpen;
        }

        private void AddSummaryMetrics(WLBacktestReport report)
        {
            SetSummaryStatistic("WL_NetProfit", report.NetProfit);
            SetSummaryStatistic("WL_NetProfitPct", report.NetProfitPercent);
            SetSummaryStatistic("WL_APR", report.AprPercent);
            SetSummaryStatistic("WL_MaxDrawdown", report.MaximumDrawdown);
            SetSummaryStatistic("WL_MaxDrawdownPct", report.MaximumDrawdownPercent);
            SetSummaryStatistic("WL_MaxDrawdownMagnitudePct", report.MaximumDrawdownMagnitude);
            SetSummaryStatistic("WL_RecoveryFactor", report.RecoveryFactor);
            SetSummaryStatistic("WL_ProfitFactor", report.ProfitFactor);
            SetSummaryStatistic("WL_GrossProfit", report.GrossProfit);
            SetSummaryStatistic("WL_GrossLoss", report.GrossLoss);
            SetSummaryStatistic("WL_SharpeRatio", report.SharpeRatio);
            SetSummaryStatistic("WL_SortinoRatio", report.SortinoRatio);
            SetSummaryStatistic("WL_WinRatePct", report.WinRatePercent);
            SetSummaryStatistic("WL_AvgProfitPct", report.AverageProfitPercent);
            SetSummaryStatistic("WL_AvgBarsHeld", report.AverageBarsHeld);
            SetSummaryStatistic("WL_ExposurePct", report.ExposurePercent);
            SetWLMetric("WL_TradeCount", report.TradeCount);
            SetWLMetric("WL_WinningTradeCount", report.WinningTradeCount);
            SetWLMetric("WL_LosingTradeCount", report.LosingTradeCount);
            SetWLMetric("WL_BreakEvenTradeCount", report.BreakEvenTradeCount);
            SetWLMetric("WL_NsfCount", report.NsfCount);
        }

        private void SetSummaryStatistic(string key, decimal? value)
        {
            if (value.HasValue)
            {
                SetWLMetric(key, value.Value.ToString(CultureInfo.InvariantCulture));
                _wlPublishedSummaryMetrics.Add(key);
            }
            else if (_wlPublishedSummaryMetrics.Remove(key))
            {
                // The statistics service has no remove API; an empty value clears the stale number.
                base.SetSummaryStatistic(key, string.Empty);
            }
        }

        private void SetWLMetric(string key, string value)
        {
            base.SetSummaryStatistic(key, value);
        }

        private void SetWLMetric(string key, int value)
        {
            base.SetSummaryStatistic(key, value.ToString(CultureInfo.InvariantCulture));
        }

        private sealed record WLFutureMarginSnapshot(decimal Quantity, decimal Margin);

        private void SaveArtifacts(WLBacktestReport report)
        {
            if (ObjectStore == null)
            {
                return;
            }
            var prefix = _wlScoreCardOptions.ArtifactKeyPrefix.TrimEnd('/');
            SaveArtifact($"{prefix}/equity-drawdown.json", report.EquityAndDrawdownCurve);
            SaveArtifact($"{prefix}/closed-trades.json", report.ClosedTrades);
            SaveArtifact($"{prefix}/nsf-positions.json", report.NsfPositions);
        }

        private void SaveArtifact<T>(string key, T value)
        {
            var json = JsonSerializer.Serialize(value);
            if (!ObjectStore.SaveString(key, json))
            {
                throw new IOException($"Unable to save WL ScoreCard artifact '{key}'.");
            }
        }
    }
}
