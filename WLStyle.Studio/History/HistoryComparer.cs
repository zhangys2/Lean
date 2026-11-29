using System.Globalization;
using Contract = WLStyle.Studio.Contracts;
using Importer = QuantConnect.WLStyle.Studio.ResultImport.ResultImporter;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Compares two imported documents without changing either one. Units are kept verbatim; a
/// mismatch produces a warning and no numeric delta. Curve points are joined only at timestamps
/// that actually exist in a source; gaps are reported, never interpolated or zero-filled.
/// </summary>
public sealed class HistoryComparer
{
    public HistoryCompareResponse Compare(Contract.StudioResultDocument a, Contract.StudioResultDocument b)
    {
        var warnings = new List<string>();

        var metrics = CompareMetrics(a, b, warnings);
        var parameters = CompareParameters(a, b, warnings);
        var configuration = CompareConfiguration(a, b, warnings);
        var coverage = BuildCoverage(a, b, warnings);
        var curves = CompareCurves(a, b, coverage, warnings);
        var trades = CompareTrades(a, b);

        var all = new List<string>(coverage.Warnings);
        all.AddRange(warnings);
        return new HistoryCompareResponse(
            a.Run.Id, b.Run.Id, coverage, metrics, parameters, configuration,
            curves, trades, all);
    }

    private static CompareCoverage BuildCoverage(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b, List<string> warnings)
    {
        var entries = new List<CoverageEntry>();
        foreach (var document in new[] { a, b })
        {
            var curve = document.ScoreCard.EquityAndDrawdownCurve;
            var curvePoints = curve.Value ?? Array.Empty<Contract.EquityPoint>();
            entries.Add(new CoverageEntry(
                document.Run.Id, "equityAndDrawdownCurve", curve.Availability, curve.Reason,
                curvePoints.Count,
                curvePoints.Count == 0 ? null : curvePoints.Min(point => point.TimeUtc),
                curvePoints.Count == 0 ? null : curvePoints.Max(point => point.TimeUtc)));

            var trades = document.ScoreCard.ClosedTrades;
            entries.Add(new CoverageEntry(
                document.Run.Id, "closedTrades", trades.Availability, trades.Reason,
                trades.Value?.Count ?? 0, null, null));

            entries.Add(new CoverageEntry(
                document.Run.Id, "leanStatistics", document.LeanStatistics.Availability, null,
                document.LeanStatistics.Values.Count, null, null));
            entries.Add(new CoverageEntry(
                document.Run.Id, "wlStatistics", document.WLStatistics.Availability, null,
                document.WLStatistics.Values.Count, null, null));

            var hasParameters = document.Strategy.Parameters.Count > 0;
            entries.Add(new CoverageEntry(
                document.Run.Id, "parameters", hasParameters ? "available" : "unavailable",
                hasParameters ? null : Importer.NotRecorded,
                document.Strategy.Parameters.Count, null, null));

            var config = CountEffectiveConfiguration(document);
            entries.Add(new CoverageEntry(
                document.Run.Id, "configuration", config == 0 ? "unavailable" : "partial",
                config == 0 ? Importer.NotRecorded : null, config, null, null));
        }

        var parametersComparable = a.Strategy.Parameters.Count > 0 && b.Strategy.Parameters.Count > 0;
        if (!parametersComparable)
        {
            warnings.Add("PARAMETERS_UNAVAILABLE: at least one run has no recorded parameters; "
                         + "the diff shows the absence and does not invent defaults.");
        }
        var configurationComparable = CountEffectiveConfiguration(a) > 0
                                      && CountEffectiveConfiguration(b) > 0;
        if (!configurationComparable)
        {
            warnings.Add("CONFIGURATION_UNAVAILABLE: recorded configuration is incomplete in at "
                         + "least one run; unavailable fields keep their source reason.");
        }

        var coverageWarnings = new List<string>();
        var aCurve = entries.First(entry => entry.RunId == a.Run.Id && entry.Section == "equityAndDrawdownCurve");
        var bCurve = entries.First(entry => entry.RunId == b.Run.Id && entry.Section == "equityAndDrawdownCurve");
        if (aCurve.Availability != "available")
        {
            coverageWarnings.Add($"CURVE_UNAVAILABLE_IN_A: {aCurve.Reason ?? "no equity curve artifact"}");
        }
        if (bCurve.Availability != "available")
        {
            coverageWarnings.Add($"CURVE_UNAVAILABLE_IN_B: {bCurve.Reason ?? "no equity curve artifact"}");
        }
        if (aCurve.Availability == "available" && bCurve.Availability == "available")
        {
            if (aCurve.SampleCount != bCurve.SampleCount)
            {
                coverageWarnings.Add($"COVERAGE_MISMATCH: equity curves have {aCurve.SampleCount} and "
                                     + $"{bCurve.SampleCount} samples; the difference is visible before comparison.");
            }
            if (aCurve.FirstUtc != bCurve.FirstUtc || aCurve.LastUtc != bCurve.LastUtc)
            {
                coverageWarnings.Add($"TIME_RANGE_MISMATCH: {FormatTime(aCurve.FirstUtc)}–{FormatTime(aCurve.LastUtc)} "
                                     + $"versus {FormatTime(bCurve.FirstUtc)}–{FormatTime(bCurve.LastUtc)}.");
            }
        }

        var preliminaryCurves = aCurve.Availability == "available"
                                && bCurve.Availability == "available"
                                && aCurve.SampleCount > 0 && bCurve.SampleCount > 0;
        return new CompareCoverage(
            entries, preliminaryCurves, parametersComparable, configurationComparable, coverageWarnings);
    }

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

