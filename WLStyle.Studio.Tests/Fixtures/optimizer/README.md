# Optimizer fixtures

Real outputs from Lean's Optimizer.Launcher on the PR #9 source head `a10009d13d39998ce7824b079630e89227af3c0d` (`origin/feature/wl-p4-t7-fix`). The T6 `WLParityDemo` backtest exported the parameter ranges; a six-combination subset (3 `riskPct` values × 2 `stopPct` values, `lookback` fixed at 20) drove the T7 grid table. The table records one completed candidate and five real failed children. A separate two-window WFO run captured each in-sample table and selected out-of-sample result. All data came from Lean sample data; no raw market-data files are included.

## Files

| File | Bytes | Source fields and units | `StudioResultDocument` v1 section |
|---|---:|---|---|
| `parameter-export.json` | 563 | `optimization-strategy`; `optimization-criterion.target/extremum`; `parameters[].name/min/max/step/minStep`. Parameter values are numeric decimals in each algorithm parameter's own unit. | Optimizer parameter-range/configuration input; not a candidate result. |
| `grid/wl-optimization-table.json` | 2,521 | Objective `Statistics.Net Profit`, maximize=true; configured columns `Statistics.Sharpe Ratio` and `Statistics.Drawdown`; six rows with `rank`, `runId`, `processStatus`, `failed`, `feasible`, `orderListHash`, `parameters`, `metrics`, and nullable `objective`. | Optimizer candidates, process/feasibility status, rank, objective and configured metrics. |
| `grid/wl-optimization-table.csv` | 631 | CSV form of the same table rows and values. | Same optimizer-candidate section as the JSON table. |
| `grid/child-result.json` | 63,672 | Real Lean child result for successful run `cc340c29-29b5-4474-a1c1-e71ac1ebaeb5` (`lookback=20`, `riskPct=2`, `stopPct=5`); includes state, statistics, orders, charts and performance series. Source statistics retain Lean's units. | One raw result referenced by the matching optimizer candidate; it does not replace or recalculate table metrics. |
| `walk-forward/wl-walk-forward-summary.json` | 843 | Two windows: index, IS/OOS `start`, `endExclusive`, inclusive Lean end, selected parameters, annual returns and nullable efficiency ratio. Dates are ISO calendar dates; annual-return values are emitted numeric values; the ratio is dimensionless. | WFO window summary and selected parameters. |
| `walk-forward/window-00/wl-optimization-table.json` | 1,548 | Three in-sample candidates plus one `out-of-sample` row; status, rank, objective, parameters, metrics, flags and order-list hash. The OOS row has rank 0 and status `out-of-sample`. | Window 0 IS candidates and a separately labeled OOS row; the OOS row is not ranked as a candidate. |
| `walk-forward/window-00/wl-optimization-table.csv` | 444 | CSV form of window 0 table. | Same WFO window section as its JSON table. |
| `walk-forward/window-00/oos-00.json` | 20,498 | Raw selected OOS Lean result, including state/statistics and available result series. Source statistics retain Lean's units. | Window 0 OOS result, kept separate from candidate ranking. |
| `walk-forward/window-01/wl-optimization-table.json` | 1,548 | Three in-sample candidates plus one rank-0 `out-of-sample` row, with the same fields as window 0. | Window 1 IS candidates and separately labeled OOS row. |
| `walk-forward/window-01/wl-optimization-table.csv` | 444 | CSV form of window 1 table. | Same WFO window section as its JSON table. |
| `walk-forward/window-01/oos-01.json` | 20,510 | Raw selected OOS Lean result, including state/statistics and available result series. Source statistics retain Lean's units. | Window 1 OOS result, kept separate from candidate ranking. |

The table's `numericUnitConvention` is copied from Lean: `Invariant decimal; percent signs removed without scaling; currency remains in the source statistic's native unit; non-numeric values preserved.` The WFO summary's annual-return fields are raw numeric values as emitted; `efficiencyRatio` is preserved as `null` when unavailable. No OOS metric is promoted into an optimizer candidate or used to rank candidates.

The six grid rows contain one completed child and five failed children (`failed=true`, `feasible=false`, null objective/hash). Those failures are actual deterministic `WLParityDemo` runtime checks for non-default parameter combinations: two report a first-entry quantity mismatch (`232 != 465`, `697 != 465`), and three report a first-entry stop mismatch (`83.3955652926 != 81.6760691010`). The completed row has `lookback=20`, `riskPct=2`, `stopPct=5`. The optimizer's native progress output selected `(lookback=20, riskPct=2, stopPct=3)` at objective `2.33918` before that child failed; the emitted table rejects it and ranks the completed `(20,2,5)` child at `110.376`. The source and output contain no native-selection warning field; no warning was synthesized. Per the SPEC's PR #13 integration risk, the `WLParityDemo` output here is used only as the T6 parameter-export input and is not P5 acceptance evidence for parity behavior.

## Deterministic normalization

- JSON object keys are sorted with `jq -S`; CSV line endings are normalized to LF.
- Arrays and numeric-, date-, and `RollingWindow`-keyed histories with more than eight entries are sorted where applicable and trimmed to the first two plus last two entries. Smaller collections remain intact. This retains edges without committing long performance histories.
- `Hostname` is replaced with `fixture-host`; CPU usage, total/used RAM and uptime with `fixture-redacted`. Non-empty username fields, machine/host identifiers, and IP-address fields are replaced with fixed placeholders if present. Absolute home/temp paths are replaced with `fixture-path`.
- No market-data files, real machine telemetry values, user names, host identifiers, IP addresses, or absolute host paths are retained.
