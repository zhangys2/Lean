using System.Globalization;
using System.Text.RegularExpressions;
using Contract = WLStyle.Studio.Contracts;
using Importer = QuantConnect.WLStyle.Studio.ResultImport.ResultImporter;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Compares two imported documents without changing either one. Units are strict: a delta is
/// produced only for equal, established numeric units with the same currency identity. Curve
/// points are joined only at real source timestamps; gaps are reported, never interpolated.
/// Coverage is derived from that same exact join and is serialized before the curve data.
/// </summary>
public sealed class HistoryComparer
{
    private static readonly Regex PercentPattern = new(@"^-?[0-9]+(\.[0-9]+)?%$", RegexOptions.Compiled);
    private static readonly Regex CurrencyPattern =
        new(@"^-?\$([0-9]+|[1-9][0-9]{0,2}(,[0-9]{3})+)(\.[0-9]+)?$", RegexOptions.Compiled);
    private static readonly Regex PlainPattern = new(@"^-?[0-9]+(\.[0-9]+)?$", RegexOptions.Compiled);

    /// <summary>Test seam: join input budget (default <see cref="HistoryBounds.MaxCompareIndexedPoints"/>).</summary>
    internal static int MaxIndexedPoints { get; set; } = HistoryBounds.MaxCompareIndexedPoints;

    public HistoryCompareResponse Compare(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b,
        int pointOffset = 0, int pointLimit = HistoryBounds.DefaultComparePoints,
        DateBound? windowStart = null, DateBound? windowEnd = null)
    {
        var warnings = new List<string>();
        var metrics = CompareMetrics(a, b, warnings, out var metricsTruncated);
        var parameters = CompareParameters(a, b, warnings, out var parametersTruncated);
        var configuration = CompareConfiguration(a, b, warnings);
        var alignment = AlignCurves(a, b, windowStart, windowEnd);
        var coverage = BuildCoverage(a, b, alignment);
        var curves = PageCurves(alignment, pointOffset, pointLimit, windowStart, windowEnd,
            out var curveTruncated);
        var trades = CompareTrades(a, b, out var tradeTruncated);

        var all = new List<string>(coverage.Warnings);
        all.AddRange(warnings);
        all.AddRange(curves.Warnings);
        var truncatedWarnings = all.Count > HistoryBounds.MaxWarnings;
        return new HistoryCompareResponse(
            a.Run.Id, b.Run.Id, coverage, metrics, metricsTruncated, parameters, configuration,
            curves with { Truncated = curves.Truncated || curveTruncated },
            trades with { Truncated = trades.Truncated || tradeTruncated },
            truncatedWarnings ? all.Take(HistoryBounds.MaxWarnings).ToArray() : all,
            truncatedWarnings, parametersTruncated);
    }

    // ---- metrics ---------------------------------------------------------------------------

    private sealed record MetricFact(string Raw, decimal? Number, string Unit, string Source, string Currency);

    private static IReadOnlyList<MetricComparison> CompareMetrics(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b,
        List<string> warnings, out bool truncated)
    {
        var left = FlattenMetrics(a);
        var right = FlattenMetrics(b);
        var keys = left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal).ToArray();
        // Keys are source names; very long ones are shown capped, never rewritten at the source.
        var totalKeys = keys.Length;
        truncated = totalKeys > HistoryBounds.MaxMetricRows;
        keys = keys.Take(HistoryBounds.MaxMetricRows).ToArray();
        if (truncated)
        {
            warnings.Add($"METRICS_TRUNCATED: showing {HistoryBounds.MaxMetricRows} of {totalKeys} keys.");
        }

