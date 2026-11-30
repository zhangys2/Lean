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
using System.Text;
using System.Text.Json;
using NodaTime;
using Newtonsoft.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Indicators;
using QuantConnect.Orders;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>
    /// Opt-in, bounded per-symbol chart capture for Studio. All parameters are validated in
    /// <see cref="PostInitialize"/> and cached; the default-off end-of-run path is one null
    /// check and allocates no capture objects. Bars are accumulated by the existing adapter
    /// lifecycle; warm-up bar indices are recorded by <see cref="OnWarmupFinished"/> so the
    /// chart-local range and the run's warm-up stay separate.
    /// </summary>
    /// <remarks>
    /// This is a Studio visualization contract, not a WealthLab numerical-parity claim.
    /// The exact v1 wire contract is documented in <c>Algorithm.WLStyle/readme.md</c>.
    /// </remarks>
    public abstract partial class WLStrategyBase
    {
        /// <summary>Set to <c>true</c> to enable chart capture.</summary>
        public const string StudioChartsEnabledKey = "wl-charts";
        public const string StudioChartsSymbolsKey = "wl-charts-symbols";
        public const string StudioChartsStartKey = "wl-charts-start";
        public const string StudioChartsEndKey = "wl-charts-end";
        public const string StudioChartsIndicatorsKey = "wl-charts-indicators";
        public const string StudioChartsMaxBarsKey = "wl-charts-max-bars";
        public const string StudioChartsMaxMarkersKey = "wl-charts-max-markers";
        public const string StudioChartsMaxIndicatorsKey = "wl-charts-max-indicators";
        public const string StudioChartsMaxPointsKey = "wl-charts-max-points";
        public const string StudioChartsMaxSymbolsKey = "wl-charts-max-symbols";
        public const string StudioChartsMaxBytesKey = "wl-charts-max-bytes";
        public const string StudioChartsMaxRunPointsKey = "wl-charts-max-run-points";
        public const string StudioChartsMaxRunBytesKey = "wl-charts-max-run-bytes";

        public const string StudioChartsKeyPrefix = "wl-studio-chart";

        private const int DefaultMaxBars = 2000;
        private const int DefaultMaxMarkers = 500;
        private const int DefaultMaxIndicators = 4000;
        private const int DefaultMaxPoints = 10000;
        private const int DefaultMaxSymbols = 8;
        private const int DefaultMaxBytes = 2 * 1024 * 1024;
        private const int DefaultMaxRunPoints = 50000;
        private const int DefaultMaxRunBytes = 8 * 1024 * 1024;
        private const int HardMaxInputLength = 4096;
        private const int MaxTagLength = 128;

        private static readonly long[] BucketSpans =
        {
            TimeSpan.TicksPerSecond, 5 * TimeSpan.TicksPerSecond, 15 * TimeSpan.TicksPerSecond,
            30 * TimeSpan.TicksPerSecond, TimeSpan.TicksPerMinute, 2 * TimeSpan.TicksPerMinute,
            5 * TimeSpan.TicksPerMinute, 10 * TimeSpan.TicksPerMinute, 15 * TimeSpan.TicksPerMinute,
            30 * TimeSpan.TicksPerMinute, TimeSpan.TicksPerHour, 2 * TimeSpan.TicksPerHour,
            4 * TimeSpan.TicksPerHour, 6 * TimeSpan.TicksPerHour, 12 * TimeSpan.TicksPerHour,
            TimeSpan.TicksPerDay
        };

        private WLStudioChartOptions _studioChartOptions;
        private readonly Dictionary<Symbol, int> _studioWarmupCounts = new();
        private bool _studioChartsFinalized;

        /// <summary>
        /// Validates all chart parameters once the engine has applied job dates and the
        /// out-of-sample cap, before the first data slice. This is the second (setup) call
        /// site agreed in P5-F fix round 1; the end-of-run call site is the only per-bar-free one.
        /// </summary>
        public override void PostInitialize()
        {
            InitializeWLStudioCharts();
            base.PostInitialize();
        }

        /// <summary>Records how many delivered bars were warm-up bars per symbol.</summary>
        public override void OnWarmupFinished()
        {
            if (_studioChartOptions != null)
            {
                foreach (var pair in _histories)
                {
                    _studioWarmupCounts[pair.Key] = pair.Value.Count;
                }
            }
            base.OnWarmupFinished();
        }

        protected void InitializeWLStudioCharts()
        {
            var enabled = GetParameter(StudioChartsEnabledKey, null);
            if (enabled == null)
            {
                // Distinguish absent from present-but-null without copying the parameter map.
                var raw = Config.Get("parameters");
                if (string.IsNullOrEmpty(raw)
                    || raw.IndexOf("\"" + StudioChartsEnabledKey + "\"", StringComparison.Ordinal) < 0)
                {
                    return;
                }
                throw new ArgumentException(
                    $"Parameter '{StudioChartsEnabledKey}' is present but has no value.");
            }

            if (LiveMode)
            {
                throw new InvalidOperationException(
                    $"Studio chart parameter '{StudioChartsEnabledKey}' is backtest-only.");
            }
            if (!bool.TryParse(enabled.Trim(), out var isEnabled))
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsEnabledKey}' must be 'true' or 'false', not '{enabled}'.",
                    StudioChartsEnabledKey);
            }
            if (!isEnabled)
            {
                return;
            }

            var symbolText = Required(StudioChartsSymbolsKey);
            var symbols = new List<StudioChartSymbol>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in symbolText.Split(','))
            {
                var text = part.Trim();
                if (text.Length == 0 || text.Length > 64)
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsSymbolsKey}' symbol '{text}' is empty or too long.");
                }
                if (!seen.Add(text))
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsSymbolsKey}' lists '{text}' more than once.");
                }
                symbols.Add(new StudioChartSymbol(text));
            }
            if (symbols.Count == 0 || symbols.Count > Positive(StudioChartsMaxSymbolsKey, DefaultMaxSymbols, 1, 64))
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsSymbolsKey}' must list 1 to "
                    + Positive(StudioChartsMaxSymbolsKey, DefaultMaxSymbols, 1, 64) + " symbols.");
            }

            var runStart = StartDate.Date;
            var runEnd = EndDate.Date.AddDays(1).AddTicks(-1);
            var start = Boundary(StudioChartsStartKey, runStart, endOfDay: false);
            var end = Boundary(StudioChartsEndKey, runEnd, endOfDay: true);
            if (start < runStart || end > runEnd || start >= end)
            {
                throw new ArgumentException(
                    $"Studio chart range {start:yyyy-MM-ddTHH:mm:ss}..{end:yyyy-MM-ddTHH:mm:ss} "
                    + $"must be inside the run window {runStart:yyyy-MM-dd}..{runEnd:yyyy-MM-dd} "
                    + "and end after it starts.");
            }

            var maxBars = Positive(StudioChartsMaxBarsKey, DefaultMaxBars, 1, 100000);
            var maxMarkers = Positive(StudioChartsMaxMarkersKey, DefaultMaxMarkers, 0, 100000);
            var maxIndicators = Positive(StudioChartsMaxIndicatorsKey, DefaultMaxIndicators, 0, 200000);
            var maxPoints = Positive(StudioChartsMaxPointsKey, DefaultMaxPoints, 1, 500000);
            var maxBytes = Positive(StudioChartsMaxBytesKey, DefaultMaxBytes, 256, 64 * 1024 * 1024);
            var maxRunPoints = Positive(StudioChartsMaxRunPointsKey, DefaultMaxRunPoints, 1, 1000000);
            var maxRunBytes = Positive(StudioChartsMaxRunBytesKey, DefaultMaxRunBytes, 256, 256 * 1024 * 1024);
            var maxSymbols = Positive(StudioChartsMaxSymbolsKey, DefaultMaxSymbols, 1, 64);

            var indicators = new List<string>();
            var indicatorText = GetParameter(StudioChartsIndicatorsKey, null);
            if (indicatorText != null)
            {
                if (indicatorText.Length > 256)
                {
                    throw new ArgumentException($"Parameter '{StudioChartsIndicatorsKey}' is too long.");
                }
                var seenIndicator = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var part in indicatorText.Split(','))
                {
                    var name = part.Trim().ToUpperInvariant();
                    if (name != "SMA" && name != "EMA" && name != "BB" && name != "RSI"
                        && name != "MACD" && name != "ATR")
                    {
                        throw new ArgumentException(
                            $"Parameter '{StudioChartsIndicatorsKey}' value '{part.Trim()}' is not one of "
                            + "SMA, EMA, BB, RSI, MACD, ATR.");
                    }
                    if (seenIndicator.Add(name))
                    {
                        indicators.Add(name);
                    }
                }
            }

            _studioChartOptions = new WLStudioChartOptions(
                symbols, start, end, indicators, maxBars, maxMarkers, maxIndicators, maxPoints,
                maxBytes, maxRunPoints, maxRunBytes, maxSymbols);
        }

        private string Required(string key)
        {
            var text = GetParameter(key, null);
            if (text == null || text.Trim().Length == 0)
            {
                throw new ArgumentException($"Parameter '{key}' is required when charts are enabled.", key);
            }
            if (text.Length > HardMaxInputLength)
            {
                throw new ArgumentException($"Parameter '{key}' is too long.", key);
            }
            return text;
        }

        private int Positive(string key, int fallback, int minimum, int maximum)
        {
            var text = GetParameter(key, null);
            if (text == null)
            {
                return fallback;
            }
            if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value < minimum || value > maximum)
            {
                throw new ArgumentOutOfRangeException(
                    key, text, $"Parameter '{key}' must be an integer from {minimum} to {maximum}.");
            }
            return value;
        }

        private DateTime Boundary(string key, DateTime fallback, bool endOfDay)
        {
            var text = GetParameter(key, null);
            if (text == null)
            {
                return fallback;
            }
            if (DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
            {
                return endOfDay ? date.Date.AddDays(1).AddTicks(-1) : date.Date;
            }
            if (DateTime.TryParseExact(text.Trim(), "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var precise))
            {
                return precise;
            }
            throw new ArgumentException(
                $"Parameter '{key}' value '{text}' is not yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss.", key);
        }

        /// <summary>
        /// Serializes once per configured symbol at algorithm end. The off path returns before
        /// any flag write, parameter lookup or allocation.
        /// </summary>
        protected void FinalizeWLStudioCharts()
        {
            var options = _studioChartOptions;
            if (options == null || _studioChartsFinalized)
            {
                return;
            }
            _studioChartsFinalized = true;

            if (ObjectStore == null)
            {
                throw new InvalidOperationException("Studio chart capture requires an object store.");
            }

            var runPoints = 0;
            var runBytes = 0;
            foreach (var request in options.Symbols)
            {
                var artifact = BuildArtifact(request, options, ref runPoints, ref runBytes);
                var key = $"{StudioChartsKeyPrefix}/{ChartKey(artifact.KeyIdentity)}.json";
                if (!ObjectStore.SaveString(key, artifact.Json))
                {
                    throw new System.IO.IOException($"Unable to save Studio chart artifact '{key}'.");
                }
            }
        }

        private StudioChartArtifact BuildArtifact(
            StudioChartSymbol request,
            WLStudioChartOptions options,
            ref int runPoints,
            ref int runBytes)
        {
            var candidates = new List<Symbol>();
            foreach (var security in Securities.Values)
            {
                if (security.Type != SecurityType.Equity || security.Symbol.ID.Market != Market.USA)
                {
                    continue;
                }
                var sid = security.Symbol.ID.ToString();
                if (sid.Equals(request.Text, StringComparison.OrdinalIgnoreCase)
                    || security.Symbol.Value.Equals(request.Text, StringComparison.OrdinalIgnoreCase))
                {
                    if (!candidates.Contains(security.Symbol))
                    {
                        candidates.Add(security.Symbol);
                    }
                }
            }

            if (candidates.Count > 1)
            {
                return Rejection(request.Text, "ambiguous-symbol", options,
                    "the configured symbol matches more than one US equity SID");
            }
            var symbol = candidates.Count == 1 ? candidates[0] : null;
            var resolvedSecurity = symbol != null && Securities.TryGetValue(symbol, out var foundSecurity)
                ? foundSecurity
                : null;
            var identity = symbol?.ID.ToString() ?? request.Text;
            var display = symbol?.Value ?? request.Text;
            var history = symbol != null && _histories.TryGetValue(symbol, out var found) ? found : null;
            var timeZone = resolvedSecurity?.Exchange.TimeZone ?? TimeZones.NewYork;
            var warmup = symbol != null && _studioWarmupCounts.TryGetValue(symbol, out var count) ? count : 0;

            var truncations = new List<object>();
            var bars = new List<StudioBar>();
            var markers = new List<StudioMarker>();
            var series = new List<StudioIndicatorState>();
            var usedBytes = 512; // envelope allowance
            var droppedBars = 0;
            var droppedMarkers = 0;
            var droppedIndicators = 0;
            var droppedPointRows = 0;
            var droppedByteRows = 0;

            // Markers are collected first so fills always get their reserved budget.
            if (symbol != null)
            {
                CollectMarkers(symbol, timeZone, options, warmup, markers, truncations,
                    ref usedBytes, ref droppedMarkers);
            }

            long bucketTicks = TimeSpan.TicksPerMinute;
            var inRange = 0;
            if (history != null)
            {
                for (var index = warmup; index < history.Count; index++)
                {
                    var local = history.DateTimes[index];
                    if (local < options.StartLocal || local > options.EndLocal)
                    {
                        continue;
                    }
                    inRange++;
                }
                bucketTicks = ChooseBucketSpan(bucketTicks, inRange, options.MaxBars);
                foreach (var marker in markers)
                {
                    marker.BucketLocal = new DateTime(
                        marker.LocalTime.Ticks / bucketTicks * bucketTicks, DateTimeKind.Unspecified);
                }
            }

            if (history != null && inRange > 0)
            {
                var buckets = new Dictionary<long, StudioBar>();
                foreach (var name in options.Indicators)
                {
                    series.Add(new StudioIndicatorState(name));
                }

                var lastIndicatorTime = DateTime.MinValue;
                for (var index = 0; index < history.Count; index++)
                {
                    var local = history.DateTimes[index];
                    var indicatorTime = local <= lastIndicatorTime ? lastIndicatorTime.AddTicks(1) : local;
                    lastIndicatorTime = indicatorTime;
                    for (var i = 0; i < series.Count; i++)
                    {
                        series[i].Update(
                            history.Open[index], history.High[index], history.Low[index],
                            history.Close[index], indicatorTime);
                    }

                    if (index < warmup || local < options.StartLocal || local > options.EndLocal)
                    {
                        continue;
                    }
                    var bucketStart = local.Ticks / bucketTicks * bucketTicks;
                    if (!buckets.TryGetValue(bucketStart, out var bucket))
                    {
                        if (buckets.Count >= options.MaxBars)
                        {
                            droppedBars++;
                            continue;
                        }
                        bucket = new StudioBar(bucketStart, local);
                        buckets.Add(bucketStart, bucket);
                    }
                    bucket.Add(history, index, history.FillForward[index]);

                    for (var i = 0; i < series.Count; i++)
                    {
                        var values = series[i].LastReady();
                        if (values != null)
                        {
                            series[i].Capture(bucketStart, new DateTime(bucketStart, DateTimeKind.Unspecified),
                                values, options.MaxBars, ref droppedIndicators);
                        }
                    }
                }

                foreach (var bucket in buckets.Values.OrderBy(value => value.BucketLocal))
                {
                    if (bars.Count + markers.Count + series.Sum(state => state.ValueCount) + 1
                        > options.MaxPoints)
                    {
                        droppedPointRows++;
                        continue;
                    }
                    var row = bucket.ToDocument(timeZone);
                    var bytes = Bytes(row);
                    if (usedBytes + bytes > options.MaxBytes)
                    {
                        droppedByteRows++;
                        continue;
                    }
                    usedBytes += bytes;
                    bars.Add(bucket);
                }
                foreach (var state in series)
                {
                    state.EnforceByteBudget(options.MaxIndicators, options.MaxBytes,
                        ref usedBytes, ref droppedIndicators);
                }
            }

            AddTruncation(truncations, "bars", options.MaxBars, bars.Count, droppedBars,
                options, timeZone);
            AddTruncation(truncations, "markers", options.MaxMarkers, markers.Count, droppedMarkers,
                options, timeZone);
            AddTruncation(truncations, "indicators", options.MaxIndicators,
                series.Sum(state => state.ValueCount), droppedIndicators, options, timeZone);
            AddTruncation(truncations, "points", options.MaxPoints,
                bars.Count + markers.Count + series.Sum(state => state.ValueCount),
                droppedPointRows, options, timeZone);
            AddTruncation(truncations, "bytes", options.MaxBytes, usedBytes,
                droppedByteRows, options, timeZone);

            var points = bars.Count + markers.Count + series.Sum(state => state.ValueCount);
            var envelope = new
            {
                schemaVersion = 1,
                status = history == null ? "missing" : "complete",
                symbol = display,
                symbolId = symbol?.ID.ToString(),
                keyIdentity = identity,
                resolution = resolvedSecurity?.Resolution.ToString(),
                warmupBars = warmup,
                range = new
                {
                    startLocal = StudioTime.Stamp(options.StartLocal, timeZone).Local,
                    endLocal = StudioTime.Stamp(options.EndLocal, timeZone).Local,
                    timeZone = timeZone.Id,
                    bucketSpanTicks = bucketTicks
                },
                budget = new
                {
                    maxBars = options.MaxBars, maxMarkers = options.MaxMarkers,
                    maxIndicators = options.MaxIndicators, maxPoints = options.MaxPoints,
                    maxBytes = options.MaxBytes, usedPoints = points, usedBytes,
                    barCount = bars.Count, markerCount = markers.Count,
                    indicatorCount = series.Sum(state => state.ValueCount)
                },
                truncations,
                bars = bars.Select(bar => bar.ToDocument(timeZone)).ToList(),
                markers = markers.Select(marker => marker.ToDocument(timeZone)).ToList(),
                indicators = series.Where(state => state.ValueCount > 0)
                    .Select(state => state.ToDocument(timeZone)).ToList()
            };
            var json = JsonSerializer.Serialize(envelope);
            var bytesTotal = Encoding.UTF8.GetByteCount(json);
            if (points > options.MaxPoints || bytesTotal > options.MaxBytes)
            {
                return Rejection(request.Text, "total-budget-exceeded", options,
                    $"points={points}/{options.MaxPoints}, bytes={bytesTotal}/{options.MaxBytes}");
            }

            if (runPoints + points > options.MaxRunPoints || runBytes + bytesTotal > options.MaxRunBytes)
            {
                return Rejection(request.Text, "run-budget-exceeded", options,
                    $"run points={runPoints + points}/{options.MaxRunPoints}, "
                    + $"run bytes={runBytes + bytesTotal}/{options.MaxRunBytes}");
            }
            runPoints += points;
            runBytes += bytesTotal;
            return new StudioChartArtifact(identity, json);
        }

        private void CollectMarkers(
            Symbol symbol,
            DateTimeZone timeZone,
            WLStudioChartOptions options,
            int warmup,
            List<StudioMarker> markers,
            List<object> truncations,
            ref int usedBytes,
            ref int droppedMarkers)
        {
            foreach (var ticket in Transactions.GetOrderTickets())
            {
                if (ticket.Symbol != symbol)
                {
                    continue;
                }
                foreach (var orderEvent in ticket.OrderEvents)
                {
                    if (orderEvent == null || orderEvent.FillQuantity == 0m
                        || (orderEvent.Status != OrderStatus.Filled
                            && orderEvent.Status != OrderStatus.PartiallyFilled))
                    {
                        continue;
                    }
                    var local = orderEvent.UtcTime.ConvertFromUtc(timeZone);
                    if (local < options.StartLocal || local > options.EndLocal)
                    {
                        continue;
                    }
                    if (markers.Count >= options.MaxMarkers)
                    {
                        droppedMarkers++;
                        continue;
                    }
                    var marker = new StudioMarker(orderEvent, ticket.Tag, local);
                    var bytes = Bytes(marker.ToDocument(timeZone));
                    if (usedBytes + bytes > options.MaxBytes)
                    {
                        droppedMarkers++;
                        continue;
                    }
                    usedBytes += bytes;
                    markers.Add(marker);
                }
                if (markers.Count >= options.MaxMarkers && droppedMarkers > 0)
                {
                    break;
                }
            }
        }

        private static void AddTruncation(
            List<object> truncations,
            string budget,
            int limit,
            int kept,
            int dropped,
            WLStudioChartOptions options,
            DateTimeZone timeZone)
        {
            if (dropped <= 0)
            {
                return;
            }
            truncations.Add(new
            {
                budget,
                limit,
                kept,
                dropped,
                fromLocal = StudioTime.Stamp(options.StartLocal, timeZone).Local,
                toLocal = StudioTime.Stamp(options.EndLocal, timeZone).Local,
                fromUtc = StudioTime.Stamp(options.StartLocal, timeZone).Utc,
                toUtc = StudioTime.Stamp(options.EndLocal, timeZone).Utc
            });
        }

        private static long ChooseBucketSpan(long minimum, int inRange, int maxBars)
        {
            if (inRange <= maxBars)
            {
                return minimum > 0 ? minimum : TimeSpan.TicksPerMinute;
            }
            var span = TimeSpan.TicksPerDay;
            foreach (var candidate in BucketSpans)
            {
                if (candidate < minimum)
                {
                    continue;
                }
                span = candidate;
                var buckets = (long)(Math.Ceiling((double)inRange * minimum / candidate) + 1);
                if (buckets <= maxBars)
                {
                    break;
                }
            }
            return span;
        }

        private StudioChartArtifact Rejection(
            string identity,
            string reason,
            WLStudioChartOptions options,
            string detail)
        {
            var document = new
            {
                schemaVersion = 1,
                status = "rejected",
                symbol = identity,
                symbolId = (string)null,
                keyIdentity = identity,
                rejection = new { reason, detail },
                range = new
                {
                    startLocal = options.StartLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                    endLocal = options.EndLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
                },
                budget = new { maxPoints = options.MaxPoints, maxBytes = options.MaxBytes },
                truncations = Array.Empty<object>(),
                bars = Array.Empty<object>(),
                markers = Array.Empty<object>(),
                indicators = Array.Empty<object>()
            };
            return new StudioChartArtifact(identity, JsonSerializer.Serialize(document));
        }

        private static int Bytes(object row) =>
            Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(row));

        private static string ChartKey(string identity)
        {
            var builder = new StringBuilder(identity.Length);
            foreach (var character in identity)
            {
                builder.Append(char.IsAsciiLetterOrDigit(character) || character == '.' || character == '-'
                    ? character
                    : '_');
            }
            return builder.ToString();
        }

        private sealed record StudioChartSymbol(string Text);

        private sealed record WLStudioChartOptions(
            IReadOnlyList<StudioChartSymbol> Symbols,
            DateTime StartLocal,
            DateTime EndLocal,
            IReadOnlyList<string> Indicators,
            int MaxBars,
            int MaxMarkers,
            int MaxIndicators,
            int MaxPoints,
            int MaxBytes,
            int MaxRunPoints,
            int MaxRunBytes,
            int MaxSymbols);

        private sealed record StudioChartArtifact(string KeyIdentity, string Json);

        private static class StudioTime
        {
            public static (string Local, string Utc) Stamp(DateTime local, DateTimeZone zone)
            {
                var mapping = zone.MapLocal(LocalDateTime.FromDateTime(local));
                DateTime utc;
                NodaTime.Offset offset;
                if (mapping.Count > 0)
                {
                    var zoned = mapping.First();
                    offset = zoned.Offset;
                    utc = zoned.ToInstant().ToDateTimeUtc();
                }
                else
                {
                    // Skipped wall time: use the offset in force before the transition.
                    offset = mapping.EarlyInterval.WallOffset;
                    utc = new DateTime(local.Ticks - offset.Ticks, DateTimeKind.Utc);
                }
                var seconds = offset.Seconds;
                var sign = seconds < 0 ? '-' : '+';
                var magnitude = Math.Abs(seconds);
                var offsetText = $"{sign}{magnitude / 3600:00}:{magnitude % 3600 / 60:00}";
                var localText = local.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + offsetText;
                var utcText = utc.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
                return (localText, utcText);
            }
        }

        private sealed class StudioBar
        {
            public StudioBar(long bucketLocalTicks, DateTime firstLocal)
            {
                BucketLocalTicks = bucketLocalTicks;
                BucketLocal = new DateTime(bucketLocalTicks, DateTimeKind.Unspecified);
                First = true;
            }

            public long BucketLocalTicks { get; }
            public DateTime BucketLocal { get; }
            public decimal Open { get; private set; }
            public decimal High { get; private set; }
            public decimal Low { get; private set; }
            public decimal Close { get; private set; }
            public decimal Volume { get; private set; }
            public bool FillForward { get; private set; }
            public int Count { get; private set; }
            private bool First { get; set; }

            public void Add(BarHistory history, int index, bool fillForward)
            {
                var open = (decimal)history.Open[index];
                var high = (decimal)history.High[index];
                var low = (decimal)history.Low[index];
                var close = (decimal)history.Close[index];
                if (First)
                {
                    Open = open;
                    High = high;
                    Low = low;
                    First = false;
                }
                else
                {
                    if (high > High) High = high;
                    if (low < Low) Low = low;
                }
                Close = close;
                Volume += (decimal)history.Volume[index];
                FillForward |= fillForward;
                Count++;
            }

            public object ToDocument(DateTimeZone zone)
            {
                var stamp = StudioTime.Stamp(BucketLocal, zone);
                return new
                {
                    timeLocal = stamp.Local,
                    timeUtc = stamp.Utc,
                    open = Open,
                    high = High,
                    low = Low,
                    close = Close,
                    volume = Volume,
                    fillForward = FillForward,
                    sourceBars = Count
                };
            }
        }

        private sealed class StudioMarker
        {
            public StudioMarker(OrderEvent orderEvent, string tag, DateTime local)
            {
                UtcTime = orderEvent.UtcTime;
                LocalTime = local;
                OrderId = orderEvent.OrderId;
                EventId = orderEvent.Id;
                Symbol = orderEvent.Symbol.Value;
                Quantity = orderEvent.FillQuantity;
                Price = orderEvent.FillPrice;
                Currency = orderEvent.FillPriceCurrency;
                Status = orderEvent.Status.ToString();
                Type = orderEvent.OrderType?.ToString();
                Tag = tag == null ? null : tag.Length > MaxTagLength ? tag[..MaxTagLength] : tag;
                var fee = orderEvent.OrderFee?.Value;
                Fee = fee?.Amount ?? 0m;
                FeeCurrency = fee?.Currency ?? string.Empty;
            }

            public DateTime UtcTime { get; }
            public DateTime LocalTime { get; }
            public int OrderId { get; }
            public int EventId { get; }
            public string Symbol { get; }
            public decimal Quantity { get; }
            public decimal Price { get; }
            public string Currency { get; }
            public string Status { get; }
            public string Type { get; }
            public string Tag { get; }
            public decimal Fee { get; }
            public string FeeCurrency { get; }
            public DateTime BucketLocal { get; set; }

            public object ToDocument(DateTimeZone zone)
            {
                var stamp = StudioTime.Stamp(LocalTime, zone);
                return new
                {
                    timeLocal = stamp.Local,
                    timeUtc = stamp.Utc,
                    orderId = OrderId,
                    eventId = EventId,
                    symbol = Symbol,
                    side = Quantity > 0m ? "Buy" : "Sell",
                    quantity = Quantity,
                    fillPrice = Price,
                    fillPriceCurrency = Currency,
                    orderType = Type,
                    status = Status,
                    tag = Tag,
                    fee = Fee,
                    feeCurrency = FeeCurrency,
                    bucketLocal = StudioTime.Stamp(BucketLocal, zone).Local
                };
            }
        }

        private sealed class StudioValue
        {
            public StudioValue(DateTime bucketLocal, decimal value)
            {
                BucketLocal = bucketLocal;
                Value = value;
            }

            public DateTime BucketLocal { get; }
            public decimal Value { get; }

            public object ToDocument(string name, string parameters, DateTimeZone zone)
            {
                var stamp = StudioTime.Stamp(BucketLocal, zone);
                return new
                {
                    name,
                    parameters,
                    values = new[] { new { timeLocal = stamp.Local, timeUtc = stamp.Utc, value = Value } }
                };
            }
        }

        private sealed class StudioIndicatorState
        {
            private readonly string _name;
            private readonly SimpleMovingAverage _sma;
            private readonly ExponentialMovingAverage _ema;
            private readonly BollingerBands _bb;
            private readonly RelativeStrengthIndex _rsi;
            private readonly MovingAverageConvergenceDivergence _macd;
            private readonly AverageTrueRange _atr;
            private readonly List<(string Name, Func<decimal?> Read)> _readers = new();
            private readonly Dictionary<string, SortedDictionary<long, StudioValue>> _series = new();

            public StudioIndicatorState(string name)
            {
                _name = name;
                switch (name)
                {
                    case "SMA":
                        _sma = new SimpleMovingAverage(20);
                        _readers.Add((Name: "SMA", Read: () => Ready(_sma) ? _sma.Current.Value : (decimal?)null));
                        break;
                    case "EMA":
                        _ema = new ExponentialMovingAverage(20);
                        _readers.Add((Name: "EMA", Read: () => Ready(_ema) ? _ema.Current.Value : (decimal?)null));
                        break;
                    case "BB":
                        _bb = new BollingerBands(20, 2m);
                        _readers.Add((Name: "BBUpper", Read: () => Ready(_bb) ? _bb.UpperBand.Current.Value : (decimal?)null));
                        _readers.Add((Name: "BBMiddle", Read: () => Ready(_bb) ? _bb.MiddleBand.Current.Value : (decimal?)null));
                        _readers.Add((Name: "BBLower", Read: () => Ready(_bb) ? _bb.LowerBand.Current.Value : (decimal?)null));
                        break;
                    case "RSI":
                        _rsi = new RelativeStrengthIndex(14);
                        _readers.Add((Name: "RSI", Read: () => Ready(_rsi) ? _rsi.Current.Value : (decimal?)null));
                        break;
                    case "MACD":
                        _macd = new MovingAverageConvergenceDivergence(12, 26, 9);
                        _readers.Add((Name: "MACD", Read: () => Ready(_macd) ? _macd.Current.Value : (decimal?)null));
                        _readers.Add((Name: "MACDSignal", Read: () => Ready(_macd) ? _macd.Signal.Current.Value : (decimal?)null));
                        _readers.Add((Name: "MACDHistogram", Read: () => Ready(_macd) ? _macd.Histogram.Current.Value : (decimal?)null));
                        break;
                    case "ATR":
                        _atr = new AverageTrueRange(14);
                        _readers.Add((Name: "ATR", Read: () => Ready(_atr) ? _atr.Current.Value : (decimal?)null));
                        break;
                }
            }

            public string Name => _name;
            public string Parameters => _name switch
            {
                "SMA" => "SMA(20)",
                "EMA" => "EMA(20)",
                "BB" => "BB(20,2)",
                "RSI" => "RSI(14)",
                "MACD" => "MACD(12,26,9)",
                "ATR" => "ATR(14,Wilders)",
                _ => string.Empty
            };
            public int ValueCount => _series.Values.Sum(values => values.Count);

            public void Update(double open, double high, double low, double close, DateTime endTime)
            {
                if (_sma != null) _sma.Update(endTime, (decimal)close);
                if (_ema != null) _ema.Update(endTime, (decimal)close);
                if (_bb != null) _bb.Update(endTime, (decimal)close);
                if (_rsi != null) _rsi.Update(endTime, (decimal)close);
                if (_macd != null) _macd.Update(endTime, (decimal)close);
                if (_atr != null)
                {
                    _atr.Update(new TradeBar(
                        endTime - TimeSpan.FromMinutes(1), QuantConnect.Symbol.Empty,
                        (decimal)open, (decimal)high, (decimal)low, (decimal)close, 0m,
                        TimeSpan.FromMinutes(1)) { EndTime = endTime });
                }
            }

            /// <summary>Last ready value per component after the latest replay update.</summary>
            public List<(string Name, decimal Value)> LastReady()
            {
                List<(string, decimal)> values = null;
                foreach (var reader in _readers)
                {
                    var value = reader.Read();
                    if (value.HasValue)
                    {
                        values ??= new List<(string, decimal)>();
                        values.Add((reader.Name, value.Value));
                    }
                }
                return values;
            }

            /// <summary>
            /// Downsamples indicator output by keeping the last ready value in each time-aligned
            /// bucket per component (never recomputing indicators on aggregated bars).
            /// </summary>
            public void Capture(
                long bucketTicks,
                DateTime bucketLocal,
                List<(string Name, decimal Value)> values,
                int maxBuckets,
                ref int dropped)
            {
                foreach (var pair in values)
                {
                    if (!_series.TryGetValue(pair.Name, out var points))
                    {
                        points = new SortedDictionary<long, StudioValue>();
                        _series.Add(pair.Name, points);
                    }
                    if (!points.ContainsKey(bucketTicks) && points.Count >= maxBuckets)
                    {
                        dropped++;
                        continue;
                    }
                    points[bucketTicks] = new StudioValue(bucketLocal, pair.Value);
                }
            }

            public void EnforceByteBudget(int maxIndicators, int maxBytes, ref int usedBytes, ref int dropped)
            {
                foreach (var pair in _series)
                {
                    var points = pair.Value;
                    var keys = points.Keys.ToList();
                    foreach (var key in keys)
                    {
                        if (ValueCount > maxIndicators)
                        {
                            points.Remove(key);
                            dropped++;
                            continue;
                        }
                        var row = new
                        {
                            timeLocal = StudioTime.Stamp(points[key].BucketLocal, TimeZones.Utc).Local,
                            timeUtc = StudioTime.Stamp(points[key].BucketLocal, TimeZones.Utc).Utc,
                            value = points[key].Value
                        };
                        var bytes = Bytes(row);
                        if (usedBytes + bytes > maxBytes)
                        {
                            points.Remove(key);
                            dropped++;
                            continue;
                        }
                        usedBytes += bytes;
                    }
                }
            }

            public object ToDocument(DateTimeZone zone) => new
            {
                name = _name,
                parameters = Parameters,
                series = _readers.Select(reader =>
                {
                    var values = new List<object>();
                    if (_series.TryGetValue(reader.Name, out var points))
                    {
                        foreach (var value in points.Values)
                        {
                            var stamp = StudioTime.Stamp(value.BucketLocal, zone);
                            values.Add(new
                            {
                                timeLocal = stamp.Local,
                                timeUtc = stamp.Utc,
                                value = value.Value
                            });
                        }
                    }
                    return new { name = reader.Name, parameters = Parameters, values };
                }).ToList()
            };

            private static bool Ready(IndicatorBase<IndicatorDataPoint> indicator) => indicator.IsReady;

            private static bool Ready(IndicatorBase<IBaseDataBar> indicator) => indicator.IsReady;
        }
    }
}
