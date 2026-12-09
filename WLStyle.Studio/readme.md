# WLStyle Studio

Local, single-user research host for WLStyle strategies: a read-only results viewer, a backtest
runner, an optimizer viewer, a strategy editor and run history. It binds to loopback only and never
loads a strategy assembly into the host process.

## Capability declaration (P5-G / form v3)

The catalog verifies `WLStrategyBase` subclasses with `System.Reflection.Metadata` (base-type walk;
no `Assembly.Load`, no execution). When the engine build satisfies the P5-G adapter contract, the
**six base keys** (`wl-start`, `wl-end`, `wl-cash`, `wl-margin-factor`, `wl-commission`, `wl-slippage`)
are **applicable** for every verified type: a blank field means **omit the override** (engine default).
Date overrides are **shorten-only** against the published job window (same rule as
`ValidateEffectiveWindow`); the future end cap uses the algorithm equity zone (`America/New_York`),
not UTC yesterday.

Opt-in keys (`wl-symbols`, `wl-sizer` / `wl-sizer-amount`) still require
`[WLStudioCapabilities]` on the strategy; a missing attribute / version mismatch fails **closed** to
**unknown**. Lean rejects a supplied opt-in key the running strategy does not honour. Resolution,
symbols and sizer that are non-applicable and unpublished are not required by the form or the
server (engine defaults); the local-data gate runs only when an effective window and a checkable
universe/resolution are known.

The run view shows the **catalog universe, not manifest text**: symbols, traded symbols and the
recorded `wl-symbols` value are projected only as the full admitting set (no subsets or duplicates).

Backtest requests may opt into chart capture with `captureCharts: { enabled: true, symbols: [...], indicators: [...] }`.
The catalog must verify the selected strategy as a `WLStrategyBase` subclass. Studio accepts 1–8 unique
uppercase engine-format symbols and any unique subset of SMA, EMA, BB, RSI, MACD, and ATR. It writes
`wl-charts=true`, `wl-charts-symbols`, and (when selected) `wl-charts-indicators`; omitted capture
leaves the existing Lean parameters unchanged. The Backtest form seeds chart symbols from the catalog-published
strategy universe, else from the symbols typed for the run, else it leaves the field empty: it never invents a
ticker or keeps another strategy's, and an empty field must be filled before capture can be submitted. Chart
capture is off unless explicitly checked and remains subject to the engine's bounded artifact budgets.

### Limits of the declaration check

- The strategy and engine assemblies are read with a **64 MiB ceiling** (`StudioCapabilityReader.MaxAssemblyBytes`); a larger file is treated as unreadable and fails closed to `unknown`.
- A start request body is capped at **6.3 MB** (`BacktestsEndpoints.MaxBodyBytes`), also for chunked bodies.
- The engine DLL is **re-verified by digest at launch**; a replacement between that check and the child's load is not excluded. This is a same-user local race on a single-user tool, and running the launcher from a pinned copy of the tree is deliberately not done.
- Chart artifacts are opened only as regular files inside the run's chart folder; symlinks, FIFOs, devices and sockets are refused. A **hard link** to another file is not detected and is served under its in-folder name. The regular-file check can race another process that swaps the entry for a FIFO before the descriptor is opened, so the open may block before containment is verified. The non-Linux, non-Windows fallback checks file attributes only, so it does not prove the entry is a regular file.

## Tests

The real-engine integration tests are **not hermetic**: they need the checkout's **Release** artifacts
(`Launcher/bin/Release/QuantConnect.Lean.Launcher.dll`, `QuantConnect.Algorithm.CSharp.dll` and its
pdb) and the local market `Data/` tree. Build the solution in Release and keep the data folder in
place before running the Studio suite.