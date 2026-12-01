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
    string? AvailabilityReason,
    bool Deletable = false,
    string? DeleteUnavailableReason = null,
    bool ParametersTruncated = false);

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
    string? DeltaUnit,
    bool Comparable,
    string? Reason,
    IReadOnlyList<string> Warnings,
    string? ACurrency = null,
    string? BCurrency = null);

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
    int CurveCommonCount,
    int CurveOnlyInA,
    int CurveOnlyInB,
    int CurveAmbiguousTimes,
    IReadOnlyList<string> Warnings);

public sealed record CurveValue(
    decimal Equity, decimal Drawdown, decimal? DrawdownPercent, string? Currency);

/// <summary>Gap is "none", "missing-in-a", "missing-in-b" or "other-unavailable"; a missing
/// side is always null and never zero-filled.</summary>
public sealed record CurvePoint(DateTime TimeUtc, CurveValue? A, CurveValue? B, string Gap);

public sealed record CurveGapSegment(string Side, DateTime StartUtc, DateTime EndUtc, int MissingSamples);

/// <summary>
/// One page of the exact join. <see cref="TotalPoints"/> and <see cref="TotalGaps"/> describe the
/// whole requested window; <see cref="Points"/> and <see cref="Gaps"/> are capped and each cap is
/// marked (<see cref="Truncated"/>, <see cref="GapsTruncated"/>).
/// </summary>
public sealed record CurveComparison(
    bool Comparable,
    int TotalPoints,
    int Offset,
    int Limit,
    bool Truncated,
    int AmbiguousTimes,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CurveGapSegment> Gaps,
    IReadOnlyList<CurvePoint> Points,
    int TotalGaps = 0,
    bool GapsTruncated = false);

public sealed record TradeCoverage(string RunId, string Availability, string? Reason, int? Count);

/// <summary>
/// Trades are bucketed by (symbol, entry, exit, direction). Within a key, the recorded details
/// (quantity, entry/exit price, entry basis, fees, net profit, return, bars held) are compared as
/// multisets; no unique pairing is invented for a key with several trades. Null counts mean
/// unknown, never zero. <see cref="UnavailableReasons"/> lists every reason a comparison is
/// incomplete (missing artifact, key budget, ambiguous keys).
/// </summary>
public sealed record TradeComparison(
    IReadOnlyList<TradeCoverage> Runs,
    int? CommonTrades,
    int? OnlyTradesInA,
    int? OnlyTradesInB,
    int? DifferingKeys,
    int? AmbiguousMatches,
    bool Truncated,
    bool Comparable,
    int? DifferingDetails = null,
    IReadOnlyList<string>? UnavailableReasons = null);

public sealed record HistoryCompareResponse(
    string A,
    string B,
    CompareCoverage Coverage,
    IReadOnlyList<MetricComparison> Metrics,
    bool MetricsTruncated,
    IReadOnlyList<ParameterDifference> Parameters,
    IReadOnlyList<ConfigurationDifference> Configuration,
    CurveComparison Curves,
    TradeComparison Trades,
    IReadOnlyList<string> Warnings,
    bool WarningsTruncated,
    bool ParametersTruncated = false);

public sealed record DeleteTokenResponse(
    string Id, string Token, DateTimeOffset ExpiresUtc, string Warning);

/// <summary>The run left the results root by one rename; <see cref="TrashEntry"/> is root-relative.</summary>
public sealed record DeleteResult(string Id, bool Deleted, string TrashEntry);

public static class HistoryFieldNames
{
    public static readonly string[] ConfigurationFields =
    {
        "Dataset", "Symbols", "Resolution", "StartDate", "EndDate",
        "StartingCapital", "AccountCurrency", "MarginFactor"
    };
}
