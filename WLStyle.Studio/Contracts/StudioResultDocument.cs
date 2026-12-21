namespace WLStyle.Studio.Contracts;

public sealed record StudioResultDocument(
    int SchemaVersion,
    RunIdentity Run,
    StrategyIdentity Strategy,
    BacktestConfiguration Configuration,
    IReadOnlyList<ArtifactReference> Artifacts,
    MetricSection LeanStatistics,
    RawMetricSection WLStatistics,
    IReadOnlyDictionary<string, string> AdditionalStatistics,
    ScoreCardSection ScoreCard,
    ReturnSeriesSection MonthlyReturns,
    ReturnSeriesSection AnnualReturns,
    OptimizerSection Optimizer,
    ChartSection PriceChart);

public sealed record RunIdentity(
    string Id,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    string Status);

public sealed record StrategyIdentity(
    string? Name,
    SourceValue<string> TypeName,
    SourceValue<string> SourceRevision,
    IReadOnlyDictionary<string, string> Parameters);

public sealed record BacktestConfiguration(
    SourceValue<string> Dataset,
    SourceValue<IReadOnlyList<string>> Symbols,
    SourceValue<string> Resolution,
    DateTimeOffset? StartDate,
    DateTimeOffset? EndDate,
    SourceValue<string> StartingCapital,
    string AccountCurrency,
    SourceValue<decimal?> MarginFactor);

public sealed record SourceValue<T>(T? Value, string? Reason);

public sealed record ArtifactReference(
    string Kind,
    string Path,
    string PathKind,
    string Availability,
    string? Reason,
    string? MediaType);

public sealed record MetricSection(
    string Availability,
    IReadOnlyDictionary<string, LeanMetricValue> Values);

public sealed record RawMetricSection(
    string Availability,
    IReadOnlyDictionary<string, string> Values);

public sealed record LeanMetricValue(
    string RawValue,
    decimal? ParsedValue,
    string? Unit);

public sealed record ScoreCardSection(
    string Availability,
    string? Reason,
    decimal? StartingEquity,
    decimal? EndingEquity,
    decimal? NetProfit,
    decimal? NetProfitPercent,
    decimal? AprPercent,
    decimal? MaximumDrawdown,
    decimal? MaximumDrawdownPercent,
    decimal? MaximumDrawdownMagnitude,
    decimal? RecoveryFactor,
    decimal? ProfitFactor,
    decimal? GrossProfit,
    decimal? GrossLoss,
    decimal? SharpeRatio,
    decimal? SortinoRatio,
    decimal? WinRatePercent,
    decimal? AverageProfitPercent,
    decimal? AverageBarsHeld,
    decimal? ExposurePercent,
    int? TradeCount,
    int? WinningTradeCount,
    int? LosingTradeCount,
    int? BreakEvenTradeCount,
    int? NsfCount,
    ArtifactSection<IReadOnlyList<EquityPoint>> EquityAndDrawdownCurve,
    ArtifactSection<IReadOnlyList<ClosedTrade>> ClosedTrades,
    ArtifactSection<IReadOnlyList<NsfPosition>> NsfPositions);

public sealed record ArtifactSection<T>(
    string Availability,
    string? Reason,
    T? Value);

public sealed record EquityPoint(
    DateTime TimeUtc,
    decimal Equity,
    decimal Drawdown,
    decimal? DrawdownPercent);

public sealed record ClosedTrade(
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
    decimal? ReturnPercent,
    SourceValue<string> Direction,
    SourceValue<decimal?> Mae,
    SourceValue<decimal?> Mfe,
    SourceValue<decimal?> MaePercent,
    SourceValue<decimal?> MfePercent)
{
    /// <summary>
    /// Strategy source location of the first entry order, when the run recorded one. Not part of the
    /// positional shape, so destructuring a trade row keeps the fields it had before sources existed.
    /// </summary>
    public OrderSource EntrySource { get; init; }

    /// <summary>Strategy source location of the last closing order, when the run recorded one.</summary>
    public OrderSource ExitSource { get; init; }
}

public sealed record OrderSource(string File, int Line);

public sealed record NsfPosition(
    string Symbol,
    DateTime SignalTimeUtc,
    string Reason,
    decimal Quantity);

public sealed record ReturnSeriesSection(
    string Availability,
    string Unit,
    IReadOnlyList<ReturnPoint> Values)
{
    public string? Reason { get; init; }
    public string? TimeZoneId { get; init; }
    public string? EnablementTimeZoneId { get; init; }
    public string? TzdbVersion { get; init; }
    public string? Provenance { get; init; }
    public PeriodCoverage? Coverage { get; init; }
    public IReadOnlyList<PeriodReturnRow> Periods { get; init; } = [];
}

public sealed record PeriodReturnRow(DateOnly PeriodStart, DateOnly PeriodEnd, decimal? Return, string? Reason,
    DateTimeOffset? PreviousCloseTimeUtc, decimal? PreviousCloseEquity, DateTimeOffset? CloseTimeUtc,
    decimal? CloseEquity, bool IsPartial, IReadOnlyList<string> Warnings);

public sealed record PeriodCoverage(DateTime ConfiguredStartLocal, DateTime ConfiguredEndLocal,
    DateTimeOffset? ObservedStartTimeUtc, DateTimeOffset? ObservedEndTimeUtc, decimal StartingEquity,
    DateTimeOffset StartingEquityTimeUtc, PeriodDiagnostics Diagnostics, PeriodRatioOptions RatioOptions,
    IReadOnlyList<string> Warnings);

public sealed record PeriodDiagnostics(int EligiblePointCount, int WarmupSliceCount, int MissingBarSliceCount,
    int FillForwardOnlySliceCount, int NonIncreasingTimestampCount, IReadOnlyList<RejectedTimestamp> RejectedTimestamps);

public sealed record RejectedTimestamp(DateTimeOffset TimeUtc, string Reason);

public sealed record PeriodRatioOptions(decimal MonthlyMinimumAcceptableReturn,
    IReadOnlyDictionary<DateTime, decimal> MonthlyRiskFreeReturns);

public sealed record ReturnPoint(DateOnly PeriodStart, decimal Return);

/// <summary>Provisional shape; PR #9 optimizer-table output is not a stable import contract.</summary>
public sealed record OptimizerSection(
    string Availability,
    string ContractStatus,
    string? ObjectiveName,
    string? ObjectiveUnit,
    IReadOnlyList<OptimizerCandidate> Candidates,
    IReadOnlyList<WalkForwardWindow> WalkForwardWindows);

public sealed record OptimizerCandidate(
    int Rank,
    string Status,
    IReadOnlyDictionary<string, string> Parameters,
    decimal? ObjectiveValue,
    IReadOnlyDictionary<string, string> Metrics);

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
    decimal? EfficiencyRatio);

public sealed record ChartSection(
    string Availability,
    string? Reason,
    IReadOnlyList<PriceBar> Bars);

public sealed record PriceBar(
    string Symbol,
    DateTime TimeUtc,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume);
