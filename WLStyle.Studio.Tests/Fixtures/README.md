# Phase 4 result fixtures

These are captured outputs from the current Lean master checkout, run with the `WLParityDemo` (#13) and `WLPhase4ScoreCardRegressionAlgorithm` (#12) regression tests. They are observational parser fixtures, not Phase 4 parity acceptance evidence: SPEC.md records unresolved integration risks for #12 and #13. No market-data files, proprietary names, UI assets, or screenshots are included.

## Deterministic trimming and normalization

The Lean result files and ScoreCard equity series were copied from the real test output, then normalized with `jq -S` for stable JSON key ordering. For any array or ordered series longer than eight entries, the fixture retains the first two and last two entries. Numeric-keyed object maps are sorted numerically and trimmed the same way; timestamp-keyed maps are sorted chronologically; `RollingWindow` entries are grouped by window prefix and trimmed independently. All other fields and retained series values are unchanged.

Machine metadata is normalized in `ServerStatistics` and `State`: every `Hostname` value is `fixture-host`; `CPU Usage`, `Total RAM (MB)`, `Used RAM (MB)`, and `Up Time` values are `fixture-redacted`. The audit found no nonempty usernames, home-directory paths, IP addresses, or host machine IDs. Order/trade GUIDs remain because they identify result records, not the host. The demo's 153-order map is four representative orders, not its full order history. The ScoreCard equity artifact is four of its 390 points. Summary JSON and the one-row closed-trades artifact are not shortened. These transformations are deliberately lossy and must not be used for performance or parity calculations.

## Manifest

Sizes are exact byte counts in this checkout. `StudioResultDocument` section names below describe the intended read-only view; these files are Lean outputs, not already-normalized Studio documents.

| File | Bytes | Contents and units | Intended result section(s) |
|---|---:|---|---|
| `p4-demo/result.json` | 60,273 | Lean backtest JSON: `AlgorithmConfiguration`, `Charts`, `Orders`, `ProfitLoss`, `RollingWindow`, `Statistics`, runtime/server statistics, state, and total performance. Summary statistics retain Lean's original strings/units; equity/chart values are account currency (USD) and dates/times remain source values. Four retained order rows. | Run identity/configuration, Lean summary statistics, equity/available charts, order/fill context. |
| `p4-demo/summary.json` | 6,113 | Lean summary JSON: configuration, charts, rolling window, runtime/server statistics, state, total performance, and original `Statistics` strings. | Run identity, Lean summary statistics, available chart series. |
| `p4-demo/parameter-export.json` | 562 | Actual emitted optimizer parameter fragment: GridSearch strategy, `Statistics.Net Profit` maximize criterion, and `lookback` (bars), `riskPct` and `stopPct` (percentage-valued inputs) min/max/step metadata. It contains parameter definitions, not candidates or results. | Selected/configured parameters only; optimizer candidates/status/rank/objective rows are unavailable. |
| `p4-scorecard/result.json` | 22,112 | Lean backtest JSON plus the actual `WL_*` ScoreCard statistic strings; includes Charts, two orders, summary/runtime/state fields. Currency metrics are in account currency (USD); `WL_*Pct` values retain the producer's numeric representation and names. | Lean and Phase 4 summary statistics, available equity/chart data, order/fill context. |
| `p4-scorecard/summary.json` | 6,009 | Lean summary JSON with the same original Lean and `WL_*` statistic strings, plus configuration/charts/runtime/state fields. | Run identity and summary statistics. |
| `p4-scorecard/storage/wl-scorecard/equity-drawdown.json` | 566 | Four retained points from the 390-point series: `TimeUtc` (UTC), `Equity` and `Drawdown` (USD), `DrawdownPercent` (fraction as emitted). | ScoreCard equity/drawdown. |
| `p4-scorecard/storage/wl-scorecard/closed-trades.json` | 392 | One SPY long trade: UTC entry/exit times, quantity (shares), entry/exit prices and basis (USD/share), fees/net profit (USD), bars held, return percent, direction. | Closed trades/positions. |
| `p4-scorecard/storage/wl-scorecard/nsf-positions.json` | 3 | Actual empty JSON array (`[]`) from this run. | NSF rows; empty because this regression produced zero NSF positions. |
| `partial/missing-scorecard/result.json` | 22,112 | Copy of the actual ScoreCard result JSON, with the same host-metadata normalization. | Lean and Phase 4 summary statistics, available result data. |
| `partial/missing-scorecard/summary.json` | 6,009 | Copy of the actual ScoreCard summary JSON. | Lean and Phase 4 summary statistics. |
| `partial/missing-scorecard/storage/wl-scorecard/closed-trades.json` | 392 | Copy of the actual one-row closed-trades artifact. | Closed trades/positions. |
| `partial/missing-scorecard/storage/wl-scorecard/nsf-positions.json` | 3 | Copy of the actual empty NSF artifact. | NSF rows. |
| `malformed/truncated-result.json` | 105 | Intentionally truncated JSON ending inside `Charts`. | Negative parser case; reject malformed result. |
| `malformed/out-of-root.json` | 92 | Minimal request-shaped path fixture: the artifact path `../../outside/equity-drawdown.json` escapes `results/run-1`. It is not a Lean output file. | Path confinement negative case; reject an artifact outside the configured results root. |

The partial case mirrors `p4-scorecard/` except that `storage/wl-scorecard/equity-drawdown.json` is absent.

Both captured `closed-trades.json` artifacts predate the T9 trade excursions, so they are kept exactly as captured and serve the back-compat case: their rows have no `Mae`, `Mfe`, `MaePercent` or `MfePercent`, and the importer must report those as not recorded rather than zero. `ResultsTestSupport`'s `excursions` variant copies the same run and adds the four fields to prove the current row shape parses.

## P4 output gaps

- These runs do not produce per-symbol OHLC bars, plotted indicators, or execution markers. Generic Lean charts are not substitutes for the P5-F artifact.
- The #13 export is only parameter-range metadata. There is no optimizer-candidate table, candidate rank/status, objective result rows, or WFO IS/OOS windows. Native optimizer output is owned by the unresolved #9 integration.
- The #12 ScoreCard output here has no monthly/annual returns artifact; the NSF artifact is empty. The #13 run log reports NSF counts, but does not provide structured NSF rows. Do not infer rows from the equity curve or logs.
- SPEC.md notes unresolved #12 curve/per-bar and futures-basis concerns and #13 entry/coverage/export concerns. These fixtures show what these exact runs emitted; they do not make those contracts stable or establish parity acceptance.
