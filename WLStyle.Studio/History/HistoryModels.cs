namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Read-only view of an imported result run. No value here is written back to the results root;
/// unavailable source facts stay null with their reason instead of becoming a default value.
/// </summary>
public sealed record HistoryRunSummary(
    string Id,
    string? Strategy,
    string Status,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    DateTimeOffset? IntervalStartUtc,
    DateTimeOffset? IntervalEndUtc,
    IReadOnlyDictionary<string, string> Parameters,
    string? ResultHash,
    string? SourceHash,
    string? SourceHashReason,
    string ScoreCardAvailability,
    string? AvailabilityReason);

/// <summary>One alignment row of two imported metric sections.</summary>
public sealed record MetricComparison(
    string Key,
    string Source,
    string? AValue,
    string? AUnit,
    decimal? ANumber,
    string? BValue,
    string? BUnit,
    decimal? BNumber,
    decimal? Delta,
    bool Comparable,
    IReadOnlyList<string> Warnings);

/// <summary>A raw parameter value; strings stay verbatim as required by the importer.</summary>
public sealed record ParameterDifference(string Key, string? A, string? B, string Status);

/// <summary>Effective configuration values that the importer can actually attribute to a run.</summary>
public sealed record ConfigurationDifference(
    string Field, string? A, string? B, string Status, string? Reason);

/// <summary>Availability of one section of one run, shown before any curve is drawn.</summary>
public sealed record CoverageEntry(
    string RunId,
    string Section,
    string Availability,
    string? Reason,
    int SampleCount,
    DateTime? FirstUtc,
    DateTime? LastUtc);

/// <summary>
/// Coverage is intentionally first in the comparison payload: coverage differences are visible
/// before the aligned curve data, and no curve point is fabricated to hide them.
/// </summary>
public sealed record CompareCoverage(
    IReadOnlyList<CoverageEntry> Runs,
    bool CurvesComparable,
    bool ParametersComparable,
    bool ConfigurationComparable,
    IReadOnlyList<string> Warnings);

public sealed record CurveValue(decimal Equity, decimal Drawdown, decimal? DrawdownPercent);

/// <summary>Gap is "none", "missing-in-a" or "missing-in-b"; a missing side is always null.</summary>
public sealed record CurvePoint(DateTime TimeUtc, CurveValue? A, CurveValue? B, string Gap);

public sealed record CurveGapSegment(string Side, DateTime StartUtc, DateTime EndUtc, int MissingSamples);

public sealed record CurveComparison(
    bool Comparable,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CurveGapSegment> Gaps,
    IReadOnlyList<CurvePoint> Points);

public sealed record TradeCoverage(string RunId, string Availability, string? Reason, int Count);

public sealed record TradeComparison(
    IReadOnlyList<TradeCoverage> Runs,
    int CommonKeys,
    int OnlyInA,
    int OnlyInB,
    bool Comparable);

public sealed record HistoryCompareResponse(
    string A,
    string B,
    CompareCoverage Coverage,
    IReadOnlyList<MetricComparison> Metrics,
    IReadOnlyList<ParameterDifference> Parameters,
    IReadOnlyList<ConfigurationDifference> Configuration,
    CurveComparison Curves,
    TradeComparison Trades,
    IReadOnlyList<string> Warnings);

public sealed record DeleteTokenResponse(
    string Id, string Token, DateTimeOffset ExpiresUtc, string Warning);

public sealed record DeleteResult(string Id, bool Deleted);

/// <summary>Names of the configuration fields surfaced in a comparison diff.</summary>
public static class HistoryFieldNames
{
    public static readonly string[] ConfigurationFields =
    {
        "Dataset", "Symbols", "Resolution", "StartDate", "EndDate",
        "StartingCapital", "AccountCurrency", "MarginFactor"
    };
}
