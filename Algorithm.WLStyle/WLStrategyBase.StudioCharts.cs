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
using System.Text.RegularExpressions;
using NodaTime;
using QuantConnect.Data.Market;
using QuantConnect.Indicators;
using QuantConnect.Orders;
using QuantConnect.Securities;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>
    /// Opt-in, bounded per-symbol chart capture for Studio. All parameters are validated in
    /// <see cref="InitializeWLStudioCharts"/> (from the shared <c>PostInitialize</c> seam) and
    /// cached; the default-off end-of-run path is one null check and allocates no capture objects.
    /// Bars are accumulated by the existing adapter lifecycle; warm-up bar indices are recorded by
    /// <see cref="OnWarmupFinished"/> so the chart-local range and the run's warm-up stay separate.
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
        public const string StudioChartsBudgetExhaustedKey = StudioChartsKeyPrefix + "/budget-exhausted.json";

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
        // Large enough for a SID-keyed rejection with a short reason; FixedSizeJson trims to this.
        private const int RejectionPayloadBytes = 512;
        private const int BudgetExhaustedPayloadBytes = 256;

        /// <summary>
        /// Sentinel returned by <see cref="GetParameter"/> when the chart switch key is absent.
        /// Distinguishes absent (off) from present-null without reading process-global config.
        /// </summary>
        private const string ChartSwitchAbsent = "\u0001__wl_charts_absent__";

        private static readonly Regex EquityTickerPattern = new(
            @"^[A-Z0-9][A-Z0-9.\-]{0,15}$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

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
        private Dictionary<Symbol, int> _studioWarmupCounts;
        private bool _studioChartsFinalized;
        private bool _studioChartsBudgetExhaustedWritten;

        /// <summary>True when chart capture options were cached during setup.</summary>
        protected bool StudioChartsCaptureEnabled => _studioChartOptions != null;

        /// <summary>Records how many delivered bars were warm-up bars per symbol.</summary>
        public override void OnWarmupFinished()
        {
            if (_studioChartOptions != null)
            {
                _studioWarmupCounts ??= new Dictionary<Symbol, int>();
                foreach (var pair in _histories)
                {
                    _studioWarmupCounts[pair.Key] = pair.Value.Count;
                }
            }
            base.OnWarmupFinished();
        }

        /// <summary>
        /// Validates all chart parameters once the engine has applied job dates and the
        /// out-of-sample cap, before the first data slice. Invoked from the shared
        /// <c>PostInitialize</c> seam in <c>WLStrategyBase.cs</c>.
        /// </summary>
        protected void InitializeWLStudioCharts()
        {
            // Read only the algorithm's own parameter map. The sentinel default distinguishes
            // an absent key (chart-off) from a present null without touching Config.
            var enabled = GetParameter(StudioChartsEnabledKey, ChartSwitchAbsent);
            if (ReferenceEquals(enabled, ChartSwitchAbsent) || enabled == ChartSwitchAbsent)
            {
                return;
            }
            if (enabled == null)
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsEnabledKey}' is present but has no value.");
            }

            if (LiveMode)
            {
                throw new InvalidOperationException(
                    $"Studio chart parameter '{StudioChartsEnabledKey}' is backtest-only.");
            }
            if (enabled.Length > 32
                || !bool.TryParse(enabled.Trim(), out var isEnabled))
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsEnabledKey}' must be 'true' or 'false', not '{TruncateForError(enabled)}'.",
                    StudioChartsEnabledKey);
            }
            if (!isEnabled)
            {
                return;
            }

            var maxSymbols = Positive(StudioChartsMaxSymbolsKey, DefaultMaxSymbols, 1, 64);
            var symbolText = Required(StudioChartsSymbolsKey);
            var symbols = new List<StudioChartSymbol>();
            var seenRaw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenSid = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in symbolText.Split(','))
            {
                var text = part.Trim();
                if (text.Length == 0 || text.Length > 64)
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsSymbolsKey}' symbol '{TruncateForError(text)}' is empty or too long.");
                }
                if (!seenRaw.Add(text))
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsSymbolsKey}' lists '{text}' more than once.");
                }
                var resolved = ResolveConfiguredSymbol(text);
                if (!seenSid.Add(resolved.Sid))
                {
                    // Canonical SID already requested under another alias — keep one artifact.
                    continue;
                }
                symbols.Add(resolved);
            }
            if (symbols.Count == 0 || symbols.Count > maxSymbols)
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsSymbolsKey}' must list 1 to {maxSymbols} unique US equity SIDs.");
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

            _studioWarmupCounts = new Dictionary<Symbol, int>();
            _studioChartOptions = new WLStudioChartOptions(
                symbols, start, end, indicators, maxBars, maxMarkers, maxIndicators, maxPoints,
                maxBytes, maxRunPoints, maxRunBytes, maxSymbols);
        }

        private StudioChartSymbol ResolveConfiguredSymbol(string text)
        {
            if (SecurityIdentifier.TryParse(text, out var sid))
            {
                if (sid.SecurityType != SecurityType.Equity || sid.Market != Market.USA)
                {
                    throw new ArgumentException(
                        $"Parameter '{StudioChartsSymbolsKey}' value '{text}' is not a US equity SID.");
                }
                var fromSid = new QuantConnect.Symbol(sid, sid.Symbol);
                return new StudioChartSymbol(text, fromSid, sid.ToString(), fromSid.Value);
            }

            if (!EquityTickerPattern.IsMatch(text))
            {
                throw new ArgumentException(
                    $"Parameter '{StudioChartsSymbolsKey}' value '{TruncateForError(text)}' is not a valid "
                    + "US equity ticker or SID.",
                    nameof(text));
            }

            var created = QuantConnect.Symbol.Create(text, SecurityType.Equity, Market.USA);
            return new StudioChartSymbol(text, created, created.ID.ToString(), created.Value);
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
            if (text.Length > 32
                || !int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value < minimum || value > maximum)
            {
                throw new ArgumentOutOfRangeException(
                    key, TruncateForError(text),
                    $"Parameter '{key}' must be an integer from {minimum} to {maximum}.");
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
            if (text.Length > 32)
            {
                throw new ArgumentException(
                    $"Parameter '{key}' value '{TruncateForError(text)}' is not yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss.",
                    key);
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

        private static string TruncateForError(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }
            return text.Length <= 64 ? text : text[..64] + "…";
        }

        /// <summary>
        /// Importer canonical decimal string: invariant culture, no scientific notation tricks.
        /// Chart JSON emits every Lean decimal this way so readers never widen through IEEE double.
        /// </summary>
        private static string DecimalString(decimal value) =>
            value.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Serializes once per configured symbol at algorithm end. The off path returns before
        /// any flag write, parameter lookup or allocation. Chart I/O failures never fail the
        /// backtest or skip the final results flush: they record <c>unavailable</c> when possible.
        /// </summary>
        protected void FinalizeWLStudioCharts()
        {
            var options = _studioChartOptions;
            if (options == null || _studioChartsFinalized)
            {
                return;
            }
            _studioChartsFinalized = true;

            try
            {
                if (ObjectStore == null)
                {
                    // No store to write an unavailable artifact into; leave the backtest intact.
                    return;
                }

                var runPoints = 0;
                var runBytes = 0;
                foreach (var request in options.Symbols)
                {
                    if (_studioChartsBudgetExhaustedWritten)
                    {
                        break;
                    }

                    StudioChartArtifact artifact;
                    try
                    {
                        artifact = BuildArtifact(request, options, runPoints, runBytes);
                    }
                    catch (Exception buildError)
                    {
                        artifact = Unavailable(request, "build-failed", TruncateForError(buildError.Message));
                    }

                    if (artifact == null)
                    {
                        TryWriteBudgetExhaustedMarker(options, ref runBytes);
                        break;
                    }

                    var payloadBytes = Encoding.UTF8.GetByteCount(artifact.Json);
                    // Room check only: charge runPoints/runBytes after a save that lands.
                    if (runBytes + payloadBytes > options.MaxRunBytes)
                    {
                        TryWriteBudgetExhaustedMarker(options, ref runBytes);
                        break;
                    }

                    var key = $"{StudioChartsKeyPrefix}/{ChartKey(artifact.KeyIdentity)}.json";
                    try
                    {
                        if (ObjectStore.SaveString(key, artifact.Json))
                        {
                            runBytes += payloadBytes;
                            runPoints += artifact.Points;
                        }
                        else
                        {
                            var unavailable = Unavailable(
                                request, "save-failed", "ObjectStore.SaveString returned false");
                            if (ObjectStore.SaveString(key, unavailable.Json))
                            {
                                runBytes += Encoding.UTF8.GetByteCount(unavailable.Json);
                            }
                        }
                    }
                    catch (Exception saveError)
                    {
                        try
                        {
                            var unavailable = Unavailable(
                                request, "save-failed", TruncateForError(saveError.Message));
                            if (ObjectStore.SaveString(key, unavailable.Json))
                            {
                                runBytes += Encoding.UTF8.GetByteCount(unavailable.Json);
                            }
                        }
                        catch
                        {
                            // Still do not fail the backtest; nothing charged.
                        }
                    }
                }
            }
            catch
            {
                // Chart capture is optional after initialization.
            }
        }

        private void TryWriteBudgetExhaustedMarker(WLStudioChartOptions options, ref int runBytes)
        {
            if (_studioChartsBudgetExhaustedWritten || ObjectStore == null)
            {
                return;
            }
            _studioChartsBudgetExhaustedWritten = true;
            try
            {
                var json = FixedSizeJson(
                    new
                    {
                        schemaVersion = 1,
                        status = "budget-exhausted",
                        reason = "run-byte-budget",
                        maxRunBytes = options.MaxRunBytes,
                        usedRunBytes = runBytes
                    },
                    BudgetExhaustedPayloadBytes);
                // Pre-reserved: allowed to land even when it pushes past max-run-bytes.
                runBytes += Encoding.UTF8.GetByteCount(json);
                ObjectStore.SaveString(StudioChartsBudgetExhaustedKey, json);
            }
            catch
            {
                // Optional chart path must not fail the backtest.
            }
        }

        private StudioChartArtifact BuildArtifact(
            StudioChartSymbol request,
            WLStudioChartOptions options,
            int runPoints,
            int runBytes)
        {
            var symbol = request.Symbol;
            var identity = request.Sid;
            var display = request.Display;
            var history = _histories.TryGetValue(symbol, out var found) ? found : null;
            Securities.TryGetValue(symbol, out var resolvedSecurity);
            var timeZone = resolvedSecurity?.Exchange.TimeZone ?? TimeZones.NewYork;
            var warmup = _studioWarmupCounts != null
                && _studioWarmupCounts.TryGetValue(symbol, out var count) ? count : 0;

            var truncations = new List<object>();
            var bars = new List<StudioBar>();
            var markers = new List<StudioMarker>();
            var series = new List<StudioIndicatorState>();
            var usedBytes = 0;
            var totalIndicatorValues = 0;
            var droppedBars = 0;
            var droppedMarkers = 0;
            var droppedIndicators = 0;
            var droppedPointRows = 0;
            var droppedByteRows = 0;

            // Stage fills; they only consume leftover points/bytes after price (and indicators).
            CollectMarkers(symbol, timeZone, options, markers, ref droppedMarkers);

            long bucketTicks = TimeSpan.TicksPerMinute;
            var inRange = 0;
            var downsample = false;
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
                downsample = inRange > options.MaxBars;
                bucketTicks = ChooseBucketSpan(history, warmup, options, inRange);
            }

            if (history != null && inRange > 0)
            {
                var buckets = new Dictionary<long, StudioBar>();
                var lastIndicatorTime = DateTime.MinValue;
                if (options.Indicators.Count > 0 && options.MaxIndicators > 0)
                {
                    foreach (var name in options.Indicators)
                    {
                        series.Add(new StudioIndicatorState(name));
                    }
                }
                else if (options.Indicators.Count > 0)
                {
                    // Zero indicator budget: drop every staged value, keep price intact.
                    droppedIndicators = Math.Max(1, options.Indicators.Count);
                }

                for (var index = 0; index < history.Count; index++)
                {
                    var local = history.DateTimes[index];
                    if (series.Count > 0)
                    {
                        var indicatorTime = local <= lastIndicatorTime ? lastIndicatorTime.AddTicks(1) : local;
                        lastIndicatorTime = indicatorTime;
                        for (var i = 0; i < series.Count; i++)
                        {
                            series[i].Update(
                                history.Open[index], history.High[index], history.Low[index],
                                history.Close[index], indicatorTime);
                        }
                    }

                    if (index < warmup || local < options.StartLocal || local > options.EndLocal)
                    {
                        continue;
                    }
                    // Fit path: one bucket per delivered bar. Downsample path: floor to span.
                    var bucketStart = downsample
                        ? local.Ticks / bucketTicks * bucketTicks
                        : local.Ticks;
                    if (!buckets.TryGetValue(bucketStart, out var bucket))
                    {
                        if (buckets.Count >= options.MaxBars)
                        {
                            droppedBars++;
                            continue;
                        }
                        bucket = new StudioBar(bucketStart);
                        buckets.Add(bucketStart, bucket);
                    }
                    bucket.Add(history, index, history.FillForward[index]);

                    for (var i = 0; i < series.Count; i++)
                    {
                        var values = series[i].LastReady();
                        if (values == null)
                        {
                            continue;
                        }
                        series[i].Capture(
                            bucketStart,
                            new DateTime(bucketStart, DateTimeKind.Unspecified),
                            values,
                            options.MaxIndicators,
                            ref totalIndicatorValues,
                            ref droppedIndicators);
                    }
                }

                // (a) Price rows first up to max-points. Markers never displace bars.
                foreach (var bucket in buckets.Values.OrderBy(value => value.BucketLocal))
                {
                    if (bars.Count + 1 > options.MaxPoints)
                    {
                        droppedPointRows++;
                        droppedBars++;
                        continue;
                    }
                    bars.Add(bucket);
                }
            }

            var emptyMarkers = new List<StudioMarker>();
            var emptySeries = new List<StudioIndicatorState>();

            // (b) Binary-search the longest price prefix that fits alone. Never cut for overlays.
            if (bars.Count > 0)
            {
                var built = bars.Count;
                var keep = LongestFittingBarPrefix(
                    options, history, display, identity, resolvedSecurity, warmup, timeZone, bucketTicks,
                    truncations, bars, emptyMarkers, emptySeries,
                    droppedBars, droppedMarkers, droppedIndicators, droppedPointRows, droppedByteRows);
                if (keep <= 0)
                {
                    return Rejection(
                        request, "total-budget-exceeded", options,
                        $"points=0/{options.MaxPoints}, bytes=price-only");
                }
                if (keep < built)
                {
                    var remove = built - keep;
                    bars.RemoveRange(keep, remove);
                    // Byte-prefix cuts are not a bars-budget truncation.
                    droppedByteRows += remove;
                }
            }

            // (c) Indicators only for surviving bar timestamps; whole series or nothing for bytes.
            if (series.Count > 0)
            {
                var keptTicks = new HashSet<long>(bars.Select(bar => bar.BucketLocalTicks));
                foreach (var state in series)
                {
                    droppedIndicators += state.KeepOnlyBuckets(keptTicks);
                }

                var pointRoom = Math.Max(0, options.MaxPoints - bars.Count);
                while (series.Sum(state => state.ValueCount) > pointRoom
                    || series.Sum(state => state.ValueCount) > options.MaxIndicators)
                {
                    // Drop the last family entirely rather than re-trimming timestamps.
                    var last = series[series.Count - 1];
                    var removed = last.ClearAll();
                    series.RemoveAt(series.Count - 1);
                    droppedIndicators += removed;
                    droppedPointRows += removed;
                    if (removed <= 0 && series.Count == 0)
                    {
                        break;
                    }
                }

                for (var i = 0; i < series.Count;)
                {
                    var trial = series.GetRange(0, i + 1);
                    var size = MeasurePayload(
                        options, history, display, identity, resolvedSecurity, warmup, timeZone, bucketTicks,
                        truncations, bars, emptyMarkers, trial,
                        droppedBars, droppedMarkers, droppedIndicators, droppedPointRows, droppedByteRows);
                    if (size <= options.MaxBytes)
                    {
                        i++;
                        continue;
                    }
                    var removed = series[i].ClearAll();
                    series.RemoveAt(i);
                    droppedIndicators += removed;
                    droppedByteRows += removed;
                }
            }

            // (d) Markers take leftover points/bytes only; never displace a bar.
            var markerRoom = Math.Max(0, options.MaxPoints - bars.Count
                - series.Sum(state => state.ValueCount));
            while (markers.Count > markerRoom)
            {
                markers.RemoveAt(markers.Count - 1);
                droppedMarkers++;
                droppedPointRows++;
            }
            AttachMarkersToPublishedBuckets(markers, bars, bucketTicks, downsample);

            // (e) Measure. Remeasure after clearing markers; drop an indicator family only when
            // still over. Fallback after shedding uses the FINAL counters (never a pre-admission
            // snapshot); if that price-only document is still over, re-fit the bar prefix once.
            var json = SerializeWithTruncations(
                history, display, identity, resolvedSecurity, warmup, options, timeZone, bucketTicks,
                truncations, bars, markers, series,
                droppedBars, droppedMarkers, droppedIndicators, droppedPointRows, droppedByteRows,
                out var bytesTotal, out var points, out usedBytes);

            if (bytesTotal > options.MaxBytes && markers.Count > 0)
            {
                droppedMarkers += markers.Count;
                droppedByteRows += markers.Count;
                markers.Clear();
                json = SerializeWithTruncations(
                    history, display, identity, resolvedSecurity, warmup, options, timeZone, bucketTicks,
                    truncations, bars, markers, series,
                    droppedBars, droppedMarkers, droppedIndicators, droppedPointRows, droppedByteRows,
                    out bytesTotal, out points, out usedBytes);
            }
            while (bytesTotal > options.MaxBytes && series.Count > 0)
            {
                var last = series[series.Count - 1];
                var removed = last.ClearAll();
                series.RemoveAt(series.Count - 1);
                droppedIndicators += removed;
                droppedByteRows += removed;
                json = SerializeWithTruncations(
                    history, display, identity, resolvedSecurity, warmup, options, timeZone, bucketTicks,
                    truncations, bars, markers, series,
                    droppedBars, droppedMarkers, droppedIndicators, droppedPointRows, droppedByteRows,
                    out bytesTotal, out points, out usedBytes);
            }
            if (bytesTotal > options.MaxBytes)
            {
                // Overlays are shed; rebuild price-only with the final drop counters so
                // markers/indicators truncation records survive (no pre-admission snapshot).
                json = SerializeWithTruncations(
                    history, display, identity, resolvedSecurity, warmup, options, timeZone, bucketTicks,
                    truncations, bars, emptyMarkers, emptySeries,
                    droppedBars, droppedMarkers, droppedIndicators, droppedPointRows, droppedByteRows,
                    out bytesTotal, out points, out usedBytes);
                if (bytesTotal > options.MaxBytes && bars.Count > 0)
                {
                    var built = bars.Count;
                    var keep = LongestFittingBarPrefix(
                        options, history, display, identity, resolvedSecurity, warmup, timeZone,
                        bucketTicks, truncations, bars, emptyMarkers, emptySeries,
                        droppedBars, droppedMarkers, droppedIndicators, droppedPointRows,
                        droppedByteRows);
                    if (keep <= 0)
                    {
                        return Rejection(
                            request, "total-budget-exceeded", options,
                            $"points=0/{options.MaxPoints}, bytes=price-only");
                    }
                    if (keep < built)
                    {
                        var remove = built - keep;
                        bars.RemoveRange(keep, remove);
                        droppedByteRows += remove;
                    }
                    json = SerializeWithTruncations(
                        history, display, identity, resolvedSecurity, warmup, options, timeZone,
                        bucketTicks, truncations, bars, emptyMarkers, emptySeries,
                        droppedBars, droppedMarkers, droppedIndicators, droppedPointRows,
                        droppedByteRows, out bytesTotal, out points, out usedBytes);
                }
            }

            if (bytesTotal > options.MaxBytes
                || points > options.MaxPoints
                || runPoints + points > options.MaxRunPoints
                || runBytes + bytesTotal > options.MaxRunBytes)
            {
                var reason = bytesTotal > options.MaxBytes || points > options.MaxPoints
                    ? "total-budget-exceeded"
                    : "run-budget-exceeded";
                var detail = reason == "total-budget-exceeded"
                    ? $"points={points}/{options.MaxPoints}, bytes={bytesTotal}/{options.MaxBytes}"
                    : $"run points={runPoints + points}/{options.MaxRunPoints}, "
                        + $"run bytes={runBytes + bytesTotal}/{options.MaxRunBytes}";
                return Rejection(request, reason, options, detail);
            }

            return new StudioChartArtifact(identity, json, points);
        }

        /// <summary>
        /// Longest prefix of <paramref name="bars"/> whose price-only document fits max-bytes.
        /// Returns 0 when even a single bar cannot fit.
        /// </summary>
        private int LongestFittingBarPrefix(
            WLStudioChartOptions options,
            BarHistory history,
            string display,
            string identity,
            Security resolvedSecurity,
            int warmup,
            DateTimeZone timeZone,
            long bucketTicks,
            List<object> truncations,
            List<StudioBar> bars,
            List<StudioMarker> markers,
            List<StudioIndicatorState> series,
            int droppedBars,
            int droppedMarkers,
            int droppedIndicators,
            int droppedPointRows,
            int droppedByteRows)
        {
            if (bars.Count == 0)
            {
                return 0;
            }
            var emptyMarkers = markers ?? new List<StudioMarker>();
            var emptySeries = series ?? new List<StudioIndicatorState>();
            bool Fits(int count)
            {
                if (count <= 0)
                {
                    return true;
                }
                var prefix = bars.GetRange(0, count);
                var extraDropped = bars.Count - count;
                // Byte-prefix probes count toward bytes.dropped only, not bars.dropped.
                return MeasurePayload(
                    options, history, display, identity, resolvedSecurity, warmup, timeZone, bucketTicks,
                    truncations, prefix, emptyMarkers, emptySeries,
                    droppedBars, droppedMarkers, droppedIndicators, droppedPointRows,
                    droppedByteRows + extraDropped) <= options.MaxBytes;
            }

            if (!Fits(1))
            {
                return 0;
            }
            if (Fits(bars.Count))
            {
                return bars.Count;
            }

            var lo = 1;
            var hi = bars.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (Fits(mid))
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return lo;
        }

        private int MeasurePayload(
            WLStudioChartOptions options,
            BarHistory history,
            string display,
            string identity,
            Security resolvedSecurity,
            int warmup,
            DateTimeZone timeZone,
            long bucketTicks,
            List<object> truncations,
            List<StudioBar> bars,
            List<StudioMarker> markers,
            List<StudioIndicatorState> series,
            int droppedBars,
            int droppedMarkers,
            int droppedIndicators,
            int droppedPointRows,
            int droppedByteRows)
        {
            SerializeWithTruncations(
                history, display, identity, resolvedSecurity, warmup, options, timeZone, bucketTicks,
                truncations, bars, markers, series,
                droppedBars, droppedMarkers, droppedIndicators, droppedPointRows, droppedByteRows,
                out var bytesTotal, out _, out _);
            return bytesTotal;
        }

        private string SerializeWithTruncations(
            BarHistory history,
            string display,
            string identity,
            Security resolvedSecurity,
            int warmup,
            WLStudioChartOptions options,
            DateTimeZone timeZone,
            long bucketTicks,
            List<object> truncations,
            List<StudioBar> bars,
            List<StudioMarker> markers,
            List<StudioIndicatorState> series,
            int droppedBars,
            int droppedMarkers,
            int droppedIndicators,
            int droppedPointRows,
            int droppedByteRows,
            out int bytesTotal,
            out int points,
            out int usedBytes)
        {
            // Converge bytes.kept with the UTF-8 length of the document that includes it.
            bytesTotal = 0;
            usedBytes = 0;
            points = bars.Count + markers.Count + series.Sum(state => state.ValueCount);
            var json = string.Empty;
            for (var pass = 0; pass < 4; pass++)
            {
                truncations.Clear();
                AddTruncation(truncations, "bars", options.MaxBars, bars.Count, droppedBars,
                    options, timeZone);
                AddTruncation(truncations, "markers", options.MaxMarkers, markers.Count, droppedMarkers,
                    options, timeZone);
                AddTruncation(truncations, "indicators", options.MaxIndicators,
                    series.Sum(state => state.ValueCount), droppedIndicators, options, timeZone);
                points = bars.Count + markers.Count + series.Sum(state => state.ValueCount);
                AddTruncation(truncations, "points", options.MaxPoints, points,
                    droppedPointRows, options, timeZone);
                // kept is the size of the artifact about to be written (converges with usedBytes).
                AddTruncation(truncations, "bytes", options.MaxBytes, bytesTotal,
                    droppedByteRows, options, timeZone);
                var status = history == null || history.Count == 0
                    ? "missing"
                    : truncations.Count > 0 ? "truncated" : "complete";
                json = SerializeArtifact(
                    status, display, identity, resolvedSecurity, warmup, options, timeZone, bucketTicks,
                    truncations, bars, markers, series, out usedBytes);
                if (usedBytes == bytesTotal)
                {
                    break;
                }
                bytesTotal = usedBytes;
            }
            return json;
        }

        private string SerializeArtifact(
            string status,
            string display,
            string identity,
            Security resolvedSecurity,
            int warmup,
            WLStudioChartOptions options,
            DateTimeZone timeZone,
            long bucketTicks,
            List<object> truncations,
            List<StudioBar> bars,
            List<StudioMarker> markers,
            List<StudioIndicatorState> series,
            out int usedBytes)
        {
            var points = bars.Count + markers.Count + series.Sum(state => state.ValueCount);
            // Converge usedBytes with the UTF-8 length of the payload that includes it.
            usedBytes = 0;
            var json = string.Empty;
            for (var pass = 0; pass < 4; pass++)
            {
                var body = new
                {
                    schemaVersion = 1,
                    status,
                    symbol = display,
                    symbolId = identity,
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
                        maxBytes = options.MaxBytes, usedPoints = points,
                        usedBytes,
                        barCount = bars.Count, markerCount = markers.Count,
                        indicatorCount = series.Sum(state => state.ValueCount)
                    },
                    truncations,
                    bars = bars.Select(bar => bar.ToDocument(timeZone)).ToList(),
                    markers = markers.Select(marker => marker.ToDocument(timeZone)).ToList(),
                    indicators = series.Where(state => state.ValueCount > 0)
                        .Select(state => state.ToDocument(timeZone)).ToList()
                };
                json = JsonSerializer.Serialize(body);
                var next = Encoding.UTF8.GetByteCount(json);
                if (next == usedBytes)
                {
                    break;
                }
                usedBytes = next;
            }
            return json;
        }

        private void CollectMarkers(
            Symbol symbol,
            DateTimeZone timeZone,
            WLStudioChartOptions options,
            List<StudioMarker> markers,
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
                    var tag = orderEvent.Tag ?? ticket.Tag;
                    // Byte fit is decided after attachment fields are filled; collect up to the
                    // marker count cap here and let the final size trim drop excess markers.
                    markers.Add(new StudioMarker(orderEvent, tag, local));
                }
            }
        }

        private static void AttachMarkersToPublishedBuckets(
            List<StudioMarker> markers,
            List<StudioBar> bars,
            long bucketTicks,
            bool downsample)
        {
            if (markers.Count == 0)
            {
                return;
            }
            if (bars.Count == 0)
            {
                foreach (var marker in markers)
                {
                    marker.BucketLocal = null;
                    marker.Attachment = null;
                    marker.AttachmentReason = "no-price-data";
                }
                return;
            }

            var span = bucketTicks > 0 ? bucketTicks : TimeSpan.TicksPerMinute;
            var byTicks = bars.ToDictionary(bar => bar.BucketLocalTicks);
            var orderedTicks = byTicks.Keys.OrderBy(ticks => ticks).ToArray();
            foreach (var marker in markers)
            {
                // Fit path: exact-match a fill on a published bar end time (daily precise-end
                // closes are not on the midnight floor grid). Floor only when downsampling.
                if (byTicks.TryGetValue(marker.LocalTime.Ticks, out var exactBar))
                {
                    marker.BucketLocal = exactBar.BucketLocal;
                    marker.Attachment = "exact";
                    marker.AttachmentReason = null;
                    continue;
                }
                if (downsample)
                {
                    var floor = marker.LocalTime.Ticks / span * span;
                    if (byTicks.TryGetValue(floor, out var floored))
                    {
                        marker.BucketLocal = floored.BucketLocal;
                        marker.Attachment = "exact";
                        marker.AttachmentReason = null;
                        continue;
                    }
                }

                var target = marker.LocalTime.Ticks;
                var best = NearestTick(orderedTicks, target);
                marker.BucketLocal = byTicks[best].BucketLocal;
                marker.Attachment = "nearest";
                marker.AttachmentReason = null;
            }
        }

        private static long NearestTick(long[] orderedTicks, long target)
        {
            var index = Array.BinarySearch(orderedTicks, target);
            if (index >= 0)
            {
                return orderedTicks[index];
            }
            var insert = ~index;
            if (insert <= 0)
            {
                return orderedTicks[0];
            }
            if (insert >= orderedTicks.Length)
            {
                return orderedTicks[orderedTicks.Length - 1];
            }
            var before = orderedTicks[insert - 1];
            var after = orderedTicks[insert];
            return Math.Abs(before - target) <= Math.Abs(after - target) ? before : after;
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

        private static long ChooseBucketSpan(
            BarHistory history,
            int warmup,
            WLStudioChartOptions options,
            int inRange)
        {
            // Start from the data's actual resolution (smallest positive in-range delta).
            var native = ObservedBarSpanTicks(history, warmup, options);
            if (inRange <= options.MaxBars)
            {
                return native;
            }

            // Grow from the native span until occupancy fits MaxBars.
            foreach (var candidate in BucketSpans)
            {
                if (candidate < native)
                {
                    continue;
                }
                var occupied = new HashSet<long>();
                for (var index = warmup; index < history.Count; index++)
                {
                    var local = history.DateTimes[index];
                    if (local < options.StartLocal || local > options.EndLocal)
                    {
                        continue;
                    }
                    occupied.Add(local.Ticks / candidate * candidate);
                    if (occupied.Count > options.MaxBars)
                    {
                        break;
                    }
                }
                if (occupied.Count <= options.MaxBars)
                {
                    return candidate;
                }
            }
            return Math.Max(native, TimeSpan.TicksPerDay);
        }

        private static long ObservedBarSpanTicks(
            BarHistory history,
            int warmup,
            WLStudioChartOptions options)
        {
            long minimum = long.MaxValue;
            DateTime? previous = null;
            for (var index = warmup; index < history.Count; index++)
            {
                var local = history.DateTimes[index];
                if (local < options.StartLocal || local > options.EndLocal)
                {
                    continue;
                }
                if (previous.HasValue)
                {
                    var delta = local.Ticks - previous.Value.Ticks;
                    if (delta > 0 && delta < minimum)
                    {
                        minimum = delta;
                    }
                }
                previous = local;
            }
            return minimum == long.MaxValue || minimum <= 0 ? TimeSpan.TicksPerMinute : minimum;
        }

        private StudioChartArtifact Rejection(
            StudioChartSymbol request,
            string reason,
            WLStudioChartOptions options,
            string detail)
        {
            // Keep the body short so FixedSizeJson can always meet RejectionPayloadBytes.
            var document = new
            {
                schemaVersion = 1,
                status = "rejected",
                symbol = request.Display,
                symbolId = request.Sid,
                keyIdentity = request.Sid,
                rejection = new { reason, detail = TruncateForError(detail) },
                budget = new { maxPoints = options.MaxPoints, maxBytes = options.MaxBytes },
                truncations = Array.Empty<object>(),
                bars = Array.Empty<object>(),
                markers = Array.Empty<object>(),
                indicators = Array.Empty<object>()
            };
            return new StudioChartArtifact(
                request.Sid, FixedSizeJson(document, RejectionPayloadBytes), 0);
        }

        private static StudioChartArtifact Unavailable(
            StudioChartSymbol request,
            string reason,
            string detail)
        {
            var document = new
            {
                schemaVersion = 1,
                status = "unavailable",
                symbol = request.Display,
                symbolId = request.Sid,
                keyIdentity = request.Sid,
                unavailable = new { reason, detail },
                truncations = Array.Empty<object>(),
                bars = Array.Empty<object>(),
                markers = Array.Empty<object>(),
                indicators = Array.Empty<object>()
            };
            return new StudioChartArtifact(request.Sid, JsonSerializer.Serialize(document), 0);
        }

        private static string FixedSizeJson(object document, int size)
        {
            var json = JsonSerializer.Serialize(document);
            var bytes = Encoding.UTF8.GetByteCount(json);
            if (bytes > size)
            {
                // Trim the optional detail field until the payload fits the hard cap.
                while (bytes > size && json.Contains("\"detail\":", StringComparison.Ordinal))
                {
                    var detailKey = "\"detail\":\"";
                    var start = json.IndexOf(detailKey, StringComparison.Ordinal);
                    if (start < 0)
                    {
                        break;
                    }
                    start += detailKey.Length;
                    var end = json.IndexOf('"', start);
                    if (end <= start)
                    {
                        break;
                    }
                    var detail = json[start..end];
                    if (detail.Length == 0)
                    {
                        break;
                    }
                    var trimmed = detail.Length <= 8 ? string.Empty : detail[..^8];
                    json = json[..start] + trimmed + json[end..];
                    bytes = Encoding.UTF8.GetByteCount(json);
                }
                if (bytes > size)
                {
                    json = json[..Math.Min(json.Length, size)];
                    bytes = Encoding.UTF8.GetByteCount(json);
                }
            }
            if (bytes < size)
            {
                var pad = size - bytes - 12;
                if (pad < 0)
                {
                    return json;
                }
                var padded = json.EndsWith('}')
                    ? json[..^1] + ",\"pad\":\"" + new string('x', Math.Max(0, pad)) + "\"}"
                    : json;
                while (Encoding.UTF8.GetByteCount(padded) > size && pad > 0)
                {
                    pad--;
                    padded = json[..^1] + ",\"pad\":\"" + new string('x', pad) + "\"}";
                }
                while (Encoding.UTF8.GetByteCount(padded) < size)
                {
                    pad++;
                    padded = json[..^1] + ",\"pad\":\"" + new string('x', pad) + "\"}";
                }
                return padded;
            }
            return json;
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

        private sealed record StudioChartSymbol(string Text, QuantConnect.Symbol Symbol, string Sid, string Display);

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

        private sealed record StudioChartArtifact(string KeyIdentity, string Json, int Points);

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
            public StudioBar(long bucketLocalTicks)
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
                var bar = history.BarAt(index);
                var open = bar.Open;
                var high = bar.High;
                var low = bar.Low;
                var close = bar.Close;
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
                Volume += bar.Volume;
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
                    open = DecimalString(Open),
                    high = DecimalString(High),
                    low = DecimalString(Low),
                    close = DecimalString(Close),
                    volume = DecimalString(Volume),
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
            public DateTime? BucketLocal { get; set; }
            public string Attachment { get; set; }
            public string AttachmentReason { get; set; }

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
                    quantity = DecimalString(Quantity),
                    fillPrice = DecimalString(Price),
                    fillPriceCurrency = Currency,
                    orderType = Type,
                    status = Status,
                    tag = Tag,
                    fee = DecimalString(Fee),
                    feeCurrency = FeeCurrency,
                    bucketLocal = BucketLocal.HasValue
                        ? StudioTime.Stamp(BucketLocal.Value, zone).Local
                        : null,
                    attachment = Attachment,
                    attachmentReason = AttachmentReason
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

            public void Capture(
                long bucketTicks,
                DateTime bucketLocal,
                List<(string Name, decimal Value)> values,
                int maxIndicators,
                ref int totalIndicatorValues,
                ref int dropped)
            {
                // Admit the whole composite timestamp together, or drop every component.
                var newComponents = 0;
                foreach (var pair in values)
                {
                    if (!_series.TryGetValue(pair.Name, out var points) || !points.ContainsKey(bucketTicks))
                    {
                        newComponents++;
                    }
                }
                if (newComponents > 0 && totalIndicatorValues + newComponents > maxIndicators)
                {
                    dropped += values.Count;
                    return;
                }

                foreach (var pair in values)
                {
                    if (!_series.TryGetValue(pair.Name, out var points))
                    {
                        points = new SortedDictionary<long, StudioValue>();
                        _series.Add(pair.Name, points);
                    }
                    if (!points.ContainsKey(bucketTicks))
                    {
                        totalIndicatorValues++;
                    }
                    points[bucketTicks] = new StudioValue(bucketLocal, pair.Value);
                }
            }

            public int ClearAll()
            {
                var removed = ValueCount;
                _series.Clear();
                return removed;
            }

            /// <summary>
            /// Drops every sample whose bucket is not in the kept price series.
            /// </summary>
            public int KeepOnlyBuckets(HashSet<long> kept)
            {
                var removed = 0;
                foreach (var points in _series.Values)
                {
                    var stale = points.Keys.Where(key => !kept.Contains(key)).ToList();
                    foreach (var key in stale)
                    {
                        points.Remove(key);
                        removed++;
                    }
                }
                return removed;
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
                                value = DecimalString(value.Value)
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
