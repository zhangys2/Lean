# Studio backtest runner — known limits

Trusted local single-user tool. Not a sandbox for untrusted strategy code.

## Operator recovery

- **No clear-quarantine API.** Admission quarantine (reap-timeout / persistence-fault) lifts only when the host process restarts and no live marker or stored process group remains. Restart Studio to clear it.
- **No child subreaper.** Zombies adopted by an outside parent cannot be reaped; they keep `kill(-pgid, 0)` from returning ESRCH and end as `reap-timeout` plus quarantine. OS/reboot reaping is the recovery path.

## Data and listing

- **Local data gate is “data found”, not full coverage.** One in-range daily/hour row or one minute trade zip admits the request. Studio has no market calendar; missing-day completeness is not claimed. Lean’s `show-missing-data-logs` stays off in the audited run config.
- **Results listing.** Studio-owned folders (`.run-owned` + manifest) appear under `GET /api/results` only when the runner committed `completed`. Failed, cancelled, in-progress and interrupted runs stay on `/api/runs`. Imported folders without a Studio manifest are unchanged.

## Chart capture

- Workspace runs default chart capture to the first eight engine-valid, deduplicated symbols of the request's effective universe, and off when none survive. Existing `/api/backtests` clients may opt in with `captureCharts`; the API accepts capture only for strategies discovered by the metadata catalog as `WLStrategyBase` subclasses, with at most eight unique uppercase engine-format symbols and the engine's six supported indicator names. That API defaults capture off, so requests without the optional block receive exactly the previous parameter set. Chart data is bounded by the engine's per-symbol and per-run budgets; rejected, missing, or budget-exhausted artifacts may leave no bars to display.

## Engine diagnostics

- **Only a narrow allowlist of known rejections is surfaced.** When the child exits nonzero, Studio scans at most the last 64 KiB from each source, in precedence order: stderr, stdout, then `log.txt` if strategy code created it. The Studio ConsoleLogHandler config does not create `log.txt`. It opens sources with no-follow regular-handle checks, skips source read failures, and classifies only complete records. A clipped record is marked with byte `0xFF` before its newline. The published `failureDetail` is fixed Studio text plus two validated dates, never captured log text. The phrase is an exact allowlist, not proof of authenticated origin, and appears in list, detail, and matching retained or synthesized SSE terminal frames.
- **No detail is available** for unrecognized or empty output, unsafe source reads, or outcomes other than durable `failed`/`engine-error` (for example cancellation or persistence fault). Those runs show their own outcome code; unrecognized engine failures show only `engine-error`. Byte-capped raw captures stay local in the run folder and are never published.

## Date preflight

- **Out-of-sample end cap is the engine's call.** Studio rejects a start after today and an end after yesterday (America/New_York), and enforces shorten-only against a published window. An end override past the configured out-of-sample cutoff but not past the published end is left to Lean; Studio does not mirror that cutoff. Studio’s audited launch config does **not** set `out-of-sample-max-end-date` (it is not in `RunConfigWriter`’s allowlist), so a normal Studio run has no cutoff. The recognized message is still reachable: for a strategy that publishes no end date, an end override past the strategy's own end date passes preflight and Lean rejects it (`RealEngineEndOverrideTests`). The named `StudioSmaCrossWLStyle` cutoff scenario is not reachable through this Studio launch config; `Tests/Algorithm/WLStudioOverridesTests.cs` supplies the cap directly to its engine harness. When Lean rejects with the recognized message, Studio surfaces the bounded detail described above; otherwise only `engine-error` is shown. Operators can inspect `stdout.log` and `stderr.log` under the Studio results root; Lean does not write `log.txt` with the Studio ConsoleLogHandler config, though strategy code can create it. Each captured stdout/stderr file is independently capped by configurable `MaxLogBytes` (256 KiB by default) and may be truncated; if none of these files contains the message, its absence is inconclusive.

## Process and UI (deferred)

- **Progress manifest rewrites** under the run gate (`OnOutput`) can contend with cancel/commit when `OutputEventLines` is low. Not fixed: bounded by default (500); durability rules still hold for the terminal write.
- A process that leaves its group **and** strips its run marker escapes tracking.