    private static IReadOnlyList<MetricComparison> CompareMetrics(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b, List<string> warnings)
    {
        var left = FlattenMetrics(a);
        var right = FlattenMetrics(b);
        var rows = new List<MetricComparison>();
        foreach (var key in left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal)
                     .OrderBy(key => key, StringComparer.Ordinal))
        {
            var hasA = left.TryGetValue(key, out var factA);
            var hasB = right.TryGetValue(key, out var factB);
            var rowWarnings = new List<string>();
            decimal? delta = null;
            var comparable = false;

            if (!hasA)
            {
                rowWarnings.Add($"MISSING_IN_A: metric '{key}' has no source value in run {a.Run.Id}.");
            }
            else if (!hasB)
            {
                rowWarnings.Add($"MISSING_IN_B: metric '{key}' has no source value in run {b.Run.Id}.");
            }
            else
            {
                var unitA = NormalizeUnit(factA.Unit);
                var unitB = NormalizeUnit(factB.Unit);
                if (!string.Equals(unitA, unitB, StringComparison.Ordinal))
                {
                    rowWarnings.Add($"UNIT_MISMATCH: metric '{key}' is {unitA} in run {a.Run.Id} and "
                                    + $"{unitB} in run {b.Run.Id}; values were not converted or compared.");
                }
                else if (factA.Number.HasValue && factB.Number.HasValue)
                {
                    delta = factB.Number.Value - factA.Number.Value;
                    comparable = true;
                }
                else if (string.Equals(factA.Raw, factB.Raw, StringComparison.Ordinal))
                {
                    comparable = true;
                }
                else
                {
                    rowWarnings.Add($"VALUE_NOT_NUMERIC: metric '{key}' has no comparable numeric value; "
                                    + "raw values are shown without a delta.");
                }
            }

            warnings.AddRange(rowWarnings);
            rows.Add(new MetricComparison(
                key,
                hasA ? factA.Source : hasB ? factB.Source : "unknown",
                hasA ? factA.Raw : null,
                hasA ? factA.Unit : null,
                hasA ? factA.Number : null,
                hasB ? factB.Raw : null,
                hasB ? factB.Unit : null,
                hasB ? factB.Number : null,
                delta, comparable, rowWarnings));
        }
        return rows;
    }

    private sealed record MetricFact(string Raw, decimal? Number, string Unit, string Source);

    private static Dictionary<string, MetricFact> FlattenMetrics(Contract.StudioResultDocument document)
    {
        var facts = new Dictionary<string, MetricFact>(StringComparer.Ordinal);
        foreach (var pair in document.LeanStatistics.Values)
        {
            facts["lean:" + pair.Key] = new MetricFact(
                pair.Value.RawValue, pair.Value.ParsedValue, pair.Value.Unit, "lean");
        }
        foreach (var pair in document.WLStatistics.Values)
        {
            facts["wl:" + pair.Key] = new MetricFact(
                pair.Value, ParseNumber(pair.Value), InferUnit(pair.Value), "wl");
        }
        foreach (var pair in document.AdditionalStatistics)
        {
            facts["additional:" + pair.Key] = new MetricFact(
                pair.Value, ParseNumber(pair.Value), InferUnit(pair.Value), "additional");
        }
        return facts;
    }

    /// <summary>
    /// Units are derived only from the source text's own markers. A bare number keeps an
    /// unspecified unit; it is never promoted to percent or currency because a sibling run uses
    /// that unit. This is what makes a percent-versus-bare-number mismatch detectable.
    /// </summary>
    private static string InferUnit(string raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.EndsWith('%'))
        {
            return "percent";
        }
        var unsigned = text.StartsWith('-') || text.StartsWith('+') ? text[1..] : text;
        return unsigned.StartsWith('$') ? "currency" : null;
    }

    private static decimal? ParseNumber(string raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.EndsWith('%'))
        {
            text = text[..^1].Trim();
        }
        var unsigned = text.StartsWith('-') || text.StartsWith('+') ? text[1..] : text;
        if (unsigned.StartsWith('$'))
        {
            text = text[..1] + unsigned[1..].Replace(",", string.Empty, StringComparison.Ordinal);
        }
        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                   CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string NormalizeUnit(string unit) => string.IsNullOrEmpty(unit) ? "unspecified" : unit;

    private static IReadOnlyList<ParameterDifference> CompareParameters(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b, List<string> warnings)
    {
        var rows = new List<ParameterDifference>();
        foreach (var key in a.Strategy.Parameters.Keys.Concat(b.Strategy.Parameters.Keys)
                     .Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal))
        {
            var hasA = a.Strategy.Parameters.TryGetValue(key, out var valueA);
            var hasB = b.Strategy.Parameters.TryGetValue(key, out var valueB);
            var status = !hasA ? "only-in-b" : !hasB ? "only-in-a"
                : string.Equals(valueA, valueB, StringComparison.Ordinal) ? "same" : "changed";
            if (status == "changed")
            {
                warnings.Add($"PARAMETER_CHANGED: '{key}' is '{valueA}' in run {a.Run.Id} and "
                             + $"'{valueB}' in run {b.Run.Id} (values are raw text).");
            }
            rows.Add(new ParameterDifference(key, hasA ? valueA : null, hasB ? valueB : null, status));
        }
        return rows;
    }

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
                reason = factB?.Reason ?? Importer.NotRecorded;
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
            rows.Add(new ConfigurationDifference(
                field, factA?.Value, factB?.Value, status, reason));
        }
        return rows;
    }

    private sealed record ConfigFact(string Value, string Reason);

    private static Dictionary<string, ConfigFact> FlattenConfiguration(Contract.StudioResultDocument document)
    {
        var config = document.Configuration;
        var facts = new Dictionary<string, ConfigFact>(StringComparer.Ordinal);
        facts["Dataset"] = Describe(config.Dataset);
        facts["Symbols"] = Describe(config.Symbols);
        facts["Resolution"] = Describe(config.Resolution);
        facts["StartDate"] = config.StartDate.HasValue
            ? new ConfigFact(config.StartDate.Value.ToString("O", CultureInfo.InvariantCulture), null)
            : new ConfigFact(null, Importer.NotRecorded);
        facts["EndDate"] = config.EndDate.HasValue
            ? new ConfigFact(config.EndDate.Value.ToString("O", CultureInfo.InvariantCulture), null)
            : new ConfigFact(null, Importer.NotRecorded);
        facts["StartingCapital"] = Describe(config.StartingCapital);
        facts["AccountCurrency"] = string.IsNullOrEmpty(config.AccountCurrency)
            ? new ConfigFact(null, Importer.NotRecorded)
            : new ConfigFact(config.AccountCurrency, null);
        facts["MarginFactor"] = config.MarginFactor.Value.HasValue
            ? new ConfigFact(config.MarginFactor.Value.Value.ToString(CultureInfo.InvariantCulture), null)
            : new ConfigFact(null, config.MarginFactor.Reason ?? Importer.NotRecorded);
        return facts;
    }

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

    private static CurveComparison CompareCurves(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b,
        CompareCoverage coverage, List<string> warnings)
    {
        var sectionA = a.ScoreCard.EquityAndDrawdownCurve;
        var sectionB = b.ScoreCard.EquityAndDrawdownCurve;
        var warningsOut = new List<string>();
        if (sectionA.Availability != "available" || sectionB.Availability != "available")
        {
            warningsOut.Add("CURVES_NOT_ALIGNED: one or both curves are unavailable; no series was synthesized.");
            return new CurveComparison(false, warningsOut, Array.Empty<CurveGapSegment>(),
                Array.Empty<CurvePoint>());
        }

        var mapA = Index(sectionA.Value, a.Run.Id, warningsOut);
        var mapB = Index(sectionB.Value, b.Run.Id, warningsOut);
        var points = new List<CurvePoint>();
        var gaps = new List<CurveGapSegment>();
        string openSide = null;
        var openStart = default(DateTime);
        var openEnd = default(DateTime);
        var openCount = 0;

        void CloseGap()
        {
            if (openSide != null)
            {
                gaps.Add(new CurveGapSegment(openSide, openStart, openEnd, openCount));
                openSide = null;
                openCount = 0;
            }
        }

        foreach (var time in mapA.Keys.Concat(mapB.Keys).Distinct().OrderBy(value => value))
        {
            var hasA = mapA.TryGetValue(time, out var pointA);
            var hasB = mapB.TryGetValue(time, out var pointB);
            var gap = !hasA ? "missing-in-a" : !hasB ? "missing-in-b" : "none";
            if (gap == "none")
            {
                CloseGap();
            }
            else if (openSide == gap)
            {
                openEnd = time;
                openCount++;
            }
            else
            {
                CloseGap();
                openSide = gap;
                openStart = time;
                openEnd = time;
                openCount = 1;
            }

            points.Add(new CurvePoint(
                time,
                hasA ? new CurveValue(pointA.Equity, pointA.Drawdown, pointA.DrawdownPercent) : null,
                hasB ? new CurveValue(pointB.Equity, pointB.Drawdown, pointB.DrawdownPercent) : null,
                gap));
        }
        CloseGap();

        var common = points.Count(point => point.Gap == "none");
        foreach (var gap in gaps)
        {
            warningsOut.Add($"MISSING_SAMPLES: {gap.MissingSamples} aligned time(s) from "
                            + $"{FormatTime(gap.StartUtc)} to {FormatTime(gap.EndUtc)} are "
                            + $"{gap.Side}; the missing side is null, not zero or interpolated.");
        }
        if (common == 0)
        {
            warningsOut.Add("NO_COMMON_TIMESTAMPS: the two curves cannot be overlaid on a shared time axis.");
        }

        var comparable = mapA.Count > 0 && mapB.Count > 0 && common > 0 && gaps.Count == 0;
        if (comparable)
        {
            warningsOut.Add($"ALIGNED: {common} shared timestamps compared without interpolation.");
        }
        warnings.AddRange(warningsOut);
        return new CurveComparison(comparable, warningsOut, gaps, points);
    }

    private static Dictionary<DateTime, Contract.EquityPoint> Index(
        IReadOnlyList<Contract.EquityPoint> points, string id, List<string> warnings)
    {
        var map = new Dictionary<DateTime, Contract.EquityPoint>();
        foreach (var point in points)
        {
            if (!map.TryAdd(point.TimeUtc, point))
            {
                warnings.Add($"DUPLICATE_TIMESTAMPS: run {id} has more than one curve point at "
                             + $"{FormatTime(point.TimeUtc)}; only the first is used and none is averaged.");
            }
        }
        return map;
    }

    private static TradeComparison CompareTrades(
        Contract.StudioResultDocument a, Contract.StudioResultDocument b)
    {
        var sectionA = a.ScoreCard.ClosedTrades;
        var sectionB = b.ScoreCard.ClosedTrades;
        var rows = new[]
        {
            new TradeCoverage(a.Run.Id, sectionA.Availability, sectionA.Reason, sectionA.Value?.Count ?? 0),
            new TradeCoverage(b.Run.Id, sectionB.Availability, sectionB.Reason, sectionB.Value?.Count ?? 0)
        };
        if (sectionA.Value == null || sectionB.Value == null)
        {
            return new TradeComparison(rows, 0, 0, 0, false);
        }
        var left = sectionA.Value.Select(Key).ToHashSet(StringComparer.Ordinal);
        var right = sectionB.Value.Select(Key).ToHashSet(StringComparer.Ordinal);
        return new TradeComparison(
            rows, left.Intersect(right, StringComparer.Ordinal).Count(),
            left.Except(right, StringComparer.Ordinal).Count(),
            right.Except(left, StringComparer.Ordinal).Count(), true);
    }

    private static string Key(Contract.ClosedTrade trade) => string.Join(
        "\u0001", trade.Symbol, trade.EntryTimeUtc.ToString("O", CultureInfo.InvariantCulture),
        trade.ExitTimeUtc.ToString("O", CultureInfo.InvariantCulture));

    private static string FormatTime(DateTime? time) =>
        time?.ToString("O", CultureInfo.InvariantCulture) ?? "none";

    private static string FormatTime(DateTime time) =>
        time.ToString("O", CultureInfo.InvariantCulture);
}
