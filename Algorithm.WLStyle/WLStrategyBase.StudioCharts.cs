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
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using NodaTime;
using QuantConnect.Data.Market;
using QuantConnect.Indicators;
using QuantConnect.Orders;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>
    /// Optional, bounded per-symbol chart capture for Studio. Nothing happens unless the
    /// <c>wl-charts</c> parameter is explicitly <c>true</c>. Bars are accumulated into the
    /// adapter's existing per-symbol <see cref="BarHistory"/> during the normal lifecycle;
    /// this partial reads those histories plus the engine's real order events once, at the
    /// single end-of-algorithm call site, and writes one immutable object-store artifact per
    /// configured symbol. No growing artifact is rewritten per bar and no computed indicator
    /// value is ever fed back to strategy code.
    /// </summary>
    /// <remarks>
    /// This is a Studio visualization contract, not a WealthLab numerical-parity claim.
    /// The wire format is documented in <c>Algorithm.WLStyle/readme.md</c> as a proposed
    /// StudioResultDocument companion contract.
    /// </remarks>
    public abstract partial class WLStrategyBase
    {
        /// <summary>Set to <c>true</c> to enable chart capture. Absent or <c>false</c> is off.</summary>
        public const string StudioChartsEnabledKey = "wl-charts";

        /// <summary>Comma-separated equity tickers to capture; required when enabled.</summary>
        public const string StudioChartsSymbolsKey = "wl-charts-symbols";

        /// <summary>Optional local ISO start boundary (<c>yyyy-MM-dd</c> or <c>yyyy-MM-ddTHH:mm:ss</c>).</summary>
        public const string StudioChartsStartKey = "wl-charts-start";

        /// <summary>Optional local ISO end boundary; cannot extend past the run's end date.</summary>
        public const string StudioChartsEndKey = "wl-charts-end";

        /// <summary>Maximum combined bar + marker + indicator points per symbol (1..100000).</summary>
        public const string StudioChartsMaxPointsKey = "wl-charts-max-points";

        /// <summary>Comma subset of SMA, EMA, BB, RSI, MACD, ATR. Absent means no indicators.</summary>
        public const string StudioChartsIndicatorsKey = "wl-charts-indicators";

        /// <summary>Object-store key prefix: <c>wl-studio-chart/&lt;symbol&gt;.json</c>.</summary>
        public const string StudioChartsKeyPrefix = "wl-studio-chart";

        private const int DefaultMaxPoints = 20000;
        private const int HardMaxPoints = 100000;

        private static readonly Regex ChartTickerPattern = new(
            @"^[A-Z0-9][A-Z0-9.\-]{0,15}$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly HashSet<string> SupportedIndicators = new(StringComparer.OrdinalIgnoreCase)
        {
            "SMA", "EMA", "BB", "RSI", "MACD", "ATR"
        };

        private bool _studioChartsFinalized;

        /// <summary>
        /// Serializes the bounded chart artifacts once, after all bars and fills have been
        /// delivered. Invoked from the single <see cref="OnEndOfAlgorithm"/> call site in
        /// <c>WLStrategyBase.cs</c>.
        /// </summary>
        protected void FinalizeWLStudioCharts()
        {
            if (_studioChartsFinalized)
            {
                return;
            }
            _studioChartsFinalized = true;

            if (!IsWLStudioChartsEnabled())
            {
                return;
            }

            var options = ParseWLStudioChartOptions();
            if (ObjectStore == null)
            {
                throw new InvalidOperationException(
                    "Per-symbol Studio charts were requested but the algorithm has no object store.");
            }

            foreach (var ticker in options.Symbols)
            {
                var document = BuildWLStudioChart(ticker, options);
                var json = JsonSerializer.Serialize(document);
                var key = $"{StudioChartsKeyPrefix}/{ChartKeyFor(ticker)}.json";
                if (!ObjectStore.SaveString(key, json))
                {
                    throw new System.IO.IOException($"Unable to save Studio chart artifact '{key}'.");
                }
            }
        }

        private bool IsWLStudioChartsEnabled()
        {
            var parameters = GetParameters();
            if (!parameters.TryGetValue(StudioChartsEnabledKey, out var text) || text == null)
            {
                return false;
            }

            var trimmed = text.Trim();
            if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // A present malformed switch must not be silently treated as "off".
            throw new ArgumentException(
                $"Parameter '{StudioChartsEnabledKey}' must be 'true' or 'false', not '{text}'.",
                StudioChartsEnabledKey);
        }

        private WLStudioChartOptions ParseWLStudioChartOptions()
        {
            var parameters = GetParameters();
            var symbolsText = ReadChartValue(parameters, StudioChartsSymbolsKey);
            if (symbolsText == null)
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsSymbolsKey}' is required when '{StudioChartsEnabledKey}' is true.");
            }

            var symbols = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in symbolsText.Split(','))
            {
                var ticker = part.Trim();
                if (!ChartTickerPattern.IsMatch(ticker)
                    || Array.Exists(ticker.Split('.'), component => component.Length == 0))
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsSymbolsKey}' ticker '{ticker}' is not a supported equity ticker.");
                }
                if (!seen.Add(ticker))
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsSymbolsKey}' lists '{ticker}' more than once.");
                }
                symbols.Add(ticker);
            }
            if (symbols.Count == 0)
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsSymbolsKey}' must list at least one ticker.");
            }

            var runStart = StartDate.Date;
            var runEnd = EndDate.Date;
            var start = ParseChartBoundary(parameters, StudioChartsStartKey, runStart, atEndOfDay: false);
            var end = ParseChartBoundary(parameters, StudioChartsEndKey, runEnd, atEndOfDay: true);
            if (start < runStart)
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsStartKey}' ({start:yyyy-MM-ddTHH:mm:ss}) is before the run start {runStart:yyyy-MM-dd}.");
            }
            if (end > runEnd.AddDays(1).AddTicks(-1))
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsEndKey}' ({end:yyyy-MM-ddTHH:mm:ss}) is after the run end {runEnd:yyyy-MM-dd}.");
            }
            if (start >= end)
            {
                throw new ArgumentException(
                    $"Studio chart range must end after it starts: {start:yyyy-MM-ddTHH:mm:ss} >= {end:yyyy-MM-ddTHH:mm:ss}.");
            }

            var maxPoints = DefaultMaxPoints;
            var budgetText = ReadChartValue(parameters, StudioChartsMaxPointsKey);
            if (budgetText != null)
            {
                if (!int.TryParse(budgetText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out maxPoints)
                    || maxPoints < 1 || maxPoints > HardMaxPoints)
                {
                    throw new ArgumentOutOfRangeException(
                        StudioChartsMaxPointsKey,
                        budgetText,
                        $"Parameter '{StudioChartsMaxPointsKey}' must be an integer from 1 to {HardMaxPoints}.");
                }
            }

            var indicators = new List<string>();
            var indicatorsText = ReadChartValue(parameters, StudioChartsIndicatorsKey);
            if (indicatorsText != null)
            {
                var indicatorSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var part in indicatorsText.Split(','))
                {
                    var name = part.Trim().ToUpperInvariant();
                    if (!SupportedIndicators.Contains(name))
                    {
                        throw new ArgumentException(
                            $"Parameter '{StudioChartsIndicatorsKey}' value '{part.Trim()}' is not one of "
                            + "SMA, EMA, BB, RSI, MACD, ATR.");
                    }
                    if (indicatorSeen.Add(name))
                    {
                        indicators.Add(name);
                    }
                }
                if (indicators.Count == 0)
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsIndicatorsKey}' must name at least one indicator.");
                }
            }

            return new WLStudioChartOptions(symbols, start, end, maxPoints, indicators);
        }

        private static string ReadChartValue(IReadOnlyDictionary<string, string> parameters, string key)
        {
            if (!parameters.TryGetValue(key, out var value))
            {
                return null;
            }
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"Parameter '{key}' is present but has no value.", key);
            }
            return value;
        }

        private DateTime ParseChartBoundary(
            IReadOnlyDictionary<string, string> parameters,
            string key,
            DateTime fallback,
            bool atEndOfDay)
        {
            var text = ReadChartValue(parameters, key);
            if (text == null)
            {
                return atEndOfDay ? fallback.Date.AddDays(1).AddTicks(-1) : fallback.Date;
            }
            if (DateTime.TryParseExact(
                    text.Trim(),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var dateOnly))
            {
                return atEndOfDay ? dateOnly.Date.AddDays(1).AddTicks(-1) : dateOnly.Date;
            }
            if (DateTime.TryParseExact(
                    text.Trim(),
                    "yyyy-MM-ddTHH:mm:ss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var precise))
            {
                return precise;
            }
            throw new ArgumentException(
                $"Parameter '{key}' value '{text}' is not an ISO date or local timestamp "
                + "(yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss).",
                key);
        }

        private object BuildWLStudioChart(string ticker, WLStudioChartOptions options)
        {
            Symbol symbol = null;
            BarHistory history = null;
            // Hand-built probes may deliver bars without a subscribed security; the
            // histories are authoritative for the captured data either way.
            foreach (var candidate in _histories.Keys.Concat(Securities.Keys))
            {
                if (candidate.Value.Equals(ticker, StringComparison.OrdinalIgnoreCase))
                {
                    symbol = candidate;
                    _histories.TryGetValue(candidate, out history);
                    break;
                }
            }

            var security = symbol != null && Securities.TryGetValue(symbol, out var found) ? found : null;
            var timeZone = security?.Exchange.TimeZone ?? TimeZones.NewYork;
            var bars = new List<object>();
            var markers = CollectWLStudioMarkers(symbol, ticker, options, timeZone);
            var indicators = new List<WLStudioIndicatorState>();
            if (history != null)
            {
                foreach (var name in options.Indicators)
                {
                    indicators.Add(new WLStudioIndicatorState(name));
                }
            }

            var usedBudget = markers.Count;
            var truncated = markers.Count >= options.MaxPoints;
            var droppedBars = truncated ? history?.Count ?? 0 : 0;
            if (history != null)
            {
                for (var index = 0; index < history.Count; index++)
                {
                    // BarHistory stores each bar's EndTime (exchange local), which is the time
                    // Lean's own charts use for the point. The OHLCV series stay index-aligned.
                    var localTime = history.DateTimes[index];
                    if (localTime > options.EndLocal)
                    {
                        break;
                    }

                    // Indicators see every delivered bar up to the configured end, including
                    // pre-range warm-up bars, but no value is emitted before the range starts.
                    // Feed values and the end timestamp as decimals/dates, never as strategy state.
                    foreach (var indicator in indicators)
                    {
                        indicator.Update(
                            history.Open[index],
                            history.High[index],
                            history.Low[index],
                            history.Close[index],
                            localTime);
                    }

                    if (localTime < options.StartLocal)
                    {
                        continue;
                    }

                    var pointCount = 1 + indicators.Sum(state => state.ReadySeriesCount);
                    if (usedBudget + pointCount > options.MaxPoints)
                    {
                        truncated = true;
                        droppedBars = history.Count - index;
                        break;
                    }
                    usedBudget += pointCount;

                    var utcTime = DateTime.SpecifyKind(localTime.ConvertToUtc(timeZone), DateTimeKind.Utc);
                    bars.Add(new
                    {
                        timeLocal = localTime,
                        timeUtc = utcTime,
                        open = (decimal)history.Open[index],
                        high = (decimal)history.High[index],
                        low = (decimal)history.Low[index],
                        close = (decimal)history.Close[index],
                        volume = (decimal)history.Volume[index],
                        fillForward = history.FillForward[index]
                    });
                    foreach (var indicator in indicators)
                    {
                        indicator.Emit(localTime, utcTime);
                    }
                }
            }

            var indicatorDocuments = indicators
                .Where(state => state.HasValues)
                .Select(state => state.ToDocument())
                .ToList();
            var usedPoints = bars.Count + markers.Count + indicators.Sum(state => state.ValueCount);
            var missing = history == null || bars.Count == 0;
            var status = missing ? "missing" : truncated ? "truncated" : "complete";
            var notices = new List<object>();
            if (missing)
            {
                notices.Add(new
                {
                    kind = "missing",
                    reason = "no bars delivered for the configured symbol and range",
                    symbol = ticker
                });
            }
            if (truncated)
            {
                notices.Add(new
                {
                    kind = "truncated",
                    reason = "over-budget",
                    maxPoints = options.MaxPoints,
                    droppedBars = droppedBars,
                    message = "bar and indicator points were truncated; execution markers are preserved"
                });
            }

            return new
            {
                schemaVersion = 1,
                symbol = ticker,
                symbolId = symbol?.ToString(),
                resolution = security?.Resolution.ToString(),
                status,
                range = new
                {
                    startLocal = options.StartLocal,
                    endLocal = options.EndLocal,
                    timeZone = timeZone.Id
                },
                budget = new
                {
                    maxPoints = options.MaxPoints,
                    usedPoints,
                    barCount = bars.Count,
                    markerCount = markers.Count,
                    truncated
                },
                notices,
                bars,
                markers,
                indicators = indicatorDocuments
            };
        }

        private List<object> CollectWLStudioMarkers(
            Symbol symbol,
            string ticker,
            WLStudioChartOptions options,
            DateTimeZone timeZone)
        {
            var rows = new List<(DateTime Utc, int OrderId, int EventId, object Row)>();
            foreach (var ticket in Transactions.GetOrderTickets())
            {
                if (!ticket.Symbol.Value.Equals(ticker, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (var orderEvent in ticket.OrderEvents)
                {
                    if (orderEvent == null
                        || (orderEvent.Status != OrderStatus.Filled && orderEvent.Status != OrderStatus.PartiallyFilled)
                        || (symbol != null && orderEvent.Symbol != symbol))
                    {
                        continue;
                    }

                    var localTime = orderEvent.UtcTime.ConvertFromUtc(timeZone);
                    if (localTime < options.StartLocal || localTime > options.EndLocal)
                    {
                        continue;
                    }
                    var fee = orderEvent.OrderFee?.Value;
                    rows.Add((orderEvent.UtcTime, orderEvent.OrderId, orderEvent.Id, new
                    {
                        timeLocal = localTime,
                        timeUtc = DateTime.SpecifyKind(orderEvent.UtcTime, DateTimeKind.Utc),
                        orderId = orderEvent.OrderId,
                        eventId = orderEvent.Id,
                        symbol = orderEvent.Symbol.Value,
                        side = orderEvent.Direction == OrderDirection.Buy ? "Buy" : "Sell",
                        quantity = orderEvent.FillQuantity,
                        fillPrice = orderEvent.FillPrice,
                        fillPriceCurrency = orderEvent.FillPriceCurrency,
                        orderType = orderEvent.OrderType?.ToString(),
                        status = orderEvent.Status.ToString(),
                        tag = ticket.Tag ?? string.Empty,
                        fee = fee?.Amount ?? 0m,
                        feeCurrency = fee?.Currency ?? string.Empty
                    }));
                }
            }

            return rows
                .OrderBy(row => row.Utc)
                .ThenBy(row => row.OrderId)
                .ThenBy(row => row.EventId)
                .Select(row => row.Row)
                .ToList();
        }

        private static string ChartKeyFor(string ticker)
        {
            return Regex.Replace(ticker, @"[^A-Za-z0-9_.\-]", "_");
        }

        private sealed record WLStudioChartOptions(
            IReadOnlyList<string> Symbols,
            DateTime StartLocal,
            DateTime EndLocal,
            int MaxPoints,
            IReadOnlyList<string> Indicators);

        /// <summary>
        /// One Lean-native indicator family. Every component stays in warm-up until Lean
        /// reports it ready; only ready component values are emitted inside the chart range.
        /// </summary>
        private sealed class WLStudioIndicatorState
        {
            private readonly string _name;
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _sma = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _ema = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _bbUpper = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _bbMiddle = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _bbLower = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _rsi = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _macd = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _macdSignal = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _macdHistogram = new();
            private readonly List<(DateTime Local, DateTime Utc, decimal Value)> _atr = new();

            private readonly SimpleMovingAverage _smaIndicator;
            private readonly ExponentialMovingAverage _emaIndicator;
            private readonly BollingerBands _bbIndicator;
            private readonly RelativeStrengthIndex _rsiIndicator;
            private readonly MovingAverageConvergenceDivergence _macdIndicator;
            private readonly AverageTrueRange _atrIndicator;

            public WLStudioIndicatorState(string name)
            {
                _name = name;
                switch (name)
                {
                    case "SMA":
                        _smaIndicator = new SimpleMovingAverage(20);
                        break;
                    case "EMA":
                        _emaIndicator = new ExponentialMovingAverage(20);
                        break;
                    case "BB":
                        _bbIndicator = new BollingerBands(20, 2m);
                        break;
                    case "RSI":
                        _rsiIndicator = new RelativeStrengthIndex(14);
                        break;
                    case "MACD":
                        _macdIndicator = new MovingAverageConvergenceDivergence(12, 26, 9);
                        break;
                    case "ATR":
                        _atrIndicator = new AverageTrueRange(14);
                        break;
                }
            }

            /// <summary>Number of component series that are ready after the latest update.</summary>
            public int ReadySeriesCount =>
                (_smaIndicator?.IsReady == true ? 1 : 0)
                + (_emaIndicator?.IsReady == true ? 1 : 0)
                + (_bbIndicator?.IsReady == true ? 3 : 0)
                + (_rsiIndicator?.IsReady == true ? 1 : 0)
                + (_macdIndicator?.IsReady == true ? 3 : 0)
                + (_atrIndicator?.IsReady == true ? 1 : 0);

            public void Update(double open, double high, double low, double close, DateTime endTime)
            {
                if (_smaIndicator != null)
                {
                    _smaIndicator.Update(endTime, (decimal)close);
                }
                if (_emaIndicator != null)
                {
                    _emaIndicator.Update(endTime, (decimal)close);
                }
                if (_bbIndicator != null)
                {
                    _bbIndicator.Update(endTime, (decimal)close);
                }
                if (_rsiIndicator != null)
                {
                    _rsiIndicator.Update(endTime, (decimal)close);
                }
                if (_macdIndicator != null)
                {
                    _macdIndicator.Update(endTime, (decimal)close);
                }
                if (_atrIndicator != null)
                {
                    _atrIndicator.Update(new TradeBar(
                        endTime - TimeSpan.FromMinutes(1),
                        QuantConnect.Symbol.Empty,
                        (decimal)open,
                        (decimal)high,
                        (decimal)low,
                        (decimal)close,
                        0m,
                        TimeSpan.FromMinutes(1)) { EndTime = endTime });
                }
            }

            public void Emit(DateTime local, DateTime utc)
            {
                if (_smaIndicator?.IsReady == true)
                {
                    _sma.Add((local, utc, _smaIndicator.Current.Value));
                }
                if (_emaIndicator?.IsReady == true)
                {
                    _ema.Add((local, utc, _emaIndicator.Current.Value));
                }
                if (_bbIndicator?.IsReady == true)
                {
                    _bbUpper.Add((local, utc, _bbIndicator.UpperBand.Current.Value));
                    _bbMiddle.Add((local, utc, _bbIndicator.MiddleBand.Current.Value));
                    _bbLower.Add((local, utc, _bbIndicator.LowerBand.Current.Value));
                }
                if (_rsiIndicator?.IsReady == true)
                {
                    _rsi.Add((local, utc, _rsiIndicator.Current.Value));
                }
                if (_macdIndicator?.IsReady == true)
                {
                    _macd.Add((local, utc, _macdIndicator.Current.Value));
                    _macdSignal.Add((local, utc, _macdIndicator.Signal.Current.Value));
                    _macdHistogram.Add((local, utc, _macdIndicator.Histogram.Current.Value));
                }
                if (_atrIndicator?.IsReady == true)
                {
                    _atr.Add((local, utc, _atrIndicator.Current.Value));
                }
            }

            public bool HasValues =>
                _sma.Count > 0 || _ema.Count > 0 || _bbUpper.Count > 0 || _rsi.Count > 0
                || _macd.Count > 0 || _atr.Count > 0;

            public int ValueCount =>
                _sma.Count + _ema.Count + _bbUpper.Count + _bbMiddle.Count + _bbLower.Count
                + _rsi.Count + _macd.Count + _macdSignal.Count + _macdHistogram.Count + _atr.Count;

            public object ToDocument()
            {
                var series = new List<object>();
                AddSeries(series, _name, _name == "MACD" ? "MACD(12,26,9)" : Parameters(), _sma);
                AddSeries(series, "EMA", "EMA(20)", _ema);
                AddSeries(series, "BBUpper", "BB(20,2)", _bbUpper);
                AddSeries(series, "BBMiddle", "BB(20,2)", _bbMiddle);
                AddSeries(series, "BBLower", "BB(20,2)", _bbLower);
                AddSeries(series, "RSI", "RSI(14)", _rsi);
                AddSeries(series, "MACDSignal", "MACD(12,26,9)", _macdSignal);
                AddSeries(series, "MACDHistogram", "MACD(12,26,9)", _macdHistogram);
                AddSeries(series, "ATR", "ATR(14,Wilders)", _atr);
                return new
                {
                    name = _name,
                    parameters = _name == "MACD" ? "MACD(12,26,9)" : Parameters(),
                    series
                };
            }

            private string Parameters() => _name switch
            {
                "SMA" => "SMA(20)",
                "EMA" => "EMA(20)",
                "BB" => "BB(20,2)",
                "RSI" => "RSI(14)",
                "ATR" => "ATR(14,Wilders)",
                _ => string.Empty
            };

            private static void AddSeries(
                List<object> series,
                string name,
                string parameters,
                List<(DateTime Local, DateTime Utc, decimal Value)> values)
            {
                if (values.Count == 0)
                {
                    return;
                }
                series.Add(new
                {
                    name,
                    parameters,
                    values = values.Select(value => new
                    {
                        timeLocal = value.Local,
                        timeUtc = value.Utc,
                        value = value.Value
                    }).ToList()
                });
            }
        }
    }
}
