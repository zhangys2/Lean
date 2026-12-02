# Studio backtest runner — known limits

Trusted local single-user tool. Not a sandbox for untrusted strategy code.

## Operator recovery

- **No clear-quarantine API.** Admission quarantine (reap-timeout / persistence-fault) lifts only when the host process restarts and no live marker or stored process group remains. Restart Studio to clear it.
- **No child subreaper.** Zombies adopted by an outside parent cannot be reaped; they keep `kill(-pgid, 0)` from returning ESRCH and end as `reap-timeout` plus quarantine. OS/reboot reaping is the recovery path.

## Data and listing

- **Local data gate is “data found”, not full coverage.** One in-range daily/hour row or one minute trade zip admits the request. Studio has no market calendar; missing-day completeness is not claimed. Lean’s `show-missing-data-logs` stays off in the audited run config.
- **Results listing.** Studio-owned folders (`.run-owned` + manifest) appear under `GET /api/results` only when the runner committed `completed`. Failed, cancelled, in-progress and interrupted runs stay on `/api/runs`. Imported folders without a Studio manifest are unchanged.

## Engine diagnostics

- **The engine’s own message is surfaced, bounded and scrubbed.** When the child exits nonzero, Studio stores up to 3 lines / 400 characters of the last captured `stderr.log`, `stdout.log`, or `log.txt` as `failureDetail` (list, detail, and the SSE terminal frame). ANSI/control characters are removed, absolute paths and the home directory become `<path>`, and token/email-like values become `<redacted>`; stack traces are never included. The full, unscrubbed output stays in the run folder (`stdout.log`, `stderr.log`, and the engine’s `log.txt`).

## Date preflight

- **Out-of-sample end cap is the engine's call.** Studio rejects a start after today and an end after yesterday (America/New_York), and enforces shorten-only against a published window. An end override past the configured out-of-sample cutoff but not past the published end is left to Lean, which rejects the run. Studio does not mirror that cutoff, and it shows only the generic failure code `engine-error`; Lean's own message is not surfaced in the UI or API. An operator can look in the run's folder under the Studio results root: `stdout.log` and `stderr.log` hold the engine's captured output (Lean's `log.txt` is there too if the engine wrote one). If none contains the message, its absence is inconclusive: each capture is capped by `MaxLogBytes` (256 KiB by default) and may be truncated.

## Process and UI (deferred)

- **Progress manifest rewrites** under the run gate (`OnOutput`) can contend with cancel/commit when `OutputEventLines` is low. Not fixed: bounded by default (500); durability rules still hold for the terminal write.
- A process that leaves its group **and** strips its run marker escapes tracking.
