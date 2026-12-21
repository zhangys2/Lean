# Studio result contract v1

`StudioResultDocument` is a normalized, read-only view; it does not claim every field comes from a Lean result file. `schemaVersion` and availability labels are Studio envelope metadata. Keep exact source strings. Parse only when the source syntax and unit are known, and never fill missing data with zero or fabricated rows. Casing of Lean result JSON varies; importers must accept both PascalCase and camelCase.

## Run, strategy, configuration, and artifacts

`run.id` is the result-folder name, not an ID inferred from a child JSON property. Status preserves the source enum string (for example `Completed`). Start/end timestamps preserve the full UTC timestamps. Strategy keeps the recorded short name in `name`; `typeName` and `sourceRevision` are `SourceValue` fields and use reason `not recorded by source` when absent. Parameter values are raw strings.

Dataset, resolution, and margin factor use the same nullable `SourceValue` representation and exact absence reason. Symbols can be derived from result events/trades and must be labelled as derived; do not imply they are the configured universe. Start/end bounds preserve source timestamps, including end-of-day semantics. Starting capital preserves the source summary string. Account currency comes from `AlgorithmConfiguration.AccountCurrency`.

`ArtifactReference.PathKind` distinguishes a result-folder relative path from a per-run Lean ObjectStore key, and from `chart-list-route`, which points at the chart list route instead of a file. ScoreCard ObjectStore artifacts may be read only from an ObjectStore root configured and isolated for that run. A shared/unattributed root is not evidence that an artifact belongs to this run; report it as unavailable with reason `object-store artifact not attributable to this run`. ObjectStore keys are logical keys (such as `wl-scorecard/closed-trades.json`), not physical files in the result folder. Media type is not emitted by Lean and remains nullable/inferred by the importer.

Sources: `Engine/Results/BacktestingResultHandler.cs` (result/summary/order-event files); `Engine/Initializer.cs` (`log.txt`); `Algorithm.WLStyle/WLStrategyBase.ScoreCard.cs` (`ObjectStore` keys); `Common/Statistics/StatisticsBuilder.cs` (`AlgorithmConfiguration`/summary fields).

## Lean and WL statistics

Lean summary statistics are strings. `LeanMetricValue.RawValue` preserves the exact string; `ParsedValue` and `Unit` are optional and only populated for recognized numeric forms and known suffixes. For example, `%` is percent, `$` is currency, and a bare numeric value has no unit unless the statistic's documented name establishes one. Do not parse identifiers such as `Lowest Capacity Asset` as decimals.

`WLStatistics.Values` preserves raw values keyed by the exact source key. The P4 publisher's documented summary keys are:

`WL_NetProfit`, `WL_NetProfitPct`, `WL_APR`, `WL_MaxDrawdown`, `WL_MaxDrawdownPct`, `WL_MaxDrawdownMagnitudePct`, `WL_RecoveryFactor`, `WL_ProfitFactor`, `WL_GrossProfit`, `WL_GrossLoss`, `WL_SharpeRatio`, `WL_SortinoRatio`, `WL_WinRatePct`, `WL_AvgProfitPct`, `WL_AvgBarsHeld`, `WL_ExposurePct`, `WL_TradeCount`, `WL_WinningTradeCount`, `WL_LosingTradeCount`, `WL_BreakEvenTradeCount`, and `WL_NsfCount`.

Any additional `WL_*` keys go to `additionalStatistics` unchanged and are labelled undocumented; never drop unfamiliar keys. Undefined values may be absent or emitted as an empty string when a previously published nullable value is cleared. Empty values are not zero. `WL_SharpeRatio` is optional in real summaries.

Units of documented WL keys follow their source meanings: profit/equity/drawdown dollar fields use account currency; `*Pct` fields are percentage points; ratios are unitless; counts are counts; `WL_AvgBarsHeld` is bars. `WL_GrossLoss` remains negative; consumers may use its absolute value for profit-factor calculations but must not rewrite the source value.

Sources: `Algorithm.WLStyle/WLStrategyBase.ScoreCard.cs` (`AddSummaryMetrics`, null clearing); `Algorithm.WLStyle/WLScoreCard.cs` (metric calculations); `Common/Statistics/StatisticsBuilder.cs` and `Common/Statistics/PerformanceMetrics.cs` (Lean statistic names/formatting).

## ScoreCard

The entire ScoreCard may be unavailable with a reason. When present, every scalar remains nullable where its source can be undefined or not present. The curve, closed-trade, and NSF payloads each have independent availability because P4 writes separate ObjectStore artifacts; missing one does not invalidate the others. Read these artifacts only through a per-run ObjectStore root; otherwise they are unavailable because they cannot be attributed to that run. A missing `nsf-positions.json` remains unavailable even when `WL_NsfCount` is zero. Counts and rows are distinct: `NsfCount` may exceed the number of exported NSF rows.

