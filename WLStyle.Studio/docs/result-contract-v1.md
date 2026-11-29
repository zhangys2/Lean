# Studio result contract v1

`StudioResultDocument` is a normalized, read-only projection of a completed Lean run. `schemaVersion` is `1`. Source artifacts stay immutable; artifact paths are relative to the configured result root. Optional data is represented by an explicit availability value (`available` or `unavailable`), never by invented rows. Numeric values retain the source value and unit; formatting belongs to the UI.

## Run, strategy, configuration, artifacts

`run` identifies the terminal run and UTC lifecycle timestamps. `strategy` preserves the fully-qualified type, source revision and selected parameter values. `configuration` records dataset, symbols, resolution, inclusive date bounds, starting capital, account currency and optional margin factor. `artifacts` contains only relative paths and media types.

Sources: `Algorithm.WLStyle/WLPortfolioRules.cs` (starting capital, margin factor); `Algorithm.CSharp/WLStyle/WLParityDemo.cs` (`AddParameter` names/ranges and configured start/end/cash/symbols/resolution). The source revision, run identity, dataset and artifact reference wrapper are Studio envelope metadata; they are not asserted to be fields emitted by the P4 ScoreCard.

## Statistics

`leanStatistics.values` and `wlStatistics.values` preserve source statistic names and raw values. Each value carries its unit as a string; no scale conversion or metric renaming is permitted. `WL_*` keys are emitted by `WLStrategyBase.ScoreCard.cs`; nullable values are omitted from Lean's summary output when undefined, so consumers must not replace them with zero. Lean summary statistics are imported as emitted by Lean and retain their original string names/representations.

Sources: `Algorithm.WLStyle/WLStrategyBase.ScoreCard.cs` (`WL_NetProfit`, `WL_NetProfitPct`, `WL_APR`, `WL_MaxDrawdown`, `WL_MaxDrawdownPct`, `WL_MaxDrawdownMagnitudePct`, `WL_RecoveryFactor`, `WL_ProfitFactor`, `WL_GrossProfit`, `WL_GrossLoss`, `WL_SharpeRatio`, `WL_SortinoRatio`, `WL_WinRatePct`, `WL_AvgProfitPct`, `WL_AvgBarsHeld`, `WL_ExposurePct`, `WL_TradeCount`, `WL_WinningTradeCount`, `WL_LosingTradeCount`, `WL_BreakEvenTradeCount`, `WL_NsfCount`); `Common/Statistics/StatisticsBuilder.cs` (Lean summary generation).

Units follow the source fields: currency amounts use account currency; `*Pct` uses percentage points; ratios are unitless; counts are counts; average bars held is bars. The metric `unit` string is explicit for every entry.

## ScoreCard

`scoreCard` mirrors `WLBacktestReport`: starting/ending equity, net profit and percent, APR percent, drawdown amount/percent/magnitude, recovery/profit factors, gross profit/loss, Sharpe/Sortino, win rate, average trade return, average bars held, exposure, trade outcome counts, NSF count, curve, closed trades, and NSF rows. Curve and trade timestamps are UTC. Equity/drawdown, prices, fees and net profit use account currency; quantities and volume preserve the source quantity/volume; returns are percentage points; bars held is bars. `returnPercent` is null when the source entry basis is not positive. The closed-trade artifact adds `Direction` from the producer even though the report's base trade record excludes it.

Sources: `Algorithm.WLStyle/WLScoreCard.cs` (`WLScoreCardTrade`, `WLScoreCardNsfPosition`, `WLScoreCardCurvePoint`, `WLBacktestReport`); `Algorithm.WLStyle/WLStrategyBase.ScoreCard.cs` (serialization of `equity-drawdown.json`, `closed-trades.json`, and `nsf-positions.json`). A missing artifact makes its relevant section unavailable; do not reconstruct trades or NSF rows from the curve.

## Monthly and annual returns

The P4 report calculates monthly returns internally for Sharpe/Sortino but `WLBacktestReport` does not expose the series. Annual returns are likewise not present in that report. Therefore both sections are explicitly `unavailable` in this contract until a source artifact supplies them; ratios do not substitute for return rows.

Source: `Algorithm.WLStyle/WLScoreCard.cs` (`BuildMonthlyReturns` is internal to calculation; the public report record has no monthly/annual series).

## Optimizer and walk-forward

`optimizer` is provisional, marked with `contractStatus: "provisional-pr-9"`. Its candidate shape carries attempt status, parameter values, rank, objective value/unit and metric values; windows keep IS and OOS ranges/metrics separate, and selected parameters are recorded with each window. Do not treat it as a supported parser contract or use OOS metrics for candidate rank. PR #9 is open and its table/WFO output is not stable.

Sources: `Optimizer/OptimizationResult.cs` (current optimizer result exposes parameter set, backtest id and serialized backtest result); `SPEC.md`, “P5-C — Native optimizer and walk-forward UI” (intended candidate and distinct IS/OOS view). PR #9 table rows remain unavailable to this v1 fixture/importer until merged.

## Price chart

Price bars carry symbol, UTC time, OHLC and volume only when a source artifact exists. The P4 ScoreCard does not capture per-symbol bars, so an absent chart is `unavailable` with a reason; do not synthesize bars or markers from trades.

Source: `SPEC.md`, “Result contract” (charts only when source outputs contain them); `Algorithm.WLStyle/WLScoreCard.cs` (no price-bar artifact in its report).
