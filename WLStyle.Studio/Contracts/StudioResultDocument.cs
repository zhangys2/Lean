namespace WLStyle.Studio.Contracts;

public sealed record StudioResultDocument(
    int SchemaVersion,
    RunIdentity Run,
    StrategyIdentity Strategy,
    BacktestConfiguration Configuration,
    IReadOnlyList<ArtifactReference> Artifacts,
    MetricSection LeanStatistics,
    MetricSection WLStatistics,
    ScoreCardSection ScoreCard,
    ReturnSeriesSection MonthlyReturns,
    ReturnSeriesSection AnnualReturns,
    OptimizerSection Optimizer,
    ChartSection PriceChart);

public sealed record RunIdentity(
    string Id,
    DateTimeOffset StartedUtc,
    DateTimeOffset CompletedUtc,
    string Status);

public sealed record StrategyIdentity(
    string TypeName,
    string SourceRevision,
    IReadOnlyDictionary<string, decimal> Parameters);

public sealed record BacktestConfiguration(
    string Dataset,
    IReadOnlyList<string> Symbols,
    string Resolution,
    DateOnly StartDate,
    DateOnly EndDate,
    decimal StartingCapital,
    string AccountCurrency,
    decimal? MarginFactor);

public sealed record ArtifactReference(
    string Kind,
    string RelativePath,
    string MediaType);

public sealed record MetricSection(
    string Availability,
    IReadOnlyDictionary<string, MetricValue> Values);

public sealed record MetricValue(decimal? Value, string Unit);

public sealed record ScoreCardSection(
    string Availability,
    decimal StartingEquity,
    decimal EndingEquity,
    decimal NetProfit,
    decimal? NetProfitPercent,
    decimal? AprPercent,
    decimal? MaximumDrawdown,
    decimal? MaximumDrawdownPercent,
    decimal? MaximumDrawdownMagnitude,
    decimal? RecoveryFactor,
    decimal? ProfitFactor,
    decimal GrossProfit,
    decimal GrossLoss,
    decimal? SharpeRatio,
    decimal? SortinoRatio,
    decimal? WinRatePercent,
    decimal? AverageProfitPercent,
    decimal? AverageBarsHeld,
    decimal? ExposurePercent,
    int TradeCount,
    int WinningTradeCount,
    int LosingTradeCount,
    int BreakEvenTradeCount,
    int NsfCount,
    IReadOnlyList<EquityPoint> EquityAndDrawdownCurve,
    IReadOnlyList<ClosedTrade> ClosedTrades,
    IReadOnlyList<NsfPosition> NsfPositions);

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
    string Direction);

public sealed record NsfPosition(
    string Symbol,
    DateTime SignalTimeUtc,
    string Reason,
    decimal Quantity);

public sealed record ReturnSeriesSection(
    string Availability,
    string Unit,
    IReadOnlyList<ReturnPoint> Values);

public sealed record ReturnPoint(DateOnly PeriodStart, decimal Return);

/// <summary>Provisional shape; PR #9 optimizer-table output is not a stable import contract.</summary>
public sealed record OptimizerSection(
    string Availability,
    string ContractStatus,
    string? Objective,
    string? ObjectiveUnit,
    IReadOnlyList<OptimizerCandidate> Candidates,
    IReadOnlyList<WalkForwardWindow> WalkForwardWindows);

public sealed record OptimizerCandidate(
    int Rank,
    string Status,
    IReadOnlyDictionary<string, decimal> Parameters,
    decimal? ObjectiveValue,
    string? ObjectiveUnit,
    IReadOnlyDictionary<string, MetricValue> Metrics);

public sealed record WalkForwardWindow(
    int Index,
    DateOnly InSampleStart,
    DateOnly InSampleEnd,
    DateOnly OutOfSampleStart,
    DateOnly OutOfSampleEnd,
    IReadOnlyDictionary<string, decimal> SelectedParameters,
    IReadOnlyDictionary<string, MetricValue> InSampleMetrics,
    IReadOnlyDictionary<string, MetricValue> OutOfSampleMetrics);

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
