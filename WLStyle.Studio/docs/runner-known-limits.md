# Studio backtest runner — known limits

Trusted local single-user tool. Not a sandbox for untrusted strategy code.

## Operator recovery

- **No clear-quarantine API.** Admission quarantine (reap-timeout / persistence-fault) lifts only when the host process restarts and no live marker or stored process group remains. Restart Studio to clear it.
- **No child subreaper.** Zombies adopted by an outside parent cannot be reaped; they keep `kill(-pgid, 0)` from returning ESRCH and end as `reap-timeout` plus quarantine. OS/reboot reaping is the recovery path.

## Data and listing

- **Local data gate is “data found”, not full coverage.** One in-range daily/hour row or one minute trade zip admits the request. Studio has no market calendar; missing-day completeness is not claimed. Lean’s `show-missing-data-logs` stays off in the audited run config.
- **Results listing.** Studio-owned folders (`.run-owned` + manifest) appear under `GET /api/results` only when the runner committed `completed`. Failed, cancelled, in-progress and interrupted runs stay on `/api/runs`. Imported folders without a Studio manifest are unchanged.

## Date preflight

- **Out-of-sample end cap is the engine's call.** Studio rejects a start after today and an end after yesterday (America/New_York), and enforces shorten-only against a published window. An end override between the published job end and the configured out-of-sample cutoff is left to Lean, which fails the run with its own message; Studio does not mirror that cutoff.

## Process and UI (deferred)

- **Progress manifest rewrites** under the run gate (`OnOutput`) can contend with cancel/commit when `OutputEventLines` is low. Not fixed: bounded by default (500); durability rules still hold for the terminal write.
- A process that leaves its group **and** strips its run marker escapes tracking.
