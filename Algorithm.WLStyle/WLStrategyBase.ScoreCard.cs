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
using NodaTime.TimeZones;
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

        /// <summary>Object-store key prefix for ScoreCard artifacts.</summary>
        public string ArtifactKeyPrefix { get; init; } = "wl-scorecard";

        /// <summary>Monthly minimum acceptable return used for Sortino.</summary>
        public decimal MonthlyMinimumAcceptableReturn { get; init; }

        /// <summary>Optional effective monthly risk-free returns keyed by algorithm-local month start.</summary>
        public IReadOnlyDictionary<DateTime, decimal> MonthlyRiskFreeReturns { get; init; }
    }

    public abstract partial class WLStrategyBase
    {
        private readonly List<WLScoreCardEquityPoint> _wlScoreCardEquityPoints = new();
        private readonly Dictionary<Symbol, WLScoreCardExcursionWindow> _wlScoreCardWindows = new();
        private readonly Dictionary<Symbol, decimal> _wlScoreCardClosedQuantities = new();
        private int _wlScoreCardConvertedTradeCount;
        private readonly Dictionary<Symbol, WLFutureMarginSnapshot> _wlFutureEntryMargins = new();
        private readonly Dictionary<string, WLScoreCardTrade> _wlClosedTradeRows = new(StringComparer.Ordinal);
        private readonly HashSet<string> _wlPublishedSummaryMetrics = new(StringComparer.Ordinal);
        private WLScoreCardOptions _wlScoreCardOptions;
        private Func<WLScoreCardNsfSnapshot> _wlScoreCardNsf;
        private decimal _wlScoreCardStartingEquity;
        private DateTimeOffset _wlScoreCardStartingTimeUtc;
        private string _wlScoreCardEnablementZone;
        private int _wlWarmupSlices;
        private int _wlMissingBarSlices;
        private int _wlFillForwardOnlySlices;
        private readonly List<WLPeriodRejectedTimestamp> _wlRejectedTimestamps = new();
        private WLBacktestReport _wlBacktestReport;
        private bool _wlScoreCardFinalized;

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
            _wlScoreCardStartingTimeUtc = DateTime.SpecifyKind(UtcTime, DateTimeKind.Utc);
            _wlScoreCardEnablementZone = TimeZone.Id;
        }

        /// <summary>Samples account state after the final transaction scan for an eligible real-data slice.</summary>
        partial void SampleWLScoreCard(Slice slice)
        {
            if (_wlScoreCardOptions == null)
            {
                return;
            }
            if (IsWarmingUp)
            {
                _wlWarmupSlices++;
                return;
            }
            if (slice?.Bars == null || slice.Bars.Count == 0)
            {
                _wlMissingBarSlices++;
                return;
            }
            if (!slice.Bars.Any(bar => !bar.Value.IsFillForward))
            {
                _wlFillForwardOnlySlices++;
                return;
            }

            var timeUtc = DateTime.SpecifyKind(slice.UtcTime, DateTimeKind.Utc);
            if (_wlScoreCardEquityPoints.Count > 0 && timeUtc <= _wlScoreCardEquityPoints[^1].TimeUtc)
            {
                _wlRejectedTimestamps.Add(new WLPeriodRejectedTimestamp(timeUtc,
                    timeUtc == _wlScoreCardEquityPoints[^1].TimeUtc ? "duplicate-timestamp" : "out-of-order"));
                return;
            }

            RecordScoreCardBars(slice);
            var exposure = Securities.Values.Any(security => security.Holdings.Quantity != 0m);
            _wlScoreCardEquityPoints.Add(
                new WLScoreCardEquityPoint(timeUtc, Portfolio.TotalPortfolioValue, exposure));
            ConvertNewClosedTrades();
            CloseScoreCardWindows();
        }

        /// <summary>
        /// Reports, summary keys and artifacts are published exactly once, after the last slice,
        /// before BacktestComplete and before the engine flushes the final results packet.
        /// </summary>
        partial void FinalizeWLScoreCard()
        {
            if (_wlScoreCardOptions == null || _wlScoreCardFinalized)
            {
                return;
            }
            _wlScoreCardFinalized = true;

            var allocation = _wlFutureEntryMargins.ToDictionary(
                pair => pair.Key,
                pair => new WLFutureMarginSnapshot(pair.Value.Quantity, pair.Value.Margin));
            var trades = TradeBuilder.ClosedTrades.Select(trade => GetOrConvertTrade(trade, allocation)).ToArray();
            var points = _wlScoreCardEquityPoints.ToArray();
            var input = new WLScoreCardInput(
                _wlScoreCardStartingEquity,
                points,
                trades,
                _wlScoreCardNsf?.Invoke(),
                _wlScoreCardOptions.MonthlyMinimumAcceptableReturn,
                _wlScoreCardOptions.MonthlyRiskFreeReturns,
                TimeZone);
            _wlBacktestReport = WLScoreCard.Calculate(input);
            AddSummaryMetrics(_wlBacktestReport);
            SaveArtifacts(_wlBacktestReport, points);
        }

        private void ConvertNewClosedTrades()
        {
            // Margin belongs to the position that was open before this sample; assign it to the
            // trades that just closed, then let the open snapshot follow the remaining quantity.
            var allocation = _wlFutureEntryMargins.ToDictionary(
                pair => pair.Key,
                pair => new WLFutureMarginSnapshot(pair.Value.Quantity, pair.Value.Margin));
            CaptureFutureEntryMargins();
            _wlScoreCardClosedQuantities.Clear();
            // Rows are appended as trades close, so only the new suffix needs converting; the earlier
            // rows are already cached. This keeps a per-sample cost from growing with the run.
            var closedTrades = TradeBuilder.ClosedTrades;
            var first = Math.Min(_wlScoreCardConvertedTradeCount, closedTrades.Count);
            for (var index = first; index < closedTrades.Count; index++)
            {
                var trade = closedTrades[index];
                var converted = GetOrConvertTrade(trade, allocation);
                foreach (var symbol in trade.Symbols ?? new List<Symbol>())
                {
                    _wlScoreCardClosedQuantities.TryGetValue(symbol, out var closed);
                    _wlScoreCardClosedQuantities[symbol] = closed + converted.Quantity;
                }
            }
            _wlScoreCardConvertedTradeCount = closedTrades.Count;
            RemoveClosedFutureEntryMargins();
        }

        private WLScoreCardTrade GetOrConvertTrade(
            Trade trade, IReadOnlyDictionary<Symbol, WLFutureMarginSnapshot> allocation)
        {
            var key = trade.Id ?? string.Join(",", trade.OrderIds.OrderBy(orderId => orderId));
            if (!_wlClosedTradeRows.TryGetValue(key, out var converted))
            {
                converted = ConvertTrade(trade, allocation);
                _wlClosedTradeRows.Add(key, converted);
            }
            return converted;
        }

        private WLScoreCardTrade ConvertTrade(
            Trade trade, IReadOnlyDictionary<Symbol, WLFutureMarginSnapshot> allocation)
        {
            var symbols = trade.Symbols ?? new List<Symbol>();
            var symbolNames = symbols.Select(symbol => symbol.ID.ToString()).OrderBy(name => name, StringComparer.Ordinal);
            var representativeSymbol = symbols.FirstOrDefault();
            Security security = null;
            if (representativeSymbol != null)
            {
                Securities.TryGetValue(representativeSymbol, out security);
            }
            var entryBasis = 0m;
            var barsHeld = 0;
            DateTime? entryLocal = null;
            DateTime? exitLocal = null;
            if (security != null)
            {
                var multiplier = security.SymbolProperties.ContractMultiplier;
                if (security.Type == SecurityType.Future)
                {
                    // Only a margin captured while the position was open can fund a closed trade's
                    // basis. Without one the basis is undefined (0), never notional or live margin.
                    entryBasis = TakeFutureEntryBasis(trade, representativeSymbol, allocation);
                }
                else
                {
                    entryBasis = Math.Abs(trade.EntryPrice * trade.Quantity * multiplier
                        * security.QuoteCurrency.ConversionRate);
                }
                entryLocal = ToLocal(representativeSymbol, trade.EntryTime);
                exitLocal = ToLocal(representativeSymbol, trade.ExitTime);
                barsHeld = GetBarsHeld(
                    representativeSymbol,
                    entryLocal.Value,
                    exitLocal.Value,
                    IsExitAtOpen(trade));
            }

            var fees = Math.Abs(trade.TotalFees);
            var row = new WLScoreCardTrade(
                string.Join(";", symbolNames),
                DateTime.SpecifyKind(trade.EntryTime, DateTimeKind.Utc),
                DateTime.SpecifyKind(trade.ExitTime, DateTimeKind.Utc),
                trade.Quantity,
                trade.EntryPrice,
                trade.ExitPrice,
                fees,
                entryBasis,
                trade.ProfitLoss - fees,
                barsHeld,
                trade.Direction.ToString())
            {
                EntrySource = OrderSource(trade, entry: true),
                ExitSource = OrderSource(trade, entry: false)
            };

            // The multiplier and conversion rate come from the security, so without one the excursions
            // are genuinely unavailable.
            if (security == null)
            {
                return row;
            }
            // Where in its bar each fill happened decides whether that bar's range belongs to the
            // position. A trade opened and closed inside one delivered slice never has a window, because
            // the position is already flat when that slice is sampled: its two fills still bound both
            // extrema, with no bar range, exactly as for any other same-bar round trip.
            var isLong = trade.Direction == TradeDirection.Long;
            var entryTiming = FillTiming(trade, entry: true);
            var exitTiming = FillTiming(trade, entry: false);
            var excursion = _wlScoreCardWindows.TryGetValue(representativeSymbol, out var window)
                ? window.CalculateExcursion(
                    entryLocal, exitLocal, trade.EntryPrice, trade.ExitPrice, isLong, entryTiming, exitTiming)
                : WLScoreCard.CalculateExcursion(
                    Array.Empty<WLScoreCardBar>(), entryLocal, exitLocal,
                    trade.EntryPrice, trade.ExitPrice, isLong, entryTiming, exitTiming);
            return WLScoreCard.WithExcursion(
                row,
                excursion,
                security.SymbolProperties.ContractMultiplier,
                security.QuoteCurrency.ConversionRate);
        }

        /// <summary>
        /// The order that opened or closed the trade, chosen the way the excursion window already
        /// chooses it: this trade's own orders on that side of the position, in submission order, the
        /// first for the entry and the last for the exit. A reversal order is an exit here and an
        /// entry for the trade it opens, which is what the fills say.
        /// </summary>
        /// <returns>the order, or null when the trade carries no order id on that side</returns>
        private Order SideOrder(Trade trade, bool entry)
        {
            var direction = trade.Direction == TradeDirection.Long
                ? (entry ? OrderDirection.Buy : OrderDirection.Sell)
                : (entry ? OrderDirection.Sell : OrderDirection.Buy);
            var orders = trade.OrderIds
                .Select(Transactions.GetOrderById)
                .Where(order => order != null && order.Direction == direction)
                // Submission order; the id breaks a tie so two orders stamped in one slice still have
                // a stable first and last.
                .OrderBy(order => order.Time)
                .ThenBy(order => order.Id)
                .ToArray();
            return entry ? orders.FirstOrDefault() : orders.LastOrDefault();
        }

        /// <summary>
        /// The strategy source line that placed one side of a trade, or null when that order came from
        /// anywhere else (a liquidation, a framework-submitted order, an older run).
        /// </summary>
        private WLOrderSource OrderSource(Trade trade, bool entry)
        {
            var order = SideOrder(trade, entry);
            return order != null && _wlOrderSources.TryGetValue(order.Id, out var source) ? source : null;
        }

        /// <summary>
        /// Classifies where inside its bar one side of a trade filled. Lean stamps every fill at the
        /// bar's end, so the order type is the only evidence of the price's position in the bar.
        /// </summary>
        private WLScoreCardFillTiming FillTiming(Trade trade, bool entry)
        {
            var order = SideOrder(trade, entry);
            return order?.Type switch
            {
                // A market order fills at the security's price, which is the bar's close, and a
                // market-on-close order fills at that close too: the whole bar was held.
                OrderType.Market or OrderType.MarketOnClose => WLScoreCardFillTiming.BarEnd,
                // A market-on-open order fills at the bar's open although it is stamped at the bar's end.
                OrderType.MarketOnOpen => WLScoreCardFillTiming.BarOpen,
                // Stops and limits fill at a price inside the bar at an unknown time: attribute nothing.
                _ => WLScoreCardFillTiming.BarInterior
            };
        }

        private static decimal TakeFutureEntryBasis(
            Trade trade,
            Symbol symbol,
            IReadOnlyDictionary<Symbol, WLFutureMarginSnapshot> allocation)
        {
            if (allocation == null || !allocation.TryGetValue(symbol, out var snapshot)
                || snapshot.Margin <= 0m || snapshot.Quantity == 0m
                || Math.Sign(snapshot.Quantity) != (trade.Direction == TradeDirection.Long ? 1 : -1)
                || Math.Abs(snapshot.Quantity) < trade.Quantity)
            {
                return 0m;
            }

            var basis = snapshot.Margin / Math.Abs(snapshot.Quantity) * trade.Quantity;
            // The dictionary is owned by the caller; replace the consumed slice with what is left.
            var mutable = (Dictionary<Symbol, WLFutureMarginSnapshot>)allocation;
            mutable[symbol] = new WLFutureMarginSnapshot(
                snapshot.Quantity - Math.Sign(snapshot.Quantity) * trade.Quantity,
                snapshot.Margin - basis);
            return basis;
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
                var bar = entry.Value;
                if (bar.IsFillForward)
                {
                    continue;
                }

                // Trade conversion needs the security for its multiplier and conversion rate, so a
                // symbol the algorithm never added can never report an excursion.
                if (!Securities.TryGetValue(entry.Key, out _))
                {
                    continue;
                }

                var holding = Portfolio[entry.Key].Quantity;
                if (!_wlScoreCardWindows.TryGetValue(entry.Key, out var window))
                {
                    // Nothing is retained while a symbol is flat: a position that opens later starts its
                    // own episode, so bars from the flat time can never widen an excursion.
                    if (holding == 0m && !TradeBuilder.HasOpenPosition(entry.Key))
                    {
                        continue;
                    }
                    window = new WLScoreCardExcursionWindow();
                    _wlScoreCardWindows.Add(entry.Key, window);
                }

                window.Add(new WLScoreCardBar(
                    bar.Time, bar.EndTime, false,
                    bar.Open, bar.High, bar.Low, bar.Close));
                if (!window.HasEpisode && holding != 0m)
                {
                    // The position became visible at this bar, whose end is the entry fill stamp, so
                    // this bar is the entry bar of the episode.
                    window.BeginEpisode(Math.Sign(holding), holding);
                }
            }
        }

        /// <summary>
        /// Releases the bars of positions that are flat, and restarts a window when the net position
        /// flipped side in the same slice, so retained state tracks open holds only.
        /// </summary>
        private void CloseScoreCardWindows()
        {
            foreach (var pair in _wlScoreCardWindows.ToArray())
            {
                if (!Securities.TryGetValue(pair.Key, out _))
                {
                    _wlScoreCardWindows.Remove(pair.Key);
                    continue;
                }

                var holding = Portfolio[pair.Key].Quantity;
                if (holding == 0m && !TradeBuilder.HasOpenPosition(pair.Key))
                {
                    _wlScoreCardWindows.Remove(pair.Key);
                }
                else if (pair.Value.HasEpisode && IsNewScoreCardHold(pair.Value, pair.Key, holding))
                {
                    // The whole old hold closed in this slice and a new one is open, so the rows are
                    // already converted and the new hold starts its own episode at this bar.
                    pair.Value.BeginEpisode(Math.Sign(holding), holding);
                }
                else
                {
                    // Whatever survived this slice is what a later close has to exhaust to end the hold.
                    pair.Value.ObserveOpenQuantity(holding);
                }
            }
        }

        /// <summary>
        /// Whether the position now open is a new hold rather than the remainder of the old one. A
        /// partial exit leaves the same hold, and so does a partial exit of a pyramided episode: only a
        /// close that exhausts every unit that was open before the slice, or a reversal, ends the hold.
        /// </summary>
        private bool IsNewScoreCardHold(WLScoreCardExcursionWindow window, Symbol symbol, decimal holding)
        {
            if (Math.Sign(holding) != window.EpisodeSign)
            {
                return true;
            }
            return _wlScoreCardClosedQuantities.TryGetValue(symbol, out var closed)
                && closed > 0m && closed >= window.OpenQuantity;
        }

        private int GetBarsHeld(Symbol symbol, DateTime entryLocal, DateTime exitLocal, bool exitAtOpen)
        {
            if (!_wlScoreCardWindows.TryGetValue(symbol, out var window))
            {
                return 0;
            }

            return WLScoreCard.CalculateBarsHeld(
                window.Bars, entryLocal, exitLocal, exitAtOpen,
                _wlScoreCardOptions.CountMarketExitAsFullBar, exitStampIsBarEnd: true);
        }

        /// <summary>Converts a UTC fill stamp into the security's exchange-local bar time.</summary>
        private DateTime ToLocal(Symbol symbol, DateTime utcTime)
        {
            var timeZone = Securities[symbol].Exchange.TimeZone;
            return Instant.FromDateTimeUtc(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc))
                .InZone(timeZone).LocalDateTime.ToDateTimeUnspecified();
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

        private void SaveArtifacts(WLBacktestReport report, WLScoreCardEquityPoint[] points)
        {
            var prefix = _wlScoreCardOptions.ArtifactKeyPrefix.TrimEnd('/');
            var periodKey = $"{prefix}/period-returns.json";
            if (ObjectStore == null)
            {
                Log($"Unable to save WL ScoreCard artifact '{periodKey}': no object store.");
                return;
            }
            SaveArtifact($"{prefix}/equity-drawdown.json", report.EquityAndDrawdownCurve);
            // The artifact adds two fields the calculator row derives from the producer: the side of the
            // fills-derived trade, and the excursions. With a security, the entry and exit fills always
            // seed both extremes, so a row with no delivered bars still stores numbers (zero when the
            // entry price was that extreme). Null is only the no-security row, which has no multiplier.
            var tradeRows = report.ClosedTrades.Select(trade => new
            {
                trade.Symbol,
                trade.EntryTimeUtc,
                trade.ExitTimeUtc,
                trade.Quantity,
                trade.EntryPrice,
                trade.ExitPrice,
                trade.Fees,
                trade.EntryBasis,
                trade.NetProfit,
                trade.BarsHeld,
                trade.ReturnPercent,
                trade.Mae,
                trade.Mfe,
                trade.MaePercent,
                trade.MfePercent,
                Direction = trade.Direction,
                trade.EntrySource,
                trade.ExitSource
            }).ToArray();
            SaveArtifact($"{prefix}/closed-trades.json", tradeRows);
            SaveArtifact($"{prefix}/nsf-positions.json", report.NsfPositions);

            var periods = BuildPeriodArtifact(points);
            try
            {
                SaveArtifact(periodKey, periods);
            }
            catch (IOException error)
            {
                Log($"Unable to save WL ScoreCard artifact '{periodKey}': {error.Message}");
            }
        }

        private WLPeriodArtifact BuildPeriodArtifact(WLScoreCardEquityPoint[] points)
        {
            // Keep the full legacy snapshot. Only the producer restricts eligible observations
            // to the configured window; the calculator uses whole calendar periods.
            var first = 0;
            var end = points.Length;
            while (first < end && (points[first].TimeUtc < _wlScoreCardStartingTimeUtc.UtcDateTime || LocalTimeAt(first) < StartDate))
            {
                first++;
            }
            while (end > first && LocalTimeAt(end - 1) > EndDate)
            {
                end--;
            }
            var eligible = new ArraySegment<WLScoreCardEquityPoint>(points, first, end - first);
            var diagnostics = new WLPeriodSamplingDiagnostics
            {
                EligiblePointCount = eligible.Count,
                WarmupSliceCount = _wlWarmupSlices,
                MissingBarSliceCount = _wlMissingBarSlices,
                FillForwardOnlySliceCount = _wlFillForwardOnlySlices,
                NonIncreasingTimestampCount = _wlRejectedTimestamps.Count,
                RejectedTimestamps = _wlRejectedTimestamps
            };
            var runId = Environment.GetEnvironmentVariable("STUDIO_RUN_ID");
            var run = new WLPeriodRunMetadata(AlgorithmId, string.IsNullOrEmpty(runId) ? null : runId,
                DateTime.SpecifyKind(StartDate, DateTimeKind.Unspecified), DateTime.SpecifyKind(EndDate, DateTimeKind.Unspecified),
                TimeZone, _wlScoreCardEnablementZone, TzdbDateTimeZoneSource.Default.TzdbVersion, diagnostics);
            var options = new WLPeriodRatioOptions(_wlScoreCardOptions.MonthlyMinimumAcceptableReturn,
                _wlScoreCardOptions.MonthlyRiskFreeReturns ?? new Dictionary<DateTime, decimal>());
            return WLPeriodReturns.Calculate(new WLPeriodReturnInput(run, _wlScoreCardStartingEquity,
                _wlScoreCardStartingTimeUtc, eligible, options));

            DateTime LocalTimeAt(int index) =>
                Instant.FromDateTimeUtc(points[index].TimeUtc).InZone(TimeZone).LocalDateTime.ToDateTimeUnspecified();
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
