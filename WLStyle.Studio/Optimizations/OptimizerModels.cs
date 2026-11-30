namespace QuantConnect.WLStyle.Studio.OptimizerImport;

/// <summary>One row of GET /api/optimizations. Availability is never inferred from an empty table.</summary>
public sealed record OptimizerListEntry(
    string Id,
    string Label,
    string Availability,
    string ObjectiveName,
    string ObjectiveUnit,
    int? CandidateCount,
    int WindowCount,
    string Reason);

/// <summary>Normalized read-only view of one optimizer output folder.</summary>
public sealed record OptimizerDocument(
    string Id,
    string Availability,
    string ContractStatus,
    string ObjectiveName,
    string ObjectiveUnit,
    string NativeSelectionWarning,
    IReadOnlyList<string> ParameterNames,
    IReadOnlyList<string> NumericAxes,
    IReadOnlyList<OptimizerAttempt> Attempts,
    IReadOnlyList<WalkForwardWindow> WalkForwardWindows)
{
    public string GridReason { get; init; }
    public string WalkForwardReason { get; init; }
}

/// <summary>
/// A producer row. Rank and all parameter/metric values stay exactly as written; DisplayOrder
/// is a separate presentation key that keeps failed, infeasible and out-of-sample rows out of
/// the first positions without altering the producer's rank.
/// </summary>
public sealed record OptimizerAttempt(
    int Rank,
    string Status,
    string ParametersText,
    IReadOnlyDictionary<string, string> Parameters,
    decimal? ObjectiveValue,
    IReadOnlyDictionary<string, string> Metrics,
    bool IsFailed,
    bool IsInfeasible,
    bool IsOutOfSample,
    bool IsNonRanking,
    string NonRankingReason,
    long DisplayOrder,
    int? WindowIndex = null,
    string RunId = null)
{
    public string ObjectiveSortValue => ObjectiveValue?.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public bool IsFlagged => IsFailed || IsInfeasible || IsOutOfSample || IsNonRanking;
}

/// <summary>Metadata only: GET /{id} never carries the attempt list.</summary>
public sealed record OptimizerMetadata(
    string Id,
    string Availability,
    string ContractStatus,
    string ObjectiveName,
    string ObjectiveUnit,
    string NativeSelectionWarning,
    IReadOnlyList<string> ParameterNames,
    IReadOnlyList<string> NumericAxes,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> AxisValues,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> AxisSortValues,
    int CandidateCount,
    IReadOnlyList<WalkForwardWindow> WalkForwardWindows)
{
    public string GridReason { get; init; }
    public string WalkForwardReason { get; init; }
    public bool? Maximize { get; init; }
}

/// <summary>One bounded page from GET /{id}/table.</summary>
public sealed record OptimizerPage(
    IReadOnlyList<OptimizerAttempt> Rows,
    int Total,
    int Offset,
    int Limit);

/// <summary>A walk-forward window; both the exclusive end and the Lean end are retained.</summary>
public sealed record WalkForwardWindow(
    int Index,
    DateOnly InSampleStart,
    DateOnly InSampleEndExclusive,
    DateOnly InSampleLeanEnd,
    DateOnly OutOfSampleStart,
    DateOnly OutOfSampleEndExclusive,
    DateOnly OutOfSampleLeanEnd,
    IReadOnlyDictionary<string, string> SelectedParameters,
    decimal? InSampleAnnualReturn,
    decimal? OutOfSampleAnnualReturn,
    decimal? EfficiencyRatio)
{
    public string NativeSelectionWarning { get; init; }
}