`MaximumDrawdown` is a signed account-currency amount. `MaximumDrawdownPercent` and `MaximumDrawdownMagnitude` are percentage points, with magnitude nonnegative. `GrossLoss` is negative as emitted. `SharpeRatio` can be absent. Trade `netProfit` is after fees in the P4 report. The object-store closed-trade export contains `Direction`, `EntryBasis`, `ReturnPercent`, and `BarsHeld`; model `Direction` as optional `SourceValue<string>` because it is absent from some representations. When absent, set it to null with a reason rather than inferring a side from price or quantity. `Symbol` preserves the producer's symbol ID string, which may be a semicolon-separated multi-symbol value rather than a display ticker.

`EntrySource` and `ExitSource` are optional per trade row and contain `{File, Line}`: the strategy source location that placed the first entry order and the final closing order of that row respectively (the same first-entry/last-close rule the excursions use). `File` is a label, not a link: only the file name of the strategy source, never a directory; `Line` is a positive 32-bit integer. A row whose entry or exit order this strategy did not place through a helper it can attribute - a liquidation, a framework order, a strategy that handed in no location - carries no source at all.

Importer rules. Both spellings import: the producer writes `EntrySource`/`File`/`Line` and the API serves `entrySource`/`file`/`line`; each field is matched case-insensitively, so both read the same field, and two live spellings of one field (for example `File` and `file` together) is an ambiguous row that is rejected rather than guessed. An absent field and an explicit `null` both mean "no recorded place" and yield `null`; neither is a rejection. A field that is present but is not a plain file name and a positive integer rejects the whole closed-trade section, which then reports `unavailable` with the artifact and the field named: a path (`/`, `\`), a traversal (`.`, `..`), a separator lookalike (U+2215, U+2044, U+29F8, U+2571, U+2216, U+FF0F, U+FF3C), a leading or trailing space, a control or unpaired-surrogate character, a bidi/format, private-use or unassigned character, a name longer than 255 UTF-16 code units, a line that is zero, negative, beyond `Int32.MaxValue` or not an integer, a `File` that is not a string, a `Line` that is not a number, and a source that is not an object all reject it. The rejection reason names the row and the field and never echoes the rejected value. An artifact written before these fields existed therefore still loads, with no source rows.

The API serves each source as `{file, line}` and the Trades table and the trade inspector print it as `File.cs:123` text; neither view navigates to source. The view applies the same plain-name rule as the importer, so a document that never passed through it cannot display a directory either.

Trade excursions (`Mae`, `Mfe` in account currency and `MaePercent`, `MfePercent` in percentage points) are also optional per row and are modeled as `SourceValue<decimal?>`. `Mae` is non-positive and `Mfe` non-negative for the recorded side. An artifact written before these fields existed has no such key; report the value as absent with a reason instead of a zero, and never synthesize an excursion from entry/exit prices, Lean's equity chart, or Lean's fills-based `MAE`/`MFE`. A present but unparsable value still rejects the whole trade section. The producer's definition of the price window is in `Algorithm.WLStyle/readme.md` (`ScoreCard trade excursions`).

ScoreCard wire casing follows the actual serializer used by the producer (`JsonSerializer.Serialize` default PascalCase); parsers should also tolerate fixture/API camelCase. `EntryBasis`, bars held, return percent, curve points, and NSF rows are only available when a corresponding real artifact exists. Never synthesize these from Lean's equity chart or closed-trade rows.

Sources: `Algorithm.WLStyle/WLScoreCard.cs` (`WLBacktestReport`, trade/curve/NSF records, signed gross loss and drawdown units); `Algorithm.WLStyle/WLStrategyBase.ScoreCard.cs` (`SaveArtifacts`, summary publication); `Common/Statistics/StatisticsResults.cs` (string summary values).

## Monthly and annual returns

`monthlyReturns` and `annualReturns` share one v1 ScoreCard artifact, `storage/wl-scorecard/period-returns.json`. Studio checks the folder ID against `StudioRunId` and `AlgorithmId` against the manifest's strategy and/or built type. It does not search custom prefixes, reconstruct history, or use APR as an annual return. Missing legacy sections retain `unit: "percent"` and empty `values`. Artifact-backed sections use `unit: "fraction"`: display `0.01` as `1%`.

`periods` contains every reported calendar row in order. `periodStart` and `periodEnd` are inclusive algorithm-local dates. `previousCloseTimeUtc`/`previousCloseEquity` and `closeTimeUtc`/`closeEquity` are actual boundaries, not interpolated dates. A null `return` has a `reason` instead of a number. `isPartial` describes the configured window; `warnings` describe gaps or reconciliation exceptions. `values` contains only numeric `{periodStart, return}` pairs.

`available` means all rows are numeric and complete; `partial` means some are numeric but the series includes partial periods, warnings or N/A rows. `unavailable` has no numeric values; check `reason` and retain any N/A rows. Invalid or foreign artifacts never supply rows. Old JSON defaults `periods` to empty and the remaining additions to null: `reason`, `timeZoneId`, `enablementTimeZoneId`, `tzdbVersion`, `provenance` (`ScoreCard`) and `coverage`.

`coverage` includes configured local bounds, observed UTC bounds, `startingEquity` and `startingEquityTimeUtc` at ScoreCard enablement (not Lean summary starting capital), sampling `diagnostics`, `ratioOptions` and distinct row `warnings`. The byte and combined row limits apply to the artifact; the analytics client's 64 MiB limit applies to the whole response including periods, curve and trades.

## Optimizer and walk-forward (provisional)

The optimizer section remains `provisional-pr-9` until the upstream table contract is stable. Objective name and unit are top-level table metadata; the unit can be absent because the current output does not emit a dedicated unit. Metrics may be empty. Candidate and selected parameter values are raw Lean strings, not decimals; UI consumers may parse numerically only for sorting and heat maps, retaining the original string. Objective values retain the table's numeric value without inferred unit conversion.

Walk-forward preserves both `endExclusive` and `leanEnd`, rather than choosing one boundary interpretation. The current output has scalar `inSampleAnnualReturn`, `outOfSampleAnnualReturn`, and optional `efficiencyRatio`, not metric dictionaries. OOS values remain distinct and never affect IS candidate ranking.

Sources: `Optimizer/OptimizationResult.cs` (Lean optimizer result); `Optimizer.Launcher/WLOptimizationTable.cs` and `WLWalkForward.cs` (provisional PR #9 outputs); `SPEC.md`, P5-C (intended table and IS/OOS behavior).

## Price chart

A run that opted into chart capture writes one artifact per symbol to the per-run ObjectStore folder
`<run>/storage/wl-studio-chart/<symbol key>.json`; Studio serves and renders them on the Charts tab.
Each artifact carries `schemaVersion`, `status`, the symbol and symbol id, decimal-string OHLCV
`bars`, optional `indicators`, `markers` with an attachment or an attachment reason, and the `budget`
and `truncations` records the producer applied. `status` is the producer's own label, and every value
it writes is a persisted status the reader accepts:

| `status` | What it means |
| --- | --- |
| `complete` | Every requested point was emitted inside the artifact's budgets; `truncations` is empty. |
| `truncated` | Emitted with a non-empty `truncations` list naming what was dropped. Served as truncated with that list; it is never padded or re-derived. |
| `missing` | The symbol had no bars inside the capture window, so `bars` is empty. The artifact still exists and is listed. |
| `rejected` | The symbol's chart could not fit its own budgets even as a price-only artifact (`rejection.reason` `total-budget-exceeded`), so the producer refused it instead of writing an unusable chart. The body is short and fixed-size, with `rejection.reason` and `rejection.detail`, and `bars`, `markers` and `indicators` are empty. |
| `unavailable` | The symbol was accepted but its artifact could not be built (`unavailable.reason` `build-failed`) or saved (`save-failed`); `unavailable.detail` says why and the arrays are empty. |
| `budget-exhausted` | The run's cumulative byte budget ran out. This is not a per-symbol chart: it is one marker document `budget-exhausted.json` in the same folder with `reason: run-byte-budget`, `maxRunBytes` and `usedRunBytes`. |

A rejected or unavailable artifact keeps a short body on purpose, so it can always be written inside
the artifact byte cap. The marker document is skipped by the list route and has no symbol to open, so
requesting it as a chart is `not available` rather than a chart with no bars.

The result document's `artifacts` entry of kind `price-bars` points at the chart list route
(`pathKind: chart-list-route`, `path: charts`) and states only whether this run captured any chart
artifact; it never claims the artifacts are absent when they exist.

The list route (`GET /api/results/{id}/charts`) is bounded twice: at most 64 entries, and one
cumulative read budget (`Studio:Results:MaxChartListBytes`, 64 MiB by default, i.e. the same order as one artifact cap rather than 64 of them) across the artifacts it
inspects, because listing needs summary fields only. When the byte budget or the entry cap is reached
the response is an explicitly partial list with a `reason` saying where it stopped (and `unavailable`
when nothing fitted), rather than an error or a silently short list. A single oversized artifact is
still rejected by the per-artifact cap and appears as an `unavailable` entry with its own reason.
Reading one symbol's chart is the way to get full detail.

Existing Lean equity chart values are still not symbol OHLCV. Do not convert them into price bars and
do not synthesize fills from trade rows.

Sources: `Algorithm.WLStyle/WLStrategyBase.StudioCharts.cs` (producer and its budgets);
`WLStyle.Studio/Results/StudioChartReader.cs` (validation, list caps and the list byte budget);
`WLStyle.Studio/Results/ResultImportOptions.cs` (`MaxArtifactBytes`, `MaxChartListBytes`).
