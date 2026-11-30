# Synthetic optimizer fixture

Hand-written for P5-C1 because the omp `feature/wl-p5-c-fixtures` branch is not available yet.
No machine metadata, host names, account identifiers, run ids from a real host, or proprietary
assets are included. All ids, dates, parameter values and metrics are placeholders.

The file layout mirrors the provisional producer output: `exported-grid.json`,
`wl-window-00/wl-optimization-table.json` and `wl-walk-forward-summary.json` beneath one
results folder. It is used to characterize inclusive stepped grid identity, raw string
parameters, producer ranks, ties, failed/infeasible flags, out-of-sample rows and the
in-sample / out-of-sample window split.
