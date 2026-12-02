# Studio backtest runner — known limits

Trusted local single-user tool. Not a sandbox for untrusted strategy code.

## Operator recovery

- **No clear-quarantine API.** Admission quarantine (reap-timeout / persistence-fault) lifts only when the host process restarts and no live marker or stored process group remains. Restart Studio to clear it.
- **No child subreaper.** Zombies adopted by an outside parent cannot be reaped; they keep `kill(-pgid, 0)` from returning ESRCH and end as `reap-timeout` plus quarantine. OS/reboot reaping is the recovery path.

## Data and listing

- **Local data gate is “data found”, not full coverage.** One in-range daily/hour row or one minute trade zip admits the request. Studio has no market calendar; missing-day completeness is not claimed. Lean’s `show-missing-data-logs` stays off in the audited run config.
- **Results listing.** Studio-owned folders (`.run-owned` + manifest) appear under `GET /api/results` only when the runner committed `completed`. Failed, cancelled, in-progress and interrupted runs stay on `/api/runs`. Imported folders without a Studio manifest are unchanged.

## Engine diagnostics

- **Only a narrow allowlist of known rejections is surfaced.** When the child exits nonzero, Studio scans the captured output (stderr first, then stdout, then `log.txt`) for a small set of known WLStyle/Lean rejection messages — currently the end-override-past-the-engine-allowed-end rejection from `WLStrategyBase.StudioOverrides.cs`. The published `failureDetail` is fixed Studio text plus validated dates (never a slice of the captured text), shown in list, detail, and the SSE terminal frame.
- **No detail is available** when the output is unrecognized or empty, when the run ends in any status other than `failed`/`engine-error` (for example a cancel race or a persistence fault), or when the diagnostic file cannot be read safely. Those runs show only the generic `engine-error`. The full, unscrubbed output always stays in the run folder: Studio’s console-only launch normally leaves `stdout.log` and `stderr.log` (a Lean `log.txt` only if the engine wrote one).

## Date preflight

- **Out-of-sample end cap is the engine's call.** Studio rejects a start after today and an end after yesterday (America/New_York), and enforces shorten-only against a published window. An end override past the configured out-of-sample cutoff but not past the published end is left to Lean; Studio does not mirror that cutoff. Studio’s audited launch config does **not** set `out-of-sample-max-end-date` (it is not in `RunConfigWriter`’s allowlist), so a normal Studio run has no cutoff — the cutoff applies only when the engine is configured with one. When Lean rejects with the recognized message, Studio surfaces the bounded detail described above; otherwise only `engine-error` is shown. Operators can inspect `stdout.log` and `stderr.log` under the Studio results root, plus `log.txt` if Lean wrote it. The stdout/stderr captures are independently capped by configurable `MaxLogBytes` (256 KiB by default) and may be truncated; if none contains the message, its absence is inconclusive.

## Process and UI (deferred)

- **Progress manifest rewrites** under the run gate (`OnOutput`) can contend with cancel/commit when `OutputEventLines` is low. Not fixed: bounded by default (500); durability rules still hold for the terminal write.
- A process that leaves its group **and** strips its run marker escapes tracking.
