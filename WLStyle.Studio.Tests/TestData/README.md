# P5-A2 supplemental test data

n100's `Fixtures/` covers the populated ScoreCard run, the partial/missing-curve run, malformed JSON, and out-of-root path input. This folder keeps only the case those fixtures do not provide: provisional PR #9 optimizer output.

| Files | Origin (described, not an absolute path) | Why kept |
|---|---|---|
| `optimizer-run/exported-grid.json`, `optimizer-run/wl-walk-forward-summary.json`, `optimizer-run/wl-window-00/wl-optimization-table.json` | Optimizer.Launcher T6+T7 smoke run, PR #9 head `43722c2f` | The fixture set has parameter-range metadata only; these table and walk-forward files are needed to assert that A2 still reports the optimizer section unavailable while `provisional-pr-9` is unresolved. |

Only the three JSON artifacts a test reads are retained. Logs, data-monitor reports, failed-data-request files, child result/summary JSON, and all machine metadata were dropped. The result folder used for the optimizer test is assembled from n100's redacted `Fixtures/p4-scorecard/` files plus these three artifacts, so no host metadata is committed here.
