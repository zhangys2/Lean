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

## Workspace runs

`POST /api/workspace/runs` with `{ path, sourceHash, settings }` compiles one
workspace file plus `shared/**/*.cs` and backtests exactly that build; built-in
strategies keep running through `POST /api/backtests` unchanged. `sourceHash` is
the saved file's hash from the editor API. The build references the five Lean
assemblies beside the configured launcher — plus `Python.Runtime.dll`,
`QuantConnect.Configuration.dll` and `NodaTime.dll` when they sit beside the
launcher, engine identities that catalog built-in sources require
(`QCAlgorithm.Log` has a `PyObject` overload, so any strategy calling `Log`
fails CS0012 without Python.Runtime; `WLParityDemo` reads `Config.Get`; the
WLPhase4Transactions* algorithms bind market-hours APIs whose signatures
expose NodaTime's `DateTimeZone`) — uses the
fixed assembly name
`WLStyle.Workspace.Strategy` with a portable pdb, and must yield exactly one
runnable `WLStrategyBase` type (metadata reads only; the assembly is never
loaded into Studio), and that type must be declared in the selected file — a
strategy that lives only in `shared/**` is refused (decided from the build's
portable pdb, so a partial class with a part in the selected file counts).
`settings.strategy` is not authoritative — the compiled file defines the
strategy. A workspace descriptor uses only facts from its own bytes plus the
engine contract: a workspace type that shares a built-in's name does not
inherit the built-in's pinned settings. `settings.parameters` are validated
against the parameters read from the exact compiled snapshot (see below);
unknown, non-editable or out-of-range values are refused with **400** and no
run starts, and only supplied values reach Lean through the existing
parameter path.

Responses: **202** `{ id, status, resultUrl }` as `/api/backtests`;
**409** `source-changed` when the file no longer matches, also if it (or a
compiled shared file) changes during the compile; **409** `another-run-active`,
checked before compiling and again at admission; **422** `compile-failed` with
the existing diagnostic shape (compile errors, zero or several strategies, or
the one strategy not declared in the selected file); **400** for bad paths or
settings, and for a compiled source path that is nested deeper or longer than
the run delete budget allows (the run would otherwise be undeletable; refused
before any run folder is created, naming the file); **404** for a missing file;
**429** when a compile is already running. Same body cap, login and CSRF
protection as the existing endpoints. If the client disconnects during the
compile or before admission, the compile is cancelled and no run starts; after
the run is created a disconnect changes nothing. No failure before admission
creates a run folder.

The run snapshots the compiled bytes into its `build/` folder under the fixed
name and launches them through the existing digest checks — never the
configured DLL or an earlier build. Before launch the exact compiled sources
are written read-only to the run's `source/` folder, keeping relative paths,
and the manifest records the workspace path, per-file hashes and one aggregate
hash (`workspaceSource`; `sourceRevision` carries the aggregate hash).
`GET /api/runs/{id}/source` returns them (`404 source-unavailable` for runs
without a record, `409 source-changed` if a stored file no longer matches its
recorded hash). History shows the recorded source hash instead of
"unavailable", and the run view describes a workspace run from its own manifest
record — never from a built-in catalog entry of the same name. A run whose source
record is present but invalid still shows its recorded dates, resolution, capital,
sizer and costs, but not its strategy, symbols or parameters. Run deletion and
its fingerprint cover `source/` automatically (the fingerprint walks the whole
run tree). Manifests written before these fields existed still load and show as
before.

## Workspace folder rules

Every directory whose name starts with `.` is skipped — without descending —
when listing, snapshotting or compiling, so a workspace that is a git repo
(`.git` with its many entries) never hits the 10,000-entry traversal limit and
Studio's own files never count as sources. Files whose names start with `.`
(`.hidden.cs`, AppleDouble `._Foo.cs`, Studio's own temporary files) are
skipped the same way, so a stray dot-file breaks no listing, snapshot, compile,
run or create. API paths with a segment starting with `.` are refused with
**400** at any depth, which keeps `.studio/` (below) and `.git/` unreachable
through the source API. Studio never runs git and works without a repo.

## Parameters from source

`GET /api/workspace/parameters?path=` reads the strategy class declared in that
file — all its partial parts plus base classes found in the same compiled set
(the file plus `shared/**`) — from Roslyn syntax trees only
(`Microsoft.CodeAnalysis.CSharp`; no strategy code is run or loaded). It returns
`{ path, sourceHash, strategy, parameters }`, each parameter with `name`,
`type`, `default`, `min`, `max`, `step`, `editable` and `reason`. The real
overload is `AddParameter<T>(name, defaultValue, minValue, maxValue, step)`.
An explicit type argument (`AddParameter<decimal>("x", 2, 0, 10, 1)`) sets the
type — int, decimal or double; anything else is not editable. Without one, the
type is inferred exactly as C# infers `T`: int with double is double, int with
decimal is decimal, double with decimal does not compile and is not editable,
and any other literal type (float, long, uint, ...) is not editable. Only bare
`AddParameter(...)`, `this.AddParameter(...)` and `base.AddParameter(...)`
calls count — a call on another object does not. Literals, negative numbers,
numeric suffixes, named arguments and omitted arguments are understood. A call
with any non-literal argument, inside a loop, condition, lambda, local function
or `catch`, or on the right of `&&`, `||` or `??`, is listed as **set in code**
and is not editable. There is one row per exact name: duplicate names collapse
into a single not-editable row, and names differing only by letter case are
listed as separate rows, not editable, with a reason — the engine treats them
as distinct parameters, so neither duplicates nor case-differing names ever
block a run (the case-collision error stays for built-in catalog metadata). A
non-literal name is not listed at all. Base classes are resolved by full type
name across all partial parts (the base list may sit on any part), respecting
namespaces: a qualified base name must match exactly, an unqualified one is
looked up through the class's own and enclosing namespaces and the file's
`using` lines. When the chain cannot be resolved with certainty, the strategy's
own parameters are listed not editable with a reason instead of being guessed
from a class that happens to have the same name. Broken syntax never causes a
500 — what cannot be read is simply not listed. A workspace run derives the
same parameters from the exact compiled snapshot (not the live file) and
validates `settings.parameters` with the existing checks: unknown, non-editable
or out-of-range values are **400** with no run, and only supplied values are
passed to Lean. Built-in strategies are unchanged.

## Remembered settings

Per strategy, Studio remembers symbols, dates, capital, margin, sizer and
amount, costs, parameters and resolution at
`<workspace>/.studio/strategies/<path>.json` with a stable random `id`.
`GET`/`PUT /api/workspace/settings?path=` read and write them; PUT carries the
`baseRevision` it was based on (**409** with the current revision on mismatch,
as for source files). Writes are atomic and flushed, bounded (64 KiB), and
unknown fields are refused. Only structure is checked at write time (correct
JSON types, bounded lengths) — a user mid-edit can store incomplete or currently
invalid values; full validation stays at run time. A missing file gives empty
settings; a corrupt file is a clear **422** `settings-corrupt` (with its
revision, so an explicit PUT can replace it), is never overwritten silently, and
does not block reading or running the source. The strategy `id` is created on
first need (first settings write or first run), is recorded in a workspace
run's manifest as `strategyId` and exposed in the run view, so runs can be
found after a rename; old manifests still load and show no id. The id is not
created for a source that no longer exists (renamed or deleted while the
compile ran) — without the source, the run has no id and no settings file is
created. A settings file whose source does not exist is a **leftover**: New,
Clone, Rename and Restore to that path never inherit it — it is moved aside,
without loss (bytes and id intact), to a unique dot-name next to it that the
settings API never reads. The one exception: restoring the trash entry those
settings belong to (same hash) uses them.

## Strategy files

`GET /api/workspace/strategies` lists workspace strategies (`path`, `folder`,
`name`; `shared/**` marked `shared`) and built-ins (`typeName`, `displayName`,
read-only, plus `cloneable` and a `reason` computed by the same code the clone
uses). All mutations hold the workspace lock, refuse links, respect the
file and size limits, and never overwrite an existing target — an atomic
no-replace rename, not check-then-write (**409** on conflict):

- `POST /api/workspace/strategies/create` `{ path }` creates from a template
  that compiles, runs on the local SPY data, opts in to symbols and sizer
  overrides the way `StudioSmaCrossWLStyle` does, and declares two literal
  parameters. The class name comes from the file name, which must be a valid
  C# identifier and not a keyword — reserved or contextual (`record`, `file`,
  `required`, `scoped`, `partial`, `var`, `dynamic`, `nint`, ...) — and not
  `WLStrategyBase` (**400** otherwise).
- `POST /api/workspace/strategies/clone` `{ path, sourcePath }` clones a
  workspace file, renaming the strategy class (declaration, constructors and
  self-references, through syntax tokens) to match the target file name and
  copying the settings under a new `id`. The rename refuses (**400**) when it
  could change meaning: the old name is also declared in the file as anything
  else (member, local, parameter, other type), the new name is already used as
  an identifier in the file, or a reference after a dot would bind to something
  else (only the class's own namespace or enclosing type on the left of the dot
  is renamed). `{ path, builtIn }` clones a catalog built-in from its source in
  `Algorithm.CSharp/WLStyle` of the configured Lean checkout, matched by parsed
  type name — never by a client-supplied path. A built-in whose source file
  declares several runnable strategies is refused (**400**), because the
  single-file copy could never run; one with no source file there is a **404**.
  A strategy whose partial parts span several files is refused rather than
  copied broken.
- `POST /api/workspace/strategies/rename` `{ path, newPath, sourceHash }` moves
  the source and its settings file and keeps the `id`; the class name stays and
  past runs are untouched. Everything is checked before anything moves: no
  compile running, the source exists and matches the hash, the target differs
  from the source (same path: **400**, nothing touched), the target source is
  absent, and the target settings are absent or a leftover (moved aside, never
  inherited, never deleted). Then the source moves, then the settings; a failed
  source move leaves the settings byte-identical at the old path, and an
  interrupted rename is completed by a retry — a source already at the target
  with the expected hash is recognized as this rename's own earlier move.
- `POST /api/workspace/strategies/delete` `{ path, sourceHash }` moves source
  and settings to `.studio/trash/<timestamp>-<random>/` with the original path
  and content hashes recorded in `origin.json` (written before any move).
  Nothing is deleted permanently. `GET /api/workspace/trash` lists entries;
  `POST /api/workspace/trash/restore` `{ id, path? }` checks both targets and
  compares hashes before moving either file, so a refusal leaves the trash
  entry complete; files already back with the recorded bytes are skipped, a
  different existing target is a **409** conflict, and the entry is removed
  only when everything is restored. Past runs are kept.
- `POST /api/workspace/strategies/restore-run` `{ runId, path }` writes that
  run's selected source — verified against its recorded hash — as a new file.
  `shared/**` is not changed; the response lists the shared files that now
  differ from the run's.

Rename and delete require the source hash (**409** `source-changed` semantics on
mismatch) and are refused with **409** `compile-busy` while a compile of the
workspace is running; independently, the compile's post-build aggregate re-check
discards any build whose sources moved mid-build, so no stale build can be
admitted even if a move races a compile.

## Tests

The real-engine integration tests are **not hermetic**: they need the checkout's **Release** artifacts
(`Launcher/bin/Release/QuantConnect.Lean.Launcher.dll`, `QuantConnect.Algorithm.CSharp.dll` and its
pdb) and the local market `Data/` tree. Build the solution in Release and keep the data folder in
place before running the Studio suite.