        var rows = new List<MetricComparison>();
        foreach (var key in keys)
        {
            var hasA = left.TryGetValue(key, out var factA);
            var hasB = right.TryGetValue(key, out var factB);
            var rowWarnings = new List<string>();
            decimal? delta = null;
            string deltaUnit = null;
            string reason = null;
            var comparable = false;

            if (!hasA)
            {
                reason = "missing-in-a";
                rowWarnings.Add($"MISSING_IN_A: metric '{key}' has no source value in run {a.Run.Id}.");
            }
            else if (!hasB)
            {
                reason = "missing-in-b";
                rowWarnings.Add($"MISSING_IN_B: metric '{key}' has no source value in run {b.Run.Id}.");
            }
            else
            {
                var unitA = NormalizeUnit(factA.Unit);
                var unitB = NormalizeUnit(factB.Unit);
                if (!string.Equals(unitA, unitB, StringComparison.Ordinal))
                {
                    reason = "unit-mismatch";
                    rowWarnings.Add($"UNIT_MISMATCH: metric '{key}' is {unitA} in run {a.Run.Id} and "
                                    + $"{unitB} in run {b.Run.Id}; values were not converted or compared.");
                }
                else if (string.Equals(unitA, "currency", StringComparison.Ordinal)
                         && (string.IsNullOrEmpty(factA.Currency) || string.IsNullOrEmpty(factB.Currency)
                             || !string.Equals(factA.Currency, factB.Currency, StringComparison.Ordinal)))
                {
                    reason = string.IsNullOrEmpty(factA.Currency) || string.IsNullOrEmpty(factB.Currency)
                        ? "currency-unknown" : "currency-mismatch";
                    rowWarnings.Add($"CURRENCY_MISMATCH: metric '{key}' is "
                                    + $"{factA.Currency ?? "unknown"} in run {a.Run.Id} and "
                                    + $"{factB.Currency ?? "unknown"} in run {b.Run.Id}; no delta was computed.");
                }
                else if (!factA.Number.HasValue || !factB.Number.HasValue)
                {
                    reason = "value-not-numeric";
                    rowWarnings.Add($"VALUE_NOT_NUMERIC: metric '{key}' has no strictly parsed numeric value.");
                }
                else if (string.Equals(unitA, "unspecified", StringComparison.Ordinal))
                {
                    reason = "unit-unspecified";
                    rowWarnings.Add($"UNIT_UNSPECIFIED: metric '{key}' has no recorded unit; no delta was computed.");
                }
                else
                {
                    try
                    {
                        delta = factB.Number.Value - factA.Number.Value;
                        deltaUnit = string.Equals(unitA, "percent", StringComparison.Ordinal)
                            ? "percentage points" : unitA;
                        comparable = true;
                        reason = "compared";
                    }
                    catch (OverflowException)
                    {
                        reason = "overflow";
                        rowWarnings.Add($"OVERFLOW: metric '{key}' cannot be subtracted in decimal range; delta is null.");
                    }
                }
            }
            warnings.AddRange(rowWarnings);
            rows.Add(new MetricComparison(
                key,
                hasA ? factA.Source : hasB ? factB.Source : "unknown",
                hasA ? HistoryCatalog.Cap(factA.Raw) : null, hasA ? factA.Unit : null, hasA ? factA.Number : null,
                hasB ? HistoryCatalog.Cap(factB.Raw) : null, hasB ? factB.Unit : null, hasB ? factB.Number : null,
                delta, deltaUnit, comparable, reason, rowWarnings,
                hasA ? factA.Currency : null, hasB ? factB.Currency : null));
        }
        return rows;
    }

    private static Dictionary<string, MetricFact> FlattenMetrics(Contract.StudioResultDocument document)
    {
        var currency = string.IsNullOrEmpty(document.Configuration.AccountCurrency)
            ? null : document.Configuration.AccountCurrency;
        var facts = new Dictionary<string, MetricFact>(StringComparer.Ordinal);
        foreach (var pair in document.LeanStatistics.Values)
        {
            var raw = pair.Value.RawValue;
            var unit = pair.Value.Unit;
            facts["lean:" + pair.Key] = new MetricFact(
                raw, ParseStrict(raw, unit), unit, "lean",
                string.Equals(unit, "currency", StringComparison.Ordinal) ? currency : null);
        }
        foreach (var pair in document.WLStatistics.Values)
        {
            var unit = InferUnit(pair.Value);
            facts["wl:" + pair.Key] = new MetricFact(
                pair.Value, ParseStrict(pair.Value, unit), unit, "wl",
                string.Equals(unit, "currency", StringComparison.Ordinal) ? currency : null);
        }
        foreach (var pair in document.AdditionalStatistics)
        {
            var unit = InferUnit(pair.Value);
            facts["additional:" + pair.Key] = new MetricFact(
                pair.Value, ParseStrict(pair.Value, unit), unit, "additional",
                string.Equals(unit, "currency", StringComparison.Ordinal) ? currency : null);
        }
        return facts;
    }

    /// <summary>Units come only from source markers; a bare number stays unspecified.</summary>
    private static string InferUnit(string raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (PercentPattern.IsMatch(text))
        {
            return "percent";
        }
        if (CurrencyPattern.IsMatch(text))
        {
            return "currency";
        }
        return null;
    }

    private static decimal? ParseStrict(string raw, string unit)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (string.Equals(unit, "percent", StringComparison.Ordinal))
        {
            var match = PercentPattern.Match(text);
            return match.Success && decimal.TryParse(text[..^1],
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var percent) ? percent : null;
        }
        if (string.Equals(unit, "currency", StringComparison.Ordinal))
        {
            if (!CurrencyPattern.IsMatch(text))
            {
                return null;
            }
            var unsigned = text.TrimStart('-');
            var number = unsigned[1..].Replace(",", string.Empty, StringComparison.Ordinal);
            return decimal.TryParse(text.StartsWith('-') ? "-" + number : number,
                NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var money) ? money : null;
        }
        return PlainPattern.IsMatch(text)
               && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                   CultureInfo.InvariantCulture, out var plain)
            ? plain
            : null;
    }

    private static string NormalizeUnit(string unit) => string.IsNullOrEmpty(unit) ? "unspecified" : unit;

    // ---- parameters and configuration -------------------------------------------------------

    private static IReadOnlyList<ParameterDifference> CompareParameters(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b, List<string> warnings,
        out bool truncated)
    {
        var rows = new List<ParameterDifference>();
        var keys = a.Strategy.Parameters.Keys.Concat(b.Strategy.Parameters.Keys)
            .Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal).ToArray();
        truncated = keys.Length > HistoryBounds.MaxMetricRows;
        if (truncated)
        {
            warnings.Add($"PARAMETERS_TRUNCATED: showing {HistoryBounds.MaxMetricRows} of {keys.Length} parameters.");
        }
        var textCapped = false;
        foreach (var key in keys.Take(HistoryBounds.MaxMetricRows))
        {
            var hasA = a.Strategy.Parameters.TryGetValue(key, out var valueA);
            var hasB = b.Strategy.Parameters.TryGetValue(key, out var valueB);
            var status = !hasA ? "only-in-b" : !hasB ? "only-in-a"
                : string.Equals(valueA, valueB, StringComparison.Ordinal) ? "same" : "changed";
            var shownKey = HistoryCatalog.Cap(key);
            var shownA = hasA ? HistoryCatalog.Cap(valueA) : null;
            var shownB = hasB ? HistoryCatalog.Cap(valueB) : null;
            textCapped |= !ReferenceEquals(shownKey, key) || !ReferenceEquals(shownA, hasA ? valueA : null)
                          || !ReferenceEquals(shownB, hasB ? valueB : null);
            if (status == "changed")
            {
                warnings.Add($"PARAMETER_CHANGED: '{shownKey}' is '{shownA}' in run {a.Run.Id} and "
                             + $"'{shownB}' in run {b.Run.Id} (values are raw text).");
            }
            rows.Add(new ParameterDifference(shownKey, shownA, shownB, status));
        }
        if (textCapped)
        {
            truncated = true;
            warnings.Add($"PARAMETER_TEXT_TRUNCATED: values longer than {HistoryBounds.MaxTextLength} characters are shown shortened; the comparison used the full values.");
        }
        return rows;
    }

    private sealed record ConfigFact(string Value, string Reason);

    private static IReadOnlyList<ConfigurationDifference> CompareConfiguration(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b, List<string> warnings)
    {
        var left = FlattenConfiguration(a);
        var right = FlattenConfiguration(b);
        var rows = new List<ConfigurationDifference>();
        foreach (var field in HistoryFieldNames.ConfigurationFields)
        {
            left.TryGetValue(field, out var factA);
            right.TryGetValue(field, out var factB);
            string status;
            string reason = null;
            if (factA?.Value == null && factB?.Value == null)
            {
                status = "unavailable-both";
                reason = factA?.Reason ?? factB?.Reason ?? Importer.NotRecorded;
            }
            else if (factA?.Value == null)
            {
                status = "unavailable-in-a";
                reason = factA.Reason ?? Importer.NotRecorded;
            }
            else if (factB?.Value == null)
            {
                status = "unavailable-in-b";
                reason = factB.Reason ?? Importer.NotRecorded;
            }
            else if (string.Equals(factA.Value, factB.Value, StringComparison.Ordinal))
            {
                status = "same";
            }
            else
            {
                status = "changed";
                warnings.Add($"CONFIGURATION_CHANGED: '{field}' differs between run {a.Run.Id} "
                             + $"and run {b.Run.Id}; neither source file was modified.");
            }
            rows.Add(new ConfigurationDifference(field, HistoryCatalog.Cap(factA?.Value), HistoryCatalog.Cap(factB?.Value), status, reason));
        }
        return rows;
    }

    private static Dictionary<string, ConfigFact> FlattenConfiguration(Contract.StudioResultDocument document)
    {
        var config = document.Configuration;
        var facts = new Dictionary<string, ConfigFact>(StringComparer.Ordinal);
        facts["Dataset"] = Describe(config.Dataset);
        facts["Symbols"] = Describe(config.Symbols);
        facts["Resolution"] = Describe(config.Resolution);
        facts["StartDate"] = DateFact(config.StartDate);
        facts["EndDate"] = DateFact(config.EndDate);
        facts["StartingCapital"] = Describe(config.StartingCapital);
        facts["AccountCurrency"] = string.IsNullOrEmpty(config.AccountCurrency)
            ? new ConfigFact(null, Importer.NotRecorded)
            : new ConfigFact(config.AccountCurrency, null);
        facts["MarginFactor"] = config.MarginFactor.Value.HasValue
            ? new ConfigFact(config.MarginFactor.Value.Value.ToString(CultureInfo.InvariantCulture), null)
            : new ConfigFact(null, config.MarginFactor.Reason ?? Importer.NotRecorded);
        return facts;
    }

    private static ConfigFact DateFact(DateTimeOffset? value) => value.HasValue
        ? new ConfigFact(value.Value.ToString("O", CultureInfo.InvariantCulture), null)
        : new ConfigFact(null, Importer.NotRecorded);

    private static ConfigFact Describe<T>(Contract.SourceValue<T> source)
    {
        if (source == null || source.Value == null)
        {
            return new ConfigFact(null, source?.Reason ?? Importer.NotRecorded);
        }
        var value = source.Value switch
        {
            DateTimeOffset moment => moment.ToString("O", CultureInfo.InvariantCulture),
            IReadOnlyList<string> list => string.Join(", ", list),
            decimal number => number.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(source.Value, CultureInfo.InvariantCulture)
        };
        return new ConfigFact(value, null);
    }

    // ---- curve alignment (the single source of coverage truth) ------------------------------

    /// <summary>
    /// The exact join, held as the merged distinct timestamps plus each side's index. Counts and
    /// gap totals cover the whole join; points and gap segments are materialized only per page.
    /// </summary>
    private sealed record Alignment(
        DateTime[] Times, IndexedSeries A, IndexedSeries B, string CurrencyA, string CurrencyB,
        IReadOnlyList<CurveGapSegment> FirstGaps, int TotalGaps,
        int Common, int OnlyA, int OnlyB, int Ambiguous, bool AAvailable, bool BAvailable,
        int ACount, int BCount, bool Comparable);

    private static Alignment AlignCurves(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b,
        DateBound? windowStart, DateBound? windowEnd)
    {
        var sectionA = a.ScoreCard.EquityAndDrawdownCurve;
        var sectionB = b.ScoreCard.EquityAndDrawdownCurve;
        var availableA = sectionA.Availability == "available" && sectionA.Value != null;
        var availableB = sectionB.Availability == "available" && sectionB.Value != null;
        var currencyA = string.IsNullOrEmpty(a.Configuration.AccountCurrency)
            ? null : a.Configuration.AccountCurrency;
        var currencyB = string.IsNullOrEmpty(b.Configuration.AccountCurrency)
            ? null : b.Configuration.AccountCurrency;
        // Index only the requested window so a narrow from/to does not retain both full curves.
        var mapA = Index(sectionA.Value, availableA, windowStart, windowEnd);
        var mapB = Index(sectionB.Value, availableB, windowStart, windowEnd);
        var times = mapA.Keys.Concat(mapB.Keys).Distinct().ToArray();
        Array.Sort(times);

        var common = 0;
        var onlyA = 0;
        var onlyB = 0;
        var gaps = Gaps(times, mapA, mapB, 3, out var totalGaps);
        foreach (var time in times)
        {
            var hasA = mapA.Points.ContainsKey(time);
            var hasB = mapB.Points.ContainsKey(time);
            if (hasA && hasB) common++;
            else if (hasA) onlyA++;
            else onlyB++;
        }
        var ambiguous = mapA.Ambiguous + mapB.Ambiguous;
        var currencyOk = currencyA != null && currencyB != null
                         && string.Equals(currencyA, currencyB, StringComparison.Ordinal);
        var comparable = availableA && availableB && common > 0 && totalGaps == 0 && ambiguous == 0
                         && currencyOk;
        return new Alignment(times, mapA, mapB, currencyA, currencyB, gaps, totalGaps,
            common, onlyA, onlyB, ambiguous, availableA, availableB, mapA.Count, mapB.Count, comparable);
    }

    /// <summary>Runs of consecutive one-sided timestamps; keeps at most <paramref name="keep"/> segments.</summary>
    private static List<CurveGapSegment> Gaps(
        IEnumerable<DateTime> times, IndexedSeries a, IndexedSeries b, int keep, out int total)
    {
        var kept = new List<CurveGapSegment>();
        var count = 0;
        string openSide = null;
        var openStart = default(DateTime);
        var openEnd = default(DateTime);
        var openCount = 0;
        void Close()
        {
            if (openSide == null) return;
            count++;
            if (kept.Count < keep)
            {
                kept.Add(new CurveGapSegment(openSide, openStart, openEnd, openCount));
            }
            openSide = null;
            openCount = 0;
        }
        foreach (var time in times)
        {
            var hasA = a.Points.ContainsKey(time);
            var hasB = b.Points.ContainsKey(time);
            var gap = !hasA ? "missing-in-a" : !hasB ? "missing-in-b" : "none";
            if (gap == "none")
            {
                Close();
            }
            else if (openSide == gap)
            {
                openEnd = time;
                openCount++;
            }
            else
            {
                Close();
                openSide = gap;
                openStart = time;
                openEnd = time;
                openCount = 1;
            }
        }
        Close();
        total = count;
        return kept;
    }

    private sealed class IndexedSeries
    {
        public Dictionary<DateTime, Contract.EquityPoint> Points { get; } = new();
        public int Ambiguous { get; set; }
        public int Count => Points.Count;
        public IEnumerable<DateTime> Keys => Points.Keys;
        public bool TryGetValue(DateTime time, out Contract.EquityPoint point) => Points.TryGetValue(time, out point);
    }

    private static IndexedSeries Index(
        IReadOnlyList<Contract.EquityPoint> points, bool available,
        DateBound? windowStart, DateBound? windowEnd)
    {
        var result = new IndexedSeries();
        if (!available)
        {
            return result;
        }
        var budget = MaxIndexedPoints;
        foreach (var point in points)
        {
            if (windowStart.HasValue)
            {
                var instant = new DateTimeOffset(DateTime.SpecifyKind(point.TimeUtc, DateTimeKind.Utc));
                if (!windowStart.Value.AdmitsAtOrAfter(instant))
                {
                    continue;
                }
            }
            if (windowEnd.HasValue)
            {
                var instant = new DateTimeOffset(DateTime.SpecifyKind(point.TimeUtc, DateTimeKind.Utc));
                if (!windowEnd.Value.AdmitsAtOrBefore(instant))
                {
                    continue;
                }
            }
            if (result.Points.Count >= budget && !result.Points.ContainsKey(point.TimeUtc))
            {
                throw new HistoryQueryException("curves",
                    $"either equity curve exceeds the compare join budget of {budget} points; "
                    + "narrow the from/to window");
            }
            if (!result.Points.TryAdd(point.TimeUtc, point))
            {
                result.Ambiguous++;
            }
        }
        return result;
    }

    private static CompareCoverage BuildCoverage(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b, Alignment alignment)
    {
        var entries = new List<CoverageEntry>();
        AddRunCoverage(entries, a, alignment.A);
        AddRunCoverage(entries, b, alignment.B);

        // Every coverage warning below is derived from the exact (windowed) join, not a second estimate.
        var warnings = new List<string>();
        if (!alignment.AAvailable)
        {
            warnings.Add("CURVE_UNAVAILABLE_IN_A: " + (a.ScoreCard.EquityAndDrawdownCurve.Reason ?? "no artifact"));
        }
        if (!alignment.BAvailable)
        {
            warnings.Add("CURVE_UNAVAILABLE_IN_B: " + (b.ScoreCard.EquityAndDrawdownCurve.Reason ?? "no artifact"));
        }
        if (alignment.AAvailable && alignment.BAvailable
            && (alignment.CurrencyA == null || alignment.CurrencyB == null
                || !string.Equals(alignment.CurrencyA, alignment.CurrencyB, StringComparison.Ordinal)))
        {
            warnings.Add($"CURRENCY_MISMATCH: equity curves use "
                         + $"'{alignment.CurrencyA ?? "unknown"}' and '{alignment.CurrencyB ?? "unknown"}'; "
                         + "no conversion is applied and the series are not comparable.");
        }
        if (alignment.AAvailable && alignment.BAvailable)
        {
            if (alignment.ACount != alignment.BCount)
            {
                warnings.Add($"COVERAGE_MISMATCH: windowed equity curves have {alignment.ACount} and "
                             + $"{alignment.BCount} samples; the difference is visible before comparison.");
            }
            var aFirst = WindowFirst(alignment.A);
            var aLast = WindowLast(alignment.A);
            var bFirst = WindowFirst(alignment.B);
            var bLast = WindowLast(alignment.B);
            if (aFirst != bFirst || aLast != bLast)
            {
                warnings.Add($"TIME_RANGE_MISMATCH: {FormatTime(aFirst)}–{FormatTime(aLast)} versus "
                             + $"{FormatTime(bFirst)}–{FormatTime(bLast)} (windowed join index).");
            }
        }
        if (alignment.Ambiguous > 0)
        {
            warnings.Add($"DUPLICATE_TIMESTAMPS: {alignment.Ambiguous} duplicate time(s) are ambiguous; "
                         + "no value was averaged and alignment is not comparable.");
        }
        if (alignment.Times.Length > 0 && alignment.Common == 0)
        {
            warnings.Add("NO_COMMON_TIMESTAMPS: the two curves cannot be overlaid on a shared time axis.");
        }
        foreach (var gap in alignment.FirstGaps)
        {
            warnings.Add($"MISSING_SAMPLES: {gap.MissingSamples} aligned time(s) from {FormatTime(gap.StartUtc)} "
                         + $"to {FormatTime(gap.EndUtc)} are {gap.Side}; the missing side is null, not zero.");
        }
        if (alignment.TotalGaps > alignment.FirstGaps.Count)
        {
            warnings.Add($"MISSING_SAMPLES: {alignment.TotalGaps - alignment.FirstGaps.Count} further gap(s); "
                         + "page the curve to see them.");
        }
        if (!alignment.AAvailable || !alignment.BAvailable)
        {
            warnings.Add("ONE_SIDED_SERIES: only the available side is shown; nothing was synthesized for the other.");
        }

        var parametersComparable = a.Strategy.Parameters.Count > 0 && b.Strategy.Parameters.Count > 0;
        if (!parametersComparable)
        {
            warnings.Add("PARAMETERS_UNAVAILABLE: at least one run has no recorded parameters; "
                         + "the diff shows the absence and does not invent defaults.");
        }
        var configurationComparable = CountEffectiveConfiguration(a) > 0 && CountEffectiveConfiguration(b) > 0;
        if (!configurationComparable)
        {
            warnings.Add("CONFIGURATION_UNAVAILABLE: recorded configuration is incomplete in at least one run.");
        }
        return new CompareCoverage(
            entries, alignment.Comparable, parametersComparable, configurationComparable,
            alignment.Common, alignment.OnlyA, alignment.OnlyB, alignment.Ambiguous, warnings);
    }

    /// <summary>Coverage rows for one run; equity sample count/first/last come from the windowed index.</summary>
    private static void AddRunCoverage(
        List<CoverageEntry> entries, Contract.StudioResultDocument document, IndexedSeries windowed)
    {
        var curve = document.ScoreCard.EquityAndDrawdownCurve;
        var trades = document.ScoreCard.ClosedTrades;
        var hasParameters = document.Strategy.Parameters.Count > 0;
        var config = CountEffectiveConfiguration(document);
        entries.Add(new CoverageEntry(document.Run.Id, "equityAndDrawdownCurve", curve.Availability,
            curve.Reason, windowed.Count, WindowFirst(windowed), WindowLast(windowed)));
        entries.Add(new CoverageEntry(document.Run.Id, "closedTrades", trades.Availability,
            trades.Reason, trades.Value?.Count ?? 0, null, null));
        entries.Add(new CoverageEntry(document.Run.Id, "leanStatistics", document.LeanStatistics.Availability,
            null, document.LeanStatistics.Values.Count, null, null));
        entries.Add(new CoverageEntry(document.Run.Id, "wlStatistics", document.WLStatistics.Availability,
            null, document.WLStatistics.Values.Count, null, null));
        entries.Add(new CoverageEntry(document.Run.Id, "parameters",
            hasParameters ? "available" : "unavailable",
            hasParameters ? null : Importer.NotRecorded, document.Strategy.Parameters.Count, null, null));
        entries.Add(new CoverageEntry(document.Run.Id, "configuration",
            config == 0 ? "unavailable"
                : config == HistoryFieldNames.ConfigurationFields.Length ? "available" : "partial",
            config == 0 ? Importer.NotRecorded : null, config, null, null));
    }

    private static DateTime? WindowFirst(IndexedSeries series) =>
        series.Count > 0 ? series.Keys.Min() : null;

    private static DateTime? WindowLast(IndexedSeries series) =>
        series.Count > 0 ? series.Keys.Max() : null;

    private static int CountEffectiveConfiguration(Contract.StudioResultDocument document)
    {
        var count = 0;
        if (document.Configuration.Dataset.Value != null) count++;
        if (document.Configuration.Symbols.Value?.Count > 0) count++;
        if (document.Configuration.Resolution.Value != null) count++;
        if (document.Configuration.StartDate.HasValue) count++;
        if (document.Configuration.EndDate.HasValue) count++;
        if (document.Configuration.StartingCapital.Value != null) count++;
        if (!string.IsNullOrEmpty(document.Configuration.AccountCurrency)) count++;
        if (document.Configuration.MarginFactor.Value.HasValue) count++;
        return count;
    }

    private static CurveComparison PageCurves(
        Alignment alignment, int offset, int limit, DateBound? start, DateBound? end, out bool truncated)
    {
        // Binary search for the window; nothing outside the requested page is materialized.
        var first = 0;
        var last = alignment.Times.Length;
        if (start.HasValue)
        {
            first = LowerBound(alignment.Times, start.Value.Instant.UtcDateTime);
        }
        if (end.HasValue)
        {
            var bound = end.Value.Instant.UtcDateTime;
            last = end.Value.Inclusive ? UpperBound(alignment.Times, bound) : LowerBound(alignment.Times, bound);
        }
        var windowCount = Math.Max(0, last - first);
        var pageStart = first + Math.Min(offset, windowCount);
        var pageEnd = Math.Min(last, pageStart + limit);
        var page = new List<CurvePoint>(Math.Max(0, pageEnd - pageStart));
        for (var index = pageStart; index < pageEnd; index++)
        {
            var time = alignment.Times[index];
            var hasA = alignment.A.TryGetValue(time, out var pointA);
            var hasB = alignment.B.TryGetValue(time, out var pointB);
            page.Add(new CurvePoint(time,
                hasA ? new CurveValue(pointA.Equity, pointA.Drawdown, pointA.DrawdownPercent, alignment.CurrencyA) : null,
                hasB ? new CurveValue(pointB.Equity, pointB.Drawdown, pointB.DrawdownPercent, alignment.CurrencyB) : null,
                !hasA ? "missing-in-a" : !hasB ? "missing-in-b" : "none"));
        }
        truncated = windowCount > (pageStart - first) + page.Count;
        var gaps = Gaps(new ArraySegment<DateTime>(alignment.Times, first, windowCount), alignment.A, alignment.B,
            HistoryBounds.MaxGapSegments, out var windowGaps);
        var gapsTruncated = windowGaps > gaps.Count;
        var warnings = new List<string>
        {
            $"ALIGNED: {alignment.Common} shared timestamps; {alignment.OnlyA} one-sided in A, "
            + $"{alignment.OnlyB} one-sided in B, {alignment.Ambiguous} ambiguous; no interpolation."
        };
        if (truncated)
        {
            warnings.Add($"CURVE_TRUNCATED: showing {page.Count} of {windowCount} aligned points; "
                         + "request a window or a later offset. No downsampling was applied.");
        }
        if (gapsTruncated)
        {
            warnings.Add($"GAPS_TRUNCATED: showing {gaps.Count} of {windowGaps} gap segments in this window.");
        }
        if (!alignment.Comparable)
        {
            warnings.Add("CURVES_NOT_ALIGNED: coverage differs, currency differs or is unknown, "
                         + "duplicates exist, or a series is unavailable.");
        }
        return new CurveComparison(alignment.Comparable, windowCount, offset,
            limit, truncated, alignment.Ambiguous, warnings, gaps, page, windowGaps, gapsTruncated);
    }

    private static int LowerBound(DateTime[] times, DateTime value)
    {
        var index = Array.BinarySearch(times, value);
        return index >= 0 ? index : ~index;
    }

    private static int UpperBound(DateTime[] times, DateTime value)
    {
        var index = Array.BinarySearch(times, value);
        return index >= 0 ? index + 1 : ~index;
    }

    // ---- trades -----------------------------------------------------------------------------

    private sealed record TradeKey(string Symbol, string Entry, string Exit, string Direction);

    /// <summary>Which optional fields of one key's trades take part in its detail strings.</summary>
    private readonly record struct DetailMask(
        bool Mae, bool Mfe, bool MaePercent, bool MfePercent, bool EntrySource, bool ExitSource);

    /// <summary>
    /// Every recorded field of a closed trade that is not part of its key, minus the fields the mask
    /// dropped because one side of this key never recorded them. A run saved before those fields
    /// existed then matches a re-run that differs only by having them.
    /// </summary>
    private static string Detail(Contract.ClosedTrade trade, DetailMask mask)
    {
        var parts = new List<string>(14)
        {
            trade.Quantity.ToString(CultureInfo.InvariantCulture),
            trade.EntryPrice.ToString(CultureInfo.InvariantCulture),
            trade.ExitPrice.ToString(CultureInfo.InvariantCulture),
            trade.EntryBasis.ToString(CultureInfo.InvariantCulture),
            trade.Fees.ToString(CultureInfo.InvariantCulture),
            trade.NetProfit.ToString(CultureInfo.InvariantCulture),
            trade.ReturnPercent?.ToString(CultureInfo.InvariantCulture) ?? "none",
            trade.BarsHeld.ToString(CultureInfo.InvariantCulture)
        };
        if (mask.Mae)
        {
            parts.Add(trade.Mae.Value?.ToString(CultureInfo.InvariantCulture) ?? "none");
        }
        if (mask.Mfe)
        {
            parts.Add(trade.Mfe.Value?.ToString(CultureInfo.InvariantCulture) ?? "none");
        }
        if (mask.MaePercent)
        {
            parts.Add(trade.MaePercent.Value?.ToString(CultureInfo.InvariantCulture) ?? "none");
        }
        if (mask.MfePercent)
        {
            parts.Add(trade.MfePercent.Value?.ToString(CultureInfo.InvariantCulture) ?? "none");
        }
        if (mask.EntrySource)
        {
            parts.Add(trade.EntrySource.File);
            parts.Add(trade.EntrySource.Line.ToString(CultureInfo.InvariantCulture));
        }
        if (mask.ExitSource)
        {
            parts.Add(trade.ExitSource.File);
            parts.Add(trade.ExitSource.Line.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join("\u0002", parts);
    }

    /// <summary>
    /// The fields of a key's detail string that take part in the comparison. A field participates
    /// only when every trade under the key, on both sides, actually recorded it: one absent side
    /// drops that field for the key, and the others can still be compared. A source is kept or
    /// dropped whole, because the importer reads its file and line together.
    /// </summary>
    private static DetailMask Mask(
        IReadOnlyList<Contract.ClosedTrade> left, IReadOnlyList<Contract.ClosedTrade> right)
    {
        var mae = true;
        var mfe = true;
        var maePercent = true;
        var mfePercent = true;
        var entrySource = true;
        var exitSource = true;
        foreach (var trade in left.Concat(right))
        {
            mae &= trade.Mae.Reason != Importer.NotRecorded;
            mfe &= trade.Mfe.Reason != Importer.NotRecorded;
            maePercent &= trade.MaePercent.Reason != Importer.NotRecorded;
            mfePercent &= trade.MfePercent.Reason != Importer.NotRecorded;
            entrySource &= trade.EntrySource != null;
            exitSource &= trade.ExitSource != null;
        }
        return new DetailMask(mae, mfe, maePercent, mfePercent, entrySource, exitSource);
    }

    private static TradeComparison CompareTrades(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b, out bool truncated)
    {
        truncated = false;
        var sectionA = a.ScoreCard.ClosedTrades;
        var sectionB = b.ScoreCard.ClosedTrades;
        var rows = new[]
        {
            new TradeCoverage(a.Run.Id, sectionA.Availability, sectionA.Reason, sectionA.Value?.Count),
            new TradeCoverage(b.Run.Id, sectionB.Availability, sectionB.Reason, sectionB.Value?.Count)
        };
        var reasons = new List<string>();
        if (sectionA.Value == null)
        {
            reasons.Add($"closed trades unavailable in run {a.Run.Id}: {sectionA.Reason ?? "no artifact"}");
        }
        if (sectionB.Value == null)
        {
            reasons.Add($"closed trades unavailable in run {b.Run.Id}: {sectionB.Reason ?? "no artifact"}");
        }
        if (reasons.Count > 0)
        {
            return new TradeComparison(rows, null, null, null, null, null, false, false, null, reasons);
        }

        var left = Bucket(sectionA.Value, out var truncA);
        var right = Bucket(sectionB.Value, out var truncB);
        truncated = truncA || truncB;
        var common = 0;
        var onlyA = 0;
        var onlyB = 0;
        var differingKeys = 0;
        var differingDetails = 0;
        var ambiguous = 0;
        foreach (var key in left.Keys.Concat(right.Keys).Distinct())
        {
            left.TryGetValue(key, out var aBucket);
            right.TryGetValue(key, out var bBucket);
            var aCount = aBucket?.Count ?? 0;
            var bCount = bBucket?.Count ?? 0;
            var overlap = Math.Min(aCount, bCount);
            common += overlap;
            onlyA += aCount - overlap;
            onlyB += bCount - overlap;
            if (aCount > 1 || bCount > 1)
            {
                ambiguous++;
            }
            if (overlap == 0)
            {
                continue;
            }
            // Multiset difference of recorded details: the number of trades under this key whose
            // details have no equal counterpart on the other side. No pairing is chosen. A field
            // either side never recorded stays out of that string.
            var mask = Mask(aBucket.Trades, bBucket.Trades);
            var detailsA = DetailCounts(aBucket.Trades, mask);
            var detailsB = DetailCounts(bBucket.Trades, mask);
            var unmatched = 0;
            foreach (var detail in detailsA.Keys.Concat(detailsB.Keys).Distinct(StringComparer.Ordinal))
            {
                detailsA.TryGetValue(detail, out var inA);
                detailsB.TryGetValue(detail, out var inB);
                unmatched += Math.Abs(inA - inB);
            }
            if (unmatched > 0)
            {
                differingKeys++;
                differingDetails += unmatched;
            }
        }
        if (truncated)
        {
            reasons.Add($"more than {HistoryBounds.MaxTradeKeys} trades; only the first {HistoryBounds.MaxTradeKeys} of each run were compared");
        }
        if (ambiguous > 0)
        {
            reasons.Add($"{ambiguous} trade key(s) hold several trades; their details are compared as multisets and no unique pairing was inferred");
        }
        return new TradeComparison(rows, common, onlyA, onlyB, differingKeys, ambiguous,
            truncated, !truncated && ambiguous == 0, differingDetails, reasons);
    }

    private sealed class TradeBucket
    {
        public int Count;
        public List<Contract.ClosedTrade> Trades { get; } = new();
    }

    private static Dictionary<string, int> DetailCounts(
        List<Contract.ClosedTrade> trades, DetailMask mask)
    {
        var details = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var trade in trades)
        {
            var detail = Detail(trade, mask);
            details[detail] = details.TryGetValue(detail, out var seen) ? seen + 1 : 1;
        }
        return details;
    }

    private static Dictionary<TradeKey, TradeBucket> Bucket(
        IReadOnlyList<Contract.ClosedTrade> trades, out bool truncated)
    {
        var result = new Dictionary<TradeKey, TradeBucket>();
        truncated = trades.Count > HistoryBounds.MaxTradeKeys;
        foreach (var trade in trades.Take(HistoryBounds.MaxTradeKeys))
        {
            var key = new TradeKey(
                trade.Symbol,
                trade.EntryTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                trade.ExitTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                trade.Direction.Value ?? string.Empty);
            if (!result.TryGetValue(key, out var bucket))
            {
                bucket = new TradeBucket();
                result[key] = bucket;
            }
            bucket.Count++;
            bucket.Trades.Add(trade);
        }
        return result;
    }

    private static string FormatTime(DateTime? time) =>
        time?.ToString("O", CultureInfo.InvariantCulture) ?? "none";
}
