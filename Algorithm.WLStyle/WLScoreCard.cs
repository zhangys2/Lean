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
using NodaTime;
using System.Text.Json.Serialization;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>One closing-equity observation made on an eligible real-data slice.</summary>
    public sealed record WLScoreCardEquityPoint(DateTime TimeUtc, decimal Equity, bool HasExposure);

    /// <summary>Source location of an order-producing strategy call.</summary>
    public sealed record WLOrderSource(string File, int Line);

    /// <summary>One fills-derived completed position supplied to the WL-style report.</summary>
    public sealed record WLScoreCardTrade(
        string Symbol,
        DateTime EntryTimeUtc,
        DateTime ExitTimeUtc,
        decimal Quantity,
        decimal EntryPrice,
        decimal ExitPrice,
        decimal Fees,
        decimal EntryBasis,
        decimal NetProfit,
        int BarsHeld,
        [property: JsonIgnore] string Direction = "Long")
    {
        /// <summary>Net return as a percentage of positive entry basis, or null when undefined.</summary>
        public decimal? ReturnPercent => EntryBasis > 0m ? 100m * NetProfit / EntryBasis : null;

        /// <summary>
        /// Maximum adverse excursion: the worst unrealized move away from the entry price, in account
        /// currency and non-positive for the recorded side. Null only when the row has no security,
        /// so there is no multiplier or conversion rate. With a security, the entry and exit fill
        /// prices always seed both extremes, including when no delivered bar carried prices: the
        /// value is then the fill-to-fill move, and it is zero when the entry price was the worst
        /// price. A zero is that result, not a stand-in for a missing bar.
        /// </summary>
        public decimal? Mae { get; init; }

        /// <summary>
        /// Maximum favourable excursion: the best unrealized move away from the entry price, in account
        /// currency and non-negative for the recorded side. Null under the same condition as <see cref="Mae"/>.
        /// </summary>
        public decimal? Mfe { get; init; }

        /// <summary>The adverse price move as a percentage of the entry price, or null when undefined.</summary>
        public decimal? MaePercent { get; init; }

        /// <summary>The favourable price move as a percentage of the entry price, or null when undefined.</summary>
        public decimal? MfePercent { get; init; }

        /// <summary>Strategy source location of the first entry order, when recorded.</summary>
        public WLOrderSource EntrySource { get; init; }

        /// <summary>Strategy source location of the last closing order, when recorded.</summary>
        public WLOrderSource ExitSource { get; init; }
    }

    /// <summary>A caller-owned snapshot of NSF position data.</summary>
    public sealed record WLScoreCardNsfPosition(
        string Symbol,
        DateTime SignalTimeUtc,
        string Reason,
        decimal Quantity);

    /// <summary>Optional caller-owned NSF count and export rows.</summary>
    public sealed record WLScoreCardNsfSnapshot(
        int TotalCount,
        IReadOnlyList<WLScoreCardNsfPosition> Positions);

    /// <summary>Immutable input for <see cref="WLScoreCard.Calculate"/>.</summary>
    public sealed record WLScoreCardInput(
        decimal StartingEquity,
        IReadOnlyList<WLScoreCardEquityPoint> EquityPoints,
        IReadOnlyList<WLScoreCardTrade> ClosedTrades,
        WLScoreCardNsfSnapshot NsfSnapshot = null,
        decimal MonthlyMinimumAcceptableReturn = 0m,
        IReadOnlyDictionary<DateTime, decimal> MonthlyRiskFreeReturns = null,
        DateTimeZone AlgorithmTimeZone = null);

    /// <summary>
    /// A delivered bar interval used to count real bars held and to bound excursions. Prices stay
    /// optional so a bar can be recorded without them; a bar without prices never bounds an excursion.
    /// </summary>
    public sealed record WLScoreCardBar(
        DateTime StartTimeLocal,
        DateTime EndTimeLocal,
        bool FillForward,
        decimal? Open = null,
        decimal? High = null,
        decimal? Low = null,
        decimal? Close = null);

    /// <summary>The worst and best prices a position saw between its entry and exit fill stamps.</summary>
    public sealed record WLScoreCardExcursion(decimal AdversePrice, decimal FavourablePrice);

    /// <summary>
    /// Where inside its bar a fill happened, as far as the fill model reveals it. Lean stamps every
    /// fill at <c>Security.LocalTime</c>, the bar's end, but the fill price comes from a different
    /// point of the bar per order type, so the stamp alone cannot say which prices the position saw.
    /// </summary>
    public enum WLScoreCardFillTiming
    {
        /// <summary>Priced at the bar's end (market, market-on-close): the whole bar was held.</summary>
        BarEnd,

        /// <summary>Priced at the bar's open (market-on-open): the entry bar was held, the exit bar was not.</summary>
        BarOpen,

        /// <summary>
        /// Priced somewhere inside the bar (stop, limit): the within-bar time is unknown, so no part of
        /// that bar is attributed to the position rather than guess.
        /// </summary>
        BarInterior
    }

    /// <summary>One equity-curve point and its peak-relative drawdown.</summary>
    public sealed record WLScoreCardCurvePoint(
        DateTime TimeUtc,
        decimal Equity,
        decimal Drawdown,
        decimal? DrawdownPercent);

    /// <summary>Stable scalar and table outputs for a WL-style backtest report.</summary>
    public sealed record WLBacktestReport
    {
        public decimal StartingEquity { get; init; }
        public decimal EndingEquity { get; init; }
        public decimal NetProfit { get; init; }
        public decimal? NetProfitPercent { get; init; }
        public decimal? AprPercent { get; init; }
        public decimal? MaximumDrawdown { get; init; }
        public decimal? MaximumDrawdownPercent { get; init; }
        public decimal? MaximumDrawdownMagnitude { get; init; }
        public decimal? RecoveryFactor { get; init; }
        public decimal? ProfitFactor { get; init; }
        public decimal GrossProfit { get; init; }
        public decimal GrossLoss { get; init; }
        public decimal? SharpeRatio { get; init; }
        public decimal? SortinoRatio { get; init; }
        public decimal? WinRatePercent { get; init; }
        public decimal? AverageProfitPercent { get; init; }
        public decimal? AverageBarsHeld { get; init; }
        public decimal? ExposurePercent { get; init; }
        public int TradeCount { get; init; }
        public int WinningTradeCount { get; init; }
        public int LosingTradeCount { get; init; }
        public int BreakEvenTradeCount { get; init; }
        public int NsfCount { get; init; }
        public IReadOnlyList<WLScoreCardCurvePoint> EquityAndDrawdownCurve { get; init; }
        public IReadOnlyList<WLScoreCardTrade> ClosedTrades { get; init; }
        public IReadOnlyList<WLScoreCardNsfPosition> NsfPositions { get; init; }
    }

    /// <summary>Calculates WL-style backtest statistics from explicit Lean-derived snapshots.</summary>
    public static class WLScoreCard
    {
        /// <summary>Calculates unrounded report scalars, curves, and fills-derived trade rows.</summary>
        public static WLBacktestReport Calculate(WLScoreCardInput input)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(input.EquityPoints);
            ArgumentNullException.ThrowIfNull(input.ClosedTrades);
            if (input.StartingEquity < 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(input), "Starting equity cannot be negative.");
            }
            if (input.NsfSnapshot?.TotalCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(input), "NSF count cannot be negative.");
            }

            var points = input.EquityPoints.OrderBy(point => point.TimeUtc).ToArray();
            for (var index = 1; index < points.Length; index++)
            {
                if (points[index].TimeUtc == points[index - 1].TimeUtc)
                {
                    throw new ArgumentException("Equity point timestamps must be unique.", nameof(input));
                }
            }

            var trades = input.ClosedTrades.ToArray();
            if (trades.Any(trade => trade == null || trade.BarsHeld < 0))
            {
                throw new ArgumentException("Trades must be non-null and bars held cannot be negative.", nameof(input));
            }
            if (trades.Any(trade => trade.ExitTimeUtc < trade.EntryTimeUtc))
            {
                throw new ArgumentException("A trade cannot exit before its entry.", nameof(input));
            }
            var endingEquity = points.Length == 0 ? input.StartingEquity : points[^1].Equity;
            var netProfit = endingEquity - input.StartingEquity;
            var netProfitPercent = input.StartingEquity == 0m
                ? 0m
                : 100m * netProfit / input.StartingEquity;
            var elapsedDays = points.Length == 0 ? 0d : (points[^1].TimeUtc - points[0].TimeUtc).TotalDays;
            var apr = input.StartingEquity <= 0m || elapsedDays <= 0d
                ? null
                : SafeDecimal(100d * (Math.Pow((double)(endingEquity / input.StartingEquity), 365d / elapsedDays) - 1d));

            var curves = BuildCurve(points, input.StartingEquity);
            // Keep the percent that belongs to the worst dollar point. A later 0% at a zero peak
            // must not replace an undefined percent at the actual worst point.
            var worstPoint = curves.Count == 0
                ? null
                : curves.Aggregate((worst, point) => point.Drawdown < worst.Drawdown ? point : worst);
            decimal? worstDrawdown = worstPoint?.Drawdown;
            // Numeric worst-percent stays independent of the worst dollar point, as the pinned
            // oracle requires. Only an undefined percent at the worst dollar point must stay
            // null instead of being replaced by a later 0% mark.
            var worstDrawdownPercent = worstPoint != null && !worstPoint.DrawdownPercent.HasValue
                ? (decimal?)null
                : curves.Select(point => point.DrawdownPercent).Min();
            decimal? maxDrawdownMagnitude = worstDrawdownPercent.HasValue
                ? Math.Abs(worstDrawdownPercent.Value)
                : null;
            // Recovery always uses the worst dollar drawdown, even when its percent is undefined.
            decimal? worstDollarMagnitude = worstDrawdown.HasValue ? Math.Abs(worstDrawdown.Value) : null;
            decimal? recovery = !worstDollarMagnitude.HasValue || worstDollarMagnitude == 0m
                ? null
                : netProfit / worstDollarMagnitude.Value;

            var winners = trades.Where(trade => trade.NetProfit > 0m).ToArray();
            var losers = trades.Where(trade => trade.NetProfit < 0m).ToArray();
            var grossProfit = winners.Sum(trade => trade.NetProfit);
            var grossLossMagnitude = Math.Abs(losers.Sum(trade => trade.NetProfit));
            decimal? profitFactor = grossLossMagnitude == 0m ? null : grossProfit / grossLossMagnitude;
            decimal? winRate = trades.Length == 0 ? null : 100m * winners.Length / trades.Length;
            decimal? averageProfitPercent = trades.Length == 0 || trades.Any(trade => trade.EntryBasis <= 0m)
                ? null
                : trades.Average(trade => 100m * trade.NetProfit / trade.EntryBasis);
            decimal? averageBarsHeld = trades.Length == 0 ? null : trades.Average(trade => (decimal)trade.BarsHeld);
            decimal? exposure = points.Length == 0 ? null : 100m * points.Count(point => point.HasExposure) / points.Length;

            var monthlyReturns = BuildMonthlyReturns(
                points, input.StartingEquity, input.AlgorithmTimeZone ?? DateTimeZone.Utc);
            var sharpe = CalculateSharpe(monthlyReturns, input.MonthlyRiskFreeReturns);
            var sortino = CalculateSortino(monthlyReturns, input.MonthlyMinimumAcceptableReturn);
            var nsfRows = input.NsfSnapshot?.Positions?.ToArray() ?? Array.Empty<WLScoreCardNsfPosition>();
            var nsfCount = input.NsfSnapshot?.TotalCount ?? 0;
            if (input.NsfSnapshot != null && nsfRows.Length > nsfCount)
            {
                throw new ArgumentException("NSF rows cannot exceed the supplied NSF total count.", nameof(input));
            }

            return new WLBacktestReport
            {
                StartingEquity = input.StartingEquity,
                EndingEquity = endingEquity,
                NetProfit = netProfit,
                NetProfitPercent = netProfitPercent,
                AprPercent = apr,
                MaximumDrawdown = worstDrawdown,
                MaximumDrawdownPercent = worstDrawdownPercent,
                MaximumDrawdownMagnitude = worstDrawdownPercent.HasValue
                    ? Math.Abs(worstDrawdownPercent.Value)
                    : null,
                RecoveryFactor = recovery,
                ProfitFactor = profitFactor,
                GrossProfit = grossProfit,
                GrossLoss = -grossLossMagnitude,
                SharpeRatio = sharpe,
                SortinoRatio = sortino,
                WinRatePercent = winRate,
                AverageProfitPercent = averageProfitPercent,
                AverageBarsHeld = averageBarsHeld,
                ExposurePercent = exposure,
                TradeCount = trades.Length,
                WinningTradeCount = winners.Length,
                LosingTradeCount = losers.Length,
                BreakEvenTradeCount = trades.Length - winners.Length - losers.Length,
                NsfCount = nsfCount,
                EquityAndDrawdownCurve = curves,
                ClosedTrades = Array.AsReadOnly(trades),
                NsfPositions = Array.AsReadOnly(nsfRows)
            };
        }

        /// <summary>Counts real bars overlapping a trade's holding interval.</summary>
        public static int CalculateBarsHeld(
            IReadOnlyList<WLScoreCardBar> bars,
            DateTime entryTimeLocal,
            DateTime exitTimeLocal,
            bool exitAtOpen,
            bool countMarketExitAsFullBar = false,
            bool exitStampIsBarEnd = false)
        {
            ArgumentNullException.ThrowIfNull(bars);
            if (exitTimeLocal < entryTimeLocal)
            {
                throw new ArgumentOutOfRangeException(nameof(exitTimeLocal), "Exit time cannot precede entry time.");
            }
            if (exitTimeLocal == entryTimeLocal)
            {
                return 0;
            }

            var realBars = bars.Where(bar => !bar.FillForward)
                .OrderBy(bar => bar.EndTimeLocal)
                .ToArray();
            var entryIndex = Array.FindIndex(realBars, bar =>
                bar.EndTimeLocal == entryTimeLocal
                || (bar.StartTimeLocal <= entryTimeLocal && entryTimeLocal < bar.EndTimeLocal));
            // Lean stamps fills at security.LocalTime (the bar end), so the stamped bar itself is
            // the exit bar. A caller supplying a bar-open stamp opts into the legacy convention.
            var exitIndex = exitAtOpen && !exitStampIsBarEnd
                ? Array.FindIndex(realBars, bar => bar.StartTimeLocal == exitTimeLocal)
                : -1;
            if (exitIndex < 0)
            {
                exitIndex = Array.FindIndex(realBars, bar =>
                    bar.EndTimeLocal == exitTimeLocal
                    || (bar.StartTimeLocal < exitTimeLocal && exitTimeLocal < bar.EndTimeLocal));
            }
            if (entryIndex < 0 || exitIndex < 0 || exitIndex <= entryIndex)
            {
                return 0;
            }

            var heldBars = exitIndex - entryIndex + 1;
            if (exitAtOpen && !countMarketExitAsFullBar)
            {
                heldBars--;
            }
            return Math.Max(0, heldBars);
        }

        /// <summary>
        /// Finds the worst and best price a position saw, from the delivered bars that lie entirely
        /// inside the holding window plus the two fill prices.
        /// </summary>
        /// <remarks>
        /// Lean stamps every fill at the end of the bar it happened in, but the fill price comes from a
        /// point of that bar that depends on the order type: a market or market-on-close order fills at
        /// the bar's end, a market-on-open order fills at the bar's open, and a stop or limit fills
        /// somewhere inside it. The window therefore starts and ends at the instant the fill model
        /// implies, not at the stamp: <see cref="WLScoreCardFillTiming.BarEnd"/> keeps the bar,
        /// <see cref="WLScoreCardFillTiming.BarOpen"/> counts the entry bar but drops the exit bar, and
        /// <see cref="WLScoreCardFillTiming.BarInterior"/> drops that bar on both sides. A bar counts
        /// only when its whole interval sits inside the window, so a partially overlapped bar is excluded
        /// rather than guessed at. Fill-forward bars repeat prices and never count, and a bar recorded
        /// without prices contributes nothing. The entry and exit fill prices always count, so a same-bar
        /// round trip and a gap with no delivered bars still bound both extremes.
        /// </remarks>
        public static WLScoreCardExcursion CalculateExcursion(
            IReadOnlyList<WLScoreCardBar> bars,
            DateTime? entryTimeLocal,
            DateTime? exitTimeLocal,
            decimal entryPrice,
            decimal exitPrice,
            bool longPosition,
            WLScoreCardFillTiming entryTiming = WLScoreCardFillTiming.BarEnd,
            WLScoreCardFillTiming exitTiming = WLScoreCardFillTiming.BarEnd)
        {
            ArgumentNullException.ThrowIfNull(bars);
            if (entryTimeLocal.HasValue && exitTimeLocal.HasValue && exitTimeLocal.Value < entryTimeLocal.Value)
            {
                throw new ArgumentOutOfRangeException(nameof(exitTimeLocal), "Exit time cannot precede entry time.");
            }

            var adverse = entryPrice;
            var favourable = entryPrice;
            void Include(decimal price)
            {
                adverse = longPosition ? Math.Min(adverse, price) : Math.Max(adverse, price);
                favourable = longPosition ? Math.Max(favourable, price) : Math.Min(favourable, price);
            }

            void IncludeBar(WLScoreCardBar bar, DateTime entryBound, DateTime exitBound)
            {
                if (bar == null || bar.FillForward)
                {
                    return;
                }
                if (bar.StartTimeLocal < entryBound || bar.EndTimeLocal > exitBound)
                {
                    return;
                }
                if (bar.High.HasValue)
                {
                    Include(bar.High.Value);
                }
                if (bar.Low.HasValue)
                {
                    Include(bar.Low.Value);
                }
            }

            Include(exitPrice);
            if (entryTimeLocal.HasValue && exitTimeLocal.HasValue)
            {
                var entryBound = entryTiming == WLScoreCardFillTiming.BarOpen
                    ? BarStartEndingAt(bars, entryTimeLocal.Value) ?? entryTimeLocal.Value
                    : entryTimeLocal.Value;
                var exitBound = exitTiming == WLScoreCardFillTiming.BarEnd
                    ? exitTimeLocal.Value
                    : BarStartEndingAt(bars, exitTimeLocal.Value) ?? exitTimeLocal.Value;
                foreach (var bar in bars)
                {
                    IncludeBar(bar, entryBound, exitBound);
                }
            }
            return new WLScoreCardExcursion(adverse, favourable);
        }

        /// <summary>Gets the start of the delivered, non-fill-forward bar that ends at the stamp.</summary>
        internal static DateTime? BarStartEndingAt(IReadOnlyList<WLScoreCardBar> bars, DateTime stamp)
        {
            if (bars == null)
            {
                return null;
            }
            for (var index = bars.Count - 1; index >= 0; index--)
            {
                var bar = bars[index];
                if (bar != null && !bar.FillForward && bar.EndTimeLocal == stamp)
                {
                    return bar.StartTimeLocal;
                }
            }
            return null;
        }

        /// <summary>Adds the account-currency and percentage excursions for one closed trade row.</summary>
        /// <param name="trade">The trade row whose entry price, quantity and side anchor the excursions.</param>
        /// <param name="excursion">The prices found by <see cref="CalculateExcursion"/>.</param>
        /// <param name="contractMultiplier">The symbol's contract multiplier.</param>
        /// <param name="conversionRate">The quote-currency to account-currency conversion rate.</param>
        public static WLScoreCardTrade WithExcursion(
            WLScoreCardTrade trade,
            WLScoreCardExcursion excursion,
            decimal contractMultiplier,
            decimal conversionRate)
        {
            ArgumentNullException.ThrowIfNull(trade);
            ArgumentNullException.ThrowIfNull(excursion);

            // Lean's TradeDirection defaults to Long, so any side other than an explicit Short keeps
            // the long sign instead of silently flipping the numbers.
            var sign = string.Equals(trade.Direction, "Short", StringComparison.OrdinalIgnoreCase) ? -1m : 1m;
            var valuePerPoint = Math.Abs(trade.Quantity) * contractMultiplier * conversionRate;
            decimal? Percent(decimal price) => trade.EntryPrice > 0m
                ? 100m * sign * (price - trade.EntryPrice) / trade.EntryPrice
                : null;

            return trade with
            {
                Mae = sign * (excursion.AdversePrice - trade.EntryPrice) * valuePerPoint,
                Mfe = sign * (excursion.FavourablePrice - trade.EntryPrice) * valuePerPoint,
                MaePercent = Percent(excursion.AdversePrice),
                MfePercent = Percent(excursion.FavourablePrice)
            };
        }

        /// <summary>Converts an annual effective yield into an effective monthly yield.</summary>
        public static decimal AnnualYieldToMonthlyReturn(decimal annualYield)
        {
            if (annualYield <= -1m)
            {
                throw new ArgumentOutOfRangeException(nameof(annualYield), "Annual yield must exceed -100%.");
            }
            return SafeDecimal(Math.Pow((double)(1m + annualYield), 1d / 12d) - 1d)
                ?? throw new OverflowException("Monthly risk-free return is outside the decimal range.");
        }

        private static System.Collections.ObjectModel.ReadOnlyCollection<WLScoreCardCurvePoint> BuildCurve(
            WLScoreCardEquityPoint[] points,
            decimal startingEquity)
        {
            var result = new List<WLScoreCardCurvePoint>(points.Length);
            var peak = startingEquity;
            foreach (var point in points)
            {
                peak = Math.Max(peak, point.Equity);
                var drawdown = point.Equity - peak;
                decimal? drawdownPercent = peak == 0m ? null : 100m * drawdown / peak;
                result.Add(new WLScoreCardCurvePoint(point.TimeUtc, point.Equity, drawdown, drawdownPercent));
            }
            return result.AsReadOnly();
        }

        private static IReadOnlyList<(DateTime Month, decimal? Return)> BuildMonthlyReturns(
            WLScoreCardEquityPoint[] points,
            decimal startingEquity,
            DateTimeZone algorithmTimeZone)
        {
            if (points.Length == 0)
            {
                return Array.Empty<(DateTime, decimal?)>();
            }
            var monthEnds = points
                .GroupBy(point =>
                {
                    var utc = DateTime.SpecifyKind(point.TimeUtc, DateTimeKind.Utc);
                    var local = Instant.FromDateTimeUtc(utc).InZone(algorithmTimeZone).LocalDateTime;
                    return new DateTime(local.Year, local.Month, 1);
                })
                .Select(group => (Month: group.Key, Equity: group.Last().Equity))
                .ToArray();
            var result = new List<(DateTime Month, decimal? Return)>(monthEnds.Length);
            var previous = startingEquity;
            foreach (var month in monthEnds)
            {
                decimal? monthlyReturn = previous == 0m ? null : month.Equity / previous - 1m;
                result.Add((month.Month, monthlyReturn));
                previous = month.Equity;
            }
            return result.AsReadOnly();
        }

        private static decimal? CalculateSharpe(
            IReadOnlyList<(DateTime Month, decimal? Return)> returns,
            IReadOnlyDictionary<DateTime, decimal> riskFreeReturns)
        {
            if (returns.Count < 2 || returns.Any(item => !item.Return.HasValue))
            {
                return null;
            }

            var monthlyReturns = returns.Select(item => item.Return.Value).ToArray();
            var excessReturns = returns.Select(item => item.Return.Value -
                (riskFreeReturns != null && riskFreeReturns.TryGetValue(item.Month, out var riskFree)
                    ? riskFree
                    : 0m)).ToArray();
            var averageExcessReturn = excessReturns.Average();
            var returnAverage = monthlyReturns.Average();
            var returnVariance = monthlyReturns.Sum(value => (value - returnAverage) * (value - returnAverage))
                / (monthlyReturns.Length - 1);
            if (returnVariance <= 0m)
            {
                return null;
            }

            return SafeDecimal((double)(12m * averageExcessReturn
                / (decimal)Math.Sqrt((double)returnVariance * 12d)));
        }

        private static decimal? CalculateSortino(
            IReadOnlyList<(DateTime Month, decimal? Return)> returns,
            decimal minimumAcceptableReturn)
        {
            if (returns.Count == 0 || returns.Any(item => !item.Return.HasValue))
            {
                return null;
            }
            var values = returns.Select(item => item.Return.Value).ToArray();
            var shortfalls = values.Select(value => value - minimumAcceptableReturn)
                .Where(value => value < 0m)
                .ToArray();
            if (shortfalls.Length == 0)
            {
                return null;
            }
            var downsideDeviation = Math.Sqrt((double)shortfalls.Average(value => value * value));
            if (downsideDeviation == 0d)
            {
                return null;
            }
            var excessAverage = values.Average(value => value - minimumAcceptableReturn);
            return SafeDecimal(Math.Sqrt(12d) * (double)excessAverage / downsideDeviation);
        }

        private static decimal? SafeDecimal(double value)
        {
            return double.IsFinite(value) && value <= (double)decimal.MaxValue && value >= (double)decimal.MinValue
                ? (decimal)value
                : null;
        }
    }

    /// <summary>
    /// The bars delivered while one position is open, with running extremes. A caller keeps one window
    /// per symbol while that symbol holds a position and drops it when the position goes flat, so the
    /// retained state is bounded by the open holds and never grows with the length of the run. Each
    /// added bar is folded once and each closing row reads constant state, so a long run stays linear.
    /// </summary>
    public sealed class WLScoreCardExcursionWindow
    {
        private readonly List<WLScoreCardBar> _bars = new();
        private int _episodeStart = -1;
        private decimal? _foldedLow;
        private decimal? _foldedHigh;
        private DateTime? _foldedStartsAfter;

        /// <summary>Gets the number of retained bars, which is the length of the current hold.</summary>
        public int Count => _bars.Count;

        /// <summary>Gets a value indicating whether a position has been observed in this window.</summary>
        public bool HasEpisode => _episodeStart >= 0;

        /// <summary>Gets the net position sign the episode began with, or 0 before an episode starts.</summary>
        public int EpisodeSign { get; private set; }

        /// <summary>Gets the net position size the episode began with, or 0 before an episode starts.</summary>
        public decimal EpisodeQuantity { get; private set; }

        /// <summary>
        /// Gets the net position size still open at the last sample, or 0 before one was observed. A
        /// pyramid grows it, a partial exit shrinks it, and only a close that exhausts it ends the hold.
        /// </summary>
        public decimal OpenQuantity { get; private set; }

        /// <summary>
        /// Gets the retained bars in delivery order, which is the same sequence
        /// <see cref="WLScoreCard.CalculateBarsHeld"/> counts, so bars held stays identical.
        /// </summary>
        public IReadOnlyList<WLScoreCardBar> Bars => _bars;

        /// <summary>Adds one delivered bar; fill-forward, stale and duplicate bars are ignored.</summary>
        public void Add(WLScoreCardBar bar)
        {
            if (bar == null || bar.FillForward)
            {
                return;
            }
            if (_bars.Count > 0 && bar.EndTimeLocal <= _bars[^1].EndTimeLocal)
            {
                return;
            }
            // Every bar between the entry bar and the newest one is interior, so fold the bar that the
            // newest one supersedes. The entry bar itself is never folded; its range counts only when
            // the entry fill was priced at its open.
            if (HasEpisode && _bars.Count - 1 > _episodeStart)
            {
                Fold(_bars[^1]);
            }
            _bars.Add(bar);
        }

        /// <summary>
        /// Starts a new episode at the newest bar, which is the bar that reported the open position.
        /// Earlier bars belong to a position that is gone and are dropped.
        /// </summary>
        /// <param name="positionSign">The net position sign the episode begins with.</param>
        /// <param name="positionQuantity">The net position size the episode begins with.</param>
        public void BeginEpisode(int positionSign = 0, decimal positionQuantity = 0m)
        {
            var last = _bars.Count == 0 ? null : _bars[^1];
            _bars.Clear();
            _foldedLow = null;
            _foldedHigh = null;
            _foldedStartsAfter = null;
            _episodeStart = -1;
            EpisodeSign = positionSign;
            EpisodeQuantity = Math.Abs(positionQuantity);
            OpenQuantity = Math.Abs(positionQuantity);
            if (last != null)
            {
                _bars.Add(last);
                _episodeStart = 0;
            }
        }

        /// <summary>
        /// Records the net position size still open after a sample, so the next close can be compared
        /// with what was actually held rather than with the size the episode started at.
        /// </summary>
        /// <param name="positionQuantity">The net position size currently open.</param>
        public void ObserveOpenQuantity(decimal positionQuantity)
        {
            OpenQuantity = Math.Abs(positionQuantity);
        }

        /// <summary>
        /// Reads the worst and best price of the position that is closing now, with the same rule as
        /// <see cref="WLScoreCard.CalculateExcursion"/> over the bars of this window.
        /// </summary>
        public WLScoreCardExcursion CalculateExcursion(
            DateTime? entryTimeLocal,
            DateTime? exitTimeLocal,
            decimal entryPrice,
            decimal exitPrice,
            bool longPosition,
            WLScoreCardFillTiming entryTiming = WLScoreCardFillTiming.BarEnd,
            WLScoreCardFillTiming exitTiming = WLScoreCardFillTiming.BarEnd)
        {
            if (_bars.Count == 0)
            {
                return WLScoreCard.CalculateExcursion(
                    _bars, entryTimeLocal, exitTimeLocal, entryPrice, exitPrice, longPosition,
                    entryTiming, exitTiming);
            }

            var entryBound = entryTimeLocal;
            if (entryTiming == WLScoreCardFillTiming.BarOpen && entryTimeLocal.HasValue)
            {
                entryBound = WLScoreCard.BarStartEndingAt(_bars, entryTimeLocal.Value) ?? entryTimeLocal;
            }
            var exitBound = exitTimeLocal;
            if (exitTiming != WLScoreCardFillTiming.BarEnd && exitTimeLocal.HasValue)
            {
                exitBound = WLScoreCard.BarStartEndingAt(_bars, exitTimeLocal.Value) ?? exitTimeLocal;
            }

            // The folded extremes cover the bars after the entry bar and before the newest one, which is
            // the exit bar of a row that closes now. They are only this row's bars when the row entered no
            // later than the first folded bar: a pyramided slice enters after the episode started, and
            // prices printed before its entry must not reach it. In either of those cases the bounded scan
            // over this window gives the exact answer.
            var newest = _bars[^1];
            if (!entryTimeLocal.HasValue || !exitTimeLocal.HasValue
                || (exitBound.HasValue && newest.EndTimeLocal > exitBound.Value)
                || (entryBound.HasValue && _foldedStartsAfter is { } foldedStart && entryBound.Value > foldedStart))
            {
                return WLScoreCard.CalculateExcursion(
                    _bars, entryTimeLocal, exitTimeLocal, entryPrice, exitPrice, longPosition,
                    entryTiming, exitTiming);
            }

            var adverse = entryPrice;
            var favourable = entryPrice;
            void Include(decimal price)
            {
                adverse = longPosition ? Math.Min(adverse, price) : Math.Max(adverse, price);
                favourable = longPosition ? Math.Max(favourable, price) : Math.Min(favourable, price);
            }

            void IncludeBar(WLScoreCardBar bar)
            {
                if (bar == null || bar.FillForward)
                {
                    return;
                }
                if (entryBound.HasValue && bar.StartTimeLocal < entryBound.Value)
                {
                    return;
                }
                if (exitBound.HasValue && bar.EndTimeLocal > exitBound.Value)
                {
                    return;
                }
                if (bar.High.HasValue)
                {
                    Include(bar.High.Value);
                }
                if (bar.Low.HasValue)
                {
                    Include(bar.Low.Value);
                }
            }

            Include(exitPrice);
            if (_foldedLow.HasValue)
            {
                Include(_foldedLow.Value);
            }
            if (_foldedHigh.HasValue)
            {
                Include(_foldedHigh.Value);
            }
            if (HasEpisode)
            {
                IncludeBar(_bars[_episodeStart]);
            }
            IncludeBar(newest);
            return new WLScoreCardExcursion(adverse, favourable);
        }

        private void Fold(WLScoreCardBar bar)
        {
            // The earliest start of the folded range decides whether a later entering row may reuse it.
            _foldedStartsAfter = _foldedStartsAfter.HasValue
                ? (bar.StartTimeLocal < _foldedStartsAfter.Value ? bar.StartTimeLocal : _foldedStartsAfter.Value)
                : bar.StartTimeLocal;
            if (bar.High.HasValue)
            {
                _foldedHigh = _foldedHigh.HasValue ? Math.Max(_foldedHigh.Value, bar.High.Value) : bar.High.Value;
            }
            if (bar.Low.HasValue)
            {
                _foldedLow = _foldedLow.HasValue ? Math.Min(_foldedLow.Value, bar.Low.Value) : bar.Low.Value;
            }
        }
    }
}